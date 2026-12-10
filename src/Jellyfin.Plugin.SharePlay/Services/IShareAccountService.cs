using Jellyfin.Plugin.SharePlay.Models;

namespace Jellyfin.Plugin.SharePlay.Services;

/// <summary>
/// Manages the dedicated hidden playback-capable SharePlay user and per-grant Jellyfin device tokens.
/// </summary>
public interface IShareAccountService
{
    /// <summary>
    /// Gets a value indicating whether SharePlay is enabled and Jellyfin has completed startup.
    /// </summary>
    bool IsSharePlayActive { get; }

    /// <summary>
    /// Gets the cached SharePlay user ID if initialized.
    /// </summary>
    Guid? CachedShareUserId { get; }

    /// <summary>
    /// Ensures the managed SharePlay account exists with locked-down playback permissions.
    /// </summary>
    Task<ShareUserIdentity?> EnsureShareUserAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Mints a dedicated Jellyfin device access token for a single viewer grant.
    /// </summary>
    Task<string> CreateScopedDeviceTokenAsync(string deviceId, string shareCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes the Jellyfin device row and terminates active transcoding jobs for the given grant device ID.
    /// </summary>
    Task RevokeDeviceTokenAsync(string deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Determines whether the supplied user ID is the managed SharePlay account.
    /// </summary>
    bool IsShareUser(Guid userId);

    /// <summary>
    /// Clears cached account metadata so configuration changes take effect immediately.
    /// </summary>
    void InvalidateCache();
}
