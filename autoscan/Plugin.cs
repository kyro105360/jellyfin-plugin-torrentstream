using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.AutoScan;

public sealed class Config : BasePluginConfiguration
{
    public bool Enabled { get; set; }
    public string DownloadDirectories { get; set; } = "";
    public int ScanIntervalSeconds { get; set; } = 60;
    public int IdleGraceSeconds { get; set; } = 30;
    public bool FetchSubtitlesAfterScan { get; set; }
    public string Extensions { get; set; } = ".mkv;.mp4;.avi;.m4v;.mov;.ts;.webm;.srt;.ass;.ssa;.sub;.idx;.vtt;.sup";
}

public sealed class Plugin : BasePlugin<Config>, IHasWebPages
{
    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer) { Instance = this; }
    public static Plugin? Instance { get; private set; }
    public override string Name => "AutoScan (playback-aware)";
    public override Guid Id => Guid.Parse("34c7bf1e-18be-4697-8dbc-2965e8d35c59");
    public override string Description => "Detect media path changes and refresh download libraries when playback is idle.";
    public IEnumerable<PluginPageInfo> GetPages() =>
        [new PluginPageInfo { Name = "AutoScan", EmbeddedResourcePath = "Jellyfin.Plugin.AutoScan.Configuration.configPage.html" }];
}

public sealed class Registration : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host) =>
        services.AddHostedService<ScanWorker>();
}
