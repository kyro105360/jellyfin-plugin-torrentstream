using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AutoScan;

public sealed class ScanWorker : BackgroundService
{
    private readonly ILibraryManager _library;
    private readonly ISessionManager _sessions;
    private readonly IProviderManager _providers;
    private readonly IFileSystem _fileSystem;
    private readonly ITaskManager _tasks;
    private readonly ILogger<ScanWorker> _log;
    private readonly PlaybackGate _gate = new();
    private readonly Dictionary<Guid, HashSet<string>> _previous = new();
    private bool _subtitleSearchPending;

    public ScanWorker(ILibraryManager library, ISessionManager sessions, IProviderManager providers,
        IFileSystem fileSystem, ITaskManager tasks, ILogger<ScanWorker> log)
    {
        _library = library;
        _sessions = sessions;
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
        var grace = TimeSpan.FromSeconds(Math.Clamp(config.IdleGraceSeconds, 0, 3600));
        _log.LogInformation("AutoScan started: interval {Interval}, idle grace {Grace}, path changes only", interval, grace);
        if (config.FetchSubtitlesAfterScan)
            _log.LogInformation("AutoScan missing-subtitle checks after indexing video enabled");

        while (!stoppingToken.IsCancellationRequested) {
            try {
                await Poll(roots, extensions, grace, config.FetchSubtitlesAfterScan, stoppingToken);
                if (_subtitleSearchPending) await RunSubtitleSearch(grace, stoppingToken);
            } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                break;
            } catch (Exception ex) {
                _log.LogWarning(ex, "AutoScan poll failed; changes remain pending");
            }
            try { await Task.Delay(interval, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private bool CanStart(TimeSpan grace) =>
        _gate.CanStart(_sessions.Sessions.Any(s => s.NowPlayingItem is not null), grace);

    private async Task RunSubtitleSearch(TimeSpan grace, CancellationToken ct)
    {
        var task = _tasks.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask.Key == "DownloadSubtitles");
        if (task?.State != TaskState.Idle || !CanStart(grace)) return;
        ct.ThrowIfCancellationRequested();
        _subtitleSearchPending = false;
        // Use the native task's saved-stream check. The initial probe may see
        // embedded tracks that are excluded from playback by library settings.
        _log.LogInformation("AutoScan starting Jellyfin's missing-subtitle task after indexing video");
        await _tasks.Execute(task, new TaskOptions()).WaitAsync(ct);
    }

    private async Task Poll(HashSet<string> roots, HashSet<string> extensions, TimeSpan grace,
        bool fetchSubtitles, CancellationToken ct)
    {
        if (!CanStart(grace)) {
            _log.LogDebug("AutoScan deferred: playback active or idle grace period");
            return;
        }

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
                if (current.SetEquals(old)) {
                    _previous[id] = current;
                    continue;
                }
                if (library.RefreshProgress is double progress && progress < 100) continue;
                var item = _library.GetItemById(id);
                if (item is null || item.GetRefreshProgress() is double running && running < 100) continue;

                // Recheck immediately before starting the native refresh, including
                // sessions that began while paths were being enumerated.
                if (!CanStart(grace)) return;
                var newPaths = current.Except(old, PathSnapshot.Comparer).ToArray();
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
                if (fetchSubtitles && !_subtitleSearchPending
                    && newPaths.Any(path => _library.FindByPath(path, false) is Movie or Episode))
                {
                    _subtitleSearchPending = true;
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
        if (!matched) _log.LogDebug("AutoScan: no matching download libraries");
    }
}
