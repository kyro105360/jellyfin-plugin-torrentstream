using System.Globalization;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.SeerrStream;

internal sealed class SeriesLookup(ILibraryManager library, IUserManager users, IUserDataManager userData,
    ITVSeriesManager tv, IServiceProvider services, MetadataRepair metadataRepair) : ISeriesLookup
{
    public async Task<Guid?> Find(Guid userId, int tmdbId, int? tvdbId, CancellationToken ct)
    {
        var readiness = services.GetKeyedService<Func<string, CancellationToken, Task<bool>>>("TorrentStream.Readiness.v1");
        if (readiness is null || ct.IsCancellationRequested
            || FindEpisode(userId, tmdbId, tvdbId) is not { } pair || !await readiness(pair.Episode.Path!, ct) || ct.IsCancellationRequested) return null;
        QueueMetadataRepairIfNeeded(pair.Episode);
        return pair.Episode.RunTimeTicks is <= 0 ? null : pair.Series.Id;
    }

    public async Task<bool> HoldExisting(Guid userId, int tmdbId, int? tvdbId, Guid itemId, CancellationToken ct)
    {
        var readiness = services.GetKeyedService<Func<string, CancellationToken, Task<(bool Incomplete, bool Ready)>>>(
            "TorrentStream.IncompleteReadiness.v1");
        if (readiness is null || ct.IsCancellationRequested) return false;
        if (FindEpisode(userId, tmdbId, tvdbId, itemId) is not { } pair) return false;
        var episode = pair.Episode;
        if (episode.HasLocalAlternateVersions || episode.LinkedAlternateVersions.Length > 0
            || episode.PrimaryVersionId.HasValue) return false;
        var (incomplete, ready) = await readiness(episode.Path!, ct);
        if (ct.IsCancellationRequested || !incomplete) return false;
        if (!ready) return true;
        QueueMetadataRepairIfNeeded(episode);
        return episode.RunTimeTicks is <= 0;
    }

    public Task<bool?> ValidateExisting(Guid userId, int tmdbId, int? tvdbId, Guid itemId, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.FromResult<bool?>(null);
        var user = users.GetUserById(userId);
        if (user is null) return Task.FromResult<bool?>(null);
        if (library.GetItemById(itemId) is not Series existing) return Task.FromResult<bool?>(false);
        if (!existing.IsVisible(user)) return Task.FromResult<bool?>(null);

        var tmdb = tmdbId.ToString(CultureInfo.InvariantCulture);
        var hasTmdb = existing.ProviderIds.TryGetValue("Tmdb", out var actualTmdb);
        var hasTvdb = tvdbId is int tvdb
            && existing.ProviderIds.TryGetValue("Tvdb", out var actualTvdb)
            && actualTvdb == tvdb.ToString(CultureInfo.InvariantCulture);
        var hasAnyIdentity = (hasTmdb && actualTmdb == tmdb) || hasTvdb;
        var hasConflict = (hasTmdb && actualTmdb != tmdb)
            || (tvdbId is int expectedTvdb && existing.ProviderIds.TryGetValue("Tvdb", out var foundTvdb)
                && foundTvdb != expectedTvdb.ToString(CultureInfo.InvariantCulture));
        if (!hasAnyIdentity || hasConflict) return Task.FromResult<bool?>(false);

        var hasPhysicalEpisode = existing.GetEpisodes(user, new DtoOptions(false), false).OfType<Episode>()
            .Any(episode => !episode.IsVirtualItem && !episode.IsMissingEpisode && episode.IsVisible(user)
                && !string.IsNullOrWhiteSpace(episode.Path) && File.Exists(episode.Path));
        return Task.FromResult<bool?>(hasPhysicalEpisode);
    }

    private (Series Series, Episode Episode)? FindEpisode(Guid userId, int tmdbId, int? tvdbId, Guid? itemId = null)
    {
        var user = users.GetUserById(userId);
        if (user is null) return null;
        var ids = new Dictionary<string, string> { ["Tmdb"] = tmdbId.ToString(CultureInfo.InvariantCulture) };
        if (tvdbId is int tvdb) ids["Tvdb"] = tvdb.ToString(CultureInfo.InvariantCulture);
        var query = new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Series],
            ItemIds = itemId.HasValue ? [itemId.Value] : [],
            Recursive = true,
            IsVirtualItem = false,
            HasAnyProviderId = ids
        };
        var matches = library.GetItemList(query).OfType<Series>()
            .Where(series => series.Id != Guid.Empty && (!itemId.HasValue || series.Id == itemId)
                && series.IsVisible(user) && Directory.Exists(series.Path)
                && ids.Any(id => series.ProviderIds.TryGetValue(id.Key, out var value) && value == id.Value)
                && ids.All(id => !series.ProviderIds.TryGetValue(id.Key, out var value) || value == id.Value))
            .DistinctBy(series => series.Id).Take(2).ToArray();
        if (matches.Length != 1) return null;
        var episode = SelectEpisode(matches[0], user);
        return episode is null ? null : (matches[0], episode);
    }

    private Episode? SelectEpisode(Series series, User user)
    {
        var now = DateTime.UtcNow.AddMinutes(5);
        var options = new DtoOptions(false);
        var physical = series.GetEpisodes(user, options, false).OfType<Episode>()
            .Where(episode => !episode.IsVirtualItem && !episode.IsMissingEpisode && episode.IsVisible(user)
                && (episode.PremiereDate is not DateTime premiere || premiere <= now)
                && !string.IsNullOrWhiteSpace(episode.Path))
            .ToArray();
        var episodes = physical.Where(episode => episode.RunTimeTicks is not <= 0).ToArray();
        if (episodes.Length == 0) return FirstEpisode(physical);

        var state = userData.GetUserDataDto(series, user);
        if (state?.Played == true || state?.UnplayedItemCount is not int unplayed
            || unplayed == 0 || unplayed >= physical.Length)
            return FirstEpisode(episodes);

        var next = tv.GetNextUp(new NextUpQuery
        {
            User = user,
            SeriesId = series.Id,
            Limit = 1,
            EnableResumable = true,
            EnableTotalRecordCount = false
        }, options).Items.FirstOrDefault();
        if (next is not null && episodes.FirstOrDefault(episode => episode.Id == next.Id) is { } matching)
        {
            if (userData.GetUserData(user, matching)?.Played != true) return matching;
            var after = episodes.SkipWhile(episode => episode.Id != matching.Id).Skip(1)
                .FirstOrDefault(episode => userData.GetUserData(user, episode)?.Played != true);
            if (after is not null) return after;
        }

        var progress = userData.GetUserDataBatch(episodes, user);
        return episodes.FirstOrDefault(episode => progress.TryGetValue(episode.Id, out var data) && !data.Played && data.PlaybackPositionTicks > 0)
            ?? episodes.FirstOrDefault(episode => !progress.TryGetValue(episode.Id, out var data) || !data.Played)
            ?? episodes[0];
    }

    private static Episode? FirstEpisode(Episode[] episodes) =>
        episodes.FirstOrDefault(episode => episode.ParentIndexNumber == 1 && episode.IndexNumber == 1)
        ?? episodes.FirstOrDefault();

    private void QueueMetadataRepairIfNeeded(Episode episode)
    {
        if (episode.RunTimeTicks.GetValueOrDefault() <= 0
            || string.IsNullOrWhiteSpace(episode.GetDefaultVideoStream()?.Codec))
            metadataRepair.TryQueue(episode);
    }
}
