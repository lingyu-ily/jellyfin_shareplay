using System.Collections.Concurrent;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.SharePlay.Models;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SharePlay.Services;

/// <summary>
/// Resolves SharePlay scopes dynamically via <see cref="ILibraryManager"/> with a short-lived in-memory TTL cache
/// so multi-season TV series and seasons stay accurate without bloating on-disk grant storage.
/// </summary>
public sealed class ShareScopeResolver : IShareScopeResolver
{
    private static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromSeconds(60);
    private const int MaxCacheEntries = 256;

    private readonly ILibraryManager _libraryManager;
    private readonly IServerConfigurationManager? _serverConfigurationManager;
    private readonly ILogger<ShareScopeResolver> _logger;
    private readonly Func<DateTime> _utcNowProvider;
    private readonly TimeSpan _cacheTtl;
    private readonly ConcurrentDictionary<(ShareScopeKind ScopeKind, Guid RootItemId), CachedScope> _cache = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="ShareScopeResolver"/> class.
    /// </summary>
    public ShareScopeResolver(
        ILibraryManager libraryManager,
        IServerConfigurationManager serverConfigurationManager,
        ILogger<ShareScopeResolver> logger)
        : this(libraryManager, serverConfigurationManager, logger, () => DateTime.UtcNow, DefaultCacheTtl)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ShareScopeResolver"/> class with injectable clock/TTL for tests.
    /// </summary>
    internal ShareScopeResolver(
        ILibraryManager libraryManager,
        IServerConfigurationManager? serverConfigurationManager,
        ILogger<ShareScopeResolver> logger,
        Func<DateTime> utcNowProvider,
        TimeSpan? cacheTtl = null)
    {
        _libraryManager = libraryManager;
        _serverConfigurationManager = serverConfigurationManager;
        _logger = logger;
        _utcNowProvider = utcNowProvider;
        _cacheTtl = cacheTtl ?? DefaultCacheTtl;
    }

    /// <inheritdoc />
    public ResolvedShareScope ResolveScope(ShareLinkRecord link, ShareGrantRecord grant)
    {
        var scopeKind = grant.ScopeKind != ShareScopeKind.SingleItem
            ? grant.ScopeKind
            : link.GetEffectiveScopeKind();

        if (scopeKind == ShareScopeKind.SingleItem)
        {
            return ResolveSingleItemScope(grant);
        }

        return ResolveCollectionScopeCached(scopeKind, grant.AllowedItemId, preloadedRoot: null);
    }

    /// <inheritdoc />
    public ResolvedShareScope ResolveScopeForItem(BaseItem item)
    {
        if (item is Series series)
        {
            return ResolveCollectionScopeCached(ShareScopeKind.Series, series.Id, preloadedRoot: series);
        }

        if (item is Season season)
        {
            return ResolveCollectionScopeCached(ShareScopeKind.Season, season.Id, preloadedRoot: season);
        }

        return BuildSingleItemScope(item);
    }

    /// <inheritdoc />
    public void Invalidate(Guid rootItemId)
    {
        if (rootItemId == Guid.Empty)
        {
            return;
        }

        _cache.TryRemove((ShareScopeKind.Series, rootItemId), out _);
        _cache.TryRemove((ShareScopeKind.Season, rootItemId), out _);
    }

    private ResolvedShareScope ResolveSingleItemScope(ShareGrantRecord grant)
    {
        var baseScope = ResolvedShareScope.FromSingleItemGrant(grant);
        if (grant.AllowedItemId == Guid.Empty)
        {
            return baseScope;
        }

        if (_libraryManager.GetItemById(grant.AllowedItemId) is not Video video
            || video.LinkedAlternateVersions is null
            || video.LinkedAlternateVersions.Length == 0)
        {
            return baseScope;
        }

        var playableIds = new HashSet<Guid>(baseScope.PlayableItemIds);
        var metadataIds = new HashSet<Guid>(baseScope.MetadataItemIds);
        var imageIds = new HashSet<Guid>(baseScope.ImageItemIds);
        AddAlternateVersions(video, playableIds, metadataIds, imageIds);

        return new ResolvedShareScope
        {
            ScopeKind = baseScope.ScopeKind,
            RootItemId = baseScope.RootItemId,
            SeriesId = baseScope.SeriesId,
            SeasonNumber = baseScope.SeasonNumber,
            PlayableItemIds = playableIds,
            ContainerItemIds = baseScope.ContainerItemIds,
            NavigationItemIds = baseScope.NavigationItemIds,
            MetadataItemIds = metadataIds,
            ImageItemIds = imageIds,
            SeasonCount = baseScope.SeasonCount,
            EpisodeCount = baseScope.EpisodeCount,
            IsAvailable = baseScope.IsAvailable
        };
    }

    private ResolvedShareScope ResolveCollectionScopeCached(
        ShareScopeKind scopeKind,
        Guid rootItemId,
        BaseItem? preloadedRoot)
    {
        if (rootItemId == Guid.Empty)
        {
            return ResolvedShareScope.Unavailable(scopeKind, rootItemId);
        }

        var now = _utcNowProvider();
        var cacheKey = (scopeKind, rootItemId);

        if (_cache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAtUtc > now)
        {
            return cached.Scope;
        }

        var resolved = scopeKind == ShareScopeKind.Series
            ? BuildSeriesScope(rootItemId, preloadedRoot as Series)
            : BuildSeasonScope(rootItemId, preloadedRoot as Season);

        if (_cache.Count >= MaxCacheEntries)
        {
            PruneExpiredEntries(now);
        }

        // Only cache available scopes for the full TTL; keep unavailable lookups uncached so re-scanned items recover immediately.
        if (resolved.IsAvailable)
        {
            _cache[cacheKey] = new CachedScope(resolved, now.Add(_cacheTtl));
        }
        else
        {
            _cache.TryRemove(cacheKey, out _);
        }

        return resolved;
    }

    private ResolvedShareScope BuildSeriesScope(Guid seriesId, Series? preloaded)
    {
        var series = preloaded ?? (_libraryManager.GetItemById(seriesId) as Series);
        if (series is null)
        {
            return ResolvedShareScope.Unavailable(ShareScopeKind.Series, seriesId);
        }

        var playableIds = new HashSet<Guid>();
        var containerIds = new HashSet<Guid> { series.Id };
        var navigationIds = new HashSet<Guid> { series.Id };
        var metadataIds = new HashSet<Guid> { series.Id };
        var imageIds = new HashSet<Guid> { series.Id };
        var seasonIds = new HashSet<Guid>();
        var episodeIds = new HashSet<Guid>();
        var peopleSourceItems = new List<BaseItem> { series };

        var query = new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Season, BaseItemKind.Episode],
            Recursive = true,
            IsVirtualItem = false,
            IsMissing = false
        };

        if (!string.IsNullOrWhiteSpace(series.PresentationUniqueKey))
        {
            query.SeriesPresentationUniqueKey = series.PresentationUniqueKey;
        }
        else
        {
            query.AncestorIds = [series.Id];
        }

        var children = _libraryManager.GetItemList(query) ?? [];
        foreach (var child in children)
        {
            if (child is Season season && season.Id != Guid.Empty)
            {
                seasonIds.Add(season.Id);
                containerIds.Add(season.Id);
                navigationIds.Add(season.Id);
                metadataIds.Add(season.Id);
                imageIds.Add(season.Id);
                peopleSourceItems.Add(season);
            }
            else if (child is Episode episode && episode.Id != Guid.Empty)
            {
                navigationIds.Add(episode.Id);
                metadataIds.Add(episode.Id);
                imageIds.Add(episode.Id);
                peopleSourceItems.Add(episode);

                if (episode.SeasonId != Guid.Empty)
                {
                    seasonIds.Add(episode.SeasonId);
                    containerIds.Add(episode.SeasonId);
                    navigationIds.Add(episode.SeasonId);
                    metadataIds.Add(episode.SeasonId);
                    imageIds.Add(episode.SeasonId);
                }

                if (!episode.IsVirtualItem)
                {
                    episodeIds.Add(episode.Id);
                    playableIds.Add(episode.Id);
                    AddAlternateVersions(episode, playableIds, metadataIds, imageIds);
                }
            }
        }

        CollectPeopleImageIds(peopleSourceItems, imageIds);

        return new ResolvedShareScope
        {
            ScopeKind = ShareScopeKind.Series,
            RootItemId = series.Id,
            SeriesId = series.Id,
            PlayableItemIds = playableIds,
            ContainerItemIds = containerIds,
            NavigationItemIds = navigationIds,
            MetadataItemIds = metadataIds,
            ImageItemIds = imageIds,
            SeasonCount = seasonIds.Count,
            EpisodeCount = episodeIds.Count,
            IsAvailable = true
        };
    }

    private ResolvedShareScope BuildSeasonScope(Guid seasonId, Season? preloaded)
    {
        var season = preloaded ?? (_libraryManager.GetItemById(seasonId) as Season);
        if (season is null)
        {
            return ResolvedShareScope.Unavailable(ShareScopeKind.Season, seasonId);
        }

        var parentSeriesId = season.SeriesId != Guid.Empty
            ? season.SeriesId
            : (season.ParentId != Guid.Empty ? season.ParentId : Guid.Empty);

        var playableIds = new HashSet<Guid>();
        var containerIds = new HashSet<Guid> { season.Id };
        var navigationIds = new HashSet<Guid> { season.Id };
        var metadataIds = new HashSet<Guid> { season.Id };
        var imageIds = new HashSet<Guid> { season.Id };
        var episodeIds = new HashSet<Guid>();
        var peopleSourceItems = new List<BaseItem> { season };

        if (parentSeriesId != Guid.Empty)
        {
            // Parent series is read-only for metadata & imagery (title/backdrop on Season and Episode detail pages),
            // never added to ContainerItemIds or NavigationItemIds.
            metadataIds.Add(parentSeriesId);
            imageIds.Add(parentSeriesId);

            var parentSeries = _libraryManager.GetItemById(parentSeriesId);
            if (parentSeries is not null)
            {
                peopleSourceItems.Add(parentSeries);
            }
        }

        var seasonQuery = new InternalItemsQuery
        {
            AncestorIds = [season.Id],
            IncludeItemTypes = [BaseItemKind.Episode],
            Recursive = true,
            IsVirtualItem = false,
            IsMissing = false
        };

        var directEpisodes = _libraryManager.GetItemList(seasonQuery) ?? [];
        var allSeasonEpisodes = new List<Episode>();

        foreach (var item in directEpisodes)
        {
            if (item is Episode ep && ep.Id != Guid.Empty)
            {
                allSeasonEpisodes.Add(ep);
            }
        }

        // Mirror Jellyfin's DisplaySpecialsWithinSeasons behavior so specials shown inside this season remain playable.
        var displaySpecialsWithinSeasons = _serverConfigurationManager?.Configuration?.DisplaySpecialsWithinSeasons == true;
        if (displaySpecialsWithinSeasons
            && season.IndexNumber.HasValue
            && season.IndexNumber.Value > 0
            && parentSeriesId != Guid.Empty)
        {
            var specialsQuery = new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Episode],
                ParentIndexNumber = 0,
                Recursive = true,
                IsVirtualItem = false,
                IsMissing = false
            };

            if (!string.IsNullOrWhiteSpace(season.SeriesPresentationUniqueKey))
            {
                specialsQuery.SeriesPresentationUniqueKey = season.SeriesPresentationUniqueKey;
            }
            else
            {
                specialsQuery.AncestorIds = [parentSeriesId];
            }

            var specials = _libraryManager.GetItemList(specialsQuery) ?? [];
            foreach (var item in specials)
            {
                if (item is Episode special
                    && special.Id != Guid.Empty
                    && (special.AirsBeforeSeasonNumber == season.IndexNumber.Value
                        || special.AirsAfterSeasonNumber == season.IndexNumber.Value))
                {
                    allSeasonEpisodes.Add(special);
                }
            }
        }

        foreach (var episode in allSeasonEpisodes)
        {
            navigationIds.Add(episode.Id);
            metadataIds.Add(episode.Id);
            imageIds.Add(episode.Id);
            peopleSourceItems.Add(episode);

            if (!episode.IsVirtualItem)
            {
                episodeIds.Add(episode.Id);
                playableIds.Add(episode.Id);
                AddAlternateVersions(episode, playableIds, metadataIds, imageIds);
            }
        }

        CollectPeopleImageIds(peopleSourceItems, imageIds);

        return new ResolvedShareScope
        {
            ScopeKind = ShareScopeKind.Season,
            RootItemId = season.Id,
            SeriesId = parentSeriesId != Guid.Empty ? parentSeriesId : null,
            SeasonNumber = season.IndexNumber,
            PlayableItemIds = playableIds,
            ContainerItemIds = containerIds,
            NavigationItemIds = navigationIds,
            MetadataItemIds = metadataIds,
            ImageItemIds = imageIds,
            SeasonCount = 1,
            EpisodeCount = episodeIds.Count,
            IsAvailable = true
        };
    }

    private ResolvedShareScope BuildSingleItemScope(BaseItem item)
    {
        var playableIds = new HashSet<Guid> { item.Id };
        var navigationIds = new HashSet<Guid> { item.Id };
        var metadataIds = new HashSet<Guid> { item.Id };
        var imageIds = new HashSet<Guid> { item.Id };
        Guid? seriesId = null;

        if (item is Episode episode)
        {
            if (episode.SeasonId != Guid.Empty)
            {
                metadataIds.Add(episode.SeasonId);
                imageIds.Add(episode.SeasonId);
            }

            if (episode.SeriesId != Guid.Empty)
            {
                seriesId = episode.SeriesId;
                metadataIds.Add(episode.SeriesId);
                imageIds.Add(episode.SeriesId);
            }
        }

        if (item is Video video)
        {
            AddAlternateVersions(video, playableIds, metadataIds, imageIds);
        }

        CollectPeopleImageIds([item], imageIds);

        return new ResolvedShareScope
        {
            ScopeKind = ShareScopeKind.SingleItem,
            RootItemId = item.Id,
            SeriesId = seriesId,
            PlayableItemIds = playableIds,
            NavigationItemIds = navigationIds,
            MetadataItemIds = metadataIds,
            ImageItemIds = imageIds,
            EpisodeCount = item is Episode ? 1 : 0,
            IsAvailable = true
        };
    }

    private static void AddAlternateVersions(
        Video video,
        HashSet<Guid> playableIds,
        HashSet<Guid> metadataIds,
        HashSet<Guid> imageIds)
    {
        if (video.LinkedAlternateVersions is null || video.LinkedAlternateVersions.Length == 0)
        {
            return;
        }

        foreach (var alt in video.LinkedAlternateVersions)
        {
            if (alt?.ItemId is { } altId && altId != Guid.Empty)
            {
                playableIds.Add(altId);
                metadataIds.Add(altId);
                imageIds.Add(altId);
            }
        }
    }

    private void CollectPeopleImageIds(IReadOnlyList<BaseItem> items, HashSet<Guid> imageIds)
    {
        if (items.Count == 0)
        {
            return;
        }

        var uniquePersonNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var ids = items.Select(i => i.Id).Where(id => id != Guid.Empty).Distinct().ToList();
            var byItem = ids.Count > 0 ? _libraryManager.GetPeopleByItems(ids) : null;

            if (byItem is not null && byItem.Count > 0)
            {
                foreach (var people in byItem.Values)
                {
                    if (people is null)
                    {
                        continue;
                    }

                    foreach (var person in people)
                    {
                        if (!string.IsNullOrWhiteSpace(person.Name))
                        {
                            uniquePersonNames.Add(person.Name);
                        }
                    }
                }
            }
            else
            {
                foreach (var item in items)
                {
                    var people = _libraryManager.GetPeople(item);
                    if (people is null)
                    {
                        continue;
                    }

                    foreach (var person in people)
                    {
                        if (!string.IsNullOrWhiteSpace(person.Name))
                        {
                            uniquePersonNames.Add(person.Name);
                        }
                    }
                }
            }

            foreach (var name in uniquePersonNames)
            {
                var personId = _libraryManager.GetPersonId(name);
                if (personId != Guid.Empty)
                {
                    imageIds.Add(personId);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to enumerate cast/crew person IDs for SharePlay scope.");
        }
    }

    private void PruneExpiredEntries(DateTime now)
    {
        foreach (var kvp in _cache)
        {
            if (kvp.Value.ExpiresAtUtc <= now)
            {
                _cache.TryRemove(kvp.Key, out _);
            }
        }
    }

    private sealed record CachedScope(ResolvedShareScope Scope, DateTime ExpiresAtUtc);
}
