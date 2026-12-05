using System.Threading.Channels;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ImportedVersionPriority;

public sealed class VersionPriorityWorker : BackgroundService
{
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(3);
    private readonly ILibraryManager _libraryManager;
    private readonly LifecycleStateStore _stateStore;
    private readonly QbittorrentSyncMonitor _qbittorrent;
    private readonly VersionPriorityManager _manager;
    private readonly ILogger<VersionPriorityWorker> _logger;
    private readonly Channel<byte> _signals = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false
    });

    public VersionPriorityWorker(
        ILibraryManager libraryManager,
        LifecycleStateStore stateStore,
        QbittorrentSyncMonitor qbittorrent,
        VersionPriorityManager manager,
        ILogger<VersionPriorityWorker> logger)
    {
        _libraryManager = libraryManager;
        _stateStore = stateStore;
        _qbittorrent = qbittorrent;
        _manager = manager;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _libraryManager.ItemAdded += OnItemChanged;
        _libraryManager.ItemUpdated += OnItemUpdated;
        _libraryManager.ItemRemoved += OnItemChanged;

        try
        {
            await _stateStore.InitializeAsync(stoppingToken).ConfigureAwait(false);
            var firstRun = true;
            var nextFallback = DateTimeOffset.MinValue;
            var nextReconcileRetry = DateTimeOffset.MinValue;
            var reconcileFailures = 0;

            while (!stoppingToken.IsCancellationRequested)
            {
                var configuration = Plugin.Instance?.Configuration;
                var pollSeconds = Math.Clamp(configuration?.QbittorrentPollIntervalSeconds ?? 5, 2, 300);
                var shouldReconcile = firstRun;
                var sourceChanged = false;
                var libraryChanged = false;
                firstRun = false;

                try
                {
                    if (configuration?.Enabled == true)
                    {
                        var pathPriority = (configuration.PathPriority ?? Array.Empty<string>())
                            .Where(path => !string.IsNullOrWhiteSpace(path))
                            .ToArray();
                        var downloadRoots = pathPriority.Skip(1)
                            .Select(QbittorrentSyncMonitor.NormalizePath)
                            .ToArray();

                        if (await _qbittorrent.PollAsync(downloadRoots, stoppingToken).ConfigureAwait(false))
                        {
                            shouldReconcile = true;
                            sourceChanged = true;
                        }

                        var state = await _stateStore.SnapshotAsync(stoppingToken).ConfigureAwait(false);
                        if (state.PendingTorrentRemovals.Count > 0 || state.PendingGroupRepairs.Count > 0)
                        {
                            shouldReconcile = true;
                            libraryChanged = true;
                        }

                        var fallbackMinutes = Math.Clamp(configuration.ScanIntervalMinutes, 1, 1440);
                        if (DateTimeOffset.UtcNow >= nextFallback)
                        {
                            shouldReconcile = true;
                            nextFallback = DateTimeOffset.UtcNow.AddMinutes(fallbackMinutes);
                        }

                        if (_signals.Reader.TryRead(out _))
                        {
                            await Task.Delay(Debounce, stoppingToken).ConfigureAwait(false);
                            while (_signals.Reader.TryRead(out _))
                            {
                            }

                            shouldReconcile = true;
                        }

                        if (shouldReconcile
                            && (DateTimeOffset.UtcNow >= nextReconcileRetry || sourceChanged || libraryChanged))
                        {
                            try
                            {
                                await _manager.ReconcileAsync(stoppingToken).ConfigureAwait(false);
                                reconcileFailures = 0;
                                nextReconcileRetry = DateTimeOffset.MinValue;
                            }
                            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception exception)
                            {
                                reconcileFailures = Math.Min(reconcileFailures + 1, 10);
                                var retrySeconds = Math.Min(300, 5 * (1 << Math.Min(reconcileFailures - 1, 6)));
                                nextReconcileRetry = DateTimeOffset.UtcNow.AddSeconds(retrySeconds);
                                _logger.LogError(exception,
                                    "Version lifecycle reconciliation failed; its journal remains pending and will retry in {RetrySeconds} seconds",
                                    retrySeconds);
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "Version lifecycle worker iteration failed; pending work remains durable");
                }

                await Task.Delay(TimeSpan.FromSeconds(pollSeconds), stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            // A corrupt or incompatible journal blocks mutations rather than resetting the qBittorrent cursor.
            _logger.LogCritical(exception, "Lifecycle worker stopped before changing Jellyfin data because its durable journal could not be loaded");
        }
        finally
        {
            _libraryManager.ItemAdded -= OnItemChanged;
            _libraryManager.ItemUpdated -= OnItemUpdated;
            _libraryManager.ItemRemoved -= OnItemChanged;
            _signals.Writer.TryComplete();
        }
    }

    private void OnItemChanged(object? sender, ItemChangeEventArgs eventArgs)
    {
        if (eventArgs.Item is Movie or Episode or Series or Season)
        {
            _signals.Writer.TryWrite(0);
        }
    }

    private void OnItemUpdated(object? sender, ItemChangeEventArgs eventArgs)
    {
        const ItemUpdateType relevantUpdates = ItemUpdateType.MetadataImport
            | ItemUpdateType.MetadataDownload
            | ItemUpdateType.MetadataEdit;
        if (eventArgs.Item is (Movie or Episode or Series or Season) && (eventArgs.UpdateReason & relevantUpdates) != 0)
        {
            _signals.Writer.TryWrite(0);
        }
    }
}
