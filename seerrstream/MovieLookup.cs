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
        var matches = FindMatches(userId, tmdbId);
        if (matches.Length != 1 || ct.IsCancellationRequested) return null;
        var movie = matches[0];
        // Optional, versioned contract using only framework types.
        var readiness = services.GetKeyedService<Func<string, CancellationToken, Task<bool>>>("TorrentStream.Readiness.v1");
        if (readiness is null || !await readiness(movie.Path!, ct) || ct.IsCancellationRequested) return null;
        QueueMetadataRepairIfNeeded(movie);
        return movie.Id;
    }

    public async Task<bool> HoldExisting(Guid userId, int tmdbId, Guid itemId, CancellationToken ct)
    {
        var readiness = services.GetKeyedService<Func<string, CancellationToken, Task<(bool Incomplete, bool Ready)>>>(
            "TorrentStream.IncompleteReadiness.v1");
        if (readiness is null || ct.IsCancellationRequested) return false;
        var matches = FindMatches(userId, tmdbId, itemId);
        if (matches.Length != 1) return false;
        var movie = matches[0];
        // A group can have another playable version under the same detail page.
        if (movie.HasLocalAlternateVersions || movie.LinkedAlternateVersions.Length > 0
            || movie.PrimaryVersionId.HasValue) return false;
        var (incomplete, ready) = await readiness(movie.Path!, ct);
        if (ct.IsCancellationRequested || !incomplete) return false;
        if (!ready) return true;
        QueueMetadataRepairIfNeeded(movie);
        return false;
    }

    public Task<bool?> ValidateExisting(Guid userId, int tmdbId, Guid itemId, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.FromResult<bool?>(null);
        var user = users.GetUserById(userId);
        if (user is null) return Task.FromResult<bool?>(null);
        if (library.GetItemById(itemId) is not Video movie) return Task.FromResult<bool?>(false);
        if (!movie.IsVisible(user)) return Task.FromResult<bool?>(null);

        var expected = tmdbId.ToString(CultureInfo.InvariantCulture);
        if (!movie.ProviderIds.TryGetValue("Tmdb", out var providerId) || providerId != expected)
            return Task.FromResult<bool?>(false);

        return Task.FromResult<bool?>(HasPhysicalVersion(movie));
    }

    private Video[] FindMatches(Guid userId, int tmdbId, Guid? itemId = null)
    {
        var user = users.GetUserById(userId);
        if (user is null) return [];
        var id = tmdbId.ToString(CultureInfo.InvariantCulture);
        var query = new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Movie],
            ItemIds = itemId.HasValue ? [itemId.Value] : [],
            Recursive = true,
            IsVirtualItem = false,
            HasAnyProviderId = new Dictionary<string, string> { ["Tmdb"] = id }
        };
        // Only a unique, visible, existing local movie. Never guess among versions
        // or reveal an item from a library outside the authenticated user's scope.
        return library.GetItemList(query).OfType<Video>()
            .Where(item => item.Id != Guid.Empty && (!itemId.HasValue || item.Id == itemId) && item.IsVisible(user)
                && item.ProviderIds.TryGetValue("Tmdb", out var providerId)
                && providerId == id && !string.IsNullOrWhiteSpace(item.Path)
                && File.Exists(item.Path))
            .DistinctBy(item => item.Id).Take(2).ToArray();
    }

    private bool HasPhysicalVersion(Video movie)
    {
        if (!string.IsNullOrWhiteSpace(movie.Path) && File.Exists(movie.Path)) return true;
        if (movie.LocalAlternateVersions?.Any(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path)) == true) return true;
        return movie.LinkedAlternateVersions?.Any(link => link.ItemId is Guid id
            && library.GetItemById(id) is Video alternate
            && !string.IsNullOrWhiteSpace(alternate.Path) && File.Exists(alternate.Path)) == true;
    }

    private void QueueMetadataRepairIfNeeded(Video movie)
    {
        // Metadata repair runs independently of Play availability.
        if (movie.RunTimeTicks.GetValueOrDefault() <= 0
            || string.IsNullOrWhiteSpace(movie.GetDefaultVideoStream()?.Codec))
        {
            metadataRepair.TryQueue(movie);
        }
    }
}
