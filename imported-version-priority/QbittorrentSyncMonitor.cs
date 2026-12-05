using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ImportedVersionPriority;

/// <summary>Consumes qBittorrent's incremental Sync API without scanning the whole client each time.</summary>
public sealed class QbittorrentSyncMonitor : IDisposable
{
    private readonly LifecycleStateStore _stateStore;
    private readonly ILogger<QbittorrentSyncMonitor> _logger;
    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private readonly CookieContainer _cookies = new();
    private readonly HttpClient _httpClient;
    private readonly string? _baseUrl;
    private readonly string? _username;
    private readonly string? _password;
    private readonly Uri? _baseUri;
    private readonly StringComparison _pathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
    private int _rid;
    private bool _authenticated;
    private bool _initialized;
    private DateTimeOffset _lastConfigurationWarning;
    private long _lastSuccessfulPollMonotonicMs;

    public bool HasRecentSuccessfulPoll
    {
        get
        {
            if (Plugin.Instance?.Configuration.MonitorQbittorrent != true)
            {
                return false;
            }

            var lastPollMs = Interlocked.Read(ref _lastSuccessfulPollMonotonicMs);
            if (lastPollMs == 0)
            {
                return false;
            }

            var pollSeconds = Math.Clamp(Plugin.Instance?.Configuration.QbittorrentPollIntervalSeconds ?? 5, 2, 300);
            var elapsedMs = Environment.TickCount64 - lastPollMs;
            return elapsedMs >= 0 && elapsedMs <= TimeSpan.FromSeconds(Math.Max(15, pollSeconds * 3)).TotalMilliseconds;
        }
    }

    public QbittorrentSyncMonitor(LifecycleStateStore stateStore, ILogger<QbittorrentSyncMonitor> logger)
    {
        _stateStore = stateStore;
        _logger = logger;
        _baseUrl = NormalizeBaseUrl(Environment.GetEnvironmentVariable("QBITTORRENT_URL"));
        _baseUri = Uri.TryCreate(_baseUrl, UriKind.Absolute, out var baseUri) ? baseUri : null;
        _username = Environment.GetEnvironmentVariable("QBITTORRENT_USERNAME");
        _password = Environment.GetEnvironmentVariable("QBITTORRENT_PASSWORD");
        var handler = new HttpClientHandler { CookieContainer = _cookies, UseCookies = true };
        _httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyfin-Imported-Version-Priority/1.0");
        if (_baseUri is not null)
        {
            _httpClient.DefaultRequestHeaders.Referrer = new Uri(_baseUri, "/");
            _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Origin", _baseUri.GetLeftPart(UriPartial.Authority));
        }
    }

    public async Task<bool> PollAsync(IReadOnlyList<string> downloadRoots, CancellationToken cancellationToken)
    {
        var configuration = Plugin.Instance?.Configuration;
        if (configuration?.MonitorQbittorrent != true)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(_baseUrl) || string.IsNullOrWhiteSpace(_username) || string.IsNullOrWhiteSpace(_password))
        {
            if (DateTimeOffset.UtcNow - _lastConfigurationWarning > TimeSpan.FromMinutes(10))
            {
                _logger.LogWarning("qBittorrent monitoring is enabled, but QBITTORRENT_URL/USERNAME/PASSWORD are not all set in Jellyfin's environment");
                _lastConfigurationWarning = DateTimeOffset.UtcNow;
            }

            return false;
        }

        await _pollGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_initialized)
            {
                var state = await _stateStore.SnapshotAsync(cancellationToken).ConfigureAwait(false);
                _rid = state.QbittorrentRid;
                _initialized = true;
            }

            var delta = await GetDeltaAsync(_rid, cancellationToken).ConfigureAwait(false);
            if (delta.FullUpdate && !delta.HasTorrentSnapshot)
            {
                // qBittorrent may omit the torrents field from a full update when the
                // list is empty. Confirm that state with the authoritative torrent list
                // endpoint before allowing an empty snapshot to replace tracked records.
                delta = delta with
                {
                    Torrents = await GetTorrentSnapshotAsync(cancellationToken).ConfigureAwait(false),
                    HasTorrentSnapshot = true
                };
            }

            var roots = downloadRoots.Where(path => !string.IsNullOrWhiteSpace(path)).Select(NormalizePath).ToArray();
            var before = await _stateStore.SnapshotAsync(cancellationToken).ConfigureAwait(false);
            var previouslyTracked = new Dictionary<string, TrackedTorrent>(before.TrackedTorrents, StringComparer.OrdinalIgnoreCase);
            var removedHashes = delta.RemovedHashes.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (delta.FullUpdate && delta.Torrents.Any(torrent => string.IsNullOrWhiteSpace(torrent.ContentPath)))
            {
                throw new InvalidDataException("qBittorrent returned a full update with a torrent missing content_path; the saved cursor was not advanced.");
            }
            if (!before.QbittorrentBaselineEstablished && !delta.FullUpdate)
            {
                throw new InvalidDataException("qBittorrent did not provide the initial full update; the saved cursor was not advanced.");
            }

            var meaningfulChange = !before.QbittorrentBaselineEstablished;

            if (delta.FullUpdate)
            {
                var snapshot = delta.Torrents
                    .Where(torrent => IsWithinAnyPath(torrent.ContentPath!, roots))
                    .Select(torrent => ToTrackedTorrent(torrent, before.TrackedTorrents.GetValueOrDefault(torrent.Hash)))
                    .ToDictionary(torrent => torrent.Hash, StringComparer.OrdinalIgnoreCase);

                foreach (var hash in delta.RemovedHashes)
                {
                    if (before.TrackedTorrents.TryGetValue(hash, out var removed))
                    {
                        meaningfulChange = true;
                        AddPendingRemoval(before, removed);
                    }
                }

                if (before.QbittorrentBaselineEstablished)
                {
                    foreach (var previous in before.TrackedTorrents.Values)
                    {
                        if (!snapshot.TryGetValue(previous.Hash, out var now))
                        {
                            meaningfulChange = true;
                            AddPendingRemoval(before, previous);
                        }
                        else if (!PathsEqual(previous.ContentPath, now.ContentPath))
                        {
                            meaningfulChange = true;
                            AddPendingRemoval(before, previous);
                        }
                    }

                    if (snapshot.Keys.Except(before.TrackedTorrents.Keys, StringComparer.OrdinalIgnoreCase).Any())
                    {
                        meaningfulChange = true;
                    }
                }

                before.TrackedTorrents = snapshot;
                before.QbittorrentBaselineEstablished = true;
            }
            else if (!delta.FullUpdate)
            {
                foreach (var hash in delta.RemovedHashes)
                {
                    if (before.TrackedTorrents.TryGetValue(hash, out var removed))
                    {
                        meaningfulChange = true;
                        AddPendingRemoval(before, removed);
                        before.TrackedTorrents.Remove(hash);
                    }
                }

                foreach (var receivedUpdate in delta.Torrents)
                {
                    var update = receivedUpdate;
                    before.TrackedTorrents.TryGetValue(update.Hash, out var previous);
                    // Incremental torrent objects contain only fields that changed. A missing
                    // content_path is not evidence that the torrent moved or disappeared.
                    if (update.ContentPath is null)
                    {
                        if (previous is null
                            && removedHashes.Contains(update.Hash)
                            && previouslyTracked.ContainsKey(update.Hash))
                        {
                            update = await GetTorrentDetailsAsync(update.Hash, cancellationToken).ConfigureAwait(false);
                        }
                        else if (previous is null
                            || update.SavePath is null
                            || PathsEqual(previous.SavePath, update.SavePath))
                        {
                            continue;
                        }
                        else
                        {
                            // Location changes can be represented as a save_path-only delta. Resolve
                            // the complete current record before changing or dropping the old path.
                            update = await GetTorrentDetailsAsync(update.Hash, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    if (string.IsNullOrWhiteSpace(update.ContentPath))
                    {
                        throw new InvalidDataException($"qBittorrent returned no content_path for changed torrent {update.Hash}; the saved cursor was not advanced.");
                    }

                    if (!IsWithinAnyPath(update.ContentPath, roots))
                    {
                        if (previous is not null)
                        {
                            meaningfulChange = true;
                            AddPendingRemoval(before, previous);
                            before.TrackedTorrents.Remove(update.Hash);
                        }

                        continue;
                    }

                    var updated = ToTrackedTorrent(update, previous);
                    if (previous is null || !PathsEqual(previous.ContentPath, updated.ContentPath))
                    {
                        meaningfulChange = true;
                        if (previous is not null)
                        {
                            AddPendingRemoval(before, previous);
                        }
                    }

                    before.TrackedTorrents[updated.Hash] = updated;
                }

            }

            // Persist every new qBittorrent response id even when it contains only unrelated
            // torrent fields. Otherwise the same delta would be replayed on every poll.
            if (before.QbittorrentRid != delta.Rid
                || meaningfulChange
                || (delta.FullUpdate && !before.QbittorrentBaselineEstablished))
            {
                before.QbittorrentRid = delta.Rid;
                await _stateStore.UpdateAsync(state => CopyState(before, state), cancellationToken).ConfigureAwait(false);
            }

            // Do not advance this in-memory cursor until the durable state commit has completed.
            _rid = delta.Rid;
            Interlocked.Exchange(ref _lastSuccessfulPollMonotonicMs, Environment.TickCount64);

            if (meaningfulChange)
            {
                _logger.LogInformation("Processed qBittorrent delta {Rid}: {ChangedCount} tracked torrents, {RemovalCount} pending removals",
                    delta.Rid, before.TrackedTorrents.Count, before.PendingTorrentRemovals.Count);
            }

            return meaningfulChange;
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "qBittorrent sync poll timed out; the saved cursor and removal journal were left unchanged");
            return false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "qBittorrent sync poll failed; the saved cursor and removal journal were left unchanged");
            return false;
        }
        finally
        {
            _pollGate.Release();
        }
    }

    private async Task<QbittorrentDelta> GetDeltaAsync(int rid, CancellationToken cancellationToken)
    {
        using var response = await GetAuthenticatedResponseAsync(
            $"/api/v2/sync/maindata?rid={rid.ToString(CultureInfo.InvariantCulture)}", cancellationToken).ConfigureAwait(false);
        return await ParseDeltaAsync(response, rid, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<TorrentUpdate>> GetTorrentSnapshotAsync(CancellationToken cancellationToken)
    {
        using var response = await GetAuthenticatedResponseAsync("/api/v2/torrents/info", cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("qBittorrent torrent list response was not an array; the saved cursor was not advanced.");
        }

        var torrents = new List<TorrentUpdate>();
        foreach (var element in document.RootElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object
                || string.IsNullOrWhiteSpace(GetString(element, "hash")))
            {
                throw new InvalidDataException("qBittorrent torrent list contained a malformed record; the saved cursor was not advanced.");
            }

            var torrent = ParseTorrentUpdate(GetString(element, "hash")!, element);
            if (string.IsNullOrWhiteSpace(torrent.ContentPath))
            {
                throw new InvalidDataException($"qBittorrent torrent list omitted content_path for {torrent.Hash}; the saved cursor was not advanced.");
            }

            torrents.Add(torrent);
        }

        return torrents;
    }

    private async Task<HttpResponseMessage> GetAuthenticatedResponseAsync(string path, CancellationToken cancellationToken)
    {
        if (!_authenticated)
        {
            await LoginAsync(cancellationToken).ConfigureAwait(false);
        }

        var response = await _httpClient.GetAsync($"{_baseUrl}{path}", cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
        {
            return response;
        }

        response.Dispose();
        _authenticated = false;
        await LoginAsync(cancellationToken).ConfigureAwait(false);
        response = await _httpClient.GetAsync($"{_baseUrl}{path}", cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _authenticated = false;
        }

        return response;
    }

    private static async Task<QbittorrentDelta> ParseDeltaAsync(HttpResponseMessage response, int rid, CancellationToken cancellationToken)
    {
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("qBittorrent sync response was not a JSON object.");
        }

        var nextRid = root.TryGetProperty("rid", out var ridElement) && ridElement.TryGetInt32(out var parsedRid)
            ? parsedRid
            : throw new InvalidDataException("qBittorrent sync response did not contain a valid rid.");
        if (nextRid < 0)
        {
            throw new InvalidDataException("qBittorrent sync response contained a negative rid.");
        }
        var fullUpdate = root.TryGetProperty("full_update", out var fullElement)
            ? fullElement.ValueKind == JsonValueKind.True
                ? true
                : fullElement.ValueKind == JsonValueKind.False
                    ? false
                    : throw new InvalidDataException("qBittorrent sync response had an invalid full_update flag.")
            : false;
        var torrents = new List<TorrentUpdate>();
        var hasTorrentSnapshot = root.TryGetProperty("torrents", out var torrentsElement);
        if (hasTorrentSnapshot)
        {
            if (torrentsElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("qBittorrent sync response had an invalid torrents collection.");
            }

            foreach (var property in torrentsElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.Object)
                {
                    if (fullUpdate)
                    {
                        throw new InvalidDataException("qBittorrent full update contained a malformed torrent record.");
                    }

                    continue;
                }

                torrents.Add(ParseTorrentUpdate(property.Name, property.Value));
            }
        }
        var removedHashes = new List<string>();
        if (root.TryGetProperty("torrents_removed", out var removedElement))
        {
            if (removedElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("qBittorrent sync response had an invalid torrents_removed collection.");
            }

            if (removedElement.EnumerateArray().Any(value => value.ValueKind != JsonValueKind.String))
            {
                throw new InvalidDataException("qBittorrent sync response contained a malformed removed torrent hash.");
            }

            removedHashes.AddRange(removedElement.EnumerateArray()
                .Select(value => value.GetString()!.ToLowerInvariant()));
        }

        return new QbittorrentDelta(nextRid, fullUpdate, hasTorrentSnapshot, torrents, removedHashes);
    }

    private async Task<TorrentUpdate> GetTorrentDetailsAsync(string hash, CancellationToken cancellationToken)
    {
        using var response = await GetAuthenticatedResponseAsync(
            $"/api/v2/torrents/info?hashes={Uri.EscapeDataString(hash)}", cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("qBittorrent torrent details response was not an array.");
        }

        var element = document.RootElement.EnumerateArray()
            .FirstOrDefault(value => value.ValueKind == JsonValueKind.Object
                && string.Equals(GetString(value, "hash"), hash, StringComparison.OrdinalIgnoreCase));
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException($"qBittorrent did not return current details for changed torrent {hash}.");
        }

        var update = ParseTorrentUpdate(hash, element);
        if (string.IsNullOrWhiteSpace(update.ContentPath))
        {
            throw new InvalidDataException($"qBittorrent returned no content_path for changed torrent {hash}.");
        }

        return update;
    }

    private static TorrentUpdate ParseTorrentUpdate(string hash, JsonElement element)
        => new()
        {
            Hash = hash.ToLowerInvariant(),
            Name = GetString(element, "name"),
            ContentPath = GetString(element, "content_path") is { } contentPath ? NormalizePath(contentPath) : null,
            SavePath = GetString(element, "save_path") is { } savePath ? NormalizePath(savePath) : null,
            Category = GetString(element, "category"),
            AddedOn = GetNullableLong(element, "added_on")
        };

    private async Task LoginAsync(CancellationToken cancellationToken)
    {
        var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = _username!,
            ["password"] = _password!
        });
        using var response = await _httpClient.PostAsync($"{_baseUrl}/api/v2/auth/login", content, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var body = (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)).Trim();
        if (body.Equals("Fails.", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("qBittorrent rejected the configured WebUI credentials.");
        }

        // qBittorrent can return 204 without a SID cookie when WebUI authentication is
        // disabled or bypassed for the Jellyfin client's network. In that case the next
        // authenticated endpoint response is the authority on whether access is valid.
        _authenticated = true;
    }

    private static void AddPendingRemoval(LifecycleState state, TrackedTorrent torrent)
    {
        var operationId = $"{torrent.Hash}:{torrent.AddedOn}:{torrent.ContentPath}";
        state.PendingTorrentRemovals.TryAdd(operationId, new PendingTorrentRemoval
        {
            OperationId = operationId,
            Hash = torrent.Hash,
            Name = torrent.Name,
            ContentPath = torrent.ContentPath,
            AddedOn = torrent.AddedOn,
            QueuedAtUtc = DateTimeOffset.UtcNow
        });
    }

    private static string? GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? GetNullableLong(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.TryGetInt64(out var number) ? number : null;

    private static TrackedTorrent ToTrackedTorrent(TorrentUpdate update, TrackedTorrent? previous)
        => new()
        {
            Hash = update.Hash,
            Name = update.Name ?? previous?.Name ?? string.Empty,
            ContentPath = update.ContentPath ?? previous?.ContentPath ?? string.Empty,
            SavePath = update.SavePath ?? previous?.SavePath ?? string.Empty,
            Category = update.Category ?? previous?.Category ?? string.Empty,
            AddedOn = update.AddedOn ?? previous?.AddedOn ?? 0
        };

    private static void CopyState(LifecycleState source, LifecycleState destination)
    {
        destination.QbittorrentRid = source.QbittorrentRid;
        destination.QbittorrentBaselineEstablished = source.QbittorrentBaselineEstablished;
        destination.TrackedTorrents = new Dictionary<string, TrackedTorrent>(source.TrackedTorrents, StringComparer.OrdinalIgnoreCase);
        destination.PendingTorrentRemovals = new Dictionary<string, PendingTorrentRemoval>(source.PendingTorrentRemovals, StringComparer.OrdinalIgnoreCase);
        destination.PendingGroupRepairs = new Dictionary<string, PendingGroupRepair>(source.PendingGroupRepairs, StringComparer.OrdinalIgnoreCase);
    }

    private static string? NormalizeBaseUrl(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            return null;
        }

        return uri.ToString().TrimEnd('/');
    }

    internal static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            var fullPath = Path.GetFullPath(path);
            var root = Path.GetPathRoot(fullPath);
            return fullPath.Length > (root?.Length ?? 0)
                ? fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : fullPath;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            var root = Path.GetPathRoot(path);
            return path.Length > (root?.Length ?? 0)
                ? path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : path;
        }
    }

    internal static bool IsWithinAnyPath(string path, IReadOnlyList<string> roots)
        => roots.Any(root => IsWithinPath(path, root));

    internal static bool IsWithinPath(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        var normalizedPath = NormalizePath(path);
        var normalizedRoot = NormalizePath(root);
        try
        {
            var relativePath = Path.GetRelativePath(normalizedRoot, normalizedPath);
            return relativePath == "."
                || (!Path.IsPathRooted(relativePath)
                    && relativePath != ".."
                    && !relativePath.StartsWith(".." + Path.DirectorySeparatorChar, OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private bool PathsEqual(string first, string second)
        => string.Equals(NormalizePath(first), NormalizePath(second), _pathComparison);

    public void Dispose()
    {
        _httpClient.Dispose();
        _pollGate.Dispose();
    }

    private sealed record QbittorrentDelta(int Rid, bool FullUpdate, bool HasTorrentSnapshot, IReadOnlyList<TorrentUpdate> Torrents, IReadOnlyList<string> RemovedHashes);

    private sealed class TorrentUpdate
    {
        public string Hash { get; init; } = string.Empty;
        public string? Name { get; init; }
        public string? ContentPath { get; init; }
        public string? SavePath { get; init; }
        public string? Category { get; init; }
        public long? AddedOn { get; init; }
    }
}
