using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.SharePlay.Models;

/// <summary>
/// Computed lifecycle state of a share link.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ShareLinkStatus
{
    /// <summary>
    /// The share link is valid and can be viewed.
    /// </summary>
    Active = 0,

    /// <summary>
    /// The share link has passed its expiration time.
    /// </summary>
    Expired = 1,

    /// <summary>
    /// The share link was explicitly revoked.
    /// </summary>
    Revoked = 2,

    /// <summary>
    /// The share link reached its maximum allowed view count.
    /// </summary>
    ViewLimitReached = 3,

    /// <summary>
    /// The shared media item no longer exists in the Jellyfin library.
    /// </summary>
    ItemUnavailable = 4
}

/// <summary>
/// Result code returned when a viewer attempts to redeem a share link.
/// </summary>
public enum ShareRedeemStatus
{
    /// <summary>
    /// Redemption succeeded and a scoped Jellyfin access grant was issued.
    /// </summary>
    Success = 0,

    /// <summary>
    /// SharePlay is disabled or not ready.
    /// </summary>
    Disabled = 1,

    /// <summary>
    /// No share link exists for the supplied code.
    /// </summary>
    NotFound = 2,

    /// <summary>
    /// The share link has expired.
    /// </summary>
    Expired = 3,

    /// <summary>
    /// The share link has been revoked.
    /// </summary>
    Revoked = 4,

    /// <summary>
    /// The share link has reached its maximum view limit.
    /// </summary>
    ViewLimitReached = 5,

    /// <summary>
    /// The share link requires a password before redemption.
    /// </summary>
    PasswordRequired = 6,

    /// <summary>
    /// The provided password did not match.
    /// </summary>
    InvalidPassword = 7,

    /// <summary>
    /// Too many failed password attempts from this client.
    /// </summary>
    RateLimited = 8,

    /// <summary>
    /// The underlying Jellyfin item no longer exists.
    /// </summary>
    ItemUnavailable = 9
}

/// <summary>
/// Persistent representation of a time-limited share link.
/// </summary>
public sealed class ShareLinkRecord
{
    /// <summary>
    /// Gets or sets the unique link identifier.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Gets or sets the short URL-safe share code.
    /// </summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the shared Jellyfin item identifier.
    /// </summary>
    public Guid ItemId { get; set; }

    /// <summary>
    /// Gets or sets the cached display title of the shared item.
    /// </summary>
    public string ItemName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Jellyfin item kind name (e.g. Movie, Episode, Video).
    /// </summary>
    public string ItemType { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the optional parent series name for episodes.
    /// </summary>
    public string? SeriesName { get; set; }

    /// <summary>
    /// Gets or sets the optional season number for episodes.
    /// </summary>
    public int? SeasonNumber { get; set; }

    /// <summary>
    /// Gets or sets the optional episode number for episodes.
    /// </summary>
    public int? EpisodeNumber { get; set; }

    /// <summary>
    /// Gets or sets the user ID of the creator.
    /// </summary>
    public Guid CreatedByUserId { get; set; }

    /// <summary>
    /// Gets or sets the username of the creator.
    /// </summary>
    public string CreatedByUsername { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the UTC creation timestamp.
    /// </summary>
    public DateTime CreatedAtUtc { get; set; }

    /// <summary>
    /// Gets or sets the UTC expiration timestamp.
    /// </summary>
    public DateTime ExpiresAtUtc { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the link has been revoked.
    /// </summary>
    public bool IsRevoked { get; set; }

    /// <summary>
    /// Gets or sets the UTC revocation timestamp, if revoked.
    /// </summary>
    public DateTime? RevokedAtUtc { get; set; }

    /// <summary>
    /// Gets or sets the PBKDF2-SHA256 password hash, or null if unprotected.
    /// </summary>
    public string? PasswordHash { get; set; }

    /// <summary>
    /// Gets or sets the Base64 password salt, or null if unprotected.
    /// </summary>
    public string? PasswordSalt { get; set; }

    /// <summary>
    /// Gets or sets the optional maximum allowed views. Null means unlimited.
    /// </summary>
    public int? MaxViews { get; set; }

    /// <summary>
    /// Gets or sets the number of unique viewer redemptions recorded so far.
    /// </summary>
    public int CurrentViews { get; set; }

    /// <summary>
    /// Gets or sets an optional creator note/label.
    /// </summary>
    public string? Note { get; set; }

    /// <summary>
    /// Gets a value indicating whether this link is protected by a password.
    /// </summary>
    [JsonIgnore]
    public bool HasPassword => !string.IsNullOrEmpty(PasswordHash) && !string.IsNullOrEmpty(PasswordSalt);

    /// <summary>
    /// Computes the current status of the link at the given UTC timestamp.
    /// </summary>
    public ShareLinkStatus GetStatus(DateTime utcNow, bool itemExists = true)
    {
        if (IsRevoked)
        {
            return ShareLinkStatus.Revoked;
        }

        if (ExpiresAtUtc <= utcNow)
        {
            return ShareLinkStatus.Expired;
        }

        if (!itemExists)
        {
            return ShareLinkStatus.ItemUnavailable;
        }

        if (MaxViews.HasValue && CurrentViews >= MaxViews.Value)
        {
            return ShareLinkStatus.ViewLimitReached;
        }

        return ShareLinkStatus.Active;
    }

    /// <summary>
    /// Formats a human-readable display title including series/episode coordinates when applicable.
    /// </summary>
    [JsonIgnore]
    public string DisplayTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(SeriesName))
            {
                if (SeasonNumber.HasValue && EpisodeNumber.HasValue)
                {
                    return $"{SeriesName} S{SeasonNumber.Value:00}E{EpisodeNumber.Value:00} - {ItemName}";
                }

                return $"{SeriesName} - {ItemName}";
            }

            return string.IsNullOrWhiteSpace(ItemName) ? ItemId.ToString("N") : ItemName;
        }
    }
}

/// <summary>
/// Persistent scoped Jellyfin device grant issued when a viewer redeems a share link.
/// </summary>
public sealed class ShareGrantRecord
{
    /// <summary>
    /// Gets or sets the unique grant identifier.
    /// </summary>
    public Guid GrantId { get; set; }

    /// <summary>
    /// Gets or sets the parent share link ID.
    /// </summary>
    public Guid ShareLinkId { get; set; }

    /// <summary>
    /// Gets or sets the parent share link code.
    /// </summary>
    public string ShareCode { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Jellyfin access token bound to this grant's dedicated device.
    /// </summary>
    public string AccessToken { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Jellyfin device identifier created for this grant.
    /// </summary>
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the opaque secret stored in the viewer's HttpOnly cookie for idempotent page refreshes.
    /// </summary>
    public string GrantCookieSecret { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the single playable item ID authorized by this grant.
    /// </summary>
    public Guid AllowedItemId { get; set; }

    /// <summary>
    /// Gets or sets the cached display title for the active playback banner.
    /// </summary>
    public string ItemDisplayTitle { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the item IDs allowed for read-only metadata display (the item itself, plus Season/Series for episodes).
    /// </summary>
    public List<Guid> AllowedMetadataItemIds { get; set; } = [];

    /// <summary>
    /// Gets or sets the item IDs allowed for read-only image display (metadata IDs plus cast/crew person IDs).
    /// </summary>
    public List<Guid> AllowedImageItemIds { get; set; } = [];

    /// <summary>
    /// Gets or sets the UTC creation time.
    /// </summary>
    public DateTime CreatedAtUtc { get; set; }

    /// <summary>
    /// Gets or sets the UTC expiration time.
    /// </summary>
    public DateTime ExpiresAtUtc { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the grant has been revoked.
    /// </summary>
    public bool IsRevoked { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the Jellyfin device row has already been cleaned up.
    /// </summary>
    public bool IsDeviceCleanedUp { get; set; }

    /// <summary>
    /// Determines whether the supplied item ID is permitted for read-only metadata display.
    /// </summary>
    public bool AllowsMetadata(Guid itemId)
    {
        return itemId == AllowedItemId || AllowedMetadataItemIds.Contains(itemId);
    }

    /// <summary>
    /// Determines whether the supplied item ID is permitted for read-only image display.
    /// </summary>
    public bool AllowsImage(Guid itemId)
    {
        return itemId == AllowedItemId
               || AllowedMetadataItemIds.Contains(itemId)
               || AllowedImageItemIds.Contains(itemId);
    }
}

/// <summary>
/// Root document serialized to disk by <see cref="Services.JsonShareLinkStore"/>.
/// </summary>
public sealed class ShareStoreDocument
{
    /// <summary>
    /// Gets or sets the stored share links.
    /// </summary>
    public List<ShareLinkRecord> Links { get; set; } = [];

    /// <summary>
    /// Gets or sets the stored viewer grants.
    /// </summary>
    public List<ShareGrantRecord> Grants { get; set; } = [];
}

/// <summary>
/// Parameters for creating a new share link.
/// </summary>
public sealed class CreateShareLinkRequest
{
    /// <summary>
    /// Gets or sets the target Jellyfin item ID.
    /// </summary>
    [JsonPropertyName("itemId")]
    public Guid ItemId { get; set; }

    /// <summary>
    /// Gets or sets the requested lifetime in hours. Defaults to plugin configuration when omitted.
    /// </summary>
    [JsonPropertyName("expirationHours")]
    public double? ExpirationHours { get; set; }

    /// <summary>
    /// Gets or sets an optional access password.
    /// </summary>
    [JsonPropertyName("password")]
    public string? Password { get; set; }

    /// <summary>
    /// Gets or sets an optional maximum view count.
    /// </summary>
    [JsonPropertyName("maxViews")]
    public int? MaxViews { get; set; }

    /// <summary>
    /// Gets or sets an optional creator note.
    /// </summary>
    [JsonPropertyName("note")]
    public string? Note { get; set; }
}

/// <summary>
/// Result of redeeming a share link for native Jellyfin item playback.
/// </summary>
public sealed record ShareRedeemResult(
    ShareRedeemStatus Status,
    ShareLinkRecord? Link = null,
    ShareGrantRecord? Grant = null,
    string? ServerId = null,
    Guid? ShareUserId = null,
    int? RetryAfterSeconds = null,
    string? Message = null);

/// <summary>
/// Managed SharePlay user identity snapshot.
/// </summary>
public sealed record ShareUserIdentity(
    string ServerId,
    Guid UserId,
    string Username);

/// <summary>
/// Resolved active grant returned to the access guard middleware on each request.
/// </summary>
public sealed record ActiveShareGrantContext(
    ShareGrantRecord Grant,
    ShareLinkRecord Link);
