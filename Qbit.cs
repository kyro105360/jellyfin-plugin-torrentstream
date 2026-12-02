using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace Jellyfin.Plugin.TorrentStream;

public sealed record TorrentFile(string Hash, int Index, string Path, long Size, int First, int Last, long PieceSize, bool Aligned, bool Complete);
public sealed class Qbit : IDisposable
{
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _login = new(1,1);
    private long _authRetryAfter;
    private int _sessionGeneration;
    private string _base = "";
    private string _username = "";
    private string _password = "";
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
            if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _authRetryAfter))
                throw new InvalidOperationException("qBittorrent authentication is temporarily paused after a failed login");
            using var body = new FormUrlEncodedContent(new Dictionary<string,string> { ["username"] = _username, ["password"] = _password });
            using var result = await _http.PostAsync(_base + "/api/v2/auth/login", body, ct);
            if (result.StatusCode == HttpStatusCode.Forbidden)
                throw new HttpRequestException("qBittorrent rejected login (403); check Web UI security settings and IP bans", null, result.StatusCode);
            result.EnsureSuccessStatusCode();
            if ((await result.Content.ReadAsStringAsync(ct)).Trim() != "Ok.") throw new InvalidOperationException("qBittorrent authentication failed; check credentials");
            Interlocked.Exchange(ref _authRetryAfter, 0);
            Interlocked.Increment(ref _sessionGeneration);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch {
            Interlocked.Exchange(ref _authRetryAfter, DateTime.UtcNow.AddMinutes(1).Ticks);
            throw;
        } finally { _login.Release(); }
    }
    private async Task<JsonElement> Get(string endpoint, string query, CancellationToken ct) {
        var uri = _base + "/api/v2/" + endpoint + query;
        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _authRetryAfter))
            throw new InvalidOperationException("qBittorrent authentication is temporarily paused after a failed login");
        int generation = Volatile.Read(ref _sessionGeneration);
        using var first = await _http.GetAsync(uri, ct);
        if (first.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized) {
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
    public async Task<int[]> States(string hash, CancellationToken ct) => (await Get("torrents/pieceStates", "?hash="+hash,ct)).EnumerateArray().Select(x=>x.GetInt32()).ToArray();
    public async Task<TorrentFile?> Resolve(string path, CancellationToken ct) {
        path = SafePath(path);
        var matches = new List<(JsonElement Info,JsonElement File)>();
        foreach(var info in (await Get("torrents/info","",ct)).EnumerateArray()) {
            var hash = Str(info,"hash"); if(!Regex.IsMatch(hash,"^(?:[a-fA-F0-9]{40}|[a-fA-F0-9]{64})$")) continue;
            var roots = new[]{Str(info,"save_path"),Str(info,"download_path"),Str(info,"content_path")}.Where(Path.IsPathFullyQualified).Select(MapPath).ToArray();
            if(!roots.Any(r=>Under(path,r))) continue;
            var files = await Get("torrents/files","?hash="+hash,ct);
            foreach(var f in files.EnumerateArray()) if(Candidates(info,f,files.GetArrayLength()==1).Contains(path,PathComparer)) matches.Add((info,f));
        }
        if(matches.Count==0) return null;
        if(matches.Count!=1) throw new InvalidOperationException("No unique torrent matches download path");
        return await Describe(matches[0].Info,matches[0].File,path,ct);
    }
    public async Task<TorrentFile> ById(string hash,int index,CancellationToken ct) {
        if(!Regex.IsMatch(hash,"^(?:[a-fA-F0-9]{40}|[a-fA-F0-9]{64})$")) throw new ArgumentException("Invalid hash");
        var infos=await Get("torrents/info","?hashes="+hash,ct);
        if(infos.GetArrayLength()!=1) throw new FileNotFoundException("Torrent missing");
        var info=infos[0]; var files=await Get("torrents/files","?hash="+hash,ct);
        var file=files.EnumerateArray().Single(f=>f.GetProperty("index").GetInt32()==index);
        var paths=Candidates(info,file,files.GetArrayLength()==1).Where(InScope).Where(File.Exists).Distinct(PathComparer).ToArray();
        if(paths.Length!=1) throw new InvalidOperationException("No unique on-disk torrent path");
        return await Describe(info,file,SafePath(paths[0]),ct);
    }
    private async Task<TorrentFile> Describe(JsonElement info,JsonElement f,string path,CancellationToken ct) {
        string hash=Str(info,"hash"); int index=f.GetProperty("index").GetInt32(); long size=f.GetProperty("size").GetInt64();
        if(size<=0 || f.GetProperty("priority").GetInt32()==0) throw new InvalidOperationException("Excluded or empty torrent file");
        var range=f.GetProperty("piece_range"); int first=range[0].GetInt32(),last=range[1].GetInt32();
        long ps=(await Get("torrents/properties","?hash="+hash,ct)).GetProperty("piece_size").GetInt64();
        if(ps<=0 || first<0 || last<first) throw new InvalidOperationException("Invalid piece metadata");
        bool complete=false;
        if(f.GetProperty("progress").GetDouble()>=1 && !Str(info,"state").Contains("checking",StringComparison.OrdinalIgnoreCase)) {
            var states=await States(hash,ct); complete=last<states.Length && Enumerable.Range(first,last-first+1).All(i=>states[i]==2) && new FileInfo(path).Length==size;
        }
        return new(hash,index,path,size,first,last,ps,index==0&&first==0,complete);
    }
    public void Dispose() { _http.Dispose(); _login.Dispose(); }
}
