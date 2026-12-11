using System.Text.Json;
using Jellyfin.Plugin.SharePlay.Configuration;
using Jellyfin.Plugin.SharePlay.Models;
using Jellyfin.Plugin.SharePlay.Services;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SharePlay.Middleware;

/// <summary>
/// Enforces strict single-item, time-limited, default-deny isolation for all requests authenticated
/// as the managed SharePlay account or carrying any SharePlay grant token.
/// </summary>
public sealed class SharePlayAccessGuardMiddleware
{
    /// <summary>
    /// Response header set when a SharePlay token has expired or been revoked.
    /// </summary>
    public const string ExpiredHeader = "X-Jellyfin-SharePlay-Expired";

    /// <summary>
    /// Response header set when a SharePlay grant attempts to access a forbidden route or item.
    /// </summary>
    public const string BlockedHeader = "X-Jellyfin-SharePlay-Blocked";

    /// <summary>
    /// Response header additionally set when a SharePlay grant attempts to play or stream an item outside its authorized scope.
    /// </summary>
    public const string PlaybackBlockedHeader = "X-Jellyfin-SharePlay-Playback-Blocked";

    private const string EmptyQueryResultJson = "{\"Items\":[],\"TotalRecordCount\":0,\"StartIndex\":0}";
    private const string EmptyArrayJson = "[]";
    private const string EmptyThemeMediaJson =
        "{\"ThemeVideosResult\":{\"Items\":[],\"TotalRecordCount\":0,\"StartIndex\":0},"
        + "\"ThemeSongsResult\":{\"Items\":[],\"TotalRecordCount\":0,\"StartIndex\":0},"
        + "\"SoundtrackSongsResult\":{\"Items\":[],\"TotalRecordCount\":0,\"StartIndex\":0}}";

    private readonly RequestDelegate _next;
    private readonly ILogger<SharePlayAccessGuardMiddleware> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SharePlayAccessGuardMiddleware"/> class.
    /// </summary>
    public SharePlayAccessGuardMiddleware(
        RequestDelegate next,
        ILogger<SharePlayAccessGuardMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    /// <summary>
    /// Evaluates incoming requests and enforces scoped playback and optional read-only browsing isolation for SharePlay sessions.
    /// </summary>
    public async Task InvokeAsync(
        HttpContext context,
        IShareAccountService accountService,
        IShareLinkService linkService,
        ISharePlayConfigurationProvider configProvider,
        IServerConfigurationManager serverConfigurationManager,
        IAuthorizationContext authorizationContext,
        ITranscodeManager transcodeManager,
        ILibraryManager libraryManager)
    {
        var baseUrl = serverConfigurationManager.GetNetworkConfiguration().BaseUrl;
        var classification = SharePlayRequestClassifier.Classify(
            context.Request.Method,
            context.Request.Path.Value,
            context.Request.Query,
            baseUrl);

        // Never interfere with index.html loading or SharePlay's own endpoints (which enforce their own auth).
        if (classification.Category is SharePlayRequestCategory.WebIndexHtml
            or SharePlayRequestCategory.SharePlayPluginRoute)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        AuthorizationInfo authInfo;
        try
        {
            authInfo = await authorizationContext.GetAuthorizationInfo(context).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to resolve authorization info while evaluating SharePlay guard.");
            authInfo = new AuthorizationInfo { IsAuthenticated = false };
        }

        var token = authInfo.Token;
        var isShareUser = authInfo.IsAuthenticated && !authInfo.IsApiKey && accountService.IsShareUser(authInfo.UserId);
        var isKnownShareToken = !string.IsNullOrWhiteSpace(token) && linkService.IsKnownShareToken(token);

        // Non-SharePlay callers (regular users, admins, API keys, GuestVisit, anonymous) pass straight through.
        if (!isShareUser && !isKnownShareToken)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        // Resolve active grant — if disabled, expired, revoked, or unknown, reject immediately.
        var activeContext = linkService.TryResolveActiveGrant(token);
        if (activeContext is null)
        {
            _logger.LogInformation(
                "Rejected expired/invalid SharePlay token on {Method} {Path}",
                context.Request.Method,
                context.Request.Path.Value);
            await WriteJsonErrorAsync(
                context,
                StatusCodes.Status401Unauthorized,
                ExpiredHeader,
                "ShareLinkExpired",
                "此分享連結已過期或已被撤銷。").ConfigureAwait(false);
            return;
        }

        var grant = activeContext.Grant;
        var scope = activeContext.GetEffectiveScope();
        var shareUserId = authInfo.UserId;
        var allowBrowseOtherItems = configProvider.Current.AllowBrowseOtherItems;

        switch (classification.Category)
        {
            case SharePlayRequestCategory.SystemBootstrapRead:
            case SharePlayRequestCategory.DisplayPreferencesRead:
            case SharePlayRequestCategory.PlaybackPing:
                await _next(context).ConfigureAwait(false);
                return;

            case SharePlayRequestCategory.AuthenticationFlow:
                if (allowBrowseOtherItems)
                {
                    await _next(context).ConfigureAwait(false);
                    return;
                }

                break;

            case SharePlayRequestCategory.EncodingSubtitleConfigRead:
                await WriteSanitizedEncodingConfigAsync(context, serverConfigurationManager).ConfigureAwait(false);
                return;

            case SharePlayRequestCategory.SelfUserRead:
            case SharePlayRequestCategory.SelfUserImageRead:
                if (IsUserIdAllowed(classification, shareUserId))
                {
                    await _next(context).ConfigureAwait(false);
                    return;
                }

                break;

            case SharePlayRequestCategory.SafeNoOpWrite:
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;

            case SharePlayRequestCategory.PlaybackStartOrProgress:
                await HandlePlaybackProgressNoOpAsync(context, transcodeManager).ConfigureAwait(false);
                return;

            case SharePlayRequestCategory.PlaybackStopped:
                await HandlePlaybackStoppedNoOpAsync(context, grant.DeviceId, authInfo.DeviceId, transcodeManager).ConfigureAwait(false);
                return;

            case SharePlayRequestCategory.ActiveEncodingsDelete:
                await HandleActiveEncodingsDeleteAsync(context, grant.DeviceId, authInfo.DeviceId, transcodeManager).ConfigureAwait(false);
                return;

            case SharePlayRequestCategory.ItemPlaybackOrStream:
                if (classification.ItemId.HasValue && scope.AllowsPlayback(classification.ItemId.Value))
                {
                    await _next(context).ConfigureAwait(false);
                    return;
                }

                break;

            case SharePlayRequestCategory.ItemMetadataRead:
                if (IsUserIdAllowed(classification, shareUserId))
                {
                    if (allowBrowseOtherItems)
                    {
                        await _next(context).ConfigureAwait(false);
                        return;
                    }

                    var idsToCheck = classification.ItemIds is { Count: > 0 }
                        ? classification.ItemIds
                        : (classification.ItemId.HasValue ? [classification.ItemId.Value] : Array.Empty<Guid>());

                    var parentAllowed = !classification.ParentId.HasValue
                                        || scope.AllowsMetadata(classification.ParentId.Value)
                                        || scope.AllowsBrowseContainer(classification.ParentId.Value);

                    if (idsToCheck.Count > 0 && parentAllowed && idsToCheck.All(scope.AllowsMetadata))
                    {
                        await _next(context).ConfigureAwait(false);
                        return;
                    }
                }

                break;

            case SharePlayRequestCategory.ItemImageRead:
                if (allowBrowseOtherItems
                    || (classification.ItemId.HasValue && scope.AllowsImage(classification.ItemId.Value)))
                {
                    await _next(context).ConfigureAwait(false);
                    return;
                }

                break;

            case SharePlayRequestCategory.ThemeControlItemThemesRead:
                if (allowBrowseOtherItems
                    || (classification.ItemId.HasValue && scope.AllowsMetadata(classification.ItemId.Value)))
                {
                    await _next(context).ConfigureAwait(false);
                    return;
                }

                break;

            case SharePlayRequestCategory.ThemeControlStreamRead:
                if (classification.ItemId.HasValue
                    && IsThemeControlStreamAllowed(classification.ItemId.Value, allowBrowseOtherItems, scope, libraryManager))
                {
                    await _next(context).ConfigureAwait(false);
                    return;
                }

                break;

            case SharePlayRequestCategory.ItemChildrenRead:
                if (allowBrowseOtherItems)
                {
                    if (IsUserIdAllowed(classification, shareUserId))
                    {
                        await _next(context).ConfigureAwait(false);
                        return;
                    }

                    break;
                }

                if (scope.ScopeKind == ShareScopeKind.SingleItem)
                {
                    await WriteRawJsonAsync(context, EmptyQueryResultJson).ConfigureAwait(false);
                    return;
                }

                if (IsUserIdAllowed(classification, shareUserId)
                    && classification.ParentId.HasValue
                    && scope.AllowsBrowseContainer(classification.ParentId.Value))
                {
                    await _next(context).ConfigureAwait(false);
                    return;
                }

                break;

            case SharePlayRequestCategory.ShowSeasonsRead:
                if (allowBrowseOtherItems)
                {
                    if (IsUserIdAllowed(classification, shareUserId))
                    {
                        await _next(context).ConfigureAwait(false);
                        return;
                    }

                    break;
                }

                if (scope.ScopeKind != ShareScopeKind.Series)
                {
                    await WriteRawJsonAsync(context, EmptyQueryResultJson).ConfigureAwait(false);
                    return;
                }

                if (IsUserIdAllowed(classification, shareUserId)
                    && classification.ItemId.HasValue
                    && scope.AllowsShowSeasons(classification.ItemId.Value))
                {
                    await _next(context).ConfigureAwait(false);
                    return;
                }

                break;

            case SharePlayRequestCategory.ShowEpisodesRead:
                if (allowBrowseOtherItems)
                {
                    if (IsUserIdAllowed(classification, shareUserId))
                    {
                        await _next(context).ConfigureAwait(false);
                        return;
                    }

                    break;
                }

                if (scope.ScopeKind == ShareScopeKind.SingleItem)
                {
                    await WriteRawJsonAsync(context, EmptyQueryResultJson).ConfigureAwait(false);
                    return;
                }

                if (IsUserIdAllowed(classification, shareUserId)
                    && classification.ItemId.HasValue
                    && scope.AllowsShowEpisodes(
                        classification.ItemId.Value,
                        classification.SeasonId,
                        classification.SeasonNumber))
                {
                    await _next(context).ConfigureAwait(false);
                    return;
                }

                // If Jellyfin Web issues a generic same-series episodes lookup without a season filter under a Season grant,
                // degrade cleanly to an empty QueryResult rather than breaking the UI with a 403.
                if (scope.ScopeKind == ShareScopeKind.Season
                    && IsUserIdAllowed(classification, shareUserId)
                    && classification.ItemId.HasValue
                    && scope.SeriesId.HasValue
                    && classification.ItemId.Value == scope.SeriesId.Value
                    && !classification.SeasonId.HasValue
                    && !classification.SeasonNumber.HasValue)
                {
                    await WriteRawJsonAsync(context, EmptyQueryResultJson).ConfigureAwait(false);
                    return;
                }

                break;

            case SharePlayRequestCategory.ShowNextUpRead:
                if (allowBrowseOtherItems)
                {
                    if (IsUserIdAllowed(classification, shareUserId))
                    {
                        await _next(context).ConfigureAwait(false);
                        return;
                    }

                    break;
                }

                if (IsUserIdAllowed(classification, shareUserId)
                    && scope.AllowsShowNextUp(classification.ItemId, classification.ParentId))
                {
                    await _next(context).ConfigureAwait(false);
                    return;
                }

                await WriteRawJsonAsync(context, EmptyQueryResultJson).ConfigureAwait(false);
                return;

            case SharePlayRequestCategory.BrowseCatalogRead:
                if (allowBrowseOtherItems && IsUserIdAllowed(classification, shareUserId))
                {
                    await _next(context).ConfigureAwait(false);
                    return;
                }

                break;

            case SharePlayRequestCategory.EmptyQueryResult:
                if (allowBrowseOtherItems && classification.AllowInBrowseMode)
                {
                    if (IsUserIdAllowed(classification, shareUserId))
                    {
                        await _next(context).ConfigureAwait(false);
                        return;
                    }

                    break;
                }

                await WriteRawJsonAsync(context, EmptyQueryResultJson).ConfigureAwait(false);
                return;

            case SharePlayRequestCategory.EmptyArrayResult:
                if (allowBrowseOtherItems && classification.AllowInBrowseMode)
                {
                    if (IsUserIdAllowed(classification, shareUserId))
                    {
                        await _next(context).ConfigureAwait(false);
                        return;
                    }

                    break;
                }

                await WriteRawJsonAsync(context, EmptyArrayJson).ConfigureAwait(false);
                return;

            case SharePlayRequestCategory.EmptyThemeMediaResult:
                await WriteRawJsonAsync(context, EmptyThemeMediaJson).ConfigureAwait(false);
                return;
        }

        _logger.LogInformation(
            "Blocked SharePlay grant {GrantId} (scope {ScopeKind}, root {AllowedItemId}) from {Method} {Path}",
            grant.GrantId,
            scope.ScopeKind,
            grant.AllowedItemId,
            context.Request.Method,
            context.Request.Path.Value);

        var blockedMessage = scope.ScopeKind switch
        {
            ShareScopeKind.Series => "此分享連結僅授權觀看指定的電視節目。",
            ShareScopeKind.Season => "此分享連結僅授權觀看指定的影集季數。",
            _ => "此分享連結僅授權觀看指定的單一影片。"
        };

        var errorCode = classification.IsPrimaryPlayback
            ? "SharePlaybackScopeForbidden"
            : "ShareScopeForbidden";

        await WriteJsonErrorAsync(
            context,
            StatusCodes.Status403Forbidden,
            BlockedHeader,
            errorCode,
            blockedMessage,
            classification.IsPrimaryPlayback ? PlaybackBlockedHeader : null).ConfigureAwait(false);
    }

    private static bool IsUserIdAllowed(SharePlayRequestClassification classification, Guid shareUserId)
    {
        return (!classification.RouteUserId.HasValue || classification.RouteUserId.Value == shareUserId)
               && (!classification.QueryUserId.HasValue || classification.QueryUserId.Value == shareUserId);
    }

    private async Task HandlePlaybackProgressNoOpAsync(HttpContext context, ITranscodeManager transcodeManager)
    {
        var (playSessionId, isPaused) = await TryExtractPlaySessionInfoAsync(context).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(playSessionId))
        {
            try
            {
                transcodeManager.PingTranscodingJob(playSessionId, isPaused);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Unable to ping transcoding job {PlaySessionId} for SharePlay.", playSessionId);
            }
        }

        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private async Task HandlePlaybackStoppedNoOpAsync(
        HttpContext context,
        string grantDeviceId,
        string? callerDeviceId,
        ITranscodeManager transcodeManager)
    {
        var (playSessionId, _) = await TryExtractPlaySessionInfoAsync(context).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(playSessionId))
        {
            var effectiveDeviceId = !string.IsNullOrWhiteSpace(callerDeviceId) ? callerDeviceId : grantDeviceId;
            try
            {
                await transcodeManager.KillTranscodingJobs(effectiveDeviceId, playSessionId, _ => true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Unable to kill transcoding job {PlaySessionId} for SharePlay device {DeviceId}.", playSessionId, effectiveDeviceId);
            }
        }

        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private async Task HandleActiveEncodingsDeleteAsync(
        HttpContext context,
        string grantDeviceId,
        string? callerDeviceId,
        ITranscodeManager transcodeManager)
    {
        var requestedDeviceId = context.Request.Query["deviceId"].ToString();
        var playSessionId = context.Request.Query["playSessionId"].ToString();
        var hasPlaySessionId = !string.IsNullOrWhiteSpace(playSessionId);

        // Allow killing transcoding jobs owned by THIS grant's device, or (when a 128-bit playSessionId
        // is supplied, as Jellyfin Web does when switching subtitles/burn-in transcoding) matching the
        // authenticated caller's own browser DeviceId. Without a playSessionId, strictly require grantDeviceId.
        var matchesGrantDevice = string.IsNullOrWhiteSpace(requestedDeviceId)
                                 || string.Equals(requestedDeviceId, grantDeviceId, StringComparison.OrdinalIgnoreCase);
        var matchesCallerDeviceWithSession = hasPlaySessionId
                                             && !string.IsNullOrWhiteSpace(callerDeviceId)
                                             && string.Equals(requestedDeviceId, callerDeviceId, StringComparison.OrdinalIgnoreCase);

        if (!matchesGrantDevice && !matchesCallerDeviceWithSession)
        {
            await WriteJsonErrorAsync(
                context,
                StatusCodes.Status403Forbidden,
                BlockedHeader,
                "ShareScopeForbidden",
                "無法中止其他裝置的轉碼工作。").ConfigureAwait(false);
            return;
        }

        var effectiveDeviceId = hasPlaySessionId && !string.IsNullOrWhiteSpace(requestedDeviceId)
            ? requestedDeviceId
            : grantDeviceId;

        try
        {
            await transcodeManager.KillTranscodingJobs(
                effectiveDeviceId,
                hasPlaySessionId ? playSessionId : null,
                _ => true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to kill active encodings for SharePlay device {DeviceId}.", effectiveDeviceId);
        }

        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private static async Task WriteSanitizedEncodingConfigAsync(
        HttpContext context,
        IServerConfigurationManager serverConfigurationManager)
    {
        EncodingOptions? encoding = null;
        try
        {
            encoding = serverConfigurationManager.GetConfiguration("encoding") as EncodingOptions;
        }
        catch
        {
            encoding = null;
        }

        var payload = JsonSerializer.Serialize(new
        {
            EnableFallbackFont = encoding?.EnableFallbackFont ?? false,
            EnableSubtitleExtraction = encoding?.EnableSubtitleExtraction ?? true
        });

        await WriteRawJsonAsync(context, payload).ConfigureAwait(false);
    }

    private static async Task<(string? PlaySessionId, bool? IsPaused)> TryExtractPlaySessionInfoAsync(HttpContext context)
    {
        var querySessionId = context.Request.Query["playSessionId"].ToString();
        bool? queryPaused = bool.TryParse(context.Request.Query["isPaused"].ToString(), out var qp) ? qp : null;
        if (!string.IsNullOrWhiteSpace(querySessionId))
        {
            return (querySessionId, queryPaused);
        }

        if (context.Request.ContentLength is null or <= 0 or > 65536)
        {
            return (null, queryPaused);
        }

        try
        {
            using var doc = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, queryPaused);
            }

            string? sessionId = null;
            if (TryGetPropertyIgnoreCase(root, "PlaySessionId", out var psProp) && psProp.ValueKind == JsonValueKind.String)
            {
                sessionId = psProp.GetString();
            }

            bool? isPaused = queryPaused;
            if (TryGetPropertyIgnoreCase(root, "IsPaused", out var pausedProp)
                && (pausedProp.ValueKind == JsonValueKind.True || pausedProp.ValueKind == JsonValueKind.False))
            {
                isPaused = pausedProp.GetBoolean();
            }

            return (sessionId, isPaused);
        }
        catch
        {
            return (null, queryPaused);
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string propertyName, out JsonElement value)
    {
        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool IsThemeControlStreamAllowed(
        Guid themeItemId,
        bool allowBrowseOtherItems,
        ResolvedShareScope scope,
        ILibraryManager libraryManager)
    {
        var themeItem = libraryManager.GetItemById(themeItemId);
        if (themeItem is null || themeItem.ExtraType != ExtraType.ThemeSong)
        {
            return false;
        }

        if (allowBrowseOtherItems)
        {
            return true;
        }

        var ownerId = themeItem.OwnerId != Guid.Empty ? themeItem.OwnerId : themeItem.ParentId;
        if (ownerId == Guid.Empty)
        {
            return false;
        }

        return scope.AllowsMetadata(ownerId)
               || (scope.SeriesId.HasValue && scope.SeriesId.Value == ownerId);
    }

    private static async Task WriteRawJsonAsync(HttpContext context, string json)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
        await context.Response.WriteAsync(json, context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task WriteJsonErrorAsync(
        HttpContext context,
        int statusCode,
        string headerName,
        string errorCode,
        string message,
        string? secondaryHeaderName = null)
    {
        context.Response.StatusCode = statusCode;
        context.Response.Headers[headerName] = "true";
        if (!string.IsNullOrEmpty(secondaryHeaderName))
        {
            context.Response.Headers[secondaryHeaderName] = "true";
        }

        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";

        var payload = JsonSerializer.Serialize(new
        {
            error = errorCode,
            message
        });

        await context.Response.WriteAsync(payload, context.RequestAborted).ConfigureAwait(false);
    }
}
