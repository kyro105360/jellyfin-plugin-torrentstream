using System.Reflection;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.ImportedVersionPriority;

public sealed class Plugin : BasePlugin<PriorityConfiguration>, IHasWebPages
{
    public static readonly Guid PluginGuid = new("9ac46a07-49d2-4678-9fd1-319dc672a195");

    public Plugin(IServerApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Imported Version Priority";

    public override Guid Id => PluginGuid;

    public override string Description => "Keeps configured imported media locations as the primary Jellyfin version.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "Imported Version Priority",
            EmbeddedResourcePath = string.Concat(GetType().Namespace, ".Configuration.configurationpage.html")
        };
    }
}
