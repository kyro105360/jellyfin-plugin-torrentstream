using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ImportedVersionPriority;

public sealed class VersionPriorityManager
{
    private readonly ILibraryManager _libraryManager;
    private readonly IVideoVersionMerger _videoVersionMerger;
    private readonly ILogger<VersionPriorityManager> _logger;

    public VersionPriorityManager(
        ILibraryManager libraryManager,
        IVideoVersionMerger videoVersionMerger,
        ILogger<VersionPriorityManager> logger)
    {
        _libraryManager = libraryManager;
        _videoVersionMerger = videoVersionMerger;
        _logger = logger;
    }

    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        var configuration = Plugin.Instance?.Configuration;
        if (configuration is null || !configuration.Enabled)
        {
            return;
        }

        var paths = (configuration.PathPriority ?? Array.Empty<string>())
            .Select(NormalizePathPrefix)
            .Where(path => path.Length > 0)
            .ToArray();
        if (paths.Length == 0)
        {
            _logger.LogWarning("Imported Version Priority is enabled but no path priorities are configured");
            return;
        }

        var itemTypes = new List<BaseItemKind>(2);
        if (configuration.PrioritizeMovies)
        {
            itemTypes.Add(BaseItemKind.Movie);
        }

        if (configuration.PrioritizeEpisodes)
        {
            itemTypes.Add(BaseItemKind.Episode);
        }

        if (itemTypes.Count == 0)
        {
            return;
        }

        var videos = GetVideos(itemTypes);
        if (configuration.MergeAcrossPriorities)
        {
            await MergeAcrossPrioritiesAsync(videos, paths, cancellationToken).ConfigureAwait(false);
            // The native merge action updates Jellyfin's version relationships. Requery before
            // choosing the primary so the next step uses the server's persisted group state.
            videos = GetVideos(itemTypes);
        }

        var rootIds = videos
            .Select(video => video.PrimaryVersionId ?? video.Id)
            .Distinct()
            .ToArray();

        var groups = new List<(Video Primary, IReadOnlyList<Video> Versions)>();
        foreach (var rootId in rootIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var primary = _libraryManager.GetItemById<Video>(rootId);
            if (primary is null || !IsEnabledType(primary, configuration))
            {
                continue;
            }

            var versions = _libraryManager.GetLinkedAlternateVersions(primary)
                .Where(version => IsEnabledType(version, configuration))
                .Append(primary)
                .DistinctBy(version => version.Id)
                .ToArray();

            // This plugin changes the primary member of existing version groups. Jellyfin's
            // local alternate-file handling remains untouched.
            if (versions.Length > 1)
            {
                groups.Add((primary, versions));
            }
        }

        var changed = 0;
        foreach (var (primary, versions) in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var currentRank = GetRank(primary.Path, paths);
            if (currentRank == 0)
            {
                continue;
            }

            var ranked = versions
                .Select(version => (Version: version, Rank: GetRank(version.Path, paths)))
                .Where(candidate => candidate.Rank >= 0 && File.Exists(candidate.Version.Path))
                .ToArray();

            if (ranked.Length == 0)
            {
                continue;
            }

            var bestRank = ranked.Min(candidate => candidate.Rank);
            if (currentRank >= 0 && currentRank <= bestRank)
            {
                continue;
            }

            // If several files share the best configured root, choose the largest one as a
            // deterministic tie-breaker. A current primary already at that rank is preserved.
            var preferred = ranked
                .Where(candidate => candidate.Rank == bestRank)
                .OrderByDescending(candidate => candidate.Version.GetDefaultVideoStream()?.Width ?? 0)
                .ThenBy(candidate => candidate.Version.Id)
                .Select(candidate => candidate.Version)
                .First();

            if (preferred.Id == primary.Id)
            {
                continue;
            }

            await SetPrimaryAsync(primary, preferred, versions, cancellationToken).ConfigureAwait(false);
            changed++;
            _logger.LogInformation(
                "Set imported-version priority for {Name}: {PreferredPath} is now primary",
                preferred.Name,
                preferred.Path);
        }

        _logger.LogInformation("Imported Version Priority reconciled {GroupCount} groups; changed {ChangedCount}", groups.Count, changed);
    }

    private List<Video> GetVideos(IReadOnlyList<BaseItemKind> itemTypes)
    {
        return _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = itemTypes.ToArray(),
                IsVirtualItem = false,
                Recursive = true
            })
            .OfType<Video>()
            .Where(video => !string.IsNullOrWhiteSpace(video.Path))
            .ToList();
    }

    private async Task MergeAcrossPrioritiesAsync(
        IReadOnlyList<Video> videos,
        IReadOnlyList<string> pathPrefixes,
        CancellationToken cancellationToken)
    {
        var duplicateGroups = videos
            .Select(video => (Video: video, Key: GetMergeKey(video)))
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Key))
            .GroupBy(entry => entry.Key!, StringComparer.OrdinalIgnoreCase);

        foreach (var group in duplicateGroups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var items = group.Select(entry => entry.Video).ToArray();
            var existingItems = items
                .Where(item => File.Exists(item.Path))
                .ToArray();
            var ranks = existingItems
                .Select(item => GetRank(item.Path, pathPrefixes))
                .Where(rank => rank >= 0)
                .Distinct()
                .ToArray();
            if (ranks.Length < 2)
            {
                continue;
            }

            var roots = existingItems
                .Select(GetCurrentPrimary)
                .Where(item => item is not null)
                .Cast<Video>()
                .Where(item => File.Exists(item.Path))
                .DistinctBy(item => item.Id)
                .ToArray();
            if (roots.Length < 2)
            {
                continue;
            }

            _logger.LogInformation(
                "Grouping {VersionCount} matching versions across configured roots for {Name}",
                roots.Length,
                roots[0].Name);
            await _videoVersionMerger.MergeAsync(roots.Select(item => item.Id).ToArray(), cancellationToken).ConfigureAwait(false);
        }
    }

    private Video? GetCurrentPrimary(Video video)
    {
        if (!video.PrimaryVersionId.HasValue)
        {
            return video;
        }

        return _libraryManager.GetItemById<Video>(video.PrimaryVersionId.Value);
    }

    private static string? GetMergeKey(Video video)
    {
        if (video is Movie && video.ProviderIds.TryGetValue("Tmdb", out var movieProviderId)
            && !string.IsNullOrWhiteSpace(movieProviderId))
        {
            return $"movie:tmdb:{movieProviderId}";
        }

        if (video is not Episode episode)
        {
            return null;
        }

        foreach (var provider in new[] { "Tvdb", "Tmdb", "Imdb" })
        {
            if (episode.ProviderIds.TryGetValue(provider, out var providerId)
                && !string.IsNullOrWhiteSpace(providerId))
            {
                return $"episode:{provider}:{providerId}";
            }
        }

        if (episode.ParentIndexNumber.HasValue && episode.IndexNumber.HasValue)
        {
            return $"episode:number:{episode.SeriesName}:{episode.ParentIndexNumber}:{episode.IndexNumber}:{episode.IndexNumberEnd}";
        }

        return $"episode:title:{episode.SeriesName}:{episode.SeasonName}:{episode.Name}:{episode.ProductionYear}";
    }

    private async Task SetPrimaryAsync(
        Video oldPrimary,
        Video newPrimary,
        IReadOnlyList<Video> versions,
        CancellationToken cancellationToken)
    {
        var alternateLinks = versions
            .Where(version => version.Id != newPrimary.Id)
            .Select(version => new LinkedChild
            {
                ItemId = version.Id,
                Type = LinkedChildType.LinkedAlternateVersion
            })
            .ToArray();

        foreach (var alternate in versions.Where(version => version.Id != newPrimary.Id))
        {
            cancellationToken.ThrowIfCancellationRequested();
            alternate.SetPrimaryVersionId(newPrimary.Id);
            alternate.LinkedAlternateVersions = Array.Empty<LinkedChild>();
            await alternate.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
            await _libraryManager.RerouteLinkedChildReferencesAsync(alternate.Id, newPrimary.Id).ConfigureAwait(false);
        }

        newPrimary.SetPrimaryVersionId(null);
        newPrimary.LinkedAlternateVersions = alternateLinks;
        await newPrimary.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);

        _logger.LogDebug("Changed primary version from {OldPrimaryId} to {NewPrimaryId}", oldPrimary.Id, newPrimary.Id);
    }

    private static bool IsEnabledType(Video video, PriorityConfiguration configuration)
        => (video is Movie && configuration.PrioritizeMovies)
            || (video is Episode && configuration.PrioritizeEpisodes);

    private static string NormalizePathPrefix(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        return path.Trim().Replace('\\', '/').TrimEnd('/');
    }

    private static int GetRank(string? itemPath, IReadOnlyList<string> pathPrefixes)
    {
        if (string.IsNullOrWhiteSpace(itemPath))
        {
            return -1;
        }

        var normalizedItemPath = itemPath.Replace('\\', '/').TrimEnd('/');
        for (var index = 0; index < pathPrefixes.Count; index++)
        {
            var prefix = pathPrefixes[index];
            if (normalizedItemPath.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                || normalizedItemPath.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }
}
