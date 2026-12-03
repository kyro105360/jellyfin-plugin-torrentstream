using System.Diagnostics;

namespace Jellyfin.Plugin.TorrentStream;

// Bounded, demand-refreshed snapshots. Per-key refresh gates deduplicate
// concurrent requests. A cancelled caller never cancels another caller's wait.
internal sealed class SnapshotCache<T> : IDisposable
{
    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public T Value = default!;
        public long At;
        public bool HasValue;
        public int Users;
        public long LastUse;
        public long Generation;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _limit;
    private bool _disposed;
    private readonly Func<T, bool>? _cacheable;
    public SnapshotCache(int limit, Func<T, bool>? cacheable = null) { _limit = limit; _cacheable = cacheable; }

    public async Task<T> Get(string key, TimeSpan lifetime, Func<CancellationToken, Task<T>> fetch, CancellationToken ct)
    {
        Entry entry;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(key, out entry!))
            {
                if (_entries.Count >= _limit)
                {
                    var victim = _entries.Where(x => x.Value.Users == 0).OrderBy(x => x.Value.LastUse).FirstOrDefault();
                    if (victim.Key != null) { _entries.Remove(victim.Key); victim.Value.Gate.Dispose(); }
                }
                // If all entries are busy, use an untracked entry instead of growing the cache.
                entry = new Entry();
                if (_entries.Count < _limit) _entries.Add(key, entry);
            }
            entry.Users++;
            entry.LastUse = Stopwatch.GetTimestamp();
        }
        try
        {
            await entry.Gate.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                long generation;
                lock (_lock)
                {
                    if (entry.HasValue && Stopwatch.GetElapsedTime(entry.At) < lifetime)
                        return entry.Value;
                    generation = entry.Generation;
                    entry.HasValue = false;
                    entry.Value = default!;
                }
                var value = await fetch(ct);
                ct.ThrowIfCancellationRequested();
                lock (_lock)
                {
                    if (entry.Generation != generation)
                        throw new IOException("Torrent snapshot invalidated during refresh");
                    if (_cacheable is null || _cacheable(value)) {
                        entry.Value = value;
                        entry.At = Stopwatch.GetTimestamp();
                        entry.HasValue = true;
                    }
                }
                return value;
            }
            finally { entry.Gate.Release(); }
        }
        finally
        {
            lock (_lock)
            {
                entry.Users--;
                entry.LastUse = Stopwatch.GetTimestamp();
                if (entry.Users == 0 && (!_entries.TryGetValue(key, out var current) || current != entry))
                    entry.Gate.Dispose();
            }
        }
    }

    public void Invalidate(string key)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(key, out var entry)) return;
            entry.Generation++;
            entry.HasValue = false;
            entry.Value = default!;
        }
    }

    public void Retain(Func<string, bool> keep)
    {
        lock (_lock)
        {
            foreach (var key in _entries.Keys.Where(k => !keep(k)).ToArray())
            {
                var entry = _entries[key];
                entry.Generation++;
                entry.HasValue = false;
                entry.Value = default!;
                _entries.Remove(key);
                if (entry.Users == 0) entry.Gate.Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            foreach (var entry in _entries.Values)
            {
                entry.Generation++;
                entry.HasValue = false;
                entry.Value = default!;
                if (entry.Users == 0) entry.Gate.Dispose();
            }
            _entries.Clear();
        }
    }
}
