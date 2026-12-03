using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.SeerrStream;

internal sealed class MovieLookup(ILibraryManager library, IUserManager users, IServiceProvider services,
    MetadataRepair metadataRepair) : IMovieLookup
{
    public async Task<Guid?> Find(Guid userId, int tmdbId, CancellationToken ct)
    {
        var user = users.GetUserById(userId);
        if (user is null) return null;
        var id = tmdbId.ToString(CultureInfo.InvariantCulture);
        var query = new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Movie],
            Recursive = true,
            IsVirtualItem = false,
            HasAnyProviderId = new Dictionary<string, string> { ["Tmdb"] = id }
        };
        // Only a unique, visible, existing local movie. Never guess among versions
        // or reveal an item from a library outside the authenticated user's scope.
        var matches = library.GetItemList(query)
            .Where(item => item.Id != Guid.Empty && item.IsVisible(user)
                && item.ProviderIds.TryGetValue("Tmdb", out var providerId)
                && providerId == id && !string.IsNullOrWhiteSpace(item.Path)
                && File.Exists(item.Path))
            .DistinctBy(item => item.Id).Take(2).ToArray();
        if (matches.Length != 1 || matches[0] is not Video movie || ct.IsCancellationRequested) return null;
        // Optional, versioned contract using only framework types: no DLL dependency
        // or duplicate qBittorrent credentials. Old/missing TorrentStream fails closed.
        var readiness = services.GetKeyedService<Func<string, CancellationToken, Task<bool>>>("TorrentStream.Readiness.v1");
        if (readiness is null || !await readiness(movie.Path!, ct) || ct.IsCancellationRequested) return null;

        // A pathname can be indexed before the container probe has populated
        // its duration and video stream. Don't expose a zero-duration item.
        if (movie.RunTimeTicks.GetValueOrDefault() > 0
            && !string.IsNullOrWhiteSpace(movie.GetDefaultVideoStream()?.Codec)) return movie.Id;

        metadataRepair.TryQueue(movie);
        return null;
    }
}
