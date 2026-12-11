using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.SharePlay.Middleware;

/// <summary>
/// Categorizes an incoming HTTP request for SharePlay single-item isolation enforcement.
/// </summary>
public enum SharePlayRequestCategory
{
    /// <summary>
    /// Request is blocked for SharePlay grants (default-deny).
    /// </summary>
    Forbidden = 0,

    /// <summary>
    /// Jellyfin Web entry HTML document (<c>/web</c>, <c>/web/</c>, <c>/web/index.html</c>).
    /// </summary>
    WebIndexHtml = 1,

    /// <summary>
    /// SharePlay plugin's own endpoints (<c>/SharePlay/*</c>).
    /// </summary>
    SharePlayPluginRoute = 2,

    /// <summary>
    /// Read-only system/branding/localization/font/bitrate endpoints needed by Jellyfin Web.
    /// </summary>
    SystemBootstrapRead = 3,

    /// <summary>
    /// Read-only self user profile endpoint (<c>/Users/Me</c> or <c>/Users/{shareUserId}</c>).
    /// </summary>
    SelfUserRead = 4,

    /// <summary>
    /// Read-only display preferences (<c>GET /DisplayPreferences/*</c>).
    /// </summary>
    DisplayPreferencesRead = 5,

    /// <summary>
    /// Harmless client telemetry/session write that should return <c>204 NoContent</c> without mutating shared state.
    /// </summary>
    SafeNoOpWrite = 6,

    /// <summary>
    /// Transcoding keep-alive ping (<c>POST /Sessions/Playing/Ping</c>).
    /// </summary>
    PlaybackPing = 7,

    /// <summary>
    /// Playback start/progress report; pings active transcoding without mutating shared <c>UserData</c>.
    /// </summary>
    PlaybackStartOrProgress = 8,

    /// <summary>
    /// Playback stopped report; kills grant transcoding without mutating shared <c>UserData</c>.
    /// </summary>
    PlaybackStopped = 9,

    /// <summary>
    /// Explicit active transcoding cleanup (<c>DELETE /Videos/ActiveEncodings</c>), scoped to the grant's DeviceId.
    /// </summary>
    ActiveEncodingsDelete = 10,

    /// <summary>
    /// Playback info, video stream, HLS playlist/segment, subtitle, attachment, trickplay, or media segments.
    /// Strictly restricted to playable items inside the grant's authorized scope.
    /// </summary>
    ItemPlaybackOrStream = 11,

    /// <summary>
    /// Read-only item metadata (<c>GET /Items/{id}</c>, <c>GET /Users/{uid}/Items/{id}</c>, or <c>?Ids=...</c>).
    /// Restricted to items in the grant's allowed metadata scope.
    /// </summary>
    ItemMetadataRead = 12,

    /// <summary>
    /// Read-only item image (<c>GET/HEAD /Items/{id}/Images*</c>).
    /// Restricted to items and cast/crew people in the grant's allowed image scope.
    /// </summary>
    ItemImageRead = 13,

    /// <summary>
    /// Read-only user avatar image (<c>GET/HEAD /UserImage</c> or <c>/Users/{shareUserId}/Images*</c>).
    /// </summary>
    SelfUserImageRead = 14,

    /// <summary>
    /// Collection/recommendation endpoint returning an empty Jellyfin QueryResult JSON object.
    /// </summary>
    EmptyQueryResult = 15,

    /// <summary>
    /// Array-typed recommendation/extras endpoint returning an empty JSON array <c>[]</c>.
    /// </summary>
    EmptyArrayResult = 16,

    /// <summary>
    /// Theme media endpoint returning an empty AllThemeMediaResult JSON object.
    /// </summary>
    EmptyThemeMediaResult = 17,

    /// <summary>
    /// Container children listing (<c>GET /Items?ParentId=...</c> or <c>GET /Users/{uid}/Items?ParentId=...</c>).
    /// Restricted to authorized Series/Season containers.
    /// </summary>
    ItemChildrenRead = 18,

    /// <summary>
    /// TV series seasons listing (<c>GET /Shows/{seriesId}/Seasons</c>).
    /// Restricted to Series-scoped grants.
    /// </summary>
    ShowSeasonsRead = 19,

    /// <summary>
    /// TV show episodes listing (<c>GET /Shows/{seriesId}/Episodes</c>).
    /// Restricted to authorized Series/Season scopes with strict <c>seasonId</c>/<c>season</c> validation.
    /// </summary>
    ShowEpisodesRead = 20,

    /// <summary>
    /// TV show Next Up listing (<c>GET /Shows/NextUp</c>).
    /// Restricted to Series-scoped grants with matching <c>seriesId</c>.
    /// </summary>
    ShowNextUpRead = 21,

    /// <summary>
    /// Sanitized read-only encoding subtitle configuration (<c>GET/HEAD /System/Configuration/encoding</c>).
    /// Exposes only safe subtitle playback flags (such as <c>EnableFallbackFont</c>) without server paths.
    /// </summary>
    EncodingSubtitleConfigRead = 22,

    /// <summary>
    /// Read-only catalog, library, search, filter, named-entity, playlist-items, or named-entity image endpoint.
    /// Allowed only when <c>AllowBrowseOtherItems</c> is enabled; blocked in strict single-scope mode.
    /// </summary>
    BrowseCatalogRead = 23,

    /// <summary>
    /// Native authentication and Quick Connect initiation/polling routes so viewers clicking Sign In
    /// can transition cleanly to a real Jellyfin account when <c>AllowBrowseOtherItems</c> is enabled.
    /// </summary>
    AuthenticationFlow = 24,

    /// <summary>
    /// Scoped Theme Control item themes discovery (<c>GET/HEAD /ThemeControl/Items/{id}/Themes</c>).
    /// </summary>
    ThemeControlItemThemesRead = 25,

    /// <summary>
    /// Scoped Theme Control audio stream (<c>GET/HEAD /ThemeControl/Stream/{themeItemId}</c>).
    /// </summary>
    ThemeControlStreamRead = 26
}

/// <summary>
/// Classification result produced by <see cref="SharePlayRequestClassifier"/>.
/// </summary>
public sealed record SharePlayRequestClassification(
    SharePlayRequestCategory Category,
    Guid? ItemId = null,
    Guid? RouteUserId = null,
    IReadOnlyList<Guid>? ItemIds = null,
    Guid? QueryUserId = null,
    Guid? ParentId = null,
    Guid? SeasonId = null,
    int? SeasonNumber = null,
    bool AllowInBrowseMode = false,
    bool IsPrimaryPlayback = false);

/// <summary>
/// Pure path, method, and query classifier for SharePlay middleware.
/// </summary>
public static partial class SharePlayRequestClassifier
{
    /// <summary>
    /// Normalizes a request path by stripping any configured Jellyfin BaseUrl prefix and collapsing slashes.
    /// </summary>
    public static string NormalizePath(string? rawPath, string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return "/";
        }

        var path = MultiSlashRegex().Replace(rawPath.Trim(), "/");
        if (!path.StartsWith('/'))
        {
            path = "/" + path;
        }

        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            var normalizedBase = "/" + baseUrl.Trim().Trim('/');
            if (normalizedBase.Length > 1)
            {
                if (path.Equals(normalizedBase, StringComparison.OrdinalIgnoreCase))
                {
                    return "/";
                }

                if (path.StartsWith(normalizedBase + "/", StringComparison.OrdinalIgnoreCase))
                {
                    path = path[normalizedBase.Length..];
                }
            }
        }

        return path;
    }

    /// <summary>
    /// Classifies an incoming HTTP request.
    /// </summary>
    public static SharePlayRequestClassification Classify(
        string method,
        string? rawPath,
        IQueryCollection? query = null,
        string? baseUrl = null)
    {
        var path = NormalizePath(rawPath, baseUrl);
        var upperMethod = (method ?? "GET").ToUpperInvariant();
        var isReadMethod = upperMethod is "GET" or "HEAD";

        // 1. Web index HTML
        if (upperMethod == "GET" && IsWebIndexPath(path))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.WebIndexHtml);
        }

        // 2. Plugin's own routes
        if (path.StartsWith("/SharePlay/", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/SharePlay", StringComparison.OrdinalIgnoreCase))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.SharePlayPluginRoute);
        }

        // 3. Explicit raw file / download endpoints are ALWAYS forbidden
        if (DownloadRouteRegex().IsMatch(path))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.Forbidden);
        }

        // 4. Playback lifecycle & transcode management
        if (upperMethod == "POST" && path.Equals("/Sessions/Playing/Ping", StringComparison.OrdinalIgnoreCase))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.PlaybackPing);
        }

        if (upperMethod == "POST"
            && (path.Equals("/Sessions/Playing", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/Sessions/Playing/Progress", StringComparison.OrdinalIgnoreCase)
                || LegacyPlayingItemRegex().IsMatch(path)))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.PlaybackStartOrProgress);
        }

        if ((upperMethod == "POST" && path.Equals("/Sessions/Playing/Stopped", StringComparison.OrdinalIgnoreCase))
            || (upperMethod == "DELETE" && LegacyPlayingItemStopRegex().IsMatch(path)))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.PlaybackStopped);
        }

        if (upperMethod == "DELETE" && path.Equals("/Videos/ActiveEncodings", StringComparison.OrdinalIgnoreCase))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.ActiveEncodingsDelete);
        }

        // 5. Harmless client telemetry / preference / session writes -> 204 NoContent
        if (IsSafeNoOpWrite(upperMethod, path))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.SafeNoOpWrite);
        }

        // 6. PlaybackInfo (GET or POST) -> strictly scoped to AllowedItemId
        if (upperMethod is "GET" or "POST")
        {
            var playbackInfoMatch = PlaybackInfoRouteRegex().Match(path);
            if (playbackInfoMatch.Success)
            {
                return new SharePlayRequestClassification(
                    SharePlayRequestCategory.ItemPlaybackOrStream,
                    ItemId: TryParseGuid(playbackInfoMatch.Groups["id"].Value),
                    IsPrimaryPlayback: true);
            }
        }

        // 7. System Ping supports POST as well as GET
        if (upperMethod == "POST" && path.Equals("/System/Ping", StringComparison.OrdinalIgnoreCase))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.SystemBootstrapRead);
        }

        // 7b. Native authentication & Quick Connect initiation/polling (never /QuickConnect/Authorize)
        if (IsAuthenticationFlowRequest(upperMethod, path))
        {
            return new SharePlayRequestClassification(
                SharePlayRequestCategory.AuthenticationFlow,
                AllowInBrowseMode: true);
        }

        // 7c. Non-video media playback routes (Audio streams, LiveStreams, LiveTV) are ALWAYS forbidden,
        //     tagged as primary playback so the client can surface a friendly prompt when browsing.
        if (IsForbiddenPrimaryPlaybackRoute(upperMethod, path))
        {
            return new SharePlayRequestClassification(
                SharePlayRequestCategory.Forbidden,
                IsPrimaryPlayback: true);
        }

        // From here on, only GET/HEAD requests may be allowed.
        if (!isReadMethod)
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.Forbidden);
        }

        // 8. System, Branding, Localization, Fonts, BitrateTest
        if (IsSystemBootstrapPath(path))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.SystemBootstrapRead);
        }

        // 8b. Sanitized encoding subtitle configuration required by Jellyfin Web ASS/SSA renderer
        if (path.Equals("/System/Configuration/encoding", StringComparison.OrdinalIgnoreCase))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.EncodingSubtitleConfigRead);
        }

        // 8c. Theme Control plugin read-only assets, config, and scoped theme discovery/streaming
        if (path.Equals("/ThemeControl/client.js", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/ThemeControl/client.css", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/ThemeControl/Config", StringComparison.OrdinalIgnoreCase))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.SystemBootstrapRead);
        }

        var themeControlItemsMatch = ThemeControlItemThemesRouteRegex().Match(path);
        if (themeControlItemsMatch.Success)
        {
            return new SharePlayRequestClassification(
                SharePlayRequestCategory.ThemeControlItemThemesRead,
                ItemId: TryParseGuid(themeControlItemsMatch.Groups["id"].Value),
                AllowInBrowseMode: true);
        }

        var themeControlStreamMatch = ThemeControlStreamRouteRegex().Match(path);
        if (themeControlStreamMatch.Success)
        {
            return new SharePlayRequestClassification(
                SharePlayRequestCategory.ThemeControlStreamRead,
                ItemId: TryParseGuid(themeControlStreamMatch.Groups["id"].Value),
                AllowInBrowseMode: true);
        }

        // 9. Self user profile and user avatar
        if (path.Equals("/Users/Me", StringComparison.OrdinalIgnoreCase))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.SelfUserRead);
        }

        var userProfileMatch = SingleUserRouteRegex().Match(path);
        if (userProfileMatch.Success)
        {
            var uid = TryParseGuid(userProfileMatch.Groups["uid"].Value);
            if (uid.HasValue)
            {
                return new SharePlayRequestClassification(SharePlayRequestCategory.SelfUserRead, RouteUserId: uid);
            }
        }

        if (path.Equals("/UserImage", StringComparison.OrdinalIgnoreCase))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.SelfUserImageRead);
        }

        var userImageMatch = UserImageRouteRegex().Match(path);
        if (userImageMatch.Success)
        {
            return new SharePlayRequestClassification(
                SharePlayRequestCategory.SelfUserImageRead,
                RouteUserId: TryParseGuid(userImageMatch.Groups["uid"].Value));
        }

        // 10. DisplayPreferences read
        if (path.StartsWith("/DisplayPreferences/", StringComparison.OrdinalIgnoreCase))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.DisplayPreferencesRead);
        }

        // 11. Video streaming, HLS, subtitles, attachments, trickplay, additional parts, media segments
        var videoPlaybackMatch = VideoPlaybackRouteRegex().Match(path);
        if (videoPlaybackMatch.Success)
        {
            return new SharePlayRequestClassification(
                SharePlayRequestCategory.ItemPlaybackOrStream,
                ItemId: TryParseGuid(videoPlaybackMatch.Groups["id"].Value),
                IsPrimaryPlayback: PrimaryVideoStreamRouteRegex().IsMatch(path));
        }

        var mediaSegmentsMatch = MediaSegmentsRouteRegex().Match(path);
        if (mediaSegmentsMatch.Success)
        {
            return new SharePlayRequestClassification(
                SharePlayRequestCategory.ItemPlaybackOrStream,
                TryParseGuid(mediaSegmentsMatch.Groups["id"].Value));
        }

        // 12. Item images -> scoped to AllowedImageItemIds in strict mode; allowed in browse mode
        var itemImageMatch = ItemImageRouteRegex().Match(path);
        if (itemImageMatch.Success)
        {
            return new SharePlayRequestClassification(
                SharePlayRequestCategory.ItemImageRead,
                TryParseGuid(itemImageMatch.Groups["id"].Value),
                AllowInBrowseMode: true);
        }

        // 12b. Named entity images (Artists, Genres, MusicGenres, Persons, Studios) -> browse mode only
        if (NamedEntityImageRouteRegex().IsMatch(path))
        {
            return new SharePlayRequestClassification(
                SharePlayRequestCategory.BrowseCatalogRead,
                AllowInBrowseMode: true);
        }

        // 13. Theme media -> always empty AllThemeMediaResult (avoids auto-playing theme audio)
        if (ThemeMediaRouteRegex().IsMatch(path))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.EmptyThemeMediaResult);
        }

        // 14. Array-typed extras / latest / trailers / recommendations -> [] in strict mode, real data in browse mode
        var emptyArrayMatch = EmptyArrayRouteRegex().Match(path);
        if (emptyArrayMatch.Success)
        {
            if (!TryExtractOptionalRouteGuid(emptyArrayMatch, "uid", out var arrayRouteUserId)
                || !TryExtractOptionalQueryGuid(query, "userId", out var arrayQueryUserId))
            {
                return new SharePlayRequestClassification(SharePlayRequestCategory.Forbidden);
            }

            return new SharePlayRequestClassification(
                SharePlayRequestCategory.EmptyArrayResult,
                RouteUserId: arrayRouteUserId,
                QueryUserId: arrayQueryUserId,
                AllowInBrowseMode: true);
        }

        // 15. TV Show endpoints (Seasons, Episodes, NextUp) -> evaluated strictly against Series/Season scope
        var showSeasonsMatch = ShowSeasonsRouteRegex().Match(path);
        if (showSeasonsMatch.Success)
        {
            var seriesId = TryParseGuid(showSeasonsMatch.Groups["id"].Value);
            if (!TryExtractOptionalQueryGuid(query, "userId", out var queryUserId))
            {
                return new SharePlayRequestClassification(SharePlayRequestCategory.Forbidden);
            }

            return seriesId.HasValue
                ? new SharePlayRequestClassification(
                    SharePlayRequestCategory.ShowSeasonsRead,
                    ItemId: seriesId,
                    QueryUserId: queryUserId)
                : new SharePlayRequestClassification(SharePlayRequestCategory.Forbidden);
        }

        var showEpisodesMatch = ShowEpisodesRouteRegex().Match(path);
        if (showEpisodesMatch.Success)
        {
            var seriesId = TryParseGuid(showEpisodesMatch.Groups["id"].Value);
            if (!seriesId.HasValue
                || !TryExtractOptionalQueryGuid(query, "userId", out var queryUserId)
                || !TryExtractOptionalQueryGuid(query, "seasonId", out var seasonId))
            {
                return new SharePlayRequestClassification(SharePlayRequestCategory.Forbidden);
            }

            if (!TryExtractOptionalQueryInt(query, "season", out var seasonNumber))
            {
                return new SharePlayRequestClassification(SharePlayRequestCategory.Forbidden);
            }

            return new SharePlayRequestClassification(
                SharePlayRequestCategory.ShowEpisodesRead,
                ItemId: seriesId,
                QueryUserId: queryUserId,
                SeasonId: seasonId,
                SeasonNumber: seasonNumber);
        }

        if (ShowNextUpRouteRegex().IsMatch(path))
        {
            if (!TryExtractOptionalQueryGuid(query, "userId", out var queryUserId)
                || !TryExtractOptionalQueryGuid(query, "seriesId", out var seriesId)
                || !TryExtractOptionalQueryGuid(query, "parentId", out var parentId))
            {
                return new SharePlayRequestClassification(SharePlayRequestCategory.EmptyQueryResult);
            }

            return new SharePlayRequestClassification(
                SharePlayRequestCategory.ShowNextUpRead,
                ItemId: seriesId,
                QueryUserId: queryUserId,
                ParentId: parentId);
        }

        // 16. QueryResult-typed endpoints that stay empty even in browse mode (theme songs/videos, intros, resume)
        if (AlwaysEmptyQueryResultRouteRegex().IsMatch(path))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.EmptyQueryResult);
        }

        // 16b. QueryResult-typed views / similar / filters / genres / studios / persons / artists
        //      -> empty QueryResult in strict mode, real read-only browse in browse mode
        var browseEmptyQueryMatch = BrowseCapableEmptyQueryResultRouteRegex().Match(path);
        if (browseEmptyQueryMatch.Success)
        {
            if (!TryExtractOptionalRouteGuid(browseEmptyQueryMatch, "uid", out var viewRouteUserId)
                || !TryExtractOptionalQueryGuid(query, "userId", out var viewQueryUserId))
            {
                return new SharePlayRequestClassification(SharePlayRequestCategory.Forbidden);
            }

            return new SharePlayRequestClassification(
                SharePlayRequestCategory.EmptyQueryResult,
                RouteUserId: viewRouteUserId,
                QueryUserId: viewQueryUserId,
                AllowInBrowseMode: true);
        }

        // 16c. Additional read-only catalog/search/entity/playlist-items routes (browse mode only; 403 in strict mode)
        var browseCatalogMatch = BrowseCatalogRouteRegex().Match(path);
        if (browseCatalogMatch.Success)
        {
            if (!TryExtractOptionalRouteGuid(browseCatalogMatch, "uid", out var catRouteUserId)
                || !TryExtractOptionalQueryGuid(query, "userId", out var catQueryUserId))
            {
                return new SharePlayRequestClassification(SharePlayRequestCategory.Forbidden);
            }

            return new SharePlayRequestClassification(
                SharePlayRequestCategory.BrowseCatalogRead,
                RouteUserId: catRouteUserId,
                QueryUserId: catQueryUserId,
                AllowInBrowseMode: true);
        }

        // 17. Generic /Items or /Users/{uid}/Items list:
        //     - In strict mode: reject search queries or BoxSet/Playlist overrides (degrade to empty QueryResult),
        //       allow Ids=... as ItemMetadataRead, and allow ParentId=... as ItemChildrenRead for authorized containers.
        //     - In browse mode: allow all read-only /Items queries for the SharePlay user.
        var itemsCollectionMatch = ItemsCollectionRouteRegex().Match(path);
        if (itemsCollectionMatch.Success)
        {
            if (!TryExtractOptionalRouteGuid(itemsCollectionMatch, "uid", out var routeUserId)
                || !TryExtractOptionalQueryGuid(query, "userId", out var queryUserId))
            {
                return new SharePlayRequestClassification(SharePlayRequestCategory.Forbidden);
            }

            if (HasNonEmptyQueryValue(query, "searchTerm"))
            {
                return new SharePlayRequestClassification(
                    SharePlayRequestCategory.EmptyQueryResult,
                    RouteUserId: routeUserId,
                    QueryUserId: queryUserId,
                    AllowInBrowseMode: true);
            }

            if (TryGetQueryValue(query, "Ids", out var rawIds) && !string.IsNullOrWhiteSpace(rawIds))
            {
                if (HasBoxSetOrPlaylistIncludeItemType(query))
                {
                    return new SharePlayRequestClassification(
                        SharePlayRequestCategory.EmptyQueryResult,
                        RouteUserId: routeUserId,
                        QueryUserId: queryUserId,
                        AllowInBrowseMode: true);
                }

                var parsedIds = TryParseGuidList(rawIds);
                if (parsedIds is null || parsedIds.Count == 0)
                {
                    return new SharePlayRequestClassification(SharePlayRequestCategory.EmptyQueryResult);
                }

                if (!TryExtractOptionalQueryGuid(query, "parentId", out var parentIdWithIds))
                {
                    return new SharePlayRequestClassification(SharePlayRequestCategory.Forbidden);
                }

                return new SharePlayRequestClassification(
                    SharePlayRequestCategory.ItemMetadataRead,
                    ItemId: parsedIds.Count == 1 ? parsedIds[0] : null,
                    RouteUserId: routeUserId,
                    ItemIds: parsedIds,
                    QueryUserId: queryUserId,
                    ParentId: parentIdWithIds,
                    AllowInBrowseMode: true);
            }

            if (TryGetQueryValue(query, "ParentId", out var rawParentId) && !string.IsNullOrWhiteSpace(rawParentId))
            {
                if (HasDisallowedChildrenIncludeItemTypes(query))
                {
                    return new SharePlayRequestClassification(
                        SharePlayRequestCategory.EmptyQueryResult,
                        RouteUserId: routeUserId,
                        QueryUserId: queryUserId,
                        AllowInBrowseMode: true);
                }

                var parentId = TryParseGuid(rawParentId);
                if (parentId.HasValue)
                {
                    return new SharePlayRequestClassification(
                        SharePlayRequestCategory.ItemChildrenRead,
                        ItemId: parentId,
                        RouteUserId: routeUserId,
                        QueryUserId: queryUserId,
                        ParentId: parentId,
                        AllowInBrowseMode: true);
                }
            }

            return new SharePlayRequestClassification(
                SharePlayRequestCategory.EmptyQueryResult,
                RouteUserId: routeUserId,
                QueryUserId: queryUserId,
                AllowInBrowseMode: true);
        }

        // 18. Single item metadata read: /Items/{id} or /Users/{uid}/Items/{id}
        var singleItemMatch = SingleItemRouteRegex().Match(path);
        if (singleItemMatch.Success)
        {
            var itemId = TryParseGuid(singleItemMatch.Groups["id"].Value);
            if (!TryExtractOptionalRouteGuid(singleItemMatch, "uid", out var routeUserId)
                || !TryExtractOptionalQueryGuid(query, "userId", out var queryUserId))
            {
                return new SharePlayRequestClassification(SharePlayRequestCategory.Forbidden);
            }

            if (itemId.HasValue)
            {
                return new SharePlayRequestClassification(
                    SharePlayRequestCategory.ItemMetadataRead,
                    ItemId: itemId,
                    RouteUserId: routeUserId,
                    QueryUserId: queryUserId,
                    AllowInBrowseMode: true);
            }
        }

        return new SharePlayRequestClassification(SharePlayRequestCategory.Forbidden);
    }

    private static bool IsWebIndexPath(string path)
    {
        return path.Equals("/web", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/web/", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/web/index.html", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAuthenticationFlowRequest(string upperMethod, string path)
    {
        if (upperMethod is "GET" or "HEAD")
        {
            return path.Equals("/Users/Public", StringComparison.OrdinalIgnoreCase)
                   || path.Equals("/QuickConnect/Connect", StringComparison.OrdinalIgnoreCase);
        }

        if (upperMethod == "POST")
        {
            return path.Equals("/Users/AuthenticateByName", StringComparison.OrdinalIgnoreCase)
                   || path.Equals("/Users/AuthenticateWithQuickConnect", StringComparison.OrdinalIgnoreCase)
                   || path.Equals("/Users/ForgotPassword", StringComparison.OrdinalIgnoreCase)
                   || path.Equals("/Users/ForgotPassword/Pin", StringComparison.OrdinalIgnoreCase)
                   || path.Equals("/QuickConnect/Initiate", StringComparison.OrdinalIgnoreCase)
                   || LegacyUserAuthRegex().IsMatch(path);
        }

        return false;
    }

    private static bool IsForbiddenPrimaryPlaybackRoute(string upperMethod, string path)
    {
        if (upperMethod is "GET" or "HEAD")
        {
            return AudioStreamRouteRegex().IsMatch(path)
                   || LiveTvStreamRouteRegex().IsMatch(path);
        }

        return upperMethod == "POST" && LiveStreamLifecycleRouteRegex().IsMatch(path);
    }

    private static bool TryExtractOptionalRouteGuid(Match match, string groupName, out Guid? parsed)
    {
        parsed = null;
        var group = match.Groups[groupName];
        if (!group.Success || string.IsNullOrWhiteSpace(group.Value))
        {
            return true;
        }

        var guid = TryParseGuid(group.Value);
        if (!guid.HasValue)
        {
            return false;
        }

        parsed = guid;
        return true;
    }

    private static bool IsSafeNoOpWrite(string upperMethod, string path)
    {
        if (upperMethod != "POST")
        {
            return false;
        }

        return path.StartsWith("/DisplayPreferences/", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/Sessions/Capabilities", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/Sessions/Capabilities/Full", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/Sessions/Viewing", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/Sessions/Logout", StringComparison.OrdinalIgnoreCase)
               || path.StartsWith("/ClientLog/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSystemBootstrapPath(string path)
    {
        return path.Equals("/System/Info", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/System/Info/Public", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/System/Ping", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/System/Endpoint", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/Branding/Configuration", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/Branding/Css", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/Branding/Css.css", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/Branding/Splashscreen", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/QuickConnect/Enabled", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/Playback/BitrateTest", StringComparison.OrdinalIgnoreCase)
               || path.StartsWith("/Localization/", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/FallbackFont/Fonts", StringComparison.OrdinalIgnoreCase)
               || path.StartsWith("/FallbackFont/Fonts/", StringComparison.OrdinalIgnoreCase);
    }

    private const int MaxBatchIdsCount = 200;

    private static bool TryGetQueryValue(IQueryCollection? query, string key, out string value)
    {
        value = string.Empty;
        if (query is null || query.Count == 0)
        {
            return false;
        }

        if (query.TryGetValue(key, out var direct))
        {
            value = direct.ToString().Trim();
            return true;
        }

        foreach (var kvp in query)
        {
            if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = kvp.Value.ToString().Trim();
                return true;
            }
        }

        return false;
    }

    private static bool HasNonEmptyQueryValue(IQueryCollection? query, string key)
    {
        return TryGetQueryValue(query, key, out var value) && !string.IsNullOrWhiteSpace(value);
    }

    private static bool TryExtractOptionalQueryGuid(IQueryCollection? query, string key, out Guid? parsed)
    {
        parsed = null;
        if (!TryGetQueryValue(query, key, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var guid = TryParseGuid(raw);
        if (!guid.HasValue)
        {
            return false;
        }

        parsed = guid;
        return true;
    }

    private static bool TryExtractOptionalQueryInt(IQueryCollection? query, string key, out int? parsed)
    {
        parsed = null;
        if (!TryGetQueryValue(query, key, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (!int.TryParse(raw, out var value))
        {
            return false;
        }

        parsed = value;
        return true;
    }

    private static IReadOnlyList<Guid>? TryParseGuidList(string raw)
    {
        var parts = raw.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts.Length > MaxBatchIdsCount)
        {
            return null;
        }

        var result = new List<Guid>(parts.Length);
        foreach (var part in parts)
        {
            var guid = TryParseGuid(part);
            if (!guid.HasValue)
            {
                return null;
            }

            result.Add(guid.Value);
        }

        return result;
    }

    private static bool HasBoxSetOrPlaylistIncludeItemType(IQueryCollection? query)
    {
        if (!TryGetQueryValue(query, "IncludeItemTypes", out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Equals("BoxSet", StringComparison.OrdinalIgnoreCase)
                || part.Equals("Playlist", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasDisallowedChildrenIncludeItemTypes(IQueryCollection? query)
    {
        if (!TryGetQueryValue(query, "IncludeItemTypes", out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var allowed = part.Equals("Series", StringComparison.OrdinalIgnoreCase)
                          || part.Equals("Season", StringComparison.OrdinalIgnoreCase)
                          || part.Equals("Episode", StringComparison.OrdinalIgnoreCase)
                          || part.Equals("Video", StringComparison.OrdinalIgnoreCase);
            if (!allowed)
            {
                return true;
            }
        }

        return false;
    }

    private static Guid? TryParseGuid(string? value)
    {
        return Guid.TryParse(value, out var parsed) && parsed != Guid.Empty ? parsed : null;
    }

    [GeneratedRegex("/{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex MultiSlashRegex();

    [GeneratedRegex(@"^/Items/[^/]+/(?:File|Download)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DownloadRouteRegex();

    [GeneratedRegex(@"^/Items/(?<id>[^/]+)/PlaybackInfo/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlaybackInfoRouteRegex();

    [GeneratedRegex(@"^/(?:Users/[^/]+/)?PlayingItems/[^/]+(?:/Progress)?/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LegacyPlayingItemRegex();

    [GeneratedRegex(@"^/(?:Users/[^/]+/)?PlayingItems/[^/]+/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LegacyPlayingItemStopRegex();

    [GeneratedRegex(@"^/Users/(?<uid>[^/]+)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SingleUserRouteRegex();

    [GeneratedRegex(@"^/Users/(?<uid>[^/]+)/Images(?:/.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UserImageRouteRegex();

    [GeneratedRegex(
        @"^/Videos/(?<id>[^/]+)/(?:stream(?:\.[^/]+)?|master\.m3u8|main\.m3u8|live\.m3u8|hls1?/[^/]+/.*|[^/]+/Subtitles/.*|[^/]+/Attachments/.*|Trickplay/.*|AdditionalParts)/?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VideoPlaybackRouteRegex();

    [GeneratedRegex(
        @"^/Videos/[^/]+/(?:stream(?:\.[^/]+)?|master\.m3u8|main\.m3u8|live\.m3u8|hls1?/[^/]+/.*)/?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PrimaryVideoStreamRouteRegex();

    [GeneratedRegex(
        @"^/Audio/[^/]+/(?:stream(?:\.[^/]+)?|universal(?:\.[^/]+)?|master\.m3u8|main\.m3u8|hls1?/[^/]+/.*)/?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AudioStreamRouteRegex();

    [GeneratedRegex(@"^/LiveStreams/(?:Open|Close)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LiveStreamLifecycleRouteRegex();

    [GeneratedRegex(@"^/LiveTv/(?:LiveStreamFiles/.+|LiveRecordings/[^/]+/stream)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LiveTvStreamRouteRegex();

    [GeneratedRegex(@"^/Users/[^/]+/Authenticate/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LegacyUserAuthRegex();

    [GeneratedRegex(@"^/MediaSegments/(?<id>[^/]+)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MediaSegmentsRouteRegex();

    [GeneratedRegex(@"^/Items/(?<id>[^/]+)/Images(?:/.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ItemImageRouteRegex();

    [GeneratedRegex(@"^/(?:Artists|Genres|MusicGenres|Persons|Studios)/[^/]+/Images(?:/.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NamedEntityImageRouteRegex();

    [GeneratedRegex(@"^/Items/[^/]+/ThemeMedia/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ThemeMediaRouteRegex();

    [GeneratedRegex(
        @"^/(?:(?:Users/(?<uid>[^/]+)/)?Items/(?:Latest|[^/]+/(?:LocalTrailers|SpecialFeatures))|Movies/Recommendations)/?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmptyArrayRouteRegex();

    [GeneratedRegex(@"^/Shows/(?<id>[^/]+)/Seasons/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShowSeasonsRouteRegex();

    [GeneratedRegex(@"^/Shows/(?<id>[^/]+)/Episodes/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShowEpisodesRouteRegex();

    [GeneratedRegex(@"^/Shows/NextUp/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShowNextUpRouteRegex();

    [GeneratedRegex(
        @"^/(?:(?:Users/[^/]+/)?Items/[^/]+/(?:Intros|ThemeSongs|ThemeVideos)|(?:UserItems|Users/[^/]+/Items)/Resume)/?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AlwaysEmptyQueryResultRouteRegex();

    [GeneratedRegex(
        @"^/(?:UserViews(?:/GroupingOptions)?|Users/(?<uid>[^/]+)/Views|(?:Users/(?<uid>[^/]+)/)?Items/[^/]+/Similar|Shows/Upcoming|Items/Filters2?|Genres|Studios|Persons|MusicGenres|Artists)/?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BrowseCapableEmptyQueryResultRouteRegex();

    [GeneratedRegex(
        @"^/(?:Users/(?<uid>[^/]+)/GroupingOptions|(?:Users/(?<uid>[^/]+)/)?Items/Root|Items/Counts|Items/Suggestions|Users/(?<uid>[^/]+)/Suggestions|(?:Movies|Shows|Albums|Artists|Trailers)/[^/]+/Similar|Items/[^/]+/(?:Ancestors|Collections)|Search/Hints|Trailers|(?:Genres|Studios|Persons|MusicGenres)/[^/]+|Years(?:/[^/]+)?|Artists/(?:AlbumArtists|[^/]+)|Playlists/[^/]+(?:/Items)?|(?:UserItems|Users/(?<uid>[^/]+)/Items)/[^/]+/UserData)/?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BrowseCatalogRouteRegex();

    [GeneratedRegex(@"^/(?:Users/(?<uid>[^/]+)/)?Items/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ItemsCollectionRouteRegex();

    [GeneratedRegex(@"^/(?:Users/(?<uid>[^/]+)/)?Items/(?<id>[^/]+)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SingleItemRouteRegex();

    [GeneratedRegex(@"^/ThemeControl/Items/(?<id>[^/]+)/Themes/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ThemeControlItemThemesRouteRegex();

    [GeneratedRegex(@"^/ThemeControl/Stream/(?<id>[^/]+)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ThemeControlStreamRouteRegex();
}
