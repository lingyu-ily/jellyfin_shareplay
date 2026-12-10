using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.SharePlay.Models;

/// <summary>
/// Scope granularity of a SharePlay link or viewer grant.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ShareScopeKind
{
    /// <summary>
    /// Authorizes playback of a single video item (Movie, Episode, Video, MusicVideo).
    /// </summary>
    SingleItem = 0,

    /// <summary>
    /// Authorizes browsing and playback of all episodes belonging to a single TV Season.
    /// </summary>
    Season = 1,

    /// <summary>
    /// Authorizes browsing and playback of all seasons and episodes belonging to a TV Series.
    /// </summary>
    Series = 2
}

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
    /// Gets or sets the Jellyfin item kind name (e.g. Movie, Episode, Video, MusicVideo, Season, Series).
    /// </summary>
    public string ItemType { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the authorization scope granularity of this share link.
    /// </summary>
    public ShareScopeKind ScopeKind { get; set; } = ShareScopeKind.SingleItem;

    /// <summary>
    /// Gets or sets the optional parent series name for episodes and seasons.
    /// </summary>
    public string? SeriesName { get; set; }

    /// <summary>
    /// Gets or sets the optional season number for episodes and seasons.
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
    /// Resolves the effective scope kind, falling back to <see cref="ItemType"/> when needed.
    /// </summary>
    public ShareScopeKind GetEffectiveScopeKind()
    {
        if (ScopeKind != ShareScopeKind.SingleItem)
        {
            return ScopeKind;
        }

        if (ItemType.Equals("Series", StringComparison.OrdinalIgnoreCase))
        {
            return ShareScopeKind.Series;
        }

        if (ItemType.Equals("Season", StringComparison.OrdinalIgnoreCase))
        {
            return ShareScopeKind.Season;
        }

        return ShareScopeKind.SingleItem;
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
    /// Gets or sets the root Jellyfin item ID authorized by this grant (video, season, or series).
    /// </summary>
    public Guid AllowedItemId { get; set; }

    /// <summary>
    /// Gets or sets the scope granularity authorized by this grant.
    /// </summary>
    public ShareScopeKind ScopeKind { get; set; } = ShareScopeKind.SingleItem;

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
/// Resolved authorization scope evaluated for a SharePlay link or active viewer grant.
/// </summary>
public sealed class ResolvedShareScope
{
    /// <summary>
    /// Gets the scope granularity.
    /// </summary>
    public ShareScopeKind ScopeKind { get; init; } = ShareScopeKind.SingleItem;

    /// <summary>
    /// Gets the root shared item ID (single video, season, or series).
    /// </summary>
    public Guid RootItemId { get; init; }

    /// <summary>
    /// Gets the associated series ID for Series, Season, or Episode shares.
    /// </summary>
    public Guid? SeriesId { get; init; }

    /// <summary>
    /// Gets the season index number for Season shares.
    /// </summary>
    public int? SeasonNumber { get; init; }

    /// <summary>
    /// Gets the set of item IDs authorized for playback and media streaming.
    /// </summary>
    public IReadOnlySet<Guid> PlayableItemIds { get; init; } = new HashSet<Guid>();

    /// <summary>
    /// Gets the set of container item IDs (Series and/or Seasons) authorized for children listing.
    /// </summary>
    public IReadOnlySet<Guid> ContainerItemIds { get; init; } = new HashSet<Guid>();

    /// <summary>
    /// Gets the set of item IDs authorized for details page navigation in Jellyfin Web.
    /// </summary>
    public IReadOnlySet<Guid> NavigationItemIds { get; init; } = new HashSet<Guid>();

    /// <summary>
    /// Gets the set of item IDs authorized for read-only metadata reads.
    /// </summary>
    public IReadOnlySet<Guid> MetadataItemIds { get; init; } = new HashSet<Guid>();

    /// <summary>
    /// Gets the set of item IDs authorized for read-only image reads (including cast/crew people).
    /// </summary>
    public IReadOnlySet<Guid> ImageItemIds { get; init; } = new HashSet<Guid>();

    /// <summary>
    /// Gets the number of seasons included in this scope (for Series shares).
    /// </summary>
    public int SeasonCount { get; init; }

    /// <summary>
    /// Gets the number of playable episodes included in this scope (for Series/Season shares).
    /// </summary>
    public int EpisodeCount { get; init; }

    /// <summary>
    /// Gets a value indicating whether the underlying root item currently exists and is shareable.
    /// </summary>
    public bool IsAvailable { get; init; } = true;

    /// <summary>
    /// Determines whether the supplied item ID is permitted for playback or streaming.
    /// </summary>
    public bool AllowsPlayback(Guid itemId)
    {
        return IsAvailable && itemId != Guid.Empty && PlayableItemIds.Contains(itemId);
    }

    /// <summary>
    /// Determines whether the supplied item ID is permitted for read-only metadata display.
    /// </summary>
    public bool AllowsMetadata(Guid itemId)
    {
        return IsAvailable
               && itemId != Guid.Empty
               && (MetadataItemIds.Contains(itemId) || PlayableItemIds.Contains(itemId));
    }

    /// <summary>
    /// Determines whether the supplied item ID is permitted for read-only image display.
    /// </summary>
    public bool AllowsImage(Guid itemId)
    {
        return IsAvailable
               && itemId != Guid.Empty
               && (ImageItemIds.Contains(itemId) || MetadataItemIds.Contains(itemId) || PlayableItemIds.Contains(itemId));
    }

    /// <summary>
    /// Determines whether the supplied container ID (Series or Season) is permitted for children listing.
    /// </summary>
    public bool AllowsBrowseContainer(Guid containerId)
    {
        return IsAvailable
               && ScopeKind != ShareScopeKind.SingleItem
               && containerId != Guid.Empty
               && ContainerItemIds.Contains(containerId);
    }

    /// <summary>
    /// Determines whether <c>GET /Shows/{seriesId}/Seasons</c> is permitted.
    /// </summary>
    public bool AllowsShowSeasons(Guid seriesId)
    {
        return IsAvailable
               && ScopeKind == ShareScopeKind.Series
               && seriesId != Guid.Empty
               && seriesId == RootItemId;
    }

    /// <summary>
    /// Determines whether <c>GET /Shows/{seriesId}/Episodes</c> with the supplied query parameters is permitted.
    /// </summary>
    public bool AllowsShowEpisodes(Guid seriesId, Guid? seasonId, int? seasonNumber)
    {
        if (!IsAvailable || seriesId == Guid.Empty)
        {
            return false;
        }

        if (ScopeKind == ShareScopeKind.Series)
        {
            if (seriesId != RootItemId)
            {
                return false;
            }

            // Jellyfin's TvShowsController ignores route seriesId when seasonId is supplied,
            // so seasonId must also belong to this shared Series.
            return !seasonId.HasValue || ContainerItemIds.Contains(seasonId.Value);
        }

        if (ScopeKind == ShareScopeKind.Season)
        {
            if (!SeriesId.HasValue || seriesId != SeriesId.Value)
            {
                return false;
            }

            if (seasonId.HasValue)
            {
                return seasonId.Value == RootItemId;
            }

            return seasonNumber.HasValue
                   && SeasonNumber.HasValue
                   && seasonNumber.Value == SeasonNumber.Value;
        }

        return false;
    }

    /// <summary>
    /// Determines whether <c>GET /Shows/NextUp</c> with the supplied query parameters is permitted.
    /// </summary>
    public bool AllowsShowNextUp(Guid? seriesId, Guid? parentId)
    {
        if (!IsAvailable
            || ScopeKind != ShareScopeKind.Series
            || !seriesId.HasValue
            || seriesId.Value != RootItemId)
        {
            return false;
        }

        return !parentId.HasValue
               || parentId.Value == Guid.Empty
               || ContainerItemIds.Contains(parentId.Value);
    }

    /// <summary>
    /// Builds a <see cref="ResolvedShareScope"/> directly from a single-item <see cref="ShareGrantRecord"/>.
    /// </summary>
    public static ResolvedShareScope FromSingleItemGrant(ShareGrantRecord grant)
    {
        var playable = grant.AllowedItemId != Guid.Empty
            ? new HashSet<Guid> { grant.AllowedItemId }
            : new HashSet<Guid>();

        var metadata = new HashSet<Guid>(grant.AllowedMetadataItemIds);
        if (grant.AllowedItemId != Guid.Empty)
        {
            metadata.Add(grant.AllowedItemId);
        }

        var images = new HashSet<Guid>(grant.AllowedImageItemIds);
        images.UnionWith(metadata);

        var navigation = grant.AllowedItemId != Guid.Empty
            ? new HashSet<Guid> { grant.AllowedItemId }
            : new HashSet<Guid>();

        return new ResolvedShareScope
        {
            ScopeKind = ShareScopeKind.SingleItem,
            RootItemId = grant.AllowedItemId,
            PlayableItemIds = playable,
            NavigationItemIds = navigation,
            MetadataItemIds = metadata,
            ImageItemIds = images,
            IsAvailable = grant.AllowedItemId != Guid.Empty
        };
    }

    /// <summary>
    /// Creates an empty unavailable scope that denies all item access.
    /// </summary>
    public static ResolvedShareScope Unavailable(ShareScopeKind scopeKind, Guid rootItemId)
    {
        return new ResolvedShareScope
        {
            ScopeKind = scopeKind,
            RootItemId = rootItemId,
            IsAvailable = false
        };
    }
}

/// <summary>
/// Resolved active grant returned to the access guard middleware on each request.
/// </summary>
public sealed record ActiveShareGrantContext(
    ShareGrantRecord Grant,
    ShareLinkRecord Link,
    ResolvedShareScope? Scope = null)
{
    /// <summary>
    /// Gets the resolved scope, falling back to single-item grant fields when no explicit scope was supplied.
    /// </summary>
    public ResolvedShareScope GetEffectiveScope()
    {
        return Scope ?? ResolvedShareScope.FromSingleItemGrant(Grant);
    }
}
