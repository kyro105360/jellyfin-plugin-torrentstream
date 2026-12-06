using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SeerrStream;

public sealed class Config : BasePluginConfiguration
{
    public bool EnableDeletionSync { get; set; } = true;
    public string RadarrUrl { get; set; } = "http://radarr:7878";
    public string RadarrApiKey { get; set; } = string.Empty;
    public string SonarrUrl { get; set; } = "http://sonarr:8989";
    public string SonarrApiKey { get; set; } = string.Empty;
    public string JellyseerrUrl { get; set; } = "http://jellyseerr:5055";
    public string JellyseerrApiKey { get; set; } = string.Empty;
    public int RemovalDebounceSeconds { get; set; } = 20;
}

public sealed class Plugin : BasePlugin<Config>, IHasWebPages
{
    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "SeerrStream";
    public override Guid Id => Guid.Parse("c9310b2a-7d94-4e0b-9ab4-86f49e283c11");
    public override string Description => "Resolve Moonbase playback details and synchronize removed Jellyfin media with Seerr.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "SeerrStream",
            EmbeddedResourcePath = string.Concat(GetType().Namespace, ".Configuration.configurationpage.html")
        };
    }
}

public sealed class Registration : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        services.AddSingleton<MetadataRepair>();
        services.AddScoped<IMovieLookup, MovieLookup>();
        services.AddScoped<ISeriesLookup, SeriesLookup>();
        services.AddScoped<SeerrResultFilter>();
        services.AddHttpClient("SeerrStreamDeletionSync", client => client.Timeout = Timeout.InfiniteTimeSpan);
        services.AddHostedService<DeletionSyncWorker>();
        services.Configure<MvcOptions>(options => options.Filters.AddService<SeerrResultFilter>());
    }
}
