using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.SeerrStream;

internal sealed class MovieLookup(ILibraryManager library, IUserManager users, IServiceProvider services) : IMovieLookup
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
        if (matches.Length != 1 || ct.IsCancellationRequested) return null;
        // Optional, versioned contract using only framework types: no DLL dependency
        // or duplicate qBittorrent credentials. Old/missing TorrentStream fails closed.
        var readiness = services.GetKeyedService<Func<string, CancellationToken, Task<bool>>>("TorrentStream.Readiness.v1");
        return readiness is not null && await readiness(matches[0].Path!, ct)
            ? matches[0].Id : null;
    }
}
