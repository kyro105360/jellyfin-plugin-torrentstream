using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.IO;
using Jellyfin.Data.Enums;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AutoScan;

public sealed class ScanWorker : BackgroundService
{
    private readonly ILibraryManager _library;
    private readonly IProviderManager _providers;
    private readonly IFileSystem _fileSystem;
    private readonly ITaskManager _tasks;
    private readonly ILogger<ScanWorker> _log;
    private readonly Dictionary<Guid, HashSet<string>> _previous = new();
    private readonly HashSet<Guid> _reconciled = new();
    private int _subtitleSearchPending;

    public ScanWorker(ILibraryManager library, IProviderManager providers,
        IFileSystem fileSystem, ITaskManager tasks, ILogger<ScanWorker> log)
    {
        _library = library;
        _providers = providers;
        _fileSystem = fileSystem;
        _tasks = tasks;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || !config.Enabled) {
            _log.LogInformation("AutoScan disabled in plugin settings");
            return;
        }

        HashSet<string> roots;
        HashSet<string> extensions;
        try {
            roots = PathSnapshot.ParseRoots(config.DownloadDirectories ?? "");
            extensions = PathSnapshot.ParseExtensions(config.Extensions ?? "");
        } catch (Exception ex) {
            _log.LogWarning(ex, "AutoScan configuration invalid; no scans will run");
            return;
        }

        var interval = TimeSpan.FromSeconds(Math.Clamp(config.ScanIntervalSeconds, 1, 3600));
        _log.LogInformation("AutoScan started: interval {Interval}, path changes only", interval);
        void OnItemAdded(object? sender, ItemChangeEventArgs args)
        {
            if (args.Item is Movie or Episode && !args.Item.IsVirtualItem
                && args.Item.Path is { } path && roots.Any(root => PathSnapshot.IsUnderRoot(path, root)))
                Interlocked.Exchange(ref _subtitleSearchPending, 1);
        }

        if (config.FetchSubtitlesAfterScan) {
            _library.ItemAdded += OnItemAdded;
            _log.LogInformation("AutoScan missing-subtitle checks after indexing video enabled");
        }

        try {
            while (!stoppingToken.IsCancellationRequested) {
                try {
                    await Poll(roots, extensions, config.FetchSubtitlesAfterScan, stoppingToken);
                    if (Volatile.Read(ref _subtitleSearchPending) != 0) await RunSubtitleSearch(stoppingToken);
                } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                    break;
                } catch (Exception ex) {
                    _log.LogWarning(ex, "AutoScan poll failed; changes remain pending");
                }
                try { await Task.Delay(interval, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        } finally {
            if (config.FetchSubtitlesAfterScan) _library.ItemAdded -= OnItemAdded;
        }
    }

    private async Task RunSubtitleSearch(CancellationToken ct)
    {
        var task = _tasks.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask.Key == "DownloadSubtitles");
        if (_library.IsScanRunning || task?.State != TaskState.Idle) return;
        ct.ThrowIfCancellationRequested();
        Interlocked.Exchange(ref _subtitleSearchPending, 0);
        // Use the native task's saved-stream check. The initial probe may see
        // embedded tracks that are excluded from playback by library settings.
        _log.LogInformation("AutoScan starting Jellyfin's missing-subtitle task after indexing video");
        try {
            await _tasks.Execute(task, new TaskOptions()).WaitAsync(ct);
        } catch {
            Interlocked.Exchange(ref _subtitleSearchPending, 1);
            throw;
        }
    }

    private async Task Poll(HashSet<string> roots, HashSet<string> extensions,
        bool fetchSubtitles, CancellationToken ct)
    {
        if (_library.IsScanRunning) return;

        var folders = _library.GetVirtualFolders();
        bool matched = false;
        var live = new HashSet<Guid>();
        foreach (var library in folders) {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParse(library.ItemId, out var id)) continue;
            live.Add(id);
            try {
                var locations = (library.Locations ?? [])
                    .Where(Path.IsPathFullyQualified)
                    .Select(PathSnapshot.Normalize)
                    .ToHashSet(PathSnapshot.Comparer);
                if (!locations.Overlaps(roots)) continue;
                matched = true;

                // Refreshing a library can touch every location in it. Only operate
                // on dedicated download libraries whose entire set of roots is allowed.
                if ((library.Locations?.Length ?? 0) == 0 || library.Locations!.Any(p => !Path.IsPathFullyQualified(p)) || !locations.IsSubsetOf(roots)) {
                    _log.LogWarning("AutoScan skipped mixed-location library {Name}; configure a dedicated download library", library.Name);
                    continue;
                }

                var current = PathSnapshot.Read(locations, extensions, ct);
                var old = _previous.GetValueOrDefault(id) ?? new HashSet<string>(PathSnapshot.Comparer);
                var changed = !current.SetEquals(old);
                if (!changed && _reconciled.Contains(id)) {
                    _previous[id] = current;
                    continue;
                }
                if (library.RefreshProgress is double progress && progress < 100) continue;
                var item = _library.GetItemById(id);
                if (item is null || item.GetRefreshProgress() is double running && running < 100) continue;

                // Reconcile once on startup even when the current snapshot is empty. This removes
                // stale database records left by earlier scans or a server restart.
                if (!changed && item is CollectionFolder collection) {
                    ReconcileMissingItems(collection, locations, current, extensions);
                    _reconciled.Add(id);
                    _previous[id] = current;
                    continue;
                }

                var newPaths = current.Except(old, PathSnapshot.Comparer).ToArray();
                // An empty location can be configured before Jellyfin registers its physical folder.
                if (item is CollectionFolder collection && HasUnregisteredRoot(collection, locations, newPaths)) {
                    await _library.ValidateTopLibraryFolders(ct);
                    if (_library.GetItemById(id) is not CollectionFolder refreshed || HasUnregisteredRoot(refreshed, locations, newPaths)) {
                        _log.LogWarning("AutoScan could not register a physical location for {Name}; changes remain pending", library.Name);
                        continue;
                    }
                    item = refreshed;
                }
                int removed = old.Except(current, PathSnapshot.Comparer).Count();
                _log.LogInformation("AutoScan refreshing {Name}: {Added} added, {Removed} removed", library.Name, newPaths.Length, removed);

                var options = new MetadataRefreshOptions(new DirectoryService(_fileSystem)) {
                    MetadataRefreshMode = MetadataRefreshMode.Default,
                    ImageRefreshMode = MetadataRefreshMode.Default,
                    ReplaceAllMetadata = false,
                    ReplaceAllImages = false
                };

                // Native targeted refresh, awaited so this worker cannot overlap
                // its own scans. Only server shutdown cancels an ongoing refresh.
                await _providers.RefreshFullItem(item, options, ct);
                if (item is CollectionFolder collection)
                    ReconcileMissingItems(collection, locations, current, extensions);
                _reconciled.Add(id);
                if (fetchSubtitles && Volatile.Read(ref _subtitleSearchPending) == 0
                    && newPaths.Any(path => _library.FindByPath(path, false) is Movie or Episode))
                {
                    Interlocked.Exchange(ref _subtitleSearchPending, 1);
                }
                _previous[id] = current;
                _log.LogInformation("AutoScan refresh completed: {Name}", library.Name);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                throw;
            } catch (Exception ex) {
                _log.LogWarning(ex, "AutoScan error for {Name}; changes remain pending", library.Name);
            }
        }

        foreach (var id in _previous.Keys.Where(id => !live.Contains(id)).ToArray()) _previous.Remove(id);
        foreach (var id in _reconciled.Where(id => !live.Contains(id)).ToArray()) _reconciled.Remove(id);
        if (!matched) _log.LogDebug("AutoScan: no matching download libraries");
    }

    private void ReconcileMissingItems(CollectionFolder collection, HashSet<string> roots,
        HashSet<string> current, HashSet<string> extensions)
    {
        var items = _library.GetItemList(new InternalItemsQuery {
            ParentId = collection.Id,
            Recursive = true,
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.Video, BaseItemKind.Series, BaseItemKind.Season],
            IncludeAlternateVersions = true,
            IncludeOwnedItems = true
        });

        int removedVideos = 0;
        foreach (var video in items.OfType<Video>()) {
            var path = video.Path;
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
                || !extensions.Contains(Path.GetExtension(path))
                || !roots.Any(root => PathSnapshot.IsUnderRoot(path, root)))
                continue;

            var normalized = PathSnapshot.Normalize(path);
            // A successful full snapshot and a second existence check guard against transient
            // directory errors and races. DeleteFileLocation=false ensures the plugin never removes
            // media files even if a path reappears between these checks.
            if (current.Contains(normalized) || _fileSystem.FileExists(path)) continue;

            _log.LogInformation("AutoScan removing missing library item {Name} ({Path})",
                video.Name ?? video.GetType().Name, path);
            _library.DeleteItem(video, new DeleteOptions { DeleteFileLocation = false });
            removedVideos++;
        }

        int removedFolders = 0;
        foreach (var folder in items.OfType<Folder>()
            .Where(folder => folder is not CollectionFolder && !string.IsNullOrWhiteSpace(folder.Path)
                && Path.IsPathFullyQualified(folder.Path)
                && roots.Any(root => PathSnapshot.IsUnderRoot(folder.Path, root))
                && !Directory.Exists(folder.Path))
            .OrderByDescending(folder => folder.Path!.Length))
        {
            var stored = _library.GetItemById(folder.Id) as Folder;
            if (stored is null || stored.GetRecursiveChildren(false).OfType<Video>()
                .Any(video => !string.IsNullOrWhiteSpace(video.Path) && _fileSystem.FileExists(video.Path)))
                continue;

            _log.LogInformation("AutoScan removing missing empty folder {Name} ({Path})",
                stored.Name ?? stored.GetType().Name, stored.Path ?? string.Empty);
            _library.DeleteItem(stored, new DeleteOptions { DeleteFileLocation = false });
            removedFolders++;
        }

        if (removedVideos > 0 || removedFolders > 0)
            _log.LogInformation("AutoScan stale-item cleanup complete: {Videos} videos, {Folders} folders removed",
                removedVideos, removedFolders);
    }

    private static bool HasUnregisteredRoot(CollectionFolder folder, HashSet<string> locations, string[] newPaths)
    {
        var registered = folder.GetPhysicalFolders()
            .Select(physical => physical.Path)
            .OfType<string>()
            .Select(PathSnapshot.Normalize);
        return locations.Except(registered, PathSnapshot.Comparer)
            .Any(root => newPaths.Any(path => PathSnapshot.IsUnderRoot(path, root)));
    }
}
