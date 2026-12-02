using System.Net;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace Jellyfin.Plugin.TorrentStream;

public sealed class Bridge : BackgroundService
{
    public Qbit Api { get; }
    private readonly ILogger<Bridge> _log;
    private readonly HttpListener _listener = new();
    private readonly string _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private int _port;
    private int _wait;
    private volatile bool _enabled;
    public bool Enabled => _enabled;
    private readonly SemaphoreSlim _slots = new(32,32);
    public bool Ready => _listener.IsListening;
    public Bridge(Qbit api, ILogger<Bridge> log) { Api=api; _log=log; }
    public string Url(TorrentFile f) => $"http://127.0.0.1:{_port}/{_token}/{f.Hash}/{f.Index}/{Uri.EscapeDataString(Path.GetFileName(f.Path))}";
    protected override async Task ExecuteAsync(CancellationToken ct) {
        try {
            var config = Plugin.Instance?.Configuration;
            if (config is null) { _log.LogWarning("TorrentStream configuration unavailable at startup; streaming disabled"); return; }
            if (!config.Enabled) { _log.LogInformation("TorrentStream disabled in plugin settings"); return; }
            if (config.StreamPort is < 1025 or > 65535) throw new ArgumentException("Stream port must be between 1025 and 65535");
            _port = config.StreamPort;
            _wait = Math.Clamp(config.PieceWaitSeconds,5,600);
            Api.Configure(config);
            _enabled = true;
            _listener.Prefixes.Add($"http://127.0.0.1:{_port}/"); _listener.Start();
            _log.LogInformation("TorrentStream listening on loopback port {Port}",_port);
            while(!ct.IsCancellationRequested) {
                var ctx=await _listener.GetContextAsync().WaitAsync(ct);
                if(!_slots.Wait(0)) {ctx.Response.StatusCode=503; ctx.Response.Close(); continue;}
                _=Handle(ctx,ct);
            }
        } catch(OperationCanceledException) when(ct.IsCancellationRequested) { }
        catch(Exception ex) { _log.LogError(ex,"TorrentStream listener stopped; incomplete playback will fail closed"); }
        finally { _listener.Close(); }
    }
    private static (long Start,long End,bool Partial) Range(string? header,long size) {
        if(string.IsNullOrEmpty(header)) return (0,size-1,false);
        var m=Regex.Match(header.Trim(),@"^bytes=(\d*)-(\d*)$");
        if(!m.Success) throw new FormatException();
        var a=m.Groups[1].Value; var b=m.Groups[2].Value;
        if(a.Length==0) {if(!long.TryParse(b,out long suffix)||suffix<=0) throw new FormatException();return(Math.Max(0,size-suffix),size-1,true);}
        if(!long.TryParse(a,out long start)) throw new FormatException();
        long end=size-1;
        if(b.Length>0) {if(!long.TryParse(b,out end)) throw new FormatException();end=Math.Min(end,size-1);}
        if(start>=size||end<start) throw new FormatException(); return(start,end,true);
    }
    private async Task Handle(HttpListenerContext ctx,CancellationToken ct) {
        var response=ctx.Response; bool started=false;
        try {
            var parts=ctx.Request.Url!.AbsolutePath.Split('/',StringSplitOptions.RemoveEmptyEntries);
            if(ctx.Request.RemoteEndPoint is null || !IPAddress.IsLoopback(ctx.Request.RemoteEndPoint.Address) || parts.Length!=4 || parts[0]!=_token || !int.TryParse(parts[2],out int index)) { response.StatusCode=404; return; }
            if(ctx.Request.HttpMethod is not ("GET" or "HEAD")) {response.StatusCode=405;return;}
            var f=await Api.ById(parts[1],index,ct);
            (long start,long end,bool partial) range;
            try {range=Range(ctx.Request.Headers["Range"],f.Size);} catch(FormatException) {response.StatusCode=416;response.Headers["Content-Range"]=$"bytes */{f.Size}";return;}
            response.StatusCode=range.partial?206:200; response.ContentType="application/octet-stream";
            response.Headers["Accept-Ranges"]="bytes";response.Headers["Cache-Control"]="no-store";
            if(range.partial) response.Headers["Content-Range"]=$"bytes {range.start}-{range.end}/{f.Size}";
            response.ContentLength64=range.end-range.start+1;
            if(ctx.Request.HttpMethod=="HEAD") return;
            await using var file=new FileStream(f.Path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,262144,FileOptions.Asynchronous|FileOptions.RandomAccess);
            byte[] buffer=new byte[262144]; int[] states=[]; long polled=0;
            for(long pos=range.start;pos<=range.end;) {
                int count=(int)Math.Min(buffer.Length,Math.Min(range.end-pos+1,f.PieceSize-pos%f.PieceSize));
                // For an unaligned multi-file entry, check every possible overlapping piece.
                long low=f.First+pos/f.PieceSize;
                long high=Math.Min(f.Last,f.First+(pos+count-1+(f.Aligned?0:f.PieceSize-1))/f.PieceSize);
                if(low>high) throw new IOException("Invalid piece mapping");
                long begin=Stopwatch.GetTimestamp();bool waiting=false;
                while(true) {
                    if(states.Length==0||Stopwatch.GetElapsedTime(polled).TotalMilliseconds>=500) {states=await Api.States(f.Hash,ct);polled=Stopwatch.GetTimestamp();}
                    bool ready=high<states.Length;
                    for(long n=low;ready&&n<=high;n++) ready=states[(int)n]==2;
                    if(ready) {if(waiting)_log.LogInformation("TorrentStream resumed {Hash}/{Index} at {Position}",f.Hash,f.Index,pos);break;}
                    if(Stopwatch.GetElapsedTime(begin).TotalSeconds>=_wait)throw new TimeoutException("Missing torrent piece timed out");
                    if(!waiting){_log.LogInformation("TorrentStream waiting {Hash}/{Index} at {Position}",f.Hash,f.Index,pos);waiting=true;}
                    await Task.Delay(250,ct);
                }
                file.Position=pos; await file.ReadExactlyAsync(buffer.AsMemory(0,count),ct);
                started=true;
                using var writeTimeout=CancellationTokenSource.CreateLinkedTokenSource(ct);writeTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                await response.OutputStream.WriteAsync(buffer.AsMemory(0,count),writeTimeout.Token);
                pos+=count;
            }
        } catch(Exception ex) {
            _log.LogDebug(ex,"TorrentStream request interrupted");
            if(!started) {try{response.StatusCode=502;response.ContentLength64=0;}catch{}}
            else {try{response.Abort();}catch{}}
        } finally {try{response.Close();}catch{} _slots.Release();}
    }
}
