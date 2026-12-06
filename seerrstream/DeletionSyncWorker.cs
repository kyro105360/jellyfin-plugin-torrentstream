using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SeerrStream;

/// <summary>
/// Turns Jellyfin removal notifications into targeted Arr disk rescans followed
/// by one Seerr availability sync. Operations are idempotent and the pending
/// identities are kept in a write-through journal until every step completes.
/// </summary>
internal sealed class DeletionSyncWorker : BackgroundService
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan AvailabilityTimeout = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan AvailabilityStartTimeout = TimeSpan.FromSeconds(30);

    private readonly ILibraryManager _library;
    private readonly IHttpClientFactory _clients;
    private readonly ILogger<DeletionSyncWorker> _log;
    private readonly Channel<byte> _signals = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false
    });
    private readonly object _journalLock = new();
    private readonly Dictionary<string, RemovalTarget> _pending = new(StringComparer.Ordinal);
    private readonly string _journalPath;
    private long _nextRevision;
    private int _failures;
    private bool _configurationWarningLogged;

    public DeletionSyncWorker(ILibraryManager library, IApplicationPaths paths, IHttpClientFactory clients,
        ILogger<DeletionSyncWorker> log)
    {
        _library = library;
        _clients = clients;
        _log = log;
        _journalPath = Path.Combine(paths.PluginConfigurationsPath, "Jellyfin.Plugin.SeerrStream.deletion-sync.jsonl");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _library.ItemRemoved += OnItemRemoved;
        try
        {
            LoadJournal();
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (PendingCount() == 0)
                    {
                        await _signals.Reader.ReadAsync(stoppingToken).ConfigureAwait(false);
                    }

                    await WaitForQuietPeriodAsync(stoppingToken).ConfigureAwait(false);
                    var batch = SnapshotPending();
                    if (batch.Length == 0) continue;

                    var configuration = Plugin.Instance?.Configuration;
                    if (configuration?.EnableDeletionSync != true)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
                        continue;
                    }

                    if (!IsConfigured(configuration, batch))
                    {
                        if (!_configurationWarningLogged)
                        {
                            _log.LogWarning("SeerrStream deletion sync is waiting for the required Arr and Seerr URLs and API keys");
                            _configurationWarningLogged = true;
                        }
                        await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken).ConfigureAwait(false);
                        continue;
                    }

                    _configurationWarningLogged = false;
                    // Persist every currently queued removal before making external requests.
                    RewriteJournal();
                    await ProcessBatchAsync(configuration, batch, stoppingToken).ConfigureAwait(false);
                    CommitProcessed(batch);
                    _failures = 0;
                    _log.LogInformation("SeerrStream completed a removal batch ({MovieCount} movies, {SeriesCount} series)",
                        batch.Count(target => target.Kind == "movie"), batch.Count(target => target.Kind == "series"));
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    _failures = Math.Min(_failures + 1, 10);
                    var retrySeconds = Math.Min(300, 5 * (1 << Math.Min(_failures - 1, 6)));
                    _log.LogError(exception,
                        "SeerrStream deletion sync failed; pending removal identities remain journaled and will retry in {RetrySeconds} seconds",
                        retrySeconds);
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(retrySeconds), stoppingToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }
        }
        catch (JsonException exception)
        {
            _log.LogCritical(exception,
                "SeerrStream deletion journal is invalid; the worker stopped without overwriting it or changing Arr/Seerr state");
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            _log.LogCritical(exception, "SeerrStream deletion worker stopped before it could safely process pending removals");
        }
        finally
        {
            _library.ItemRemoved -= OnItemRemoved;
            _signals.Writer.TryComplete();
        }
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs eventArgs)
    {
        try
        {
            if (Plugin.Instance?.Configuration.EnableDeletionSync != true) return;
            var target = ResolveTarget(eventArgs.Item, eventArgs.Parent);
            if (target is null) return;

            lock (_journalLock)
            {
                var key = target.Key;
                var revision = _pending.TryGetValue(key, out var old) ? old.Revision + 1 : ++_nextRevision;
                var merged = target with
                {
                    TmdbId = target.TmdbId > 0 ? target.TmdbId : old?.TmdbId ?? 0,
                    TvdbId = target.TvdbId ?? old?.TvdbId,
                    Revision = revision
                };
                _pending[key] = merged;
                _nextRevision = Math.Max(_nextRevision, revision);
                try
                {
                    AppendJournalLocked(merged);
                }
                finally
                {
                    _signals.Writer.TryWrite(0);
                }
            }
        }
        catch (Exception exception)
        {
            // Do not throw into Jellyfin's library event publisher. The native
            // Seerr schedule remains a secondary recovery path if disk journaling fails.
            _log.LogError(exception, "SeerrStream could not journal a Jellyfin removal event");
        }
    }

    private RemovalTarget? ResolveTarget(BaseItem item, BaseItem? eventParent)
    {
        if (item is Movie movie)
        {
            return ReadId(movie.ProviderIds, "Tmdb") is int tmdb
                ? new RemovalTarget("movie", tmdb, null, 0)
                : null;
        }

        Series? series = item switch
        {
            Series value => value,
            Episode episode => episode.Series ?? FindSeries(episode.SeriesId) ?? ParentSeries(eventParent),
            Season season => season.Series ?? FindSeries(season.SeriesId) ?? ParentSeries(eventParent),
            _ => ParentSeries(eventParent)
        };
        if (series is null) return null;

        var tmdbId = ReadId(series.ProviderIds, "Tmdb") ?? 0;
        var tvdbId = ReadId(series.ProviderIds, "Tvdb");
        return tmdbId > 0 || tvdbId.HasValue
            ? new RemovalTarget("series", tmdbId, tvdbId, 0)
            : null;
    }

    private Series? FindSeries(Guid id) => id != Guid.Empty ? _library.GetItemById(id) as Series : null;

    private static Series? ParentSeries(BaseItem? item) => item switch
    {
        Series series => series,
        Episode episode => episode.Series,
        Season season => season.Series,
        _ => null
    };

    private static int? ReadId(IReadOnlyDictionary<string, string> ids, string provider)
        => ids.TryGetValue(provider, out var value)
            && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
                ? id
                : null;

    private async Task WaitForQuietPeriodAsync(CancellationToken ct)
    {
        var seconds = Math.Clamp(Plugin.Instance?.Configuration.RemovalDebounceSeconds ?? 20, 1, 120);
        while (true)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
            try
            {
                await _signals.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
                while (_signals.Reader.TryRead(out _))
                {
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private int PendingCount()
    {
        lock (_journalLock) return _pending.Count;
    }

    private RemovalTarget[] SnapshotPending()
    {
        lock (_journalLock) return _pending.Values.OrderBy(target => target.Key, StringComparer.Ordinal).ToArray();
    }

    private void LoadJournal()
    {
        lock (_journalLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_journalPath)!);
            if (!File.Exists(_journalPath)) return;
            foreach (var line in File.ReadLines(_journalPath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var target = JsonSerializer.Deserialize<RemovalTarget>(line)
                    ?? throw new JsonException("A removal journal row was empty");
                if (string.IsNullOrWhiteSpace(target.Kind) || (target.Kind != "movie" && target.Kind != "series")
                    || target.TmdbId <= 0 && !target.TvdbId.HasValue)
                    throw new JsonException("A removal journal row had an invalid identity");
                if (!_pending.TryGetValue(target.Key, out var current) || target.Revision >= current.Revision)
                    _pending[target.Key] = target;
                _nextRevision = Math.Max(_nextRevision, target.Revision);
            }
            if (_pending.Count > 0)
                _log.LogInformation("SeerrStream recovered {Count} pending removal identities from its durable journal", _pending.Count);
        }
    }

    private void AppendJournalLocked(RemovalTarget target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_journalPath)!);
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(target) + "\n");
        using var stream = new FileStream(_journalPath, FileMode.Append, FileAccess.Write, FileShare.Read,
            4096, FileOptions.WriteThrough);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private void RewriteJournal()
    {
        lock (_journalLock) RewriteJournalLocked(_pending.Values);
    }

    private void RewriteJournalLocked(IEnumerable<RemovalTarget> targets)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_journalPath)!);
        var temporary = _journalPath + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
            4096, FileOptions.WriteThrough))
        {
            foreach (var target in targets.OrderBy(target => target.Key, StringComparer.Ordinal))
            {
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(target) + "\n");
                stream.Write(bytes);
            }
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, _journalPath, overwrite: true);
    }

    private void CommitProcessed(RemovalTarget[] batch)
    {
        lock (_journalLock)
        {
            var processed = batch.ToDictionary(target => target.Key, target => target.Revision, StringComparer.Ordinal);
            var remaining = _pending.Values.Where(target => !processed.TryGetValue(target.Key, out var revision)
                || target.Revision != revision).ToArray();
            RewriteJournalLocked(remaining);
            foreach (var target in batch)
            {
                if (_pending.TryGetValue(target.Key, out var current) && current.Revision == target.Revision)
                    _pending.Remove(target.Key);
            }
        }
    }

    private static bool IsConfigured(Config configuration, RemovalTarget[] batch)
        => !string.IsNullOrWhiteSpace(configuration.JellyseerrUrl)
            && !string.IsNullOrWhiteSpace(configuration.JellyseerrApiKey)
            && (batch.All(target => target.Kind != "movie")
                || !string.IsNullOrWhiteSpace(configuration.RadarrUrl) && !string.IsNullOrWhiteSpace(configuration.RadarrApiKey))
            && (batch.All(target => target.Kind != "series")
                || !string.IsNullOrWhiteSpace(configuration.SonarrUrl) && !string.IsNullOrWhiteSpace(configuration.SonarrApiKey));

    private async Task ProcessBatchAsync(Config configuration, RemovalTarget[] batch, CancellationToken ct)
    {
        foreach (var target in batch)
        {
            ct.ThrowIfCancellationRequested();
            if (target.Kind == "movie")
                await RescanMovieAsync(configuration.RadarrUrl, configuration.RadarrApiKey, target.TmdbId, ct).ConfigureAwait(false);
            else
                await RescanSeriesAsync(configuration.SonarrUrl, configuration.SonarrApiKey, target, ct).ConfigureAwait(false);
        }

        await RunSeerrAvailabilitySyncAsync(configuration.JellyseerrUrl, configuration.JellyseerrApiKey, ct).ConfigureAwait(false);
    }

    private async Task RescanMovieAsync(string baseUrl, string apiKey, int tmdbId, CancellationToken ct)
    {
        using var document = await SendJsonAsync(HttpMethod.Get, baseUrl, $"api/v3/movie?tmdbId={tmdbId}", apiKey, null, "Radarr", ct)
            .ConfigureAwait(false);
        var ids = document.RootElement.ValueKind == JsonValueKind.Array
            ? document.RootElement.EnumerateArray()
                .Where(movie => IntProperty(movie, "tmdbId") == tmdbId)
                .Select(movie => IntProperty(movie, "id"))
                .Where(id => id > 0).Distinct().ToArray()
            : [];

        foreach (var movieId in ids)
        {
            var commandId = await StartCommandAsync(baseUrl, apiKey,
                new { name = "RescanMovie", movieId }, "Radarr", ct).ConfigureAwait(false);
            await WaitForArrCommandAsync(baseUrl, apiKey, commandId, "Radarr", ct).ConfigureAwait(false);
        }
    }

    private async Task RescanSeriesAsync(string baseUrl, string apiKey, RemovalTarget target, CancellationToken ct)
    {
        using var document = await SendJsonAsync(HttpMethod.Get, baseUrl, "api/v3/series", apiKey, null, "Sonarr", ct)
            .ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Sonarr returned an unexpected series list");
        var ids = document.RootElement.EnumerateArray()
            .Where(series => (target.TvdbId.HasValue && IntProperty(series, "tvdbId") == target.TvdbId.Value)
                || (target.TmdbId > 0 && IntProperty(series, "tmdbId") == target.TmdbId))
            .Select(series => IntProperty(series, "id"))
            .Where(id => id > 0).Distinct().ToArray();

        foreach (var seriesId in ids)
        {
            var commandId = await StartCommandAsync(baseUrl, apiKey,
                new { name = "RescanSeries", seriesId }, "Sonarr", ct).ConfigureAwait(false);
            await WaitForArrCommandAsync(baseUrl, apiKey, commandId, "Sonarr", ct).ConfigureAwait(false);
        }
    }

    private async Task<int> StartCommandAsync(string baseUrl, string apiKey, object command, string service, CancellationToken ct)
    {
        using var document = await SendJsonAsync(HttpMethod.Post, baseUrl, "api/v3/command", apiKey, command, service, ct)
            .ConfigureAwait(false);
        var id = IntProperty(document.RootElement, "id");
        if (id <= 0) throw new InvalidDataException($"{service} accepted a rescan without returning a command ID");
        return id;
    }

    private async Task WaitForArrCommandAsync(string baseUrl, string apiKey, int commandId, string service, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CommandTimeout);
        while (true)
        {
            using var document = await SendJsonAsync(HttpMethod.Get, baseUrl, $"api/v3/command/{commandId}", apiKey, null, service, timeout.Token)
                .ConfigureAwait(false);
            var status = StringProperty(document.RootElement, "status");
            if (string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase)) return;
            if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "aborted", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{service} rescan command ended with status {status}");
            await Task.Delay(TimeSpan.FromSeconds(1), timeout.Token).ConfigureAwait(false);
        }
    }

    private async Task RunSeerrAvailabilitySyncAsync(string baseUrl, string apiKey, CancellationToken ct)
    {
        await WaitForSeerrIdleAsync(baseUrl, apiKey, ct).ConfigureAwait(false);
        using var started = await SendJsonAsync(HttpMethod.Post, baseUrl,
            "api/v1/settings/jobs/availability-sync/run", apiKey, null, "Seerr", ct).ConfigureAwait(false);
        var observedRunning = BoolProperty(started.RootElement, "running");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(observedRunning ? AvailabilityTimeout : AvailabilityStartTimeout);
        var deadline = DateTimeOffset.UtcNow + (observedRunning ? AvailabilityTimeout : AvailabilityStartTimeout);

        while (true)
        {
            var running = await GetSeerrAvailabilityRunningAsync(baseUrl, apiKey, timeout.Token).ConfigureAwait(false);
            if (running && !observedRunning)
            {
                observedRunning = true;
                timeout.CancelAfter(AvailabilityTimeout);
            }
            else if (running) observedRunning = true;
            else if (observedRunning) return;
            else if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException("Seerr availability sync did not start after it was requested");
            else
                timeout.CancelAfter(deadline - DateTimeOffset.UtcNow);

            await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token).ConfigureAwait(false);
        }
    }

    private async Task WaitForSeerrIdleAsync(string baseUrl, string apiKey, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AvailabilityTimeout);
        while (await GetSeerrAvailabilityRunningAsync(baseUrl, apiKey, timeout.Token).ConfigureAwait(false))
            await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token).ConfigureAwait(false);
    }

    private async Task<bool> GetSeerrAvailabilityRunningAsync(string baseUrl, string apiKey, CancellationToken ct)
    {
        using var document = await SendJsonAsync(HttpMethod.Get, baseUrl, "api/v1/settings/jobs", apiKey, null, "Seerr", ct)
            .ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Seerr returned an unexpected jobs list");
        foreach (var job in document.RootElement.EnumerateArray())
        {
            if (string.Equals(StringProperty(job, "id"), "availability-sync", StringComparison.Ordinal))
                return BoolProperty(job, "running");
        }
        throw new InvalidOperationException("Seerr does not expose the availability-sync job");
    }

    private JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web);

    private async Task<JsonDocument> SendJsonAsync(HttpMethod method, string baseUrl, string relativePath,
        string apiKey, object? body, string service, CancellationToken ct)
    {
        if (!Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var root)
            || (root.Scheme != Uri.UriSchemeHttp && root.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException($"{service} URL must be an absolute HTTP or HTTPS URL");
        var uri = new Uri(root, relativePath);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
        if (body is not null) request.Content = JsonContent.Create(body, options: JsonOptions);
        using var response = await _clients.CreateClient("SeerrStreamDeletionSync")
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{service} returned HTTP {(int)response.StatusCode} for {method} {relativePath}");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
    }

    private static int IntProperty(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
            && value.TryGetInt32(out var number) ? number : 0;

    private static string? StringProperty(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool BoolProperty(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.True;

    private sealed record RemovalTarget(string Kind, int TmdbId, int? TvdbId, long Revision)
    {
        public string Key => Kind == "movie"
            ? $"movie:{TmdbId.ToString(CultureInfo.InvariantCulture)}"
            : $"series:{(TvdbId ?? TmdbId).ToString(CultureInfo.InvariantCulture)}";
    }
}
