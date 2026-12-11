using System.Net;
using System.Net.Mime;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SharePlay.Configuration;
using Jellyfin.Plugin.SharePlay.Models;
using Jellyfin.Plugin.SharePlay.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SharePlay.Api;

/// <summary>
/// Public entry, authorized creator, and administrative endpoints for the SharePlay plugin.
/// </summary>
[ApiController]
[Route("SharePlay")]
public sealed class SharePlayController : ControllerBase
{
    private const string ClientJsResourceName = "Jellyfin.Plugin.SharePlay.Web.shareplay.js";
    private const string ClientCssResourceName = "Jellyfin.Plugin.SharePlay.Web.shareplay.css";
    private const string EntryHtmlResourceName = "Jellyfin.Plugin.SharePlay.Web.share-entry.html";
    private const string GrantCookiePrefix = "jf_sp_grant_";

    private readonly IShareLinkService _linkService;
    private readonly IShareAccountService _accountService;
    private readonly ISharePlayConfigurationProvider _configProvider;
    private readonly IServerConfigurationManager _serverConfigurationManager;
    private readonly IServerApplicationHost _applicationHost;
    private readonly IAuthorizationContext _authorizationContext;
    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="SharePlayController"/> class.
    /// </summary>
    public SharePlayController(
        IShareLinkService linkService,
        IShareAccountService accountService,
        ISharePlayConfigurationProvider configProvider,
        IServerConfigurationManager serverConfigurationManager,
        IServerApplicationHost applicationHost,
        IAuthorizationContext authorizationContext,
        IUserManager userManager,
        ILibraryManager libraryManager)
    {
        _linkService = linkService;
        _accountService = accountService;
        _configProvider = configProvider;
        _serverConfigurationManager = serverConfigurationManager;
        _applicationHost = applicationHost;
        _authorizationContext = authorizationContext;
        _userManager = userManager;
        _libraryManager = libraryManager;
    }

    /// <summary>
    /// Serves the embedded SharePlay frontend script.
    /// </summary>
    [HttpGet("client.js")]
    [AllowAnonymous]
    [Produces("application/javascript")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult GetClientScript()
    {
        return ServeEmbeddedResource(ClientJsResourceName, "application/javascript; charset=utf-8");
    }

    /// <summary>
    /// Serves the embedded SharePlay frontend stylesheet.
    /// </summary>
    [HttpGet("client.css")]
    [AllowAnonymous]
    [Produces("text/css")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult GetClientStylesheet()
    {
        return ServeEmbeddedResource(ClientCssResourceName, "text/css; charset=utf-8");
    }

    /// <summary>
    /// Public share entry page with Open Graph metadata, password prompt, and native Jellyfin item handoff.
    /// </summary>
    [HttpGet("s/{code}")]
    [AllowAnonymous]
    [Produces("text/html")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status410Gone)]
    public async Task<ActionResult> GetShareEntryPage(
        [FromRoute] string code,
        CancellationToken cancellationToken)
    {
        await _linkService.InitializeAsync(cancellationToken).ConfigureAwait(false);
        Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";

        var template = ReadEmbeddedText(EntryHtmlResourceName);
        if (string.IsNullOrEmpty(template))
        {
            return NotFound();
        }

        var config = _configProvider.Current;
        var basePrefix = GetNormalizedBaseUrlPrefix();
        var publicBase = ResolvePublicBaseUrl(config, basePrefix);
        var now = DateTime.UtcNow;

        string state;
        int httpStatus;
        string heading;
        string message;
        string pageTitle = "Jellyfin SharePlay";
        string? displayTitle = null;
        string? overview = null;
        DateTime? expiresAtUtc = null;
        bool hasPoster = false;
        string? ogType = null;
        bool hideMeta = false;

        if (!_accountService.IsSharePlayActive)
        {
            state = "disabled";
            httpStatus = StatusCodes.Status503ServiceUnavailable;
            heading = "分享功能目前未啟用";
            message = "伺服器管理員已停用限時影片分享功能。";
        }
        else
        {
            var link = _linkService.GetLinkByCode(code);
            if (link is null)
            {
                state = "not_found";
                httpStatus = StatusCodes.Status404NotFound;
                heading = "找不到分享連結";
                message = "此分享連結不存在或已被刪除，請向分享者確認網址是否正確。";
            }
            else if (link.IsRevoked)
            {
                state = "revoked";
                httpStatus = StatusCodes.Status410Gone;
                heading = "分享連結已撤銷";
                message = "分享者已提前撤銷此連結，無法繼續觀看。";
            }
            else if (link.ExpiresAtUtc <= now)
            {
                state = "expired";
                httpStatus = StatusCodes.Status410Gone;
                heading = "分享連結已過期";
                message = "此限時分享連結已超過有效時間。";
            }
            else
            {
                var scopeKind = link.GetEffectiveScopeKind();
                var isCollection = scopeKind is ShareScopeKind.Series or ShareScopeKind.Season;
                var item = _libraryManager.GetItemById(link.ItemId);
                if (item is null || !_linkService.IsItemShareable(item))
                {
                    state = "unavailable";
                    httpStatus = StatusCodes.Status404NotFound;
                    heading = isCollection ? "節目暫時無法觀看" : "影片暫時無法觀看";
                    message = isCollection
                        ? "原分享節目已從媒體庫移除或目前無法存取。"
                        : "原分享影片已從媒體庫移除或目前無法存取。";
                }
                else
                {
                    var cookieSecret = Request.Cookies[GetGrantCookieName(link.Code)];
                    var hasValidCookie = _linkService.HasValidGrantCookie(link.Code, cookieSecret);
                    expiresAtUtc = link.ExpiresAtUtc;
                    hideMeta = link.HasPassword && config.HidePreviewMetadataWhenPasswordProtected && !hasValidCookie;
                    displayTitle = hideMeta
                        ? (isCollection ? "受密碼保護的限時分享節目" : "受密碼保護的限時分享影片")
                        : link.DisplayTitle;
                    overview = hideMeta
                        ? (isCollection ? "請輸入密碼以觀看這部限時分享節目。" : "請輸入密碼以觀看這部限時分享影片。")
                        : TrimOverview(item.Overview, isCollection);
                    hasPoster = !hideMeta && !string.IsNullOrEmpty(ResolvePreviewImagePath(item));
                    ogType = link.ItemType.Equals("Movie", StringComparison.OrdinalIgnoreCase)
                        ? "video.movie"
                        : link.ItemType.Equals("Episode", StringComparison.OrdinalIgnoreCase)
                            ? "video.episode"
                            : isCollection
                                ? "video.tv_show"
                                : "video.other";

                    if (!hasValidCookie && link.MaxViews.HasValue && link.CurrentViews >= link.MaxViews.Value)
                    {
                        state = "limit_reached";
                        httpStatus = StatusCodes.Status403Forbidden;
                        heading = "已達觀看次數上限";
                        message = "此分享連結已達到設定的最大觀看人數／次數限制。";
                    }
                    else if (!hasValidCookie && link.HasPassword)
                    {
                        state = "password_required";
                        httpStatus = StatusCodes.Status200OK;
                        heading = displayTitle;
                        message = isCollection
                            ? "此分享節目受密碼保護，請輸入密碼以進入觀看。"
                            : "此分享影片受密碼保護，請輸入密碼以進入觀看。";
                        pageTitle = $"{displayTitle} - Jellyfin SharePlay";
                    }
                    else
                    {
                        state = "ready";
                        httpStatus = StatusCodes.Status200OK;
                        heading = displayTitle;
                        message = isCollection
                            ? "正在準備您的專屬觀看連線，即將跳轉至節目頁面..."
                            : "正在準備您的專屬觀看連線，即將跳轉至影片頁面...";
                        pageTitle = $"{displayTitle} - Jellyfin SharePlay";
                    }
                }
            }
        }

        var ogMetaHtml = BuildOpenGraphMetaTags(
            config.EnableOpenGraphPreview && state is "ready" or "password_required",
            displayTitle ?? pageTitle,
            overview,
            hasPoster ? $"{publicBase}/SharePlay/Public/{Uri.EscapeDataString(code)}/Image" : null,
            $"{publicBase}/SharePlay/s/{Uri.EscapeDataString(code)}",
            ogType ?? "video.other");

        var bootstrapJson = JsonSerializer.Serialize(new
        {
            code,
            state,
            heading,
            message,
            displayTitle,
            expiresAtUtc,
            baseUrl = basePrefix,
            redeemUrl = $"{basePrefix}/SharePlay/Public/{Uri.EscapeDataString(code)}/Redeem"
        }).Replace("</", "<\\/", StringComparison.Ordinal);

        var html = template
            .Replace("{{PAGE_TITLE}}", WebUtility.HtmlEncode(pageTitle), StringComparison.Ordinal)
            .Replace("{{OG_META_TAGS}}", ogMetaHtml, StringComparison.Ordinal)
            .Replace("{{HEADING}}", WebUtility.HtmlEncode(heading), StringComparison.Ordinal)
            .Replace("{{MESSAGE}}", WebUtility.HtmlEncode(message), StringComparison.Ordinal)
            .Replace("{{BOOTSTRAP_JSON}}", bootstrapJson, StringComparison.Ordinal);

        return new ContentResult
        {
            Content = html,
            ContentType = "text/html; charset=utf-8",
            StatusCode = httpStatus
        };
    }

    /// <summary>
    /// Serves the Open Graph preview image for a single active share link.
    /// </summary>
    [HttpGet("Public/{code}/Image")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> GetSharePreviewImage(
        [FromRoute] string code,
        CancellationToken cancellationToken)
    {
        await _linkService.InitializeAsync(cancellationToken).ConfigureAwait(false);

        var config = _configProvider.Current;
        if (!_accountService.IsSharePlayActive || !config.EnableOpenGraphPreview)
        {
            return NotFound();
        }

        var link = _linkService.GetLinkByCode(code);
        if (link is null || link.IsRevoked || link.ExpiresAtUtc <= DateTime.UtcNow)
        {
            return NotFound();
        }

        if (link.HasPassword && config.HidePreviewMetadataWhenPasswordProtected)
        {
            return NotFound();
        }

        var item = _libraryManager.GetItemById(link.ItemId);
        if (item is null || !_linkService.IsItemShareable(item))
        {
            return NotFound();
        }

        var imagePath = ResolvePreviewImagePath(item);
        if (string.IsNullOrWhiteSpace(imagePath) || !System.IO.File.Exists(imagePath))
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "public, max-age=300";
        return PhysicalFile(imagePath, MimeTypes.GetMimeType(imagePath));
    }

    /// <summary>
    /// Redeems a share code (with optional password or existing HttpOnly viewer cookie) and returns a scoped Jellyfin session.
    /// </summary>
    [HttpPost("Public/{code}/Redeem")]
    [AllowAnonymous]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status410Gone)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<object>> RedeemShareLink(
        [FromRoute] string code,
        [FromBody] RedeemShareRequest? request,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";

        var cookieName = GetGrantCookieName(code);
        var existingCookieSecret = Request.Cookies[cookieName];
        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString();

        var result = await _linkService.RedeemAsync(
            code,
            request?.Password,
            existingCookieSecret,
            clientIp,
            cancellationToken).ConfigureAwait(false);

        switch (result.Status)
        {
            case ShareRedeemStatus.Success when result.Grant is not null && result.Link is not null:
                var basePrefix = GetNormalizedBaseUrlPrefix();
                Response.Cookies.Append(
                    GetGrantCookieName(result.Link.Code),
                    result.Grant.GrantCookieSecret,
                    new CookieOptions
                    {
                        HttpOnly = true,
                        SameSite = SameSiteMode.Lax,
                        Secure = Request.IsHttps,
                        Path = string.IsNullOrEmpty(basePrefix) ? "/SharePlay" : $"{basePrefix}/SharePlay",
                        Expires = new DateTimeOffset(DateTime.SpecifyKind(result.Grant.ExpiresAtUtc, DateTimeKind.Utc))
                    });

                var itemIdStr = result.Grant.AllowedItemId.ToString("N");
                var serverId = result.ServerId ?? _applicationHost.SystemId;
                var detailsUrl = $"{basePrefix}/web/index.html#/details?id={itemIdStr}&serverId={Uri.EscapeDataString(serverId)}";
                var scopeKind = result.Link.GetEffectiveScopeKind();
                var redeemedItem = _libraryManager.GetItemById(result.Grant.AllowedItemId);
                var resolvedScope = redeemedItem is not null
                    ? _linkService.ResolveScopeForItem(redeemedItem)
                    : null;
                var allowBrowseOtherItems = _configProvider.Current.AllowBrowseOtherItems;

                return Ok(new
                {
                    serverId,
                    shareUserId = result.ShareUserId?.ToString("N") ?? string.Empty,
                    accessToken = result.Grant.AccessToken,
                    itemId = itemIdStr,
                    itemName = result.Link.DisplayTitle,
                    scopeKind = scopeKind.ToString(),
                    allowedNavigationItemIds = FormatNavigationIds(resolvedScope?.NavigationItemIds, result.Grant.AllowedItemId),
                    allowedPlayableItemIds = FormatNavigationIds(resolvedScope?.PlayableItemIds, result.Grant.AllowedItemId),
                    allowBrowseOtherItems,
                    shareCode = result.Link.Code,
                    expiresAtUtc = result.Grant.ExpiresAtUtc,
                    baseUrl = basePrefix,
                    detailsUrl
                });

            case ShareRedeemStatus.PasswordRequired:
            case ShareRedeemStatus.InvalidPassword:
                return Unauthorized(new
                {
                    code = result.Status.ToString(),
                    message = result.Message
                });

            case ShareRedeemStatus.RateLimited:
                if (result.RetryAfterSeconds.HasValue)
                {
                    Response.Headers.RetryAfter = result.RetryAfterSeconds.Value.ToString();
                }

                return StatusCode(StatusCodes.Status429TooManyRequests, new
                {
                    code = result.Status.ToString(),
                    retryAfterSeconds = result.RetryAfterSeconds,
                    message = result.Message
                });

            case ShareRedeemStatus.ViewLimitReached:
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    code = result.Status.ToString(),
                    message = result.Message
                });

            case ShareRedeemStatus.Expired:
            case ShareRedeemStatus.Revoked:
                return StatusCode(StatusCodes.Status410Gone, new
                {
                    code = result.Status.ToString(),
                    message = result.Message
                });

            case ShareRedeemStatus.Disabled:
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                {
                    code = result.Status.ToString(),
                    message = result.Message
                });

            default:
                return NotFound(new
                {
                    code = result.Status.ToString(),
                    message = result.Message ?? "找不到此分享連結。"
                });
        }
    }

    /// <summary>
    /// Returns the active SharePlay session metadata for the caller's current scoped token.
    /// </summary>
    [HttpGet("Public/SessionStatus")]
    [AllowAnonymous]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<object>> GetPublicSessionStatus(CancellationToken cancellationToken)
    {
        await _linkService.InitializeAsync(cancellationToken).ConfigureAwait(false);
        Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";

        var authInfo = await _authorizationContext.GetAuthorizationInfo(HttpContext).ConfigureAwait(false);
        var active = _linkService.TryResolveActiveGrant(authInfo.Token);
        if (active is null)
        {
            return Ok(new { active = false });
        }

        var scope = active.GetEffectiveScope();
        return Ok(new
        {
            active = true,
            shareCode = active.Link.Code,
            itemId = active.Grant.AllowedItemId.ToString("N"),
            itemName = active.Link.DisplayTitle,
            scopeKind = scope.ScopeKind.ToString(),
            allowedNavigationItemIds = FormatNavigationIds(scope.NavigationItemIds, active.Grant.AllowedItemId),
            allowedPlayableItemIds = FormatNavigationIds(scope.PlayableItemIds, active.Grant.AllowedItemId),
            allowBrowseOtherItems = _configProvider.Current.AllowBrowseOtherItems,
            expiresAtUtc = active.Grant.ExpiresAtUtc,
            serverId = _applicationHost.SystemId,
            shareUserId = authInfo.UserId.ToString("N")
        });
    }

    /// <summary>
    /// Returns the current authenticated user's SharePlay link creation capabilities.
    /// </summary>
    [HttpGet("Capabilities")]
    [Authorize]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<object>> GetCapabilities(CancellationToken cancellationToken)
    {
        await _linkService.InitializeAsync(cancellationToken).ConfigureAwait(false);
        Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";

        var user = await ResolveAuthenticatedUserAsync().ConfigureAwait(false);
        var config = _configProvider.Current;
        var canCreate = _linkService.CanUserCreateShareLinks(user);
        var isAdmin = user?.HasPermission(PermissionKind.IsAdministrator) ?? false;

        return Ok(new
        {
            enabled = _accountService.IsSharePlayActive,
            canCreate,
            isAdmin,
            defaultExpirationHours = config.DefaultExpirationHours > 0 ? config.DefaultExpirationHours : 24,
            maxExpirationHours = Math.Max(1.0, config.MaxExpirationHours),
            publicBaseUrl = ResolvePublicBaseUrl(config, GetNormalizedBaseUrlPrefix())
        });
    }

    /// <summary>
    /// Checks shareability of a specific item and returns existing share links visible to the caller.
    /// </summary>
    [HttpGet("Items/{itemId}/Links")]
    [Authorize]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<object>> GetItemLinks(
        [FromRoute] Guid itemId,
        CancellationToken cancellationToken)
    {
        await _linkService.InitializeAsync(cancellationToken).ConfigureAwait(false);
        Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";

        var user = await ResolveAuthenticatedUserAsync().ConfigureAwait(false);
        if (user is null)
        {
            return Unauthorized();
        }

        if (!_linkService.CanUserCreateShareLinks(user))
        {
            return Ok(new
            {
                canCreate = false,
                shareable = false,
                links = Array.Empty<ShareLinkDto>()
            });
        }

        var item = _libraryManager.GetItemById<BaseItem>(itemId, user);
        var shareable = _linkService.IsItemShareable(item);
        var scopeKind = item is not null && shareable
            ? _linkService.GetScopeKind(item)
            : ShareScopeKind.SingleItem;
        var resolvedScope = item is not null && shareable && scopeKind != ShareScopeKind.SingleItem
            ? _linkService.ResolveScopeForItem(item)
            : null;
        var config = _configProvider.Current;
        var publicBase = ResolvePublicBaseUrl(config, GetNormalizedBaseUrlPrefix());
        var now = DateTime.UtcNow;

        var links = _linkService.GetLinksForItem(itemId, user)
            .Select(l => ShareLinkDto.FromRecord(
                l,
                BuildShareUrl(publicBase, l.Code),
                now,
                itemExists: item is not null))
            .ToList();

        return Ok(new
        {
            canCreate = true,
            shareable,
            itemName = item?.Name ?? string.Empty,
            displayTitle = item is not null ? FormatItemDisplayTitle(item) : string.Empty,
            itemType = item?.GetBaseItemKind().ToString() ?? string.Empty,
            scopeKind = scopeKind.ToString(),
            seasonCount = resolvedScope?.SeasonCount ?? 0,
            episodeCount = resolvedScope?.EpisodeCount ?? 0,
            links
        });
    }

    /// <summary>
    /// Creates a new time-limited share link for a video item.
    /// </summary>
    [HttpPost("Links")]
    [Authorize]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ShareLinkDto>> CreateLink(
        [FromBody] CreateShareLinkRequest request,
        CancellationToken cancellationToken)
    {
        var user = await ResolveAuthenticatedUserAsync().ConfigureAwait(false);
        if (user is null)
        {
            return Unauthorized();
        }

        try
        {
            var created = await _linkService.CreateLinkAsync(user, request, cancellationToken).ConfigureAwait(false);
            var publicBase = ResolvePublicBaseUrl(_configProvider.Current, GetNormalizedBaseUrlPrefix());
            return Ok(ShareLinkDto.FromRecord(created, BuildShareUrl(publicBase, created.Code), DateTime.UtcNow, true));
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    /// <summary>
    /// Revokes a share link immediately (admins may revoke any link; creators may revoke their own).
    /// </summary>
    [HttpPost("Links/{linkId}/Revoke")]
    [Authorize]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<object>> RevokeLink(
        [FromRoute] Guid linkId,
        CancellationToken cancellationToken)
    {
        var user = await ResolveAuthenticatedUserAsync().ConfigureAwait(false);
        if (user is null)
        {
            return Unauthorized();
        }

        try
        {
            var revoked = await _linkService.RevokeLinkAsync(linkId, user, cancellationToken).ConfigureAwait(false);
            if (!revoked)
            {
                return NotFound(new { message = "Share link not found." });
            }

            return Ok(new { revoked = true, linkId });
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message });
        }
    }

    /// <summary>
    /// Returns SharePlay system status for the Dashboard configuration page.
    /// </summary>
    [HttpGet("Admin/Status")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<object>> GetAdminStatus(CancellationToken cancellationToken)
    {
        await _linkService.InitializeAsync(cancellationToken).ConfigureAwait(false);

        var identity = _accountService.IsSharePlayActive
            ? await _accountService.EnsureShareUserAsync(cancellationToken).ConfigureAwait(false)
            : null;
        var (activeLinks, activeGrants) = _linkService.GetActiveCounts();

        return Ok(new
        {
            enabled = _accountService.IsSharePlayActive,
            shareUsername = identity?.Username ?? _configProvider.Current.ShareUsername,
            shareUserId = identity?.UserId.ToString("N"),
            totalLinks = _linkService.GetAllLinks().Count,
            activeLinks,
            activeGrants
        });
    }

    /// <summary>
    /// Lists all share links across the server for administrators.
    /// </summary>
    [HttpGet("Admin/Links")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<ShareLinkDto>>> GetAdminLinks(CancellationToken cancellationToken)
    {
        await _linkService.InitializeAsync(cancellationToken).ConfigureAwait(false);
        Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";

        var publicBase = ResolvePublicBaseUrl(_configProvider.Current, GetNormalizedBaseUrlPrefix());
        var now = DateTime.UtcNow;

        var items = _linkService.GetAllLinks()
            .Select(l =>
            {
                var exists = _libraryManager.GetItemById(l.ItemId) is not null;
                return ShareLinkDto.FromRecord(l, BuildShareUrl(publicBase, l.Code), now, exists);
            })
            .ToList();

        return Ok(items);
    }

    /// <summary>
    /// Extends a non-revoked share link's expiration time.
    /// </summary>
    [HttpPost("Admin/Links/{linkId}/Extend")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ShareLinkDto>> ExtendLink(
        [FromRoute] Guid linkId,
        [FromBody] ExtendShareLinkRequest? request,
        CancellationToken cancellationToken)
    {
        var updated = await _linkService.ExtendLinkAsync(linkId, request?.AddHours ?? 24, cancellationToken).ConfigureAwait(false);
        if (updated is null)
        {
            return NotFound(new { message = "Share link not found or already revoked." });
        }

        var publicBase = ResolvePublicBaseUrl(_configProvider.Current, GetNormalizedBaseUrlPrefix());
        var exists = _libraryManager.GetItemById(updated.ItemId) is not null;
        return Ok(ShareLinkDto.FromRecord(updated, BuildShareUrl(publicBase, updated.Code), DateTime.UtcNow, exists));
    }

    /// <summary>
    /// Permanently deletes a share link and revokes all of its viewer grants.
    /// </summary>
    [HttpDelete("Admin/Links/{linkId}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<object>> DeleteLink(
        [FromRoute] Guid linkId,
        CancellationToken cancellationToken)
    {
        var deleted = await _linkService.DeleteLinkAsync(linkId, cancellationToken).ConfigureAwait(false);
        if (!deleted)
        {
            return NotFound(new { message = "Share link not found." });
        }

        return Ok(new { deleted = true, linkId });
    }

    /// <summary>
    /// Purges all expired and revoked share links and revokes remaining expired grants.
    /// </summary>
    [HttpPost("Admin/PurgeExpired")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<object>> PurgeExpired(CancellationToken cancellationToken)
    {
        var removedLinks = await _linkService.PurgeInactiveLinksAsync(cancellationToken).ConfigureAwait(false);
        var cleanedGrants = await _linkService.CleanupExpiredGrantsAsync(cancellationToken).ConfigureAwait(false);
        return Ok(new { removedLinks, cleanedGrants });
    }

    private async Task<User?> ResolveAuthenticatedUserAsync()
    {
        var authInfo = await _authorizationContext.GetAuthorizationInfo(HttpContext).ConfigureAwait(false);
        if (!authInfo.IsAuthenticated || authInfo.UserId == Guid.Empty)
        {
            return null;
        }

        return _userManager.GetUserById(authInfo.UserId);
    }

    private string GetNormalizedBaseUrlPrefix()
    {
        var baseUrl = _serverConfigurationManager.GetNetworkConfiguration().BaseUrl ?? string.Empty;
        var trimmed = baseUrl.Trim().Trim('/');
        return string.IsNullOrEmpty(trimmed) ? string.Empty : "/" + trimmed;
    }

    private string ResolvePublicBaseUrl(PluginConfiguration config, string basePrefix)
    {
        if (!string.IsNullOrWhiteSpace(config.PublicBaseUrl))
        {
            var configured = config.PublicBaseUrl.Trim().TrimEnd('/');
            if (!string.IsNullOrEmpty(basePrefix)
                && !configured.EndsWith(basePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return configured + basePrefix;
            }

            return configured;
        }

        var scheme = Request.Headers["X-Forwarded-Proto"].FirstOrDefault()?.Split(',')[0].Trim();
        if (string.IsNullOrWhiteSpace(scheme))
        {
            scheme = string.IsNullOrWhiteSpace(Request.Scheme) ? "http" : Request.Scheme;
        }

        var host = Request.Headers["X-Forwarded-Host"].FirstOrDefault()?.Split(',')[0].Trim();
        if (string.IsNullOrWhiteSpace(host))
        {
            host = Request.Host.HasValue ? Request.Host.Value : "localhost:8096";
        }

        return $"{scheme}://{host}{basePrefix}";
    }

    private static string BuildShareUrl(string publicBase, string code)
    {
        return $"{publicBase.TrimEnd('/')}/SharePlay/s/{Uri.EscapeDataString(code)}";
    }

    private static string GetGrantCookieName(string code)
    {
        return GrantCookiePrefix + code;
    }

    private string? ResolvePreviewImagePath(BaseItem item)
    {
        static string? TryFromItem(BaseItem target)
        {
            var backdrop = target.GetImageInfo(ImageType.Backdrop, 0);
            if (backdrop is not null && !string.IsNullOrWhiteSpace(backdrop.Path) && System.IO.File.Exists(backdrop.Path))
            {
                return backdrop.Path;
            }

            var primary = target.GetImageInfo(ImageType.Primary, 0);
            if (primary is not null && !string.IsNullOrWhiteSpace(primary.Path) && System.IO.File.Exists(primary.Path))
            {
                return primary.Path;
            }

            return null;
        }

        var direct = TryFromItem(item);
        if (!string.IsNullOrEmpty(direct))
        {
            return direct;
        }

        if (item is Episode episode && episode.SeriesId != Guid.Empty)
        {
            var series = _libraryManager.GetItemById(episode.SeriesId);
            if (series is not null)
            {
                return TryFromItem(series);
            }
        }
        else if (item is Season season)
        {
            var parentSeriesId = season.SeriesId != Guid.Empty ? season.SeriesId : season.ParentId;
            if (parentSeriesId != Guid.Empty)
            {
                var series = _libraryManager.GetItemById(parentSeriesId);
                if (series is not null)
                {
                    return TryFromItem(series);
                }
            }
        }

        return null;
    }

    private string FormatItemDisplayTitle(BaseItem item)
    {
        if (item is Episode episode && !string.IsNullOrWhiteSpace(episode.SeriesName))
        {
            if (episode.ParentIndexNumber.HasValue && episode.IndexNumber.HasValue)
            {
                return $"{episode.SeriesName} S{episode.ParentIndexNumber.Value:00}E{episode.IndexNumber.Value:00} - {episode.Name}";
            }

            return $"{episode.SeriesName} - {episode.Name}";
        }

        if (item is Season season)
        {
            var seriesName = season.SeriesName;
            if (string.IsNullOrWhiteSpace(seriesName))
            {
                var parentSeriesId = season.SeriesId != Guid.Empty ? season.SeriesId : season.ParentId;
                if (parentSeriesId != Guid.Empty)
                {
                    seriesName = _libraryManager.GetItemById(parentSeriesId)?.Name;
                }
            }

            if (!string.IsNullOrWhiteSpace(seriesName))
            {
                return $"{seriesName} - {season.Name}";
            }
        }

        return item.Name ?? item.Id.ToString("N");
    }

    private static string[] FormatNavigationIds(IReadOnlySet<Guid>? navigationIds, Guid fallbackRootId)
    {
        if (navigationIds is not null && navigationIds.Count > 0)
        {
            return navigationIds
                .Where(id => id != Guid.Empty)
                .Select(id => id.ToString("N"))
                .ToArray();
        }

        return fallbackRootId != Guid.Empty ? [fallbackRootId.ToString("N")] : [];
    }

    private static string TrimOverview(string? overview, bool isCollection = false)
    {
        if (string.IsNullOrWhiteSpace(overview))
        {
            return isCollection
                ? "限時分享節目，點開連結即可直接觀看。"
                : "限時分享影片，點開連結即可直接觀看。";
        }

        var compact = overview.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return compact.Length <= 180 ? compact : compact[..177] + "...";
    }

    private static string BuildOpenGraphMetaTags(
        bool enabled,
        string title,
        string? description,
        string? imageUrl,
        string pageUrl,
        string ogType)
    {
        if (!enabled)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"    <meta property=\"og:type\" content=\"{WebUtility.HtmlEncode(ogType)}\" />");
        sb.AppendLine($"    <meta property=\"og:title\" content=\"{WebUtility.HtmlEncode(title)}\" />");
        if (!string.IsNullOrWhiteSpace(description))
        {
            sb.AppendLine($"    <meta property=\"og:description\" content=\"{WebUtility.HtmlEncode(description)}\" />");
        }

        sb.AppendLine($"    <meta property=\"og:url\" content=\"{WebUtility.HtmlEncode(pageUrl)}\" />");
        sb.AppendLine("    <meta property=\"og:site_name\" content=\"Jellyfin SharePlay\" />");
        if (!string.IsNullOrWhiteSpace(imageUrl))
        {
            sb.AppendLine($"    <meta property=\"og:image\" content=\"{WebUtility.HtmlEncode(imageUrl)}\" />");
            sb.AppendLine("    <meta name=\"twitter:card\" content=\"summary_large_image\" />");
        }
        else
        {
            sb.AppendLine("    <meta name=\"twitter:card\" content=\"summary\" />");
        }

        return sb.ToString();
    }

    private ActionResult ServeEmbeddedResource(string resourceName, string contentType)
    {
        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "public, max-age=300";
        return File(stream, contentType);
    }

    private static string? ReadEmbeddedText(string resourceName)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
