using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SeerrStream;

public sealed class Config : BasePluginConfiguration { }

public sealed class Plugin(IApplicationPaths paths, IXmlSerializer serializer) : BasePlugin<Config>(paths, serializer)
{
    public override string Name => "SeerrStream";
    public override Guid Id => Guid.Parse("c9310b2a-7d94-4e0b-9ab4-86f49e283c11");
    public override string Description => "Resolve indexed movies and series for Moonbase Seerr detail responses.";
}

public sealed class Registration : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        services.AddSingleton<MetadataRepair>();
        services.AddScoped<IMovieLookup, MovieLookup>();
        services.AddScoped<ISeriesLookup, SeriesLookup>();
        services.AddScoped<SeerrResultFilter>();
        services.Configure<MvcOptions>(options => options.Filters.AddService<SeerrResultFilter>());
    }
}
