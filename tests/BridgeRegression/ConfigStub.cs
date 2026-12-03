namespace Jellyfin.Plugin.TorrentStream;

// Minimal stand-in for the Jellyfin plugin configuration; the test compiles
// and exercises the actual production Bridge.cs and Qbit.cs.
public sealed class Config
{
    public bool Enabled { get; set; }
    public string QbitUrl { get; set; } = "";
    public string QbitUsername { get; set; } = "";
    public string QbitPassword { get; set; } = "";
    public string QbitApiKey { get; set; } = "";
    public string DownloadDirectories { get; set; } = "";
    public string QbitPathPrefix { get; set; } = "";
    public string JellyfinPathPrefix { get; set; } = "";
    public int StreamPort { get; set; } = 8766;
    public int PieceWaitSeconds { get; set; } = 10;
    public int ApiTimeoutSeconds { get; set; } = 5;
    public bool PreCacheDownloads { get; set; }
    public bool AutoSequentialDownload { get; set; }
    public int PreCacheIntervalSeconds { get; set; } = 60;
}
public sealed class Plugin
{
    public static Plugin? Instance { get; set; }
    public Config Configuration { get; init; } = new();
}
