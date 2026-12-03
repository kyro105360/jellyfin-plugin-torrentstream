using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace Jellyfin.Plugin.TorrentStream;

public sealed record TorrentFile(string Hash, int Index, string Path, long Size, int First, int Last, long PieceSize, bool Aligned, bool Complete, bool Checking = false);
public sealed class Qbit : IDisposable
{
    private readonly HttpClient _http;
    private readonly SnapshotCache<Dictionary<string, JsonElement>> _inventory = new(1);
    private readonly SnapshotCache<JsonElement> _files = new(128);
    private readonly SnapshotCache<long> _pieceSizes = new(128);
    private readonly SnapshotCache<byte[]> _pieces = new(128, a => a.Length <= 262144);
    private Dictionary<string, JsonElement> _lastInventory = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan InventoryLifetime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan FilesLifetime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PieceLifetime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MissingPieceLifetime = TimeSpan.FromMilliseconds(500);
    private readonly SemaphoreSlim _login = new(1,1);
    private int _sessionGeneration;
    private string _base = "";
    private string _username = "";
    private string _password = "";
    private bool _useApiKey;
    private string[] _roots = [];
    private string _remotePrefix = "";
    private string _localPrefix = "";
    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public Qbit() {
        _http = new HttpClient(new HttpClientHandler { UseCookies = true, AllowAutoRedirect = false, UseProxy = false });
    }

    internal void Configure(Config config) {
        if (!Uri.TryCreate(config.QbitUrl?.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0
            || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("Configure a valid qBittorrent HTTP(S) URL without credentials, query or fragment");
        var roots = (config.DownloadDirectories ?? "").Split(['\r','\n',';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (roots.Length == 0 || roots.Any(r => !Path.IsPathFullyQualified(r)))
            throw new ArgumentException("Configure at least one absolute Jellyfin download directory");
        _roots = roots.Select(Path.GetFullPath).Distinct(PathComparer).ToArray();
        _remotePrefix = (config.QbitPathPrefix ?? "").Trim();
        _localPrefix = (config.JellyfinPathPrefix ?? "").Trim();
        if (_remotePrefix.Length != 0 || _localPrefix.Length != 0) {
            if (!Path.IsPathFullyQualified(_remotePrefix) || !Path.IsPathFullyQualified(_localPrefix))
                throw new ArgumentException("Both path mapping prefixes must be absolute, or both blank");
            _remotePrefix = Path.GetFullPath(_remotePrefix);
            _localPrefix = Path.GetFullPath(_localPrefix);
        }
        _base = uri.AbsoluteUri.TrimEnd('/');
        _username = config.QbitUsername ?? "";
        _password = config.QbitPassword ?? "";
        var apiKey = (config.QbitApiKey ?? "").Trim();
        _useApiKey = apiKey.Length > 0;
        if (_useApiKey) {
            if (apiKey.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) throw new ArgumentException("Invalid qBittorrent API key format");
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",apiKey);
        }
        _http.Timeout = TimeSpan.FromSeconds(Math.Clamp(config.ApiTimeoutSeconds, 2, 120));
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Origin", uri.GetLeftPart(UriPartial.Authority));
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", _base + "/");
    }

    private static bool Under(string path, string root) {
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return string.Equals(path, root, PathComparison) || path.StartsWith(prefix, PathComparison);
    }
    public bool InScope(string? path) {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return false;
        try { return _roots.Any(root => Under(Path.GetFullPath(path),root)); }
        catch (ArgumentException) { return false; }
    }
    private string MapPath(string path) {
        path = Path.GetFullPath(path);
        if (_remotePrefix.Length == 0 || !Under(path,_remotePrefix)) return path;
        return Path.GetFullPath(Path.Combine(_localPrefix, Path.GetRelativePath(_remotePrefix,path)));
    }
    private string SafePath(string path) {
        path = Path.GetFullPath(path);
        if (!InScope(path)) throw new InvalidOperationException("Outside download directories");
        // Refuse symlinks in the media path rather than following outside the allowlist.
        for (string? p = path; p is not null && p != "/"; p = Path.GetDirectoryName(p)) {
            if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Symlinked media is not supported");
        }
        if (!File.Exists(path)) throw new FileNotFoundException("Torrent file missing", path);
        return path;
    }
    private async Task Authenticate(int observedGeneration, CancellationToken ct) {
        await _login.WaitAsync(ct);
        try {
            if (Volatile.Read(ref _sessionGeneration) != observedGeneration) return;
            using var body = new FormUrlEncodedContent(new Dictionary<string,string> { ["username"] = _username, ["password"] = _password });
            using var result = await _http.PostAsync(_base + "/api/v2/auth/login", body, ct);
            if (result.StatusCode == HttpStatusCode.Forbidden)
                throw new HttpRequestException("qBittorrent rejected login (403); check Web UI security settings and IP bans", null, result.StatusCode);
            result.EnsureSuccessStatusCode();
            if ((await result.Content.ReadAsStringAsync(ct)).Trim() != "Ok.") throw new InvalidOperationException("qBittorrent authentication failed; check credentials");
            Interlocked.Increment(ref _sessionGeneration);
        } finally { _login.Release(); }
    }
    private async Task<JsonElement> Get(string endpoint, string query, CancellationToken ct) {
        var uri = _base + "/api/v2/" + endpoint + query;
        int generation = Volatile.Read(ref _sessionGeneration);
        using var first = await _http.GetAsync(uri, ct);
        if (first.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized) {
            if (_useApiKey) throw new HttpRequestException("qBittorrent rejected API key authentication",null,first.StatusCode);
            await Authenticate(generation, ct);
            using var retry = await _http.GetAsync(uri, ct); retry.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await retry.Content.ReadAsByteArrayAsync(ct)); return doc.RootElement.Clone();
        }
        first.EnsureSuccessStatusCode(); using var data = JsonDocument.Parse(await first.Content.ReadAsByteArrayAsync(ct)); return data.RootElement.Clone();
    }
    private static string Str(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private IEnumerable<string> Candidates(JsonElement info, JsonElement file, bool single) {
        var name = Str(file,"name"); if (Path.IsPathRooted(name) || name.Split(['/', '\\']).Contains("..")) yield break;
        foreach(var key in new[]{"save_path","download_path"}) {
            var root = Str(info,key); if (Path.IsPathFullyQualified(root)) yield return MapPath(Path.Combine(root,name));
        }
        if(single && Path.IsPathFullyQualified(Str(info,"content_path"))) yield return MapPath(Str(info,"content_path"));
    }
    private static bool ValidHash(string hash) => Regex.IsMatch(hash, "^(?:[a-fA-F0-9]{40}|[a-fA-F0-9]{64})$");
    private static bool Unavailable(JsonElement info) {
        var state = Str(info, "state");
        return string.IsNullOrWhiteSpace(state) || state.Contains("checking", StringComparison.OrdinalIgnoreCase)
            || state.Equals("moving", StringComparison.OrdinalIgnoreCase)
            || state.Equals("missingFiles", StringComparison.OrdinalIgnoreCase)
            || state.Equals("error", StringComparison.OrdinalIgnoreCase)
            || state.Contains("metaDL", StringComparison.OrdinalIgnoreCase)
            || state.Equals("unknown", StringComparison.OrdinalIgnoreCase);
    }
    private static bool ActiveDownload(JsonElement info) => Str(info, "state") is "downloading" or "forcedDL" or "stalledDL";
    private static double Progress(JsonElement info) => info.TryGetProperty("progress", out var p) && p.TryGetDouble(out var n) ? n : -1;
    private bool ScopeOverlap(JsonElement info) {
        var roots = new[]{Str(info,"save_path"),Str(info,"download_path"),Str(info,"content_path")}
            .Where(Path.IsPathFullyQualified).Select(MapPath);
        return roots.Any(root => _roots.Any(allowed => Under(root, allowed) || Under(allowed, root)));
    }
    private void Invalidate(string hash) {
        _files.Invalidate(hash); _pieceSizes.Invalidate(hash); _pieces.Invalidate(hash);
    }
    private async Task<Dictionary<string, JsonElement>> Inventory(CancellationToken ct) =>
        await _inventory.Get("all", InventoryLifetime, async token => {
            Dictionary<string, JsonElement> next = new(StringComparer.OrdinalIgnoreCase);
            try {
                foreach (var info in (await Get("torrents/info", "", token)).EnumerateArray()) {
                    var hash = Str(info,"hash");
                    if (ValidHash(hash)) next.Add(hash, info);
                }
                foreach (var (hash, old) in _lastInventory) {
                    if (!next.TryGetValue(hash, out var now)
                        || Unavailable(now) || Unavailable(old)
                        || Progress(now) < Progress(old)
                        || (Progress(old) < 1 && Progress(now) >= 1)
                        || new[]{"save_path","download_path","content_path","added_on"}.Any(k =>
                            old.TryGetProperty(k,out var a) != now.TryGetProperty(k,out var b)
                            || a.ValueKind != b.ValueKind
                            || (a.ValueKind != JsonValueKind.Undefined && a.GetRawText() != b.GetRawText())))
                        Invalidate(hash);
                }
                _files.Retain(next.ContainsKey); _pieceSizes.Retain(next.ContainsKey); _pieces.Retain(next.ContainsKey);
                _lastInventory = next;
                return next;
            } catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch {
                // An unavailable qBittorrent must not leave old verified maps usable.
                _pieces.Retain(_ => false); _files.Retain(_ => false); _pieceSizes.Retain(_ => false);
                _lastInventory = new(StringComparer.OrdinalIgnoreCase);
                throw;
            }
        }, ct);

    private Task<JsonElement> Files(string hash, CancellationToken ct) =>
        _files.Get(hash, FilesLifetime, token => Get("torrents/files", "?hash="+hash, token), ct);
    private Task<long> PieceSize(string hash, CancellationToken ct) =>
        _pieceSizes.Get(hash, TimeSpan.FromMinutes(10), async token =>
            (await Get("torrents/properties", "?hash="+hash, token)).GetProperty("piece_size").GetInt64(), ct);

    public async Task<byte[]> States(string hash, CancellationToken ct, bool waiting = false) {
        if (!ValidHash(hash)) throw new ArgumentException("Invalid hash");
        var inventory = await Inventory(ct);
        if (!inventory.TryGetValue(hash, out var info)) throw new FileNotFoundException("Torrent missing");
        if (Unavailable(info)) return [];
        return await _pieces.Get(hash, waiting ? MissingPieceLifetime : PieceLifetime, async token =>
            (await Get("torrents/pieceStates", "?hash="+hash, token)).EnumerateArray().Select(x=>x.GetByte()).ToArray(), ct);
    }

    // Warm metadata and piece maps sequentially, one scoped active torrent at a time.
    // Do not fetch file contents, resume paused torrents, or change priorities.
    internal async Task WarmOnce(bool enableSequential, CancellationToken ct) {
        using var inventoryDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        inventoryDeadline.CancelAfter(TimeSpan.FromSeconds(3));
        var inventory = await Inventory(inventoryDeadline.Token);
        foreach (var (hash, info) in inventory) {
            ct.ThrowIfCancellationRequested();
            if (!ActiveDownload(info) || !ScopeOverlap(info)) continue;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            try {
                var files = await Files(hash, deadline.Token);
                // Confirm at least one selected file is within the configured roots.
                if (!files.EnumerateArray().Any(f => f.GetProperty("priority").GetInt32() != 0
                    && Candidates(info, f, files.GetArrayLength()==1).Any(InScope))) continue;
                await PieceSize(hash, deadline.Token);
                await States(hash, deadline.Token);
                if (enableSequential && info.TryGetProperty("seq_dl", out var sequential)
                    && sequential.ValueKind == JsonValueKind.False)
                    await EnableSequential(hash, deadline.Token);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* A failed torrent cannot block warming the rest. Playback still verifies on demand. */ }
        }
    }

    private async Task EnableSequential(string hash, CancellationToken ct) {
        // The Web API is a toggle, not a setter. Re-read the flag immediately
        // before issuing a single POST. Never retry an uncertain toggle.
        var latest = await Get("torrents/info", "?hashes="+hash, ct);
        if (latest.GetArrayLength()!=1) return;
        var info = latest[0];
        if (!ActiveDownload(info) || !ScopeOverlap(info)
            || !info.TryGetProperty("seq_dl", out var seq) || seq.ValueKind != JsonValueKind.False) return;
        using var body = new FormUrlEncodedContent(new Dictionary<string,string> { ["hashes"] = hash });
        using var result = await _http.PostAsync(_base + "/api/v2/torrents/toggleSequentialDownload", body, ct);
        result.EnsureSuccessStatusCode();
        // Inventory will refresh shortly; do not invalidate an in-flight playback lookup
        // just because a download preference changed.
    }
    private bool CouldContain(JsonElement info, string path)
    {
        // content_path is a file for a single-file torrent, or the root of a
        // multi-file torrent. Use it to avoid querying every seeding torrent
        // in a shared save directory. Include both temporary/final locations.
        var rawContent = Str(info, "content_path");
        var roots = new[]{Str(info,"save_path"),Str(info,"download_path")}
            .Where(Path.IsPathFullyQualified).Select(MapPath).Distinct(PathComparer).ToArray();
        if (!Path.IsPathFullyQualified(rawContent)) return roots.Any(r => Under(path,r));
        var content = MapPath(rawContent);
        if (Under(path,content)) return true;
        var relativeRoots = roots.Where(r => Under(content,r)).ToArray();
        if (relativeRoots.Length == 0) return roots.Any(r => Under(path,r));
        return relativeRoots.Any(r => roots.Any(other =>
            Under(path, Path.GetFullPath(Path.Combine(other, Path.GetRelativePath(r,content))))));
    }
    public async Task<TorrentFile?> Resolve(string path, CancellationToken ct) {
        path = SafePath(path);
        var matches = new List<(JsonElement Info,JsonElement File)>();
        foreach(var info in (await Inventory(ct)).Values) {
            var hash = Str(info,"hash"); if(!Regex.IsMatch(hash,"^(?:[a-fA-F0-9]{40}|[a-fA-F0-9]{64})$")) continue;
            if(!CouldContain(info,path)) continue;
            var files = await Files(hash,ct);
            foreach(var f in files.EnumerateArray()) if(Candidates(info,f,files.GetArrayLength()==1).Contains(path,PathComparer)) matches.Add((info,f));
        }
        if(matches.Count==0) return null;
        if(matches.Count!=1) throw new InvalidOperationException("No unique torrent matches download path");
        return await Describe(matches[0].Info,matches[0].File,path,ct);
    }
    public async Task<TorrentFile> ById(string hash,int index,CancellationToken ct) {
        if(!Regex.IsMatch(hash,"^(?:[a-fA-F0-9]{40}|[a-fA-F0-9]{64})$")) throw new ArgumentException("Invalid hash");
        var inventory=await Inventory(ct);
        if(!inventory.TryGetValue(hash,out var info)) throw new FileNotFoundException("Torrent missing");
        var files=await Files(hash,ct);
        var file=files.EnumerateArray().Single(f=>f.GetProperty("index").GetInt32()==index);
        var paths=Candidates(info,file,files.GetArrayLength()==1).Where(InScope).Where(File.Exists).Distinct(PathComparer).ToArray();
        if(paths.Length!=1) throw new InvalidOperationException("No unique on-disk torrent path");
        return await Describe(info,file,SafePath(paths[0]),ct);
    }
    private async Task<TorrentFile> Describe(JsonElement info,JsonElement f,string path,CancellationToken ct) {
        string hash=Str(info,"hash"); int index=f.GetProperty("index").GetInt32(); long size=f.GetProperty("size").GetInt64();
        if(size<=0 || f.GetProperty("priority").GetInt32()==0) throw new InvalidOperationException("Excluded or empty torrent file");
        var range=f.GetProperty("piece_range"); int first=range[0].GetInt32(),last=range[1].GetInt32();
        long ps=await PieceSize(hash,ct);
        if(ps<=0 || first<0 || last<first) throw new InvalidOperationException("Invalid piece metadata");
        bool complete=false;
        if(f.GetProperty("progress").GetDouble()>=1 && !Unavailable(info)) {
            var states=await States(hash,ct); complete=last<states.Length && Enumerable.Range(first,last-first+1).All(i=>states[i]==2) && new FileInfo(path).Length==size;
        }
        return new(hash,index,path,size,first,last,ps,index==0&&first==0,complete,Unavailable(info));
    }
    public void Dispose() { _inventory.Dispose(); _files.Dispose(); _pieceSizes.Dispose(); _pieces.Dispose(); _http.Dispose(); _login.Dispose(); }
}
