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
    /// Strictly restricted to <c>grant.AllowedItemId</c>.
    /// </summary>
    ItemPlaybackOrStream = 11,

    /// <summary>
    /// Read-only item metadata (<c>GET /Items/{id}</c> or <c>GET /Users/{uid}/Items/{id}</c>).
    /// Restricted to <c>grant.AllowedMetadataItemIds</c>.
    /// </summary>
    ItemMetadataRead = 12,

    /// <summary>
    /// Read-only item image (<c>GET/HEAD /Items/{id}/Images*</c>).
    /// Restricted to <c>grant.AllowedImageItemIds</c>.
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
    EmptyThemeMediaResult = 17
}

/// <summary>
/// Classification result produced by <see cref="SharePlayRequestClassifier"/>.
/// </summary>
public sealed record SharePlayRequestClassification(
    SharePlayRequestCategory Category,
    Guid? ItemId = null,
    Guid? RouteUserId = null);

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
                    TryParseGuid(playbackInfoMatch.Groups["id"].Value));
            }
        }

        // 7. System Ping supports POST as well as GET
        if (upperMethod == "POST" && path.Equals("/System/Ping", StringComparison.OrdinalIgnoreCase))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.SystemBootstrapRead);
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
                TryParseGuid(videoPlaybackMatch.Groups["id"].Value));
        }

        var mediaSegmentsMatch = MediaSegmentsRouteRegex().Match(path);
        if (mediaSegmentsMatch.Success)
        {
            return new SharePlayRequestClassification(
                SharePlayRequestCategory.ItemPlaybackOrStream,
                TryParseGuid(mediaSegmentsMatch.Groups["id"].Value));
        }

        // 12. Item images -> scoped to AllowedImageItemIds
        var itemImageMatch = ItemImageRouteRegex().Match(path);
        if (itemImageMatch.Success)
        {
            return new SharePlayRequestClassification(
                SharePlayRequestCategory.ItemImageRead,
                TryParseGuid(itemImageMatch.Groups["id"].Value));
        }

        // 13. Theme media -> empty AllThemeMediaResult
        if (ThemeMediaRouteRegex().IsMatch(path))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.EmptyThemeMediaResult);
        }

        // 14. Array-typed extras / latest / trailers / recommendations -> []
        if (EmptyArrayRouteRegex().IsMatch(path))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.EmptyArrayResult);
        }

        // 15. QueryResult-typed collections / similar / views / episodes / seasons / next up / resume -> empty QueryResult
        if (EmptyQueryResultRouteRegex().IsMatch(path))
        {
            return new SharePlayRequestClassification(SharePlayRequestCategory.EmptyQueryResult);
        }

        // 16. Generic /Items or /Users/{uid}/Items list: allow ONLY if Ids query specifies a single GUID
        var itemsCollectionMatch = ItemsCollectionRouteRegex().Match(path);
        if (itemsCollectionMatch.Success)
        {
            var routeUserId = TryParseGuid(itemsCollectionMatch.Groups["uid"].Value);
            var singleRequestedId = TryExtractSingleIdsQueryGuid(query);
            if (singleRequestedId.HasValue)
            {
                return new SharePlayRequestClassification(
                    SharePlayRequestCategory.ItemMetadataRead,
                    ItemId: singleRequestedId,
                    RouteUserId: routeUserId);
            }

            return new SharePlayRequestClassification(SharePlayRequestCategory.EmptyQueryResult);
        }

        // 17. Single item metadata read: /Items/{id} or /Users/{uid}/Items/{id}
        var singleItemMatch = SingleItemRouteRegex().Match(path);
        if (singleItemMatch.Success)
        {
            var itemId = TryParseGuid(singleItemMatch.Groups["id"].Value);
            var routeUserId = TryParseGuid(singleItemMatch.Groups["uid"].Value);
            if (itemId.HasValue)
            {
                return new SharePlayRequestClassification(
                    SharePlayRequestCategory.ItemMetadataRead,
                    ItemId: itemId,
                    RouteUserId: routeUserId);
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

    private static Guid? TryExtractSingleIdsQueryGuid(IQueryCollection? query)
    {
        if (query is null)
        {
            return null;
        }

        if (!query.TryGetValue("Ids", out var values) && !query.TryGetValue("ids", out values))
        {
            return null;
        }

        var raw = values.ToString().Trim();
        if (string.IsNullOrEmpty(raw) || raw.Contains(',', StringComparison.Ordinal))
        {
            return null;
        }

        return TryParseGuid(raw);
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

    [GeneratedRegex(@"^/MediaSegments/(?<id>[^/]+)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MediaSegmentsRouteRegex();

    [GeneratedRegex(@"^/Items/(?<id>[^/]+)/Images(?:/.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ItemImageRouteRegex();

    [GeneratedRegex(@"^/Items/[^/]+/ThemeMedia/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ThemeMediaRouteRegex();

    [GeneratedRegex(
        @"^/(?:(?:Users/[^/]+/)?Items/(?:Latest|[^/]+/(?:LocalTrailers|SpecialFeatures))|Movies/Recommendations)/?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmptyArrayRouteRegex();

    [GeneratedRegex(
        @"^/(?:UserViews(?:/GroupingOptions)?|Users/[^/]+/Views|(?:Users/[^/]+/)?Items/[^/]+/(?:Similar|Intros|ThemeSongs|ThemeVideos)|(?:UserItems|Users/[^/]+/Items)/Resume|Shows/(?:NextUp|[^/]+/(?:Episodes|Seasons))|Items/Filters2?|Genres|Studios|Persons|MusicGenres|Artists)/?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmptyQueryResultRouteRegex();

    [GeneratedRegex(@"^/(?:Users/(?<uid>[^/]+)/)?Items/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ItemsCollectionRouteRegex();

    [GeneratedRegex(@"^/(?:Users/(?<uid>[^/]+)/)?Items/(?<id>[^/]+)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SingleItemRouteRegex();
}
