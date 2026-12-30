using System.Text.Json;
using MediaBrowser.Controller;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ImportedVersionPriority;

/// <summary>
/// Persists qBittorrent cursors and pending library repairs as an atomic, write-through snapshot.
/// The pending records are a write-ahead journal: a crash replays the same idempotent repair.
/// </summary>
public sealed class LifecycleStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _statePath;
    private readonly string _temporaryPath;
    private readonly ILogger<LifecycleStateStore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LifecycleState _state = new();
    private bool _initialized;

    public LifecycleStateStore(IServerApplicationPaths paths, ILogger<LifecycleStateStore> logger)
    {
        _statePath = Path.Combine(paths.PluginConfigurationsPath, "ImportedVersionPriority.state.json");
        _temporaryPath = _statePath + ".tmp";
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
            if (File.Exists(_statePath))
            {
                await using var stream = new FileStream(_statePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                _state = await JsonSerializer.DeserializeAsync<LifecycleState>(stream, JsonOptions, cancellationToken)
                    .ConfigureAwait(false) ?? throw new InvalidDataException("Lifecycle state file was empty.");
                if (_state.SchemaVersion != LifecycleState.CurrentSchemaVersion)
                {
                    throw new InvalidDataException($"Unsupported lifecycle state schema {_state.SchemaVersion}.");
                }

                NormalizeAndValidate(_state);
            }
            else
            {
                await PersistAsync(_state, cancellationToken).ConfigureAwait(false);
            }

            _initialized = true;
            _logger.LogInformation("Loaded lifecycle journal: {TorrentCount} tracked torrents, {RemovalCount} pending removals, {RepairCount} pending repairs, {ResumeRepairCount} pending resume repairs",
                _state.TrackedTorrents.Count,
                _state.PendingTorrentRemovals.Count,
                _state.PendingGroupRepairs.Count,
                _state.PendingResumeNormalizations.Count);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Lifecycle state is unreadable; refusing to advance qBittorrent state or mutate Jellyfin versions.", exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<LifecycleState> SnapshotAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureInitialized();
            return Clone(_state);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateAsync(Action<LifecycleState> update, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureInitialized();
            var next = Clone(_state);
            update(next);
            NormalizeAndValidate(next);
            await PersistAsync(next, cancellationToken).ConfigureAwait(false);
            _state = next;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task PersistAsync(LifecycleState state, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
        await using (var stream = new FileStream(
            _temporaryPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            16 * 1024,
            FileOptions.WriteThrough))
        {
            await JsonSerializer.SerializeAsync(stream, state, JsonOptions, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }

        File.Move(_temporaryPath, _statePath, overwrite: true);
    }

    private void EnsureInitialized()
    {
        if (!_initialized)
        {
            throw new InvalidOperationException("Lifecycle state store has not been initialized.");
        }
    }

    private static LifecycleState Clone(LifecycleState state)
    {
        var json = JsonSerializer.Serialize(state, JsonOptions);
        var clone = JsonSerializer.Deserialize<LifecycleState>(json, JsonOptions)
            ?? throw new InvalidDataException("Unable to clone lifecycle state.");
        NormalizeAndValidate(clone);
        return clone;
    }

    private static void NormalizeAndValidate(LifecycleState state)
    {
        if (state.QbittorrentRid < 0)
        {
            throw new InvalidDataException("Lifecycle state contains a negative qBittorrent cursor.");
        }

        state.TrackedTorrents = Reindex(state.TrackedTorrents, "tracked torrents");
        state.PendingTorrentRemovals = Reindex(state.PendingTorrentRemovals, "pending torrent removals");
        state.PendingGroupRepairs = Reindex(state.PendingGroupRepairs, "pending group repairs");
        state.PendingResumeNormalizations = Reindex(state.PendingResumeNormalizations, "pending resume normalizations");
        state.CompletedResumeNormalizations = Reindex(state.CompletedResumeNormalizations, "completed resume normalizations");

        foreach (var (key, torrent) in state.TrackedTorrents)
        {
            if (string.IsNullOrWhiteSpace(torrent.Hash)
                || string.IsNullOrWhiteSpace(torrent.ContentPath)
                || !Path.IsPathRooted(torrent.ContentPath)
                || !string.Equals(key, torrent.Hash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Lifecycle state contains an invalid tracked torrent record.");
            }
        }

        foreach (var (key, removal) in state.PendingTorrentRemovals)
        {
            if (string.IsNullOrWhiteSpace(removal.OperationId)
                || string.IsNullOrWhiteSpace(removal.Hash)
                || string.IsNullOrWhiteSpace(removal.ContentPath)
                || !Path.IsPathRooted(removal.ContentPath)
                || !string.Equals(key, removal.OperationId, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Lifecycle state contains an invalid pending torrent removal.");
            }
        }

        foreach (var (key, repair) in state.PendingGroupRepairs)
        {
            if (string.IsNullOrWhiteSpace(repair.Key)
                || repair.ItemIds is null
                || repair.ItemIds.Count == 0
                || !string.Equals(key, repair.Key, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Lifecycle state contains an invalid pending group repair.");
            }

            repair.ItemIds = repair.ItemIds.Distinct().ToList();
        }

        foreach (var (key, repair) in state.PendingResumeNormalizations)
        {
            if (string.IsNullOrWhiteSpace(repair.Key)
                || repair.PrimaryItemId == Guid.Empty
                || repair.ItemIds is null
                || repair.ItemIds.Count < 2
                || !repair.ItemIds.Contains(repair.PrimaryItemId)
                || !string.Equals(key, repair.Key, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Lifecycle state contains an invalid pending resume normalization.");
            }

            repair.ItemIds = repair.ItemIds.Distinct().Order().ToList();
        }

        foreach (var (key, repair) in state.CompletedResumeNormalizations)
        {
            if (string.IsNullOrWhiteSpace(repair.Key)
                || repair.CompletedAtUtc == default
                || !string.Equals(key, repair.Key, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Lifecycle state contains an invalid completed resume normalization.");
            }
        }
    }

    private static Dictionary<string, TValue> Reindex<TValue>(Dictionary<string, TValue>? source, string label)
        where TValue : class
    {
        if (source is null)
        {
            throw new InvalidDataException($"Lifecycle state has no {label} collection.");
        }

        var result = new Dictionary<string, TValue>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in source)
        {
            if (string.IsNullOrWhiteSpace(key) || value is null || !result.TryAdd(key, value))
            {
                throw new InvalidDataException($"Lifecycle state contains an invalid or duplicate entry in {label}.");
            }
        }

        return result;
    }
}

public sealed class LifecycleState
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public int QbittorrentRid { get; set; }
    public bool QbittorrentBaselineEstablished { get; set; }
    public Dictionary<string, TrackedTorrent> TrackedTorrents { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, PendingTorrentRemoval> PendingTorrentRemovals { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, PendingGroupRepair> PendingGroupRepairs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, PendingResumeNormalization> PendingResumeNormalizations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, CompletedResumeNormalization> CompletedResumeNormalizations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class TrackedTorrent
{
    public string Hash { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ContentPath { get; set; } = string.Empty;
    public string SavePath { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public long AddedOn { get; set; }
}

public sealed class PendingTorrentRemoval
{
    public string OperationId { get; set; } = string.Empty;
    public string Hash { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ContentPath { get; set; } = string.Empty;
    public long AddedOn { get; set; }
    public DateTimeOffset QueuedAtUtc { get; set; }
}

public sealed class PendingGroupRepair
{
    public string Key { get; set; } = string.Empty;
    public List<Guid> ItemIds { get; set; } = [];
    public bool ForceMergeSurvivors { get; set; }
    public DateTimeOffset QueuedAtUtc { get; set; }
}

public sealed class PendingResumeNormalization
{
    public string Key { get; set; } = string.Empty;
    public Guid PrimaryItemId { get; set; }
    public List<Guid> ItemIds { get; set; } = [];
    public DateTimeOffset QueuedAtUtc { get; set; }
}

public sealed class CompletedResumeNormalization
{
    public string Key { get; set; } = string.Empty;
    public DateTimeOffset CompletedAtUtc { get; set; }
}
