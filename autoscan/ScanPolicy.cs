using System.Diagnostics;

namespace Jellyfin.Plugin.AutoScan;

internal static class PathSnapshot
{
    internal static StringComparer Comparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    internal static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    internal static HashSet<string> ParseRoots(string value)
    {
        var paths = value.Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (paths.Length == 0 || paths.Any(p => !Path.IsPathFullyQualified(p)))
            throw new ArgumentException("At least one absolute download directory is required");
        return paths.Select(Normalize).ToHashSet(Comparer);
    }

    internal static HashSet<string> ParseExtensions(string value)
    {
        var extensions = value.Split([';', ',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.StartsWith('.') ? s : "." + s).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (extensions.Count == 0 || extensions.Any(s => s.Length < 2 || s.Contains('/') || s.Contains('\\') || s.Contains('*') || s.Contains('?')))
            throw new ArgumentException("Provide at least one valid file extension");
        return extensions;
    }

    // Never inspect length, mtime or torrent progress. A failed enumeration must
    // not be mistaken for a successfully observed empty directory.
    internal static HashSet<string> Read(IEnumerable<string> roots, HashSet<string> extensions, CancellationToken ct)
    {
        var files = new HashSet<string>(Comparer);
        var pending = new Stack<string>();
        foreach (var root in roots) {
            ct.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(root);
            if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Download root is not a normal directory");
            pending.Push(root);
        }
        while (pending.TryPop(out var directory)) {
            ct.ThrowIfCancellationRequested();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory)) {
                ct.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(entry);
                if (attributes.HasFlag(FileAttributes.Directory)) {
                    if (!attributes.HasFlag(FileAttributes.ReparsePoint)) pending.Push(entry);
                } else if (extensions.Contains(Path.GetExtension(entry))) files.Add(Normalize(entry));
            }
        }
        return files;
    }
}

// Playback notification never waits for a scan or invokes its cancellation
// callbacks synchronously on Jellyfin's session-event thread.
internal sealed class PlaybackGate
{
    private readonly object _sync = new();
    private long _lastActivity = Stopwatch.GetTimestamp();
    private CancellationTokenSource? _active;
    private Task? _cancellation;

    internal void ObservePlayback()
    {
        lock (_sync) {
            _lastActivity = Stopwatch.GetTimestamp();
            if (_active is not null && _cancellation is null)
                _cancellation = _active.CancelAsync();
        }
    }

    internal bool IsQuiet(TimeSpan grace)
    {
        lock (_sync) return Stopwatch.GetElapsedTime(_lastActivity) >= grace;
    }

    internal CancellationTokenSource? TryBegin(TimeSpan grace, CancellationToken stoppingToken)
    {
        lock (_sync) {
            if (_active is not null || Stopwatch.GetElapsedTime(_lastActivity) < grace) return null;
            _active = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            return _active;
        }
    }

    internal async Task EndAsync(CancellationTokenSource scan)
    {
        Task? cancellation;
        lock (_sync) {
            if (!ReferenceEquals(_active, scan)) throw new InvalidOperationException("Unexpected scan lease");
            cancellation = _cancellation;
            _active = null;
            _cancellation = null;
        }
        try { if (cancellation is not null) await cancellation.ConfigureAwait(false); }
        finally { scan.Dispose(); }
    }
}
