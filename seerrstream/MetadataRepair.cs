using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SeerrStream;

internal sealed class MetadataRepair(
    IProviderManager providers, IFileSystem files, ISessionManager sessions, ILogger<MetadataRepair> log)
{
    private readonly HashSet<Guid> _requested = [];
    private const int MaxRequests = 128;

    internal void TryQueue(Video movie)
    {
        lock (_requested)
        {
            if (_requested.Count >= MaxRequests || _requested.Contains(movie.Id)
                || (movie.GetRefreshProgress() is double progress && progress < 100)
                || sessions.Sessions.Any(s => s.NowPlayingItem is not null)) return;

            // The initial scan may have run before the verified header arrived.
            // Retry once through Jellyfin's normal metadata pipeline so the
            // probe also searches for the library's configured subtitle languages.
            providers.QueueRefresh(movie.Id, new MetadataRefreshOptions(new DirectoryService(files))
            {
                MetadataRefreshMode = MetadataRefreshMode.Default,
                ImageRefreshMode = MetadataRefreshMode.None,
            }, RefreshPriority.Normal);
            _requested.Add(movie.Id);
            log.LogDebug("SeerrStream queued a metadata retry with automatic subtitle discovery for a startup-ready movie");
        }
    }
}
