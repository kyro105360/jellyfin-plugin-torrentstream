using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Jellyfin.Plugin.TorrentStream;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

static void Check(bool ok,string message) { if(!ok) throw new InvalidOperationException(message); }
static int FreePort() {
    using var l=new TcpListener(IPAddress.Loopback,0);
    l.Start(); return ((IPEndPoint)l.LocalEndpoint).Port;
}
static async Task Until(Func<bool> condition,string failure,int milliseconds=5000) {
    using var deadline=new CancellationTokenSource(milliseconds);
    try { while(!condition()) await Task.Delay(25,deadline.Token); }
    catch(OperationCanceledException) { throw new InvalidOperationException(failure); }
}
static async Task<HttpResponseMessage> Fetch(HttpClient client,string url,long start,long end,CancellationToken ct=default) {
    using var request=new HttpRequestMessage(HttpMethod.Get,url);
    request.Headers.Range=new RangeHeaderValue(start,end);
    return await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
}
static async Task Cancelled(Task<HttpResponseMessage> task) {
    try { using var response=await task; throw new InvalidOperationException("Abandoned range returned a response instead of cancelling"); }
    catch(OperationCanceledException) { }
}
const string hash="0123456789abcdef0123456789abcdef01234567";
const string name="video.mkv";
const string key="qbt_regression_only";
const int pieceSize=4096;
var root=Path.Combine(Path.GetTempPath(),"torrentstream-regression-"+Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var path=Path.Combine(root,name);
var data=Enumerable.Range(0,pieceSize*3).Select(i=>(byte)(i%251)).ToArray();
await File.WriteAllBytesAsync(path,data);
var port=FreePort();
int loginCount=0, middleReady=0, statesCalls=0, filesCalls=0, propertyCalls=0, sequential=0, toggleCalls=0, checking=0, removed=0;
using var fake=new HostBuilder()
    .ConfigureLogging(l=>l.ClearProviders())
    .ConfigureWebHost(web=>web.UseKestrel(o=>o.Listen(IPAddress.Loopback,port)).Configure(app=>app.Run(async ctx=>{
        string endpoint=ctx.Request.Path.Value ?? "";
        if(endpoint=="/api/v2/auth/login") {
            Interlocked.Increment(ref loginCount);
            var form=await ctx.Request.ReadFormAsync();
            if(form["username"]!="user" || form["password"]!="pass") {await ctx.Response.WriteAsync("Fails.");return;}
            ctx.Response.Cookies.Append("SID","regression",new CookieOptions{Path="/"});
            await ctx.Response.WriteAsync("Ok.");return;
        }
        if(ctx.Request.Headers.Authorization.ToString()!="Bearer "+key && ctx.Request.Cookies["SID"]!="regression") {
            ctx.Response.StatusCode=403;return;
        }
        switch(endpoint) {
            case "/api/v2/torrents/info":
                if (Volatile.Read(ref removed)==1) { await ctx.Response.WriteAsJsonAsync(Array.Empty<object>()); break; }
                await ctx.Response.WriteAsJsonAsync(new[]{new {hash,save_path=root,download_path="",content_path=path,state=Volatile.Read(ref checking)==1?"checkingDL":"downloading",progress=0.66,seq_dl=Volatile.Read(ref sequential)==1}});break;
            case "/api/v2/torrents/files":
                Interlocked.Increment(ref filesCalls);
                await ctx.Response.WriteAsJsonAsync(new[]{new {index=0,name,size=data.Length,priority=1,progress=0.66,piece_range=new[]{0,2}}});break;
            case "/api/v2/torrents/properties":
                Interlocked.Increment(ref propertyCalls);
                await ctx.Response.WriteAsJsonAsync(new {piece_size=pieceSize});break;
            case "/api/v2/torrents/pieceStates":
                Interlocked.Increment(ref statesCalls);
                await ctx.Response.WriteAsJsonAsync(new[]{2,Volatile.Read(ref middleReady)==1?2:0,2});break;
            case "/api/v2/torrents/toggleSequentialDownload":
                var toggle=await ctx.Request.ReadFormAsync();
                Check(toggle["hashes"]==hash,"Sequential change must target only the matching torrent");
                Interlocked.Increment(ref toggleCalls);
                Volatile.Write(ref sequential,Volatile.Read(ref sequential)==0?1:0);
                break;
            default:ctx.Response.StatusCode=404;break;
        }
    }))).Build();
await fake.StartAsync();
var config=new Config {Enabled=true,QbitUrl=$"http://127.0.0.1:{port}",QbitApiKey=key,QbitUsername="user",QbitPassword="pass",DownloadDirectories=root,StreamPort=FreePort(),PieceWaitSeconds=10,ApiTimeoutSeconds=5,PreCacheDownloads=true,AutoSequentialDownload=true,PreCacheIntervalSeconds=60};
Plugin.Instance=new Plugin{Configuration=config};
using var api=new Qbit();
var logger=new CaptureLogger();
using var bridge=new Bridge(api,logger);
try {
    await bridge.StartAsync(default);
    await Until(()=>bridge.Ready,"Bridge did not start");
    await Until(()=>Volatile.Read(ref toggleCalls)==1,"Background cache did not warm and enable sequential mode");
    Check(statesCalls>=1 && filesCalls==1 && propertyCalls==1,"Background cache was not warmed before playback");
    var torrent=await api.Resolve(path,default);
    await api.ById(hash,0,default);
    Check(filesCalls==1 && propertyCalls==1,"Playback repeated cached metadata requests");
    await api.WarmOnce(true,default);
    Check(toggleCalls==1,"Sequential mode was toggled off on a second pass");
    Check(torrent is {Complete:false},"Expected an incomplete matching torrent");
    // Startup readiness uses real qBittorrent API metadata, never a media probe.
    var readiness = new Readiness(bridge, Microsoft.Extensions.Logging.Abstractions.NullLogger<Readiness>.Instance);
    Check(!await readiness.CheckAsync(path, default), "Missing middle piece must suppress readiness");
    Check(await readiness.CheckIncompleteAsync(path, default) == (true, false), "Known incomplete file should be identified while waiting");
    var beforeCache = Volatile.Read(ref statesCalls);
    Check(!await readiness.CheckAsync(path, default) && statesCalls == beforeCache, "Negative result was not cached");
    Volatile.Write(ref middleReady, 1);
    Check(!await readiness.CheckAsync(path, default), "Cache should be short-lived but stable");
    await Task.Delay(2100); // Shared piece map must be refreshed, not trusted indefinitely.
    var fresh = new Readiness(bridge, Microsoft.Extensions.Logging.Abstractions.NullLogger<Readiness>.Instance);
    Check(await fresh.CheckAsync(path, default), "All required pieces must allow readiness");
    Check(await fresh.CheckIncompleteAsync(path, default) == (true, true), "Startup-ready incomplete file should retain its classification");
    beforeCache = Volatile.Read(ref statesCalls);
    Check(await fresh.CheckAsync(path, default) && statesCalls == beforeCache, "Positive result was not cached");
    Volatile.Write(ref middleReady, 0);
    await Task.Delay(2100);
    var beforeShared = Volatile.Read(ref statesCalls);
    var maps = await Task.WhenAll(Enumerable.Range(0,12).Select(_=>api.States(hash,default)));
    Check(maps.All(m=>m.SequenceEqual(new byte[]{2,0,2})) && statesCalls==beforeShared+1,"Concurrent piece requests were not deduplicated");
    Check(!await fresh.CheckAsync(path + ".missing", default), "Missing file allowed");
    Check(await fresh.CheckIncompleteAsync(path + ".missing", default) == (false, false), "Unknown file was classified as incomplete");

    const long mib = Readiness.MiB;
    var sample = new TorrentFile(hash, 0, "movie.mkv", 100*mib, 0, 99, mib, true, false);
    var pieceStates = Enumerable.Repeat((byte)2, 64).Concat(new byte[36]).ToArray();
    Check(Readiness.EnoughPieces(sample, pieceStates, 64*mib, sample.Size), "64 contiguous MiB should pass");
    pieceStates[0] = 0;
    Check(!Readiness.EnoughPieces(sample, pieceStates, 64*mib, sample.Size), "Missing header piece passed");
    pieceStates[0] = 2; pieceStates[23] = 1;
    Check(!Readiness.EnoughPieces(sample, pieceStates, 64*mib, sample.Size), "Unverified piece passed");
    pieceStates[23] = 2;
    Check(!Readiness.EnoughPieces(sample with { Aligned = false }, pieceStates, 64*mib, sample.Size), "Unaligned overlap was not checked");
    Check(!Readiness.EnoughPieces(sample, pieceStates, 64*mib, 63*mib), "Short file passed");
    Check(!Readiness.EnoughPieces(sample with { Checking = true }, pieceStates, 64*mib, sample.Size), "Checking torrent passed");
    var mp4 = sample with { Path = "movie.mp4" };
    Check(!Readiness.EnoughPieces(mp4, pieceStates, 64*mib, sample.Size), "MP4 missing tail passed");
    Array.Fill(pieceStates, (byte)2, 96, 4);
    Check(Readiness.EnoughPieces(mp4, pieceStates, 64*mib, sample.Size), "MP4 with verified tail rejected");
    string url=bridge.Url(torrent!);
    Check(loginCount==0,"Bearer authentication must skip cookie login");

    using var client=new HttpClient{Timeout=TimeSpan.FromSeconds(25)};
    async Task AssertRange(long start,long end) {
        using var result=await Fetch(client,url,start,end);
        Check(result.StatusCode==HttpStatusCode.PartialContent,"Expected 206 for downloaded range");
        Check(result.Content.Headers.ContentRange?.From==start && result.Content.Headers.ContentRange?.To==end,"Wrong Content-Range");
        var bytes=await result.Content.ReadAsByteArrayAsync();
        Check(bytes.SequenceEqual(data.Skip((int)start).Take((int)(end-start+1))),"Incorrect returned bytes");
    }
    await AssertRange(0,127);
    await AssertRange(pieceSize*2,pieceSize*2+127);
    using(var head=await client.SendAsync(new HttpRequestMessage(HttpMethod.Head,url))) {
        Check(head.IsSuccessStatusCode && head.Content.Headers.ContentLength==data.Length,"HEAD should advertise final file length");
    }
    using(var invalid=await Fetch(client,url,data.Length,data.Length+10)) {
        Check((int)invalid.StatusCode==416,"Out-of-range request must be rejected");
    }

    // A second viewer is not blocked or cancelled by a pending seek.
    using(var seek=new CancellationTokenSource()) {
        int waits=logger.Count("TorrentStream waiting");
        int cancels=logger.Count("TorrentStream request cancelled");
        var pending=Fetch(client,url,pieceSize,pieceSize+127,seek.Token);
        await Until(()=>logger.Count("TorrentStream waiting")>waits,"Missing-piece request never waited");
        await AssertRange(0,127);
        seek.Cancel();
        await Cancelled(pending);
        await Until(()=>logger.Count("TorrentStream request cancelled")>cancels,"Disconnect did not cancel the pending piece wait");
        await AssertRange(0,127);
    }
    // More than the 32-slot capacity over repeated abandoned seeks must not leak slots.
    // Cancel each batch before the piece timeout, then prove a new range works.
    for(int batch=0;batch<3;batch++) {
        using var abandon=new CancellationTokenSource();
        int waits=logger.Count("TorrentStream waiting");
        int cancels=logger.Count("TorrentStream request cancelled");
        var requests=Enumerable.Range(0,12).Select(_=>Fetch(client,url,pieceSize,pieceSize+127,abandon.Token)).ToArray();
        await Until(()=>logger.Count("TorrentStream waiting")>=waits+requests.Length,"Not all concurrent ranges reached the wait");
        abandon.Cancel();
        await Task.WhenAll(requests.Select(Cancelled));
        await Until(()=>logger.Count("TorrentStream request cancelled")>=cancels+requests.Length,"Abandoned requests did not cancel");
        await AssertRange(0,127);
    }
    // Timeout before any media bytes are sent returns 504; new seeks still work.
    using(var deadline=await Fetch(client,url,pieceSize,pieceSize+127)) {
        Check((int)deadline.StatusCode==504,"Missing-piece timeout should return 504");
    }
    await AssertRange(0,127);
    // A waiting request resumes once the missing piece becomes verified.
    int before=logger.Count("TorrentStream waiting");
    var resume=AssertRange(pieceSize,pieceSize+127);
    await Until(()=>logger.Count("TorrentStream waiting")>before,"Request did not wait for verification");
    Volatile.Write(ref middleReady,1);
    await resume;
    Check(loginCount==0,"API-key streaming must never call the login endpoint");

    // A rejected key does not silently fall back to username/password.
    using(var invalidKey=new Qbit()) {
        invalidKey.Configure(new Config{QbitUrl=config.QbitUrl,QbitApiKey="wrong",QbitUsername="user",QbitPassword="pass",DownloadDirectories=root});
        try { await invalidKey.States(hash,default); throw new InvalidOperationException("Invalid key was accepted"); }
        catch(HttpRequestException ex) when(ex.StatusCode==HttpStatusCode.Forbidden) { }
        Check(loginCount==0,"Invalid API key fell back to cookie login");
    }
    using(var legacy=new Qbit()) {
        legacy.Configure(new Config{QbitUrl=config.QbitUrl,QbitUsername="user",QbitPassword="pass",DownloadDirectories=root});
        Check((await legacy.States(hash,default)).SequenceEqual(new byte[]{2,2,2}),"Legacy cookie authentication failed");
        await legacy.States(hash,default);
        Check(loginCount==1,"Legacy session was not reused");
    }
    Volatile.Write(ref checking,1);
    await Task.Delay(2100);
    Check((await api.States(hash,default)).Length==0,"Rechecking torrent reused old verified pieces");
    Volatile.Write(ref checking,0);
    await Task.Delay(2100);
    Check((await api.States(hash,default)).SequenceEqual(new byte[]{2,2,2}),"Fresh verified map not recovered");
    Volatile.Write(ref removed,1);
    await Task.Delay(2100);
    try { await api.States(hash,default); throw new InvalidOperationException("Removed torrent reused cache"); }
    catch(FileNotFoundException) { }
    Console.WriteLine("PASS: ranges, concurrent viewer, cancelled seeks, timeout recovery, verified-piece resume, API key and legacy authentication");
} finally {
    await bridge.StopAsync(default);
    await fake.StopAsync();
    Directory.Delete(root,true);
}
sealed class CaptureLogger : ILogger<Bridge> {
    private readonly ConcurrentQueue<string> _messages=new();
    public int Count(string prefix)=>_messages.Count(m=>m.StartsWith(prefix,StringComparison.Ordinal));
    public IDisposable? BeginScope<TState>(TState state) where TState:notnull=>null;
    public bool IsEnabled(LogLevel level)=>true;
    public void Log<TState>(LogLevel level,EventId id,TState state,Exception? exception,Func<TState,Exception?,string> formatter)=>_messages.Enqueue(formatter(state,exception));
}
