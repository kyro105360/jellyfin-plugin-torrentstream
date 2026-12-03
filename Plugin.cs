using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using System.Reflection;
using System.Runtime.ExceptionServices;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.TorrentStream;

public sealed class Config : BasePluginConfiguration
{
    public bool Enabled { get; set; }
    public string QbitUrl { get; set; } = "";
    public string QbitUsername { get; set; } = "";
    public string QbitPassword { get; set; } = "";
    public string QbitApiKey { get; set; } = "";
    public string DownloadDirectories { get; set; } = "";
    public string QbitPathPrefix { get; set; } = "";
    public string JellyfinPathPrefix { get; set; } = "";
    public int StreamPort { get; set; } = 8766;
    public int PieceWaitSeconds { get; set; } = 120;
    public int ApiTimeoutSeconds { get; set; } = 10;
    public int StartupBufferMiB { get; set; } = 64;
    public bool PreCacheDownloads { get; set; } = true;
    public bool AutoSequentialDownload { get; set; } = true;
    public int PreCacheIntervalSeconds { get; set; } = 2;
    public bool PreferHls { get; set; } = true;
}
public sealed class Plugin : BasePlugin<Config>, IHasWebPages
{
    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer) { Instance = this; }
    public static Plugin? Instance { get; private set; }
    public IEnumerable<PluginPageInfo> GetPages() =>
        [new PluginPageInfo { Name = Name, EmbeddedResourcePath = "Jellyfin.Plugin.TorrentStream.Configuration.configPage.html" }];
    public override string Name => "TorrentStream (experimental)";
    public override Guid Id => Guid.Parse("5dcae3fc-a348-4d02-815d-303912fdb1a6");
    public override string Description => "Piece-aware qBittorrent playback for Jellyfin 12.4";
}
public sealed class Registration : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        var old = services.LastOrDefault(x => x.ServiceType == typeof(IMediaSourceManager));
        // Only decorate the expected registration. Never replace a third-party decorator.
        if (old?.ImplementationType?.FullName != "Emby.Server.Implementations.Library.MediaSourceManager") return;
        services.AddHttpContextAccessor();
        services.AddScoped<HlsRequestFilter>();
        services.Configure<MvcOptions>(options => options.Filters.AddService<HlsRequestFilter>());
        services.AddSingleton<Qbit>();
        services.AddSingleton<Bridge>();
        services.AddHostedService<Bridge>(sp => sp.GetRequiredService<Bridge>());
        services.AddSingleton(sp => new Readiness(sp.GetRequiredService<Bridge>(),
            sp.GetRequiredService<ILogger<Readiness>>(), Plugin.Instance?.Configuration.StartupBufferMiB ?? 64));
        services.AddKeyedSingleton<Func<string, CancellationToken, Task<bool>>>(Readiness.ServiceKey,
            (sp, _) => sp.GetRequiredService<Readiness>().CheckAsync);
        services.AddKeyedSingleton<Func<string, CancellationToken, Task<(bool Incomplete, bool Ready)>>>(
            Readiness.IncompleteServiceKey, (sp, _) => sp.GetRequiredService<Readiness>().CheckIncompleteAsync);
        services.Remove(old);
        services.AddSingleton<IMediaSourceManager>(sp => {
            var original = (IMediaSourceManager)ActivatorUtilities.CreateInstance(sp, old.ImplementationType!);
            var proxy = DispatchProxy.Create<IMediaSourceManager, SourceProxy>();
            ((SourceProxy)(object)proxy).Initialize(original, sp.GetRequiredService<Bridge>(), sp.GetRequiredService<ILogger<SourceProxy>>(), sp.GetRequiredService<IHttpContextAccessor>());
            return proxy;
        });
    }
}
// DispatchProxy forwards all non-playback operations without changing their behavior.
public class SourceProxy : DispatchProxy, IDisposable
{
    private IMediaSourceManager _inner = null!;
    private Bridge _bridge = null!;
    private ILogger _log = null!;
    private IHttpContextAccessor _http = null!;
    internal void Initialize(IMediaSourceManager inner, Bridge bridge, ILogger log, IHttpContextAccessor http) { _inner = inner; _bridge = bridge; _log = log; _http = http; }
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(method);
        try {
            var result = method.Invoke(_inner, args);
            var ct = args?.OfType<CancellationToken>().LastOrDefault() ?? default;
            return method.Name switch {
                "GetPlaybackMediaSources" when result is Task<IReadOnlyList<MediaSourceInfo>> list => RewriteList(list, ct),
                "GetMediaSource" when result is Task<MediaSourceInfo> single => RewriteOne(single, ct),
                _ => result
            };
        } catch (TargetInvocationException ex) when (ex.InnerException is not null) {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw(); throw;
        }
    }
    private async Task<IReadOnlyList<MediaSourceInfo>> RewriteList(Task<IReadOnlyList<MediaSourceInfo>> task, CancellationToken ct)
    {
        var list = await task;
        var redirected = new List<MediaSourceInfo>();
        var remuxable = new List<MediaSourceInfo>();
        foreach (var source in list)
        {
            var canRemuxWithoutVideoTranscoding = source.SupportsDirectStream && !source.SupportsTranscoding;
            if (!await Rewrite(source, ct)) continue;
            redirected.Add(source);
            if (canRemuxWithoutVideoTranscoding) remuxable.Add(source);
        }
        if (redirected.Count > 0 && Plugin.Instance?.Configuration.PreferHls == true
            && _http.HttpContext?.Items.TryGetValue(HlsRequest.Key, out var value) == true
            && value is HlsRequest preference)
        {
            try { preference.Prefer(list, redirected, remuxable); }
            catch (Exception ex) {
                preference.Restore();
                _log.LogDebug("TorrentStream HLS preference skipped ({ErrorType})", ex.GetType().Name);
            }
        }
        return list;
    }
    private async Task<MediaSourceInfo> RewriteOne(Task<MediaSourceInfo> task, CancellationToken ct)
    {
        var source = await task; if (source is not null) await Rewrite(source, ct); return source!;
    }
    private async Task<bool> Rewrite(MediaSourceInfo source, CancellationToken ct)
    {
        if (!_bridge.Ready || source.Protocol != MediaProtocol.File || !_bridge.Api.InScope(source.Path)) return false;
        TorrentFile? file;
        try {
            file = await _bridge.Api.Resolve(source.Path, ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            // qBittorrent is optional for normal library playback. No source changes have been made.
            // A download whose status is unknown is left to Jellyfin, not advertised as piece-safe.
            _log.LogWarning("TorrentStream could not verify torrent status ({ErrorType}, HTTP {Status}); leaving normal playback unchanged", ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
            return false;
        }
        if (file is null || file.Complete) return false;
        if (!_bridge.Ready) return false;
        var url = _bridge.Url(file);
        source.Path = url; source.Protocol = MediaProtocol.Http;
        source.EncoderPath = url; source.EncoderProtocol = MediaProtocol.Http;
        source.SupportsDirectPlay = false; source.SupportsDirectStream = false;
        source.SupportsProbing = false; source.Size = file.Size;
        _log.LogInformation("TorrentStream redirected incomplete torrent {Hash}/{Index}", file.Hash, file.Index);
        return true;
    }
    public void Dispose() { if (_inner is IDisposable disposable) disposable.Dispose(); }
}
