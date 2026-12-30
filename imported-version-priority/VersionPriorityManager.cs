using Jellyfin.Data.Enums;
using User = Jellyfin.Database.Implementations.Entities.User;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ImportedVersionPriority;

/// <summary>
/// Owns cross-path version links and repairs incomplete groups through Jellyfin's library APIs.
/// Every multi-item mutation is preceded by a durable repair record and is safe to replay.
/// </summary>
public sealed class VersionPriorityManager
{
    private readonly ILibraryManager _libraryManager;
    private readonly IVideoVersionMerger _videoVersionMerger;
    private readonly LifecycleStateStore _stateStore;
    private readonly QbittorrentSyncMonitor _qbittorrent;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly ILogger<VersionPriorityManager> _logger;
    private readonly SemaphoreSlim _reconcileGate = new(1, 1);

    public VersionPriorityManager(
        ILibraryManager libraryManager,
        IVideoVersionMerger videoVersionMerger,
        LifecycleStateStore stateStore,
        QbittorrentSyncMonitor qbittorrent,
        IUserManager userManager,
        IUserDataManager userDataManager,
        ILogger<VersionPriorityManager> logger)
    {
        _libraryManager = libraryManager;
        _videoVersionMerger = videoVersionMerger;
        _stateStore = stateStore;
        _qbittorrent = qbittorrent;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _logger = logger;
    }

    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        await _reconcileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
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
                _logger.LogWarning("Version lifecycle is enabled but no path priorities are configured");
                return;
            }

            var itemTypes = GetEnabledItemTypes(configuration);
            if (itemTypes.Length == 0)
            {
                return;
            }

            var before = GetVideos(itemTypes);
            await QueueRepairsAsync(before, paths, cancellationToken).ConfigureAwait(false);
            await QueueTorrentRemovalRepairsAsync(before, paths, cancellationToken).ConfigureAwait(false);
            await ProcessPendingRepairsAsync(itemTypes, paths, cancellationToken).ConfigureAwait(false);

            var videos = GetVideos(itemTypes);
            if (configuration.MergeAcrossPriorities)
            {
                await QueueCrossPriorityMergesAsync(videos, paths, cancellationToken).ConfigureAwait(false);
                await ProcessPendingRepairsAsync(itemTypes, paths, cancellationToken).ConfigureAwait(false);
                videos = GetVideos(itemTypes);
            }

            await QueuePriorityRepairsAsync(videos, paths, configuration, cancellationToken).ConfigureAwait(false);
            await ProcessPendingRepairsAsync(itemTypes, paths, cancellationToken).ConfigureAwait(false);
            await QueueMissingOrphanRepairsAsync(paths, cancellationToken).ConfigureAwait(false);
            await ProcessPendingRepairsAsync(itemTypes, paths, cancellationToken).ConfigureAwait(false);
            await CompleteTorrentRemovalsAsync(paths, cancellationToken).ConfigureAwait(false);

            if (configuration.PreferConfiguredPrimaryOnResume)
            {
                await QueueResumeNormalizationRepairsAsync(GetVideos(itemTypes), paths, cancellationToken).ConfigureAwait(false);
                await ProcessPendingResumeNormalizationsAsync(paths, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _reconcileGate.Release();
        }
    }

    private async Task QueueRepairsAsync(IReadOnlyList<Video> videos, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var state = await _stateStore.SnapshotAsync(cancellationToken).ConfigureAwait(false);
        var removalRoots = state.PendingTorrentRemovals.Values
            .Select(removal => removal.ContentPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray();
        var activeTorrentRoots = state.TrackedTorrents.Values
            .Select(torrent => torrent.ContentPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray();
        foreach (var group in videos
            .Select(video => (Video: video, Key: GetMergeKey(video)))
            .Where(entry => entry.Key is not null)
            .GroupBy(entry => entry.Key!, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var items = group.Select(entry => entry.Video).ToArray();
            var staleSources = items
                .Where(item => GetRank(item.Path, paths) > 0
                    && !File.Exists(item.Path)
                    && (_qbittorrent.HasRecentSuccessfulPoll || removalRoots.Any(root => QbittorrentSyncMonitor.IsWithinPath(item.Path, root)))
                    && !activeTorrentRoots.Any(root => QbittorrentSyncMonitor.IsWithinPath(item.Path, root))
                    && CanSafelyConfirmMissing(item.Path, paths, removalRoots))
                .ToArray();
            if (staleSources.Length == 0)
            {
                continue;
            }

            var hasLink = HasVersionRelationship(items);
            await QueueRepairAsync(group.Key, items.Select(item => item.Id), hasLink, cancellationToken).ConfigureAwait(false);
        }

        foreach (var stale in videos.Where(video => GetMergeKey(video) is null
            && GetRank(video.Path, paths) > 0
            && !File.Exists(video.Path)
            && (_qbittorrent.HasRecentSuccessfulPoll || removalRoots.Any(root => QbittorrentSyncMonitor.IsWithinPath(video.Path, root)))
            && !activeTorrentRoots.Any(root => QbittorrentSyncMonitor.IsWithinPath(video.Path, root))
            && CanSafelyConfirmMissing(video.Path, paths, removalRoots)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var related = GetRelatedGroup(stale, videos);
            await QueueRepairAsync($"item:{stale.Id}", related.Select(item => item.Id).Append(stale.Id),
                HasVersionRelationship(related), cancellationToken).ConfigureAwait(false);
        }

        // Heal dangling native links even if Jellyfin already removed the missing item's row.
        var knownIds = videos.Select(video => video.Id).ToHashSet();
        foreach (var video in videos)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var danglingChildIds = video.LinkedAlternateVersions
                .Where(link => link.ItemId.HasValue && !knownIds.Contains(link.ItemId.Value))
                .Select(link => link.ItemId!.Value)
                .ToArray();
            var missingPrimary = video.PrimaryVersionId.HasValue && !knownIds.Contains(video.PrimaryVersionId.Value);
            if (danglingChildIds.Length == 0 && !missingPrimary)
            {
                continue;
            }

            var related = GetRelatedGroup(video, videos);
            related.AddRange(danglingChildIds.Select(id => _libraryManager.GetItemById<Video>(id)).Where(item => item is not null).Cast<Video>());
            var key = GetMergeKey(video) ?? $"group:{video.PrimaryVersionId ?? video.Id}";
            await QueueRepairAsync(key, related.Select(item => item.Id).Append(video.Id).Concat(danglingChildIds), forceMergeSurvivors: true, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task QueueCrossPriorityMergesAsync(IReadOnlyList<Video> videos, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        foreach (var group in videos
            .Select(video => (Video: video, Key: GetMergeKey(video)))
            .Where(entry => entry.Key is not null)
            .GroupBy(entry => entry.Key!, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var existing = group.Select(entry => entry.Video).Where(item => File.Exists(item.Path) && GetRank(item.Path, paths) >= 0).ToArray();
            var ranks = existing.Select(item => GetRank(item.Path, paths)).Distinct().ToArray();
            if (existing.Length < 2 || ranks.Length < 2 || AreInOneVersionGroup(existing))
            {
                continue;
            }

            await QueueRepairAsync(group.Key, existing.Select(item => item.Id), forceMergeSurvivors: false, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task QueuePriorityRepairsAsync(
        IReadOnlyList<Video> videos,
        IReadOnlyList<string> paths,
        PriorityConfiguration configuration,
        CancellationToken cancellationToken)
    {
        foreach (var primary in videos.Where(video => !video.PrimaryVersionId.HasValue && video.LinkedAlternateVersions.Length > 0))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var versions = GetRelatedGroup(primary, videos)
                .Where(video => IsEnabledType(video, configuration) && File.Exists(video.Path) && GetRank(video.Path, paths) >= 0)
                .DistinctBy(video => video.Id)
                .ToArray();
            if (versions.Length < 2)
            {
                continue;
            }

            var bestRank = versions.Min(video => GetRank(video.Path, paths));
            var currentRank = GetRank(primary.Path, paths);
            if (currentRank <= bestRank)
            {
                continue;
            }

            var key = GetMergeKey(primary) ?? $"group:{primary.Id}";
            await QueueRepairAsync(key, versions.Select(item => item.Id), forceMergeSurvivors: true, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ProcessPendingRepairsAsync(
        IReadOnlyList<BaseItemKind> itemTypes,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken)
    {
        var state = await _stateStore.SnapshotAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (journalId, repair) in state.PendingGroupRepairs.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (repair.Key.StartsWith("orphan:", StringComparison.Ordinal))
            {
                await RemoveMissingOrphanItemAsync(repair.ItemIds[0], paths, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await RepairGroupAsync(repair, itemTypes, paths, cancellationToken).ConfigureAwait(false);
            }

            await _stateStore.UpdateAsync(current => current.PendingGroupRepairs.Remove(journalId), cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Completed journaled version repair {RepairKey}", repair.Key);
        }
    }

    private async Task QueueMissingOrphanRepairsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var state = await _stateStore.SnapshotAsync(cancellationToken).ConfigureAwait(false);
        var pendingRemovalRoots = state.PendingTorrentRemovals.Values
            .Select(removal => removal.ContentPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray();
        var activeTorrentRoots = state.TrackedTorrents.Values
            .Select(torrent => torrent.ContentPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray();
        var recentSync = _qbittorrent.HasRecentSuccessfulPoll;
        if (!recentSync && pendingRemovalRoots.Length == 0)
        {
            return;
        }

        var items = GetLibraryItems();
        foreach (var item in items.OrderByDescending(candidate => candidate.Path?.Length ?? 0))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var itemPath = item.Path;
            if (item is Movie or Episode
                || string.IsNullOrWhiteSpace(itemPath)
                || GetRank(itemPath, paths) <= 0
                || File.Exists(itemPath)
                || Directory.Exists(itemPath)
                || IsPathProtectedByTorrent(itemPath, activeTorrentRoots)
                || (!recentSync && !pendingRemovalRoots.Any(root => IsPathRelated(itemPath, root)))
                || !CanSafelyConfirmMissing(itemPath, paths, pendingRemovalRoots))
            {
                continue;
            }

            // Movie and episode rows are repaired as version groups above. This pass
            // covers the remaining Jellyfin rows, including Series, Season, and extras.
            await QueueRepairAsync($"orphan:{item.Id:N}", [item.Id], forceMergeSurvivors: false, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task RemoveMissingOrphanItemAsync(Guid itemId, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var item = _libraryManager.GetItemById<BaseItem>(itemId);
        if (item is null)
        {
            return;
        }

        var itemPath = item.Path;
        if (string.IsNullOrWhiteSpace(itemPath)
            || GetRank(itemPath, paths) <= 0
            || File.Exists(itemPath)
            || Directory.Exists(itemPath))
        {
            return;
        }

        var state = await _stateStore.SnapshotAsync(cancellationToken).ConfigureAwait(false);
        var pendingRemovalRoots = state.PendingTorrentRemovals.Values
            .Select(removal => removal.ContentPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray();
        if (!_qbittorrent.HasRecentSuccessfulPoll
            && !pendingRemovalRoots.Any(root => IsPathRelated(itemPath, root)))
        {
            throw new InvalidOperationException($"qBittorrent no longer provides recent removal evidence for stale Jellyfin item {itemPath}.");
        }

        var activeTorrentRoots = state.TrackedTorrents.Values
            .Select(torrent => torrent.ContentPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray();
        if (IsPathProtectedByTorrent(itemPath, activeTorrentRoots))
        {
            return;
        }

        var allItems = GetLibraryItems();
        if (!CanSafelyConfirmMissing(itemPath, paths, pendingRemovalRoots))
        {
            throw new InvalidOperationException($"Missing Jellyfin item path cannot yet be confirmed safe to remove: {itemPath}");
        }

        if (item is Folder folder && folder.GetRecursiveChildren(false)
            .Any(child => !string.IsNullOrWhiteSpace(child.Path)
                && (File.Exists(child.Path) || Directory.Exists(child.Path))))
        {
            _logger.LogWarning("Retaining missing Jellyfin container {Name} because it still has an existing child path", item.Name);
            return;
        }

        if (item is Video video && video.LocalAlternateVersions.Any(File.Exists))
        {
            _logger.LogWarning("Retaining missing Jellyfin item {Name} because a local alternate version still exists", item.Name);
            return;
        }

        var relatedVideos = new List<Video>();
        if (item is Video staleVideo)
        {
            var rootId = staleVideo.PrimaryVersionId ?? staleVideo.Id;
            relatedVideos = allItems.OfType<Video>()
                .Where(candidate => candidate.Id == rootId || candidate.PrimaryVersionId == rootId)
                .ToList();
            var primary = relatedVideos.FirstOrDefault(candidate => candidate.Id == rootId)
                ?? _libraryManager.GetItemById<Video>(rootId);
            if (primary is not null)
            {
                relatedVideos.Add(primary);
                foreach (var link in primary.LinkedAlternateVersions.Where(link => link.ItemId.HasValue))
                {
                    var linked = allItems.OfType<Video>().FirstOrDefault(candidate => candidate.Id == link.ItemId!.Value)
                        ?? _libraryManager.GetItemById<Video>(link.ItemId!.Value);
                    if (linked is not null)
                    {
                        relatedVideos.Add(linked);
                    }
                }
            }

            relatedVideos.Add(staleVideo);
            relatedVideos = relatedVideos.DistinctBy(candidate => candidate.Id).ToList();
            foreach (var candidate in relatedVideos.Where(candidate => candidate.PrimaryVersionId.HasValue
                || candidate.LinkedAlternateVersions.Length > 0))
            {
                candidate.SetPrimaryVersionId(null);
                candidate.LinkedAlternateVersions = Array.Empty<LinkedChild>();
                await candidate.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
            }

            var replacement = SelectPreferred(relatedVideos.Where(candidate => candidate.Id != staleVideo.Id).ToArray(), paths);
            if (replacement is not null)
            {
                await _libraryManager.RerouteLinkedChildReferencesAsync(staleVideo.Id, replacement.Id).ConfigureAwait(false);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(itemPath) || Directory.Exists(itemPath))
        {
            return;
        }

        _logger.LogInformation("Removing stale Jellyfin item {Name} at {Path}; file deletion is disabled", item.Name, itemPath);
        _libraryManager.DeleteItem(item, new DeleteOptions
        {
            DeleteFileLocation = false,
            DeleteFromExternalProvider = false
        });

        if (_libraryManager.GetItemById<BaseItem>(itemId) is not null)
        {
            throw new InvalidOperationException($"Jellyfin still has a stale orphan row after deletion was requested: {itemPath}");
        }

        if (item is Video linkedVideo)
        {
            var survivorIds = relatedVideos.Where(candidate => candidate.Id != linkedVideo.Id)
                .Select(candidate => candidate.Id)
                .ToHashSet();
            var survivors = GetLibraryItems().OfType<Video>()
                .Where(candidate => survivorIds.Contains(candidate.Id) && File.Exists(candidate.Path))
                .ToArray();
            if (survivors.Length > 1)
            {
                await _videoVersionMerger.MergeAsync(survivors.Select(candidate => candidate.Id).ToArray(), cancellationToken).ConfigureAwait(false);
                survivors = GetLibraryItems().OfType<Video>().Where(candidate => survivorIds.Contains(candidate.Id)).ToArray();
                var primary = FindPrimary(survivors);
                if (primary is null)
                {
                    throw new InvalidOperationException($"Jellyfin merge returned without a primary for orphan repair {itemId}.");
                }

                var preferred = SelectPreferred(survivors, paths);
                if (preferred is not null && preferred.Id != primary.Id)
                {
                    await SetPrimaryCoreAsync(primary, preferred, survivors, cancellationToken).ConfigureAwait(false);
                    survivors = GetLibraryItems().OfType<Video>().Where(candidate => survivorIds.Contains(candidate.Id)).ToArray();
                }
            }

            await VerifyGroupAsync(survivors, paths, survivors.Length > 1, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RepairGroupAsync(
        PendingGroupRepair repair,
        IReadOnlyList<BaseItemKind> itemTypes,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken)
    {
        var videos = GetVideos(itemTypes);
        var ids = repair.ItemIds.ToHashSet();
        var candidates = videos.Where(video => ids.Contains(video.Id)
                || (!repair.Key.StartsWith("group:", StringComparison.Ordinal)
                    && !repair.Key.StartsWith("item:", StringComparison.Ordinal)
                    && string.Equals(GetMergeKey(video), repair.Key, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        foreach (var item in candidates.ToArray())
        {
            candidates.AddRange(GetRelatedGroup(item, videos));
        }

        candidates = candidates.DistinctBy(video => video.Id).ToList();
        if (candidates.Count == 0)
        {
            return;
        }

        var state = await _stateStore.SnapshotAsync(cancellationToken).ConfigureAwait(false);
        var pendingRemovalRoots = state.PendingTorrentRemovals.Values
            .Select(removal => removal.ContentPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray();
        var activeTorrentRoots = state.TrackedTorrents.Values
            .Select(torrent => torrent.ContentPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray();
        foreach (var missingDownload in candidates.Where(item => GetRank(item.Path, paths) > 0 && !File.Exists(item.Path)))
        {
            if (activeTorrentRoots.Any(root => QbittorrentSyncMonitor.IsWithinPath(missingDownload.Path, root))
                || !CanSafelyConfirmMissing(missingDownload.Path, paths, pendingRemovalRoots))
            {
                throw new InvalidOperationException($"Missing download path cannot yet be confirmed safe to remove from Jellyfin: {missingDownload.Path}");
            }
        }

        var forceMerge = repair.ForceMergeSurvivors || HasVersionRelationship(candidates);

        // Reset every member before deleting stale rows. Replaying this step is safe after a crash.
        foreach (var item in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!item.PrimaryVersionId.HasValue && item.LinkedAlternateVersions.Length == 0)
            {
                continue;
            }

            item.SetPrimaryVersionId(null);
            item.LinkedAlternateVersions = Array.Empty<LinkedChild>();
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
        }

        foreach (var item in candidates.Where(item => GetRank(item.Path, paths) > 0 && !File.Exists(item.Path)).ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Never delete the file. Remove only Jellyfin's stale item row; a concurrent reappearance
            // cancels the row removal and will be picked up by the next library event.
            if (File.Exists(item.Path))
            {
                continue;
            }

            var replacement = SelectPreferred(candidates.Where(candidate => candidate.Id != item.Id && File.Exists(candidate.Path)).ToArray(), paths);
            if (replacement is not null)
            {
                await _libraryManager.RerouteLinkedChildReferencesAsync(item.Id, replacement.Id).ConfigureAwait(false);
            }

            _logger.LogInformation("Removing missing download record {Name} at {Path}; file deletion is disabled", item.Name, item.Path);
            _libraryManager.DeleteItem(item, new DeleteOptions
            {
                DeleteFileLocation = false,
                DeleteFromExternalProvider = false
            });
        }

        videos = GetVideos(itemTypes);
        var candidateIds = candidates.Select(item => item.Id).ToHashSet();
        var missingRowsStillPresent = videos.FirstOrDefault(item => candidateIds.Contains(item.Id)
            && GetRank(item.Path, paths) > 0
            && !File.Exists(item.Path));
        if (missingRowsStillPresent is not null)
        {
            throw new InvalidOperationException($"Jellyfin still has a missing download record after deletion was requested: {missingRowsStillPresent.Path}");
        }

        var survivors = videos.Where(video =>
                (ids.Contains(video.Id)
                    || (!repair.Key.StartsWith("group:", StringComparison.Ordinal)
                        && !repair.Key.StartsWith("item:", StringComparison.Ordinal)
                        && string.Equals(GetMergeKey(video), repair.Key, StringComparison.OrdinalIgnoreCase)))
                && File.Exists(video.Path)
                && GetRank(video.Path, paths) >= 0)
            .DistinctBy(video => video.Id)
            .ToArray();

        var ranks = survivors.Select(video => GetRank(video.Path, paths)).Distinct().Count();
        var expectMergedGroup = survivors.Length > 1 && (forceMerge || ranks > 1);
        if (expectMergedGroup)
        {
            await _videoVersionMerger.MergeAsync(survivors.Select(video => video.Id).ToArray(), cancellationToken).ConfigureAwait(false);
            videos = GetVideos(itemTypes);
            var survivorIds = survivors.Select(video => video.Id).ToHashSet();
            survivors = videos.Where(video => survivorIds.Contains(video.Id))
                .ToArray();
            var primary = FindPrimary(survivors);
            if (primary is null)
            {
                throw new InvalidOperationException($"Jellyfin merge returned without a primary for repair {repair.Key}.");
            }

            var linked = survivors
                .Where(video => File.Exists(video.Path))
                .ToArray();
            var preferred = SelectPreferred(linked, paths);
            if (preferred is not null && preferred.Id != primary.Id)
            {
                await SetPrimaryCoreAsync(primary, preferred, linked, cancellationToken).ConfigureAwait(false);
            }

            // GetItemById is cache-first in Jellyfin. Requery the repository-backed list
            // after writes so verification sees the state that was actually persisted.
            videos = GetVideos(itemTypes);
            survivors = videos.Where(video => survivorIds.Contains(video.Id)).ToArray();
        }

        await VerifyGroupAsync(survivors, paths, expectMergedGroup, cancellationToken).ConfigureAwait(false);
    }

    private Task VerifyGroupAsync(IReadOnlyList<Video> expected, IReadOnlyList<string> paths, bool expectMergedGroup, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The caller passes a fresh GetItemList snapshot after each repository mutation.
        // Re-resolving these IDs with GetItemById can return cache-stale alternate links.
        var current = expected.ToArray();
        if (!expectMergedGroup)
        {
            foreach (var item in current)
            {
                if (item.PrimaryVersionId.HasValue || item.LinkedAlternateVersions.Length > 0)
                {
                    throw new InvalidOperationException($"A version group was expected to be detached but still has alternate links: {item.Path}");
                }
            }

            return Task.CompletedTask;
        }

        var existingExpectedIds = expected.Where(video => File.Exists(video.Path)).Select(video => video.Id).ToHashSet();
        if (existingExpectedIds.Count < 2)
        {
            foreach (var item in current)
            {
                if (item.PrimaryVersionId.HasValue || item.LinkedAlternateVersions.Length > 0)
                {
                    throw new InvalidOperationException($"A single surviving version still has alternate links: {item.Path}");
                }
            }

            return Task.CompletedTask;
        }

        var primary = FindPrimary(current);
        if (primary is null)
        {
            throw new InvalidOperationException("The repaired version group has no resolvable Jellyfin primary.");
        }

        var linkedIds = primary.LinkedAlternateVersions
            .Where(link => link.ItemId.HasValue)
            .Select(link => link.ItemId!.Value)
            .ToHashSet();
        var actual = current
            .Where(video => video.Id == primary.Id || video.PrimaryVersionId == primary.Id || linkedIds.Contains(video.Id))
            .Where(video => File.Exists(video.Path))
            .Select(video => video.Id)
            .ToHashSet();
        if (!actual.SetEquals(existingExpectedIds))
        {
            throw new InvalidOperationException($"Version group verification failed: expected {existingExpectedIds.Count} live items, found {actual.Count}.");
        }

        var preferred = SelectPreferred(actual.Select(id => _libraryManager.GetItemById<Video>(id)).Where(item => item is not null).Cast<Video>().ToArray(), paths);
        if (preferred is not null && primary.Id != preferred.Id)
        {
            throw new InvalidOperationException("Version group verification failed: primary does not match configured path priority.");
        }

        return Task.CompletedTask;
    }

    private async Task QueueTorrentRemovalRepairsAsync(IReadOnlyList<Video> videos, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var state = await _stateStore.SnapshotAsync(cancellationToken).ConfigureAwait(false);
        foreach (var removal in state.PendingTorrentRemovals.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(removal.ContentPath))
            {
                continue;
            }

            foreach (var stale in videos.Where(video => QbittorrentSyncMonitor.IsWithinPath(video.Path, removal.ContentPath)
                && !File.Exists(video.Path)
                && GetRank(video.Path, paths) > 0
                && CanSafelyConfirmMissing(video.Path, paths, [removal.ContentPath])))
            {
                var related = GetRelatedGroup(stale, videos);
                var survivor = related.FirstOrDefault(item => File.Exists(item.Path));
                var key = GetMergeKey(stale) ?? (survivor is null ? null : GetMergeKey(survivor)) ?? $"item:{stale.Id}";
                var candidates = key.StartsWith("item:", StringComparison.Ordinal)
                    ? related
                    : videos.Where(video => string.Equals(GetMergeKey(video), key, StringComparison.OrdinalIgnoreCase)).ToList();
                candidates.AddRange(related);
                await QueueRepairAsync(key, candidates.Select(item => item.Id).Append(stale.Id),
                    HasVersionRelationship(candidates), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task QueueRepairAsync(string key, IEnumerable<Guid> itemIds, bool forceMergeSurvivors, CancellationToken cancellationToken)
    {
        var ids = itemIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return;
        }

        await _stateStore.UpdateAsync(state =>
        {
            if (!state.PendingGroupRepairs.TryGetValue(key, out var repair))
            {
                repair = new PendingGroupRepair { Key = key, QueuedAtUtc = DateTimeOffset.UtcNow };
                state.PendingGroupRepairs[key] = repair;
            }

            repair.ItemIds = repair.ItemIds.Concat(ids).Distinct().ToList();
            repair.ForceMergeSurvivors |= forceMergeSurvivors;
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task CompleteTorrentRemovalsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var configuration = Plugin.Instance?.Configuration;
        if (configuration is null)
        {
            return;
        }

        var state = await _stateStore.SnapshotAsync(cancellationToken).ConfigureAwait(false);
        foreach (var removal in state.PendingTorrentRemovals.Values)
        {
            var missingRows = GetVideos(GetEnabledItemTypes(configuration))
                .Any(video => QbittorrentSyncMonitor.IsWithinPath(video.Path, removal.ContentPath)
                    && GetRank(video.Path, paths) > 0
                    && !File.Exists(video.Path));
            if (missingRows)
            {
                continue;
            }

            await _stateStore.UpdateAsync(current =>
            {
                current.PendingTorrentRemovals.Remove(removal.OperationId);
                current.TrackedTorrents.Remove(removal.Hash);
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    private List<Video> GetRelatedGroup(Video item, IReadOnlyList<Video> videos)
    {
        var rootId = item.PrimaryVersionId ?? item.Id;
        var related = videos.Where(candidate => candidate.Id == rootId || candidate.PrimaryVersionId == rootId).ToList();
        var root = videos.FirstOrDefault(candidate => candidate.Id == rootId)
            ?? _libraryManager.GetItemById<Video>(rootId);
        if (root is not null)
        {
            related.Add(root);
            var linkedIds = root.LinkedAlternateVersions.Where(link => link.ItemId.HasValue).Select(link => link.ItemId!.Value).ToHashSet();
            related.AddRange(videos.Where(candidate => linkedIds.Contains(candidate.Id)));
            foreach (var linkedId in linkedIds)
            {
                var linked = _libraryManager.GetItemById<Video>(linkedId);
                if (linked is not null)
                {
                    related.Add(linked);
                }
            }
        }

        return related.DistinctBy(candidate => candidate.Id).ToList();
    }

    private static bool HasVersionRelationship(IEnumerable<Video> videos)
        => videos.Any(video => video.PrimaryVersionId.HasValue || video.LinkedAlternateVersions.Length > 0);

    private static bool CanSafelyConfirmMissing(
        string itemPath,
        IReadOnlyList<string> pathRoots,
        IReadOnlyList<string> removalRoots)
    {
        var rank = GetRank(itemPath, pathRoots);
        if (rank <= 0 || File.Exists(itemPath) || !Directory.Exists(pathRoots[rank]))
        {
            return false;
        }

        var knownRemoval = removalRoots.FirstOrDefault(root => QbittorrentSyncMonitor.IsWithinPath(itemPath, root));
        var confirmationPath = knownRemoval is not null
            ? Path.GetDirectoryName(knownRemoval)
            : Path.GetDirectoryName(itemPath);
        while (!string.IsNullOrWhiteSpace(confirmationPath)
            && QbittorrentSyncMonitor.IsWithinPath(confirmationPath, pathRoots[rank]))
        {
            if (Directory.Exists(confirmationPath))
            {
                return true;
            }

            if (string.Equals(confirmationPath, pathRoots[rank], OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal))
            {
                break;
            }

            confirmationPath = Path.GetDirectoryName(confirmationPath);
        }

        return false;
    }

    private static bool AreInOneVersionGroup(IReadOnlyList<Video> videos)
    {
        var roots = videos.Select(video => video.PrimaryVersionId ?? video.Id).Distinct().ToArray();
        return roots.Length == 1 && videos.All(video => video.PrimaryVersionId == roots[0] || video.Id == roots[0]);
    }

    private static Video? FindPrimary(IEnumerable<Video> videos)
    {
        var array = videos.ToArray();
        var primaryId = array.FirstOrDefault(video => !video.PrimaryVersionId.HasValue)?.Id
            ?? array.Select(video => video.PrimaryVersionId).FirstOrDefault(id => id.HasValue);
        return primaryId.HasValue ? array.FirstOrDefault(video => video.Id == primaryId.Value) : null;
    }

    private static BaseItemKind[] GetEnabledItemTypes(PriorityConfiguration configuration)
    {
        var result = new List<BaseItemKind>(2);
        if (configuration.PrioritizeMovies)
        {
            result.Add(BaseItemKind.Movie);
        }

        if (configuration.PrioritizeEpisodes)
        {
            result.Add(BaseItemKind.Episode);
        }

        return result.ToArray();
    }

    private List<Video> GetVideos(IReadOnlyList<BaseItemKind> itemTypes)
    {
        if (itemTypes.Count == 0)
        {
            return [];
        }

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

    private List<BaseItem> GetLibraryItems()
        => _libraryManager.GetItemList(new InternalItemsQuery
            {
                IsVirtualItem = false,
                Recursive = true
            })
            .Where(item => !string.IsNullOrWhiteSpace(item.Path))
            .ToList();

    private static bool IsPathRelated(string path, string root)
        => QbittorrentSyncMonitor.IsWithinPath(path, root)
            || QbittorrentSyncMonitor.IsWithinPath(root, path);

    private static bool IsPathProtectedByTorrent(string itemPath, IReadOnlyList<string> torrentRoots)
        => torrentRoots.Any(root => IsPathRelated(itemPath, root));

    private async Task QueueResumeNormalizationRepairsAsync(
        IReadOnlyList<Video> videos,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken)
    {
        var state = await _stateStore.SnapshotAsync(cancellationToken).ConfigureAwait(false);
        var rootIds = videos
            .Select(video => video.PrimaryVersionId ?? video.Id)
            .Distinct()
            .ToArray();

        foreach (var rootId in rootIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var primary = _libraryManager.GetItemById<Video>(rootId);
            if (primary is null || primary.PrimaryVersionId.HasValue)
            {
                continue;
            }

            var versions = _libraryManager.GetLinkedAlternateVersions(primary)
                .Append(primary)
                .DistinctBy(version => version.Id)
                .ToArray();
            if (versions.Length < 2 || SelectPreferred(versions, paths)?.Id != primary.Id)
            {
                continue;
            }

            var key = GetResumeNormalizationKey(primary.Id, versions);
            if (state.CompletedResumeNormalizations.ContainsKey(key)
                || state.PendingResumeNormalizations.ContainsKey(key))
            {
                continue;
            }

            var repair = new PendingResumeNormalization
            {
                Key = key,
                PrimaryItemId = primary.Id,
                ItemIds = versions.Select(version => version.Id).Order().ToList(),
                QueuedAtUtc = DateTimeOffset.UtcNow
            };

            await _stateStore.UpdateAsync(current =>
            {
                if (!current.CompletedResumeNormalizations.ContainsKey(key)
                    && !current.PendingResumeNormalizations.ContainsKey(key))
                {
                    current.PendingResumeNormalizations[key] = repair;
                }
            }, cancellationToken).ConfigureAwait(false);

            state.PendingResumeNormalizations[key] = repair;
            _logger.LogInformation(
                "Journaled resume-state normalization for {Name} to configured primary {PrimaryPath}",
                primary.Name,
                primary.Path);
        }
    }

    private async Task ProcessPendingResumeNormalizationsAsync(
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken)
    {
        var state = await _stateStore.SnapshotAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (pendingKey, repair) in state.PendingResumeNormalizations.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var primary = _libraryManager.GetItemById<Video>(repair.PrimaryItemId);
            if (primary is null)
            {
                _logger.LogWarning(
                    "Keeping pending resume-state normalization {RepairKey}; primary item {PrimaryId} is not indexed yet",
                    repair.Key,
                    repair.PrimaryItemId);
                continue;
            }

            if (primary.PrimaryVersionId.HasValue)
            {
                await RemovePendingResumeNormalizationAsync(pendingKey, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var versions = _libraryManager.GetLinkedAlternateVersions(primary)
                .Append(primary)
                .DistinctBy(version => version.Id)
                .ToArray();
            if (versions.Length < 2)
            {
                await RemovePendingResumeNormalizationAsync(pendingKey, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (SelectPreferred(versions, paths)?.Id != primary.Id)
            {
                await RemovePendingResumeNormalizationAsync(pendingKey, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var currentKey = GetResumeNormalizationKey(primary.Id, versions);
            if (state.CompletedResumeNormalizations.ContainsKey(currentKey))
            {
                await RemovePendingResumeNormalizationAsync(pendingKey, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var usersChanged = 0;
            foreach (var user in _userManager.GetUsers())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (NormalizeResumeForUser(user, primary, versions))
                {
                    usersChanged++;
                }
            }

            await _stateStore.UpdateAsync(current =>
            {
                current.PendingResumeNormalizations.Remove(pendingKey);
                current.CompletedResumeNormalizations[currentKey] = new CompletedResumeNormalization
                {
                    Key = currentKey,
                    CompletedAtUtc = DateTimeOffset.UtcNow
                };
            }, cancellationToken).ConfigureAwait(false);

            state.PendingResumeNormalizations.Remove(pendingKey);
            state.CompletedResumeNormalizations[currentKey] = new CompletedResumeNormalization
            {
                Key = currentKey,
                CompletedAtUtc = DateTimeOffset.UtcNow
            };

            _logger.LogInformation(
                "Normalized resume state for {Name} to configured primary {PrimaryPath}; updated {UserCount} users",
                primary.Name,
                primary.Path,
                usersChanged);
        }
    }

    private async Task RemovePendingResumeNormalizationAsync(string key, CancellationToken cancellationToken)
    {
        await _stateStore.UpdateAsync(current => current.PendingResumeNormalizations.Remove(key), cancellationToken)
            .ConfigureAwait(false);
    }

    private bool NormalizeResumeForUser(User user, Video primary, IReadOnlyList<Video> versions)
    {
        var states = versions
            .Select(version => (Version: version, Data: _userDataManager.GetUserData(user, version)))
            .Where(state => state.Data is not null)
            .Select(state => (state.Version, Data: state.Data!))
            .ToArray();
        var primaryData = states.FirstOrDefault(state => state.Version.Id == primary.Id).Data;
        if (primaryData is null)
        {
            _logger.LogWarning(
                "Could not normalize resume state for {Name} and user {UserId}; primary user data is unavailable",
                primary.Name,
                user.Id);
            return false;
        }

        var winner = states
            .Where(state => state.Data.PlaybackPositionTicks > 0 || state.Data.Played)
            .OrderByDescending(state => state.Data.LastPlayedDate ?? DateTime.MinValue)
            .ThenBy(state => state.Version.Id == primary.Id ? 0 : 1)
            .ThenBy(state => state.Version.Id)
            .FirstOrDefault();
        var maxPlayCount = states.Select(state => state.Data.PlayCount).DefaultIfEmpty(primaryData.PlayCount).Max();
        var changed = false;

        if (winner.Data is not null)
        {
            if (winner.Version.Id != primary.Id || primaryData.PlayCount < maxPlayCount)
            {
                _userDataManager.SaveUserData(
                    user,
                    primary,
                    new UpdateUserItemDataDto
                    {
                        PlaybackPositionTicks = winner.Data.PlaybackPositionTicks,
                        Played = winner.Data.Played,
                        PlayCount = maxPlayCount,
                        LastPlayedDate = winner.Data.LastPlayedDate ?? DateTime.UtcNow
                    },
                    UserDataSaveReason.UpdateUserData);
                changed = true;
            }
        }
        else if (primaryData.PlayCount < maxPlayCount)
        {
            _userDataManager.SaveUserData(
                user,
                primary,
                new UpdateUserItemDataDto { PlayCount = maxPlayCount },
                UserDataSaveReason.UpdateUserData);
            changed = true;
        }

        foreach (var alternate in versions.Where(version => version.Id != primary.Id))
        {
            var data = states.FirstOrDefault(state => state.Version.Id == alternate.Id).Data;
            if (data is null || (!data.Played && data.PlaybackPositionTicks <= 0))
            {
                continue;
            }

            _userDataManager.SaveUserData(
                user,
                alternate,
                new UpdateUserItemDataDto
                {
                    PlaybackPositionTicks = 0,
                    Played = false
                },
                UserDataSaveReason.UpdateUserData);
            changed = true;
        }

        return changed;
    }

    private static string GetResumeNormalizationKey(Guid primaryId, IReadOnlyList<Video> versions)
    {
        var versionIds = versions
            .Select(version => version.Id)
            .Order()
            .Select(id => id.ToString("N"));
        return $"resume-primary:{primaryId:N}:{string.Join(",", versionIds)}";
    }

    private async Task SetPrimaryCoreAsync(Video oldPrimary, Video newPrimary, IReadOnlyList<Video> versions, CancellationToken cancellationToken)
    {
        var alternates = versions.Where(version => version.Id != newPrimary.Id).DistinctBy(version => version.Id).ToArray();
        newPrimary.SetPrimaryVersionId(null);
        newPrimary.LinkedAlternateVersions = alternates.Select(version => new LinkedChild
        {
            ItemId = version.Id,
            Type = LinkedChildType.LinkedAlternateVersion
        }).ToArray();
        await newPrimary.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);

        foreach (var alternate in alternates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            alternate.SetPrimaryVersionId(newPrimary.Id);
            alternate.LinkedAlternateVersions = Array.Empty<LinkedChild>();
            await alternate.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
            await _libraryManager.RerouteLinkedChildReferencesAsync(alternate.Id, newPrimary.Id).ConfigureAwait(false);
        }

        _logger.LogInformation("Set primary version for {Name} from {OldPrimaryId} to {NewPrimaryId}", newPrimary.Name, oldPrimary.Id, newPrimary.Id);
    }

    private static Video? SelectPreferred(IReadOnlyList<Video> versions, IReadOnlyList<string> paths)
    {
        var ranked = versions.Where(version => File.Exists(version.Path))
            .Select(version => (Version: version, Rank: GetRank(version.Path, paths)))
            .Where(candidate => candidate.Rank >= 0)
            .ToArray();
        if (ranked.Length == 0)
        {
            return null;
        }

        var bestRank = ranked.Min(candidate => candidate.Rank);
        return ranked.Where(candidate => candidate.Rank == bestRank)
            .OrderByDescending(candidate => candidate.Version.GetDefaultVideoStream()?.Width ?? 0)
            .ThenBy(candidate => candidate.Version.Id)
            .Select(candidate => candidate.Version)
            .First();
    }

    private static bool IsEnabledType(Video video, PriorityConfiguration configuration)
        => (video is Movie && configuration.PrioritizeMovies) || (video is Episode && configuration.PrioritizeEpisodes);

    private static string? GetMergeKey(Video video)
    {
        if (video is Movie && video.ProviderIds.TryGetValue("Tmdb", out var movieProviderId)
            && !string.IsNullOrWhiteSpace(movieProviderId))
        {
            return $"movie:tmdb:{movieProviderId.Trim()}";
        }

        if (video is not Episode episode)
        {
            return null;
        }

        foreach (var provider in new[] { "Tvdb", "Tmdb", "Imdb" })
        {
            if (episode.ProviderIds.TryGetValue(provider, out var providerId) && !string.IsNullOrWhiteSpace(providerId))
            {
                return $"episode:{provider}:{providerId.Trim()}";
            }
        }

        if (episode.ParentIndexNumber.HasValue && episode.IndexNumber.HasValue && !string.IsNullOrWhiteSpace(episode.SeriesName))
        {
            return $"episode:number:{episode.SeriesName.Trim()}:{episode.ParentIndexNumber}:{episode.IndexNumber}:{episode.IndexNumberEnd}";
        }

        return null;
    }

    private static string NormalizePathPrefix(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        return QbittorrentSyncMonitor.NormalizePath(path);
    }

    private static int GetRank(string? itemPath, IReadOnlyList<string> pathPrefixes)
    {
        if (string.IsNullOrWhiteSpace(itemPath))
        {
            return -1;
        }

        for (var index = 0; index < pathPrefixes.Count; index++)
        {
            if (QbittorrentSyncMonitor.IsWithinPath(itemPath, pathPrefixes[index]))
            {
                return index;
            }
        }

        return -1;
    }
}
