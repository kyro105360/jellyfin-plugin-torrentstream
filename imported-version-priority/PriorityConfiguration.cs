using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.ImportedVersionPriority;

public sealed class PriorityConfiguration : BasePluginConfiguration
{
    public bool Enabled { get; set; } = true;

    /// <summary>Path prefixes in priority order, highest priority first.</summary>
    public string[] PathPriority { get; set; } = ["/data/media", "/data/downloads"];

    /// <summary>Automatically link matching items when they span configured path priorities.</summary>
    public bool MergeAcrossPriorities { get; set; } = true;

    public bool PrioritizeMovies { get; set; } = true;

    public bool PrioritizeEpisodes { get; set; } = true;

    /// <summary>Move existing per-user resume state to the configured primary once for each linked version group.</summary>
    public bool PreferConfiguredPrimaryOnResume { get; set; } = true;

    /// <summary>Fallback full-library reconciliation interval, in minutes.</summary>
    public int ScanIntervalMinutes { get; set; } = 15;

    /// <summary>Poll qBittorrent's incremental sync feed for torrent removal events.</summary>
    public bool MonitorQbittorrent { get; set; } = true;

    /// <summary>Polling interval for qBittorrent's incremental sync feed.</summary>
    public int QbittorrentPollIntervalSeconds { get; set; } = 5;
}
