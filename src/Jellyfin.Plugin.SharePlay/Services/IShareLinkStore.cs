using Jellyfin.Plugin.SharePlay.Models;

namespace Jellyfin.Plugin.SharePlay.Services;

/// <summary>
/// Thread-safe persistent store for SharePlay links and active scoped viewer grants.
/// </summary>
public interface IShareLinkStore
{
    /// <summary>
    /// Loads persisted links and grants from disk if not yet loaded.
    /// </summary>
    Task EnsureLoadedAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks up a share link by its short code.
    /// </summary>
    ShareLinkRecord? GetLinkByCode(string code);

    /// <summary>
    /// Looks up a share link by its unique ID.
    /// </summary>
    ShareLinkRecord? GetLinkById(Guid linkId);

    /// <summary>
    /// Returns a snapshot of all share links.
    /// </summary>
    IReadOnlyList<ShareLinkRecord> GetAllLinks();

    /// <summary>
    /// Returns a snapshot of all stored grants.
    /// </summary>
    IReadOnlyList<ShareGrantRecord> GetAllGrants();

    /// <summary>
    /// Fast in-memory lookup for an active, non-expired grant by Jellyfin access token.
    /// </summary>
    ActiveShareGrantContext? TryGetActiveGrantByToken(string accessToken, DateTime utcNow);

    /// <summary>
    /// Finds an active, non-expired grant matching a share code and viewer HttpOnly cookie secret.
    /// </summary>
    ShareGrantRecord? TryGetActiveGrantByCookieSecret(string shareCode, string cookieSecret, DateTime utcNow);

    /// <summary>
    /// Determines whether a Jellyfin access token belongs to any known SharePlay grant (active, expired, or revoked).
    /// </summary>
    bool IsKnownShareToken(string accessToken);

    /// <summary>
    /// Adds or updates a share link and persists to disk.
    /// </summary>
    Task UpsertLinkAsync(ShareLinkRecord link, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds or updates a grant and persists to disk.
    /// </summary>
    Task UpsertGrantAsync(ShareGrantRecord grant, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically updates a link and adds a new grant in a single disk flush.
    /// </summary>
    Task SaveLinkAndGrantAsync(ShareLinkRecord link, ShareGrantRecord grant, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a link and all of its associated grants.
    /// </summary>
    Task<IReadOnlyList<ShareGrantRecord>> DeleteLinkAsync(Guid linkId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes grants that have already been cleaned up and expired beyond retention, and saves to disk.
    /// </summary>
    Task SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes expired/revoked links and returns their associated grants for device cleanup.
    /// </summary>
    Task<(int RemovedLinks, IReadOnlyList<ShareGrantRecord> RemovedGrants)> PurgeInactiveLinksAsync(
        DateTime utcNow,
        CancellationToken cancellationToken = default);
}
