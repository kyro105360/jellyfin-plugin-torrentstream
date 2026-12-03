using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TorrentStream;

// A read-only hint for other plugins. It never opens a playback session,
// starts FFmpeg, reads media bytes, or waits for a missing piece.
internal sealed class Readiness
{
    private enum FileState { Unknown, Complete, IncompleteWaiting, IncompleteReady }

    private readonly Bridge _bridge;
    private readonly ILogger<Readiness> _log;
    private readonly long _startupBytes;
    private readonly TimeSpan _cacheLifetime;
    private readonly object _gate = new();
    private readonly Dictionary<string, (FileState State, long At)> _cache;
    private readonly HashSet<string> _inFlight;
    internal const string ServiceKey = "TorrentStream.Readiness.v1";
    internal const string IncompleteServiceKey = "TorrentStream.IncompleteReadiness.v1";
    internal const long MiB = 1024 * 1024;
    private const int MaxEntries = 256;
    private const int MaxConcurrent = 2;

    public Readiness(Bridge bridge, ILogger<Readiness> log, int bufferMiB = 64, TimeSpan? cacheLifetime = null)
    {
        _bridge = bridge;
        _log = log;
        _startupBytes = Math.Clamp(bufferMiB, 1, 1024) * MiB;
        _cacheLifetime = cacheLifetime ?? TimeSpan.FromSeconds(2);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        _cache = new(comparer);
        _inFlight = new(comparer);
    }

    public async Task<bool> CheckAsync(string path, CancellationToken cancellationToken) =>
        await GetState(path, cancellationToken) is FileState.Complete or FileState.IncompleteReady;

    public async Task<(bool Incomplete, bool Ready)> CheckIncompleteAsync(string path, CancellationToken cancellationToken)
    {
        var state = await GetState(path, cancellationToken);
        return (state is FileState.IncompleteWaiting or FileState.IncompleteReady, state == FileState.IncompleteReady);
    }

    private async Task<FileState> GetState(string path, CancellationToken cancellationToken)
    {
        if (!_bridge.Ready || !_bridge.Api.InScope(path) || cancellationToken.IsCancellationRequested) return FileState.Unknown;
        path = Path.GetFullPath(path);
        if (!File.Exists(path)) return FileState.Unknown;
        lock (_gate)
        {
            if (_cache.TryGetValue(path, out var entry) && Stopwatch.GetElapsedTime(entry.At) < _cacheLifetime)
                return entry.State;
            // Never queue or duplicate readiness lookups. Playback is independent.
            if (_inFlight.Count >= MaxConcurrent || !_inFlight.Add(path)) return FileState.Unknown;
        }
        var state = FileState.Unknown;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            var file = await _bridge.Api.Resolve(path, deadline.Token);
            if (file is null || file.Checking) return state;
            if (file.Complete) return state = FileState.Complete;
            state = FileState.IncompleteWaiting;
            var states = await _bridge.Api.States(file.Hash, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (EnoughPieces(file, states, _startupBytes, new FileInfo(path).Length)) state = FileState.IncompleteReady;
            return state;
        }
        catch (OperationCanceledException) { return state; }
        catch (Exception ex)
        {
            _log.LogDebug("TorrentStream readiness lookup failed ({ErrorType})", ex.GetType().Name);
            return state;
        }
        finally
        {
            lock (_gate)
            {
                _inFlight.Remove(path);
                // Do not let a disconnected caller poison the cache.
                if (!cancellationToken.IsCancellationRequested)
                {
                    if (_cache.Count >= MaxEntries && !_cache.ContainsKey(path))
                        _cache.Remove(_cache.MinBy(x => x.Value.At).Key);
                    _cache[path] = (state, Stopwatch.GetTimestamp());
                }
            }
        }
    }

    internal static bool EnoughPieces(TorrentFile file, byte[] states, long startupBytes, long diskLength)
    {
        if (file.Checking || file.Size <= 0 || file.PieceSize <= 0 || file.First < 0
            || file.Last < file.First || file.Last >= states.Length || startupBytes <= 0)
            return false;
        var head = Math.Min(file.Size, startupBytes);
        if (diskLength < head || !VerifiedRange(file, states, 0, head - 1)) return false;
        // MP4-family containers may put the moov index at the end. This small
        // additional verified window is conservative, not a full container parse.
        var extension = Path.GetExtension(file.Path);
        if (extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".m4v", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".mov", StringComparison.OrdinalIgnoreCase))
        {
            var tail = Math.Min(file.Size, 4 * MiB);
            if (diskLength < file.Size || !VerifiedRange(file, states, file.Size - tail, file.Size - 1))
                return false;
        }
        return true;
    }

    private static bool VerifiedRange(TorrentFile file, byte[] states, long start, long end)
    {
        // Use the same conservative overlap rule as Bridge for unknown file alignment.
        long low = (long)file.First + start / file.PieceSize;
        long high = (long)file.First + end / file.PieceSize;
        if (!file.Aligned && end % file.PieceSize != 0) high++;
        high = Math.Min(high, file.Last);
        if (low < file.First || low > high || high >= states.Length) return false;
        for (long n = low; n <= high; n++) if (states[(int)n] != 2) return false;
        return true;
    }
}
