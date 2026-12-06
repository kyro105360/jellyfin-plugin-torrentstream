using System.Net;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TorrentStream;

public sealed class Bridge : BackgroundService
{
    public Qbit Api { get; }
    private readonly ILogger<Bridge> _log;
    private readonly string _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private int _port;
    private int _wait;
    private volatile bool _enabled;
    public bool Enabled => _enabled;
    public bool Ready => _enabled;
    private readonly SemaphoreSlim _slots = new(32,32);
    public Bridge(Qbit api, ILogger<Bridge> log) { Api=api; _log=log; }
    public string Url(TorrentFile f)
    {
        var fileName = Path.GetFileName(f.Path);
        // Jellyfin's metadata-based Matroska keyframe extractor treats an .mkv Path as a
        // local file. TorrentStream supplies an HTTP bridge URL, so keep that URL extensionless
        // to skip the invalid file probe. MediaSourceInfo.Container remains unchanged for FFmpeg.
        var proxyLeaf = string.Equals(Path.GetExtension(fileName), ".mkv", StringComparison.OrdinalIgnoreCase)
            ? "source"
            : Uri.EscapeDataString(fileName);
        return $"http://127.0.0.1:{_port}/{_token}/{f.Hash}/{f.Index}/{proxyLeaf}";
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        IHost? host = null;
        try {
            var config = Plugin.Instance?.Configuration;
            if (config is null) { _log.LogWarning("TorrentStream configuration unavailable at startup; streaming disabled"); return; }
            if (!config.Enabled) { _log.LogInformation("TorrentStream disabled in plugin settings"); return; }
            if (config.StreamPort is < 1025 or > 65535) throw new ArgumentException("Stream port must be between 1025 and 65535");
            _port = config.StreamPort;
            _wait = Math.Clamp(config.PieceWaitSeconds,5,600);
            Api.Configure(config);
            // A private host with explicit loopback binding, independent of Jellyfin's public web server.
            // Suppress access logging so the random capability URL is not written to logs.
            host = new HostBuilder()
                .ConfigureLogging(logging => logging.ClearProviders())
                .ConfigureWebHost(web => web
                    .UseKestrel(options => {
                        options.AddServerHeader = false;
                        options.Listen(IPAddress.Loopback, _port, listen => listen.Protocols = HttpProtocols.Http1);
                    })
                    .Configure(app => app.Run(context => Handle(context, ct))))
                .Build();
            await host.StartAsync(ct);
            _enabled = true;
            _log.LogInformation("TorrentStream listening on loopback port {Port}",_port);
            if (config.PreCacheDownloads)
                await WarmDownloads(config, ct);
            else
                await Task.Delay(Timeout.Infinite, ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { _log.LogError(ex,"TorrentStream listener stopped; streaming disabled"); }
        finally {
            _enabled = false;
            if (host is not null) {
                try {
                    using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await host.StopAsync(shutdown.Token);
                } catch (Exception ex) {
                    _log.LogDebug(ex,"TorrentStream listener shutdown interrupted");
                } finally { host.Dispose(); }
            }
        }
    }

    private async Task WarmDownloads(Config config, CancellationToken ct)
    {
        _log.LogInformation("TorrentStream background cache warming enabled (one torrent at a time)");
        while (!ct.IsCancellationRequested)
        {
            var delay = Math.Clamp(config.PreCacheIntervalSeconds, 1, 60);
            try { await Api.WarmOnce(config.AutoSequentialDownload, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) {
                _log.LogDebug("TorrentStream cache warm interrupted ({ErrorType})", ex.GetType().Name);
                // Back off background work only; playback remains free to retry.
                delay = Math.Max(delay, 15);
            }
            await Task.Delay(TimeSpan.FromSeconds(delay), ct);
        }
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

    private async Task Handle(HttpContext ctx,CancellationToken stoppingToken)
    {
        var response=ctx.Response;
        var parts=(ctx.Request.Path.Value ?? "").Split('/',StringSplitOptions.RemoveEmptyEntries);
        if(ctx.Connection.RemoteIpAddress is null || !IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress) || parts.Length!=4 || parts[0]!=_token || !int.TryParse(parts[2],out int index)) { response.StatusCode=404; return; }
        if(!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)) { response.StatusCode=405; response.Headers.Allow="GET, HEAD"; return; }
        // Each HTTP request owns its stream and cancellation token. Never cancel another
        // viewer or an independent FFmpeg probe just because a new Range request arrives.
        using var request = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken,ctx.RequestAborted);
        var ct=request.Token;
        if(!_slots.Wait(0)) { response.StatusCode=503; response.Headers.RetryAfter="1"; return; }
        try {
            ct.ThrowIfCancellationRequested();
            var requestStart=Stopwatch.GetTimestamp();
            var f=await Api.ById(parts[1],index,ct);
            var metadataMs=Stopwatch.GetElapsedTime(requestStart).TotalMilliseconds;
            (long start,long end,bool partial) range;
            try {range=Range(ctx.Request.Headers.Range.ToString(),f.Size);} catch(FormatException) {response.StatusCode=416;response.Headers.ContentRange=$"bytes */{f.Size}";return;}
            response.StatusCode=range.partial?206:200; response.ContentType="application/octet-stream";
            response.Headers.AcceptRanges="bytes";response.Headers.CacheControl="no-store";
            if(range.partial) response.Headers.ContentRange=$"bytes {range.start}-{range.end}/{f.Size}";
            response.ContentLength=range.end-range.start+1;
            if(HttpMethods.IsHead(ctx.Request.Method)) return;
            await using var file=new FileStream(f.Path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,262144,FileOptions.Asynchronous|FileOptions.RandomAccess);
            byte[] buffer=new byte[262144]; byte[] states=[]; long polled=0; bool firstWrite=true; double waitMs=0;
            for(long pos=range.start;pos<=range.end;) {
                ct.ThrowIfCancellationRequested();
                int count=(int)Math.Min(firstWrite?65536:buffer.Length,Math.Min(range.end-pos+1,f.PieceSize-pos%f.PieceSize));
                // For an unaligned multi-file entry, check every possible overlapping piece.
                long low=f.First+pos/f.PieceSize;
                long high=Math.Min(f.Last,f.First+(pos+count-1+(f.Aligned?0:f.PieceSize-1))/f.PieceSize);
                if(low>high) throw new IOException("Invalid piece mapping");
                bool waiting=false; long waitStart=0;
                using(var pieceDeadline=CancellationTokenSource.CreateLinkedTokenSource(ct)) {
                    pieceDeadline.CancelAfter(TimeSpan.FromSeconds(_wait));
                    try {
                        while(true) {
                            pieceDeadline.Token.ThrowIfCancellationRequested();
                            if(states.Length==0||Stopwatch.GetElapsedTime(polled).TotalMilliseconds>=500) {
                                states=await Api.States(f.Hash,pieceDeadline.Token,waiting);
                                polled=Stopwatch.GetTimestamp();
                            }
                            bool ready=high<states.Length;
                            for(long n=low;ready&&n<=high;n++) ready=states[(int)n]==2;
                            if(ready) {
                                if(waiting) {
                                    var elapsed=Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds;
                                    waitMs+=elapsed;
                                    _log.LogInformation("TorrentStream resumed {Hash}/{Index} at {Position} after {WaitMs:F0} ms",f.Hash,f.Index,pos,elapsed);
                                }
                                break;
                            }
                            if(!waiting) {
                                waitStart=Stopwatch.GetTimestamp();
                                _log.LogInformation("TorrentStream waiting {Hash}/{Index} at {Position}; pieces {First}-{Last}",f.Hash,f.Index,pos,low,high);
                                waiting=true;
                            }
                            await Task.Delay(250,pieceDeadline.Token);
                        }
                    } catch(OperationCanceledException) when(!ct.IsCancellationRequested && pieceDeadline.IsCancellationRequested) {
                        throw new TimeoutException("Missing torrent piece timed out");
                    }
                }
                file.Position=pos;
                await file.ReadExactlyAsync(buffer.AsMemory(0,count),ct);
                using var writeTimeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
                writeTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                await response.Body.WriteAsync(buffer.AsMemory(0,count),writeTimeout.Token);
                if(firstWrite) {
                    firstWrite=false;
                    var elapsed=Stopwatch.GetElapsedTime(requestStart).TotalMilliseconds;
                    if(elapsed>=500) _log.LogInformation("TorrentStream first byte {Hash}/{Index} range {Start}-{End}: {TotalMs:F0} ms (metadata {MetadataMs:F0}, piece waits {WaitMs:F0})",f.Hash,f.Index,range.start,range.end,elapsed,metadataMs,waitMs);
                }
                pos+=count;
            }
        } catch(OperationCanceledException) when(ct.IsCancellationRequested) {
            _log.LogDebug("TorrentStream request cancelled (client disconnected or server stopped)");
            ctx.Abort();
        } catch(TimeoutException) {
            _log.LogInformation("TorrentStream missing-piece wait timed out; a new range request can retry");
            Fail(ctx,504);
        } catch(Exception ex) {
            _log.LogDebug("TorrentStream request interrupted ({ErrorType})",ex.GetType().Name);
            Fail(ctx,502);
        } finally { _slots.Release(); }
    }

    private static void Fail(HttpContext ctx,int status) {
        // A response that has already sent video bytes must be aborted, never padded
        // with zeros or presented as a successful truncated file.
        if(ctx.Response.HasStarted || ctx.RequestAborted.IsCancellationRequested) {ctx.Abort();return;}
        ctx.Response.Clear();
        ctx.Response.StatusCode=status;
        ctx.Response.ContentLength=0;
    }
}
