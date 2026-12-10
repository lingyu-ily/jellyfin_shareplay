using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.SharePlay.Models;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.SharePlay.Services;

/// <summary>
/// High-level business service for creating, redeeming, validating, revoking, and cleaning up share links.
/// </summary>
public interface IShareLinkService
{
    /// <summary>
    /// Ensures underlying storage is loaded.
    /// </summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Determines whether the specified user is allowed to create share links under current policy.
    /// </summary>
    bool CanUserCreateShareLinks(User? user);

    /// <summary>
    /// Determines whether the specified Jellyfin item is shareable (playable video, season, or TV series).
    /// </summary>
    bool IsItemShareable(BaseItem? item);

    /// <summary>
    /// Determines the share scope granularity for the specified Jellyfin item.
    /// </summary>
    ShareScopeKind GetScopeKind(BaseItem item);

    /// <summary>
    /// Resolves the share scope summary for the specified Jellyfin item.
    /// </summary>
    ResolvedShareScope ResolveScopeForItem(BaseItem item);

    /// <summary>
    /// Creates a new time-limited share link for a video item.
    /// </summary>
    Task<ShareLinkRecord> CreateLinkAsync(
        User creator,
        CreateShareLinkRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks up a share link by its public code.
    /// </summary>
    ShareLinkRecord? GetLinkByCode(string code);

    /// <summary>
    /// Looks up a share link by its unique ID.
    /// </summary>
    ShareLinkRecord? GetLinkById(Guid linkId);

    /// <summary>
    /// Lists all share links (for administrators).
    /// </summary>
    IReadOnlyList<ShareLinkRecord> GetAllLinks();

    /// <summary>
    /// Lists share links for a specific item visible to the requesting user.
    /// </summary>
    IReadOnlyList<ShareLinkRecord> GetLinksForItem(Guid itemId, User requestor);

    /// <summary>
    /// Counts currently active links and active viewer grants.
    /// </summary>
    (int ActiveLinks, int ActiveGrants) GetActiveCounts();

    /// <summary>
    /// Resolves an active, non-expired grant for a Jellyfin access token.
    /// </summary>
    ActiveShareGrantContext? TryResolveActiveGrant(string? accessToken);

    /// <summary>
    /// Determines whether an access token belongs to any SharePlay grant (including expired/revoked).
    /// </summary>
    bool IsKnownShareToken(string? accessToken);

    /// <summary>
    /// Checks whether a viewer already holds a valid HttpOnly grant cookie for the given share code.
    /// </summary>
    bool HasValidGrantCookie(string shareCode, string? cookieSecret);

    /// <summary>
    /// Redeems a share link (reusing an existing viewer grant cookie when valid, or verifying password and view limit).
    /// </summary>
    Task<ShareRedeemResult> RedeemAsync(
        string code,
        string? password,
        string? existingCookieSecret,
        string? clientIp,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes a share link and immediately terminates all of its issued grants and transcoding jobs.
    /// </summary>
    Task<bool> RevokeLinkAsync(Guid linkId, User actor, CancellationToken cancellationToken = default);

    /// <summary>
    /// Extends an active or expired (non-revoked) share link's expiration time.
    /// </summary>
    Task<ShareLinkRecord?> ExtendLinkAsync(Guid linkId, double addHours, CancellationToken cancellationToken = default);

    /// <summary>
    /// Permanently deletes a share link and revokes all of its grants (admin only).
    /// </summary>
    Task<bool> DeleteLinkAsync(Guid linkId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Purges all expired/revoked share links and revokes any remaining Jellyfin device tokens.
    /// </summary>
    Task<int> PurgeInactiveLinksAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Cleans up Jellyfin devices and transcoding jobs for expired or revoked grants.
    /// </summary>
    Task<int> CleanupExpiredGrantsAsync(CancellationToken cancellationToken = default);
}
