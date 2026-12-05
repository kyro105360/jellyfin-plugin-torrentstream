using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.ImportedVersionPriority;

public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<IVideoVersionMerger, JellyfinVideoVersionMerger>();
        serviceCollection.AddSingleton<VersionPriorityManager>();
        serviceCollection.AddHostedService<VersionPriorityWorker>();
    }
}
