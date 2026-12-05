using System.Threading.Channels;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ImportedVersionPriority;

public sealed class VersionPriorityWorker : BackgroundService
{
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(10);
    private readonly ILibraryManager _libraryManager;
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
        VersionPriorityManager manager,
        ILogger<VersionPriorityWorker> logger)
    {
        _libraryManager = libraryManager;
        _manager = manager;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _libraryManager.ItemAdded += OnItemAdded;
        _libraryManager.ItemUpdated += OnItemUpdated;

        try
        {
            var firstRun = true;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (!firstRun)
                    {
                        var minutes = Math.Clamp(Plugin.Instance?.Configuration.ScanIntervalMinutes ?? 15, 1, 1440);
                        using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                        waitCancellation.CancelAfter(TimeSpan.FromMinutes(minutes));
                        try
                        {
                            await _signals.Reader.ReadAsync(waitCancellation.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                        {
                            // Periodic fallback in case a library change event was missed.
                        }
                    }

                    firstRun = false;
                    await Task.Delay(Debounce, stoppingToken).ConfigureAwait(false);
                    while (_signals.Reader.TryRead(out _))
                    {
                    }

                    if (Plugin.Instance?.Configuration.Enabled == true)
                    {
                        await _manager.ReconcileAsync(stoppingToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "Imported Version Priority reconciliation failed");
                    var minutes = Math.Clamp(Plugin.Instance?.Configuration.ScanIntervalMinutes ?? 15, 1, 1440);
                    await Task.Delay(TimeSpan.FromMinutes(minutes), stoppingToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _libraryManager.ItemAdded -= OnItemAdded;
            _libraryManager.ItemUpdated -= OnItemUpdated;
            _signals.Writer.TryComplete();
        }
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs eventArgs)
    {
        if (eventArgs.Item is Movie or Episode)
        {
            _signals.Writer.TryWrite(0);
        }
    }

    private void OnItemUpdated(object? sender, ItemChangeEventArgs eventArgs)
    {
        const ItemUpdateType metadataUpdates = ItemUpdateType.MetadataImport | ItemUpdateType.MetadataDownload;
        if (eventArgs.Item is (Movie or Episode) && (eventArgs.UpdateReason & metadataUpdates) != 0)
        {
            _signals.Writer.TryWrite(0);
        }
    }
}
