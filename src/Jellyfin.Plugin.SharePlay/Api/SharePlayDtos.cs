using System.Text.Json.Serialization;
using Jellyfin.Plugin.SharePlay.Models;

namespace Jellyfin.Plugin.SharePlay.Api;

/// <summary>
/// Request payload for <c>POST /SharePlay/Public/{code}/Redeem</c>.
/// </summary>
public sealed class RedeemShareRequest
{
    /// <summary>
    /// Gets or sets the optional access password entered by the viewer.
    /// </summary>
    [JsonPropertyName("password")]
    public string? Password { get; set; }
}

/// <summary>
/// Request payload for <c>POST /SharePlay/Admin/Links/{linkId}/Extend</c>.
/// </summary>
public sealed class ExtendShareLinkRequest
{
    /// <summary>
    /// Gets or sets the number of hours to add to the link's expiration time.
    /// </summary>
    [JsonPropertyName("addHours")]
    public double AddHours { get; set; } = 24;
}

/// <summary>
/// Public/admin representation of a share link returned to the UI.
/// Explicit camelCase <see cref="JsonPropertyNameAttribute"/> attributes ensure compatibility
/// with Jellyfin's PascalCase ASP.NET Core JSON serializer policy.
/// </summary>
public sealed class ShareLinkDto
{
    /// <summary>
    /// Gets or sets the link ID.
    /// </summary>
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    /// <summary>
    /// Gets or sets the short share code.
    /// </summary>
    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the full share URL.
    /// </summary>
    [JsonPropertyName("shareUrl")]
    public string ShareUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the target Jellyfin item ID.
    /// </summary>
    [JsonPropertyName("itemId")]
    public Guid ItemId { get; set; }

    /// <summary>
    /// Gets or sets the display title of the shared video.
    /// </summary>
    [JsonPropertyName("displayTitle")]
    public string DisplayTitle { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the item kind (Movie, Episode, Video, MusicVideo, Season, Series).
    /// </summary>
    [JsonPropertyName("itemType")]
    public string ItemType { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the authorization scope granularity (SingleItem, Season, Series).
    /// </summary>
    [JsonPropertyName("scopeKind")]
    public string ScopeKind { get; set; } = nameof(Models.ShareScopeKind.SingleItem);

    /// <summary>
    /// Gets or sets the creator's username.
    /// </summary>
    [JsonPropertyName("createdByUsername")]
    public string CreatedByUsername { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the UTC creation timestamp.
    /// </summary>
    [JsonPropertyName("createdAtUtc")]
    public DateTime CreatedAtUtc { get; set; }

    /// <summary>
    /// Gets or sets the UTC expiration timestamp.
    /// </summary>
    [JsonPropertyName("expiresAtUtc")]
    public DateTime ExpiresAtUtc { get; set; }

    /// <summary>
    /// Gets or sets the computed status string.
    /// </summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = nameof(ShareLinkStatus.Active);

    /// <summary>
    /// Gets or sets a value indicating whether the link is password-protected.
    /// </summary>
    [JsonPropertyName("hasPassword")]
    public bool HasPassword { get; set; }

    /// <summary>
    /// Gets or sets the optional maximum view count.
    /// </summary>
    [JsonPropertyName("maxViews")]
    public int? MaxViews { get; set; }

    /// <summary>
    /// Gets or sets the recorded view count.
    /// </summary>
    [JsonPropertyName("currentViews")]
    public int CurrentViews { get; set; }

    /// <summary>
    /// Gets or sets the optional note.
    /// </summary>
    [JsonPropertyName("note")]
    public string? Note { get; set; }

    /// <summary>
    /// Maps a <see cref="ShareLinkRecord"/> into a <see cref="ShareLinkDto"/>.
    /// </summary>
    public static ShareLinkDto FromRecord(
        ShareLinkRecord record,
        string shareUrl,
        DateTime utcNow,
        bool itemExists = true)
    {
        return new ShareLinkDto
        {
            Id = record.Id,
            Code = record.Code,
            ShareUrl = shareUrl,
            ItemId = record.ItemId,
            DisplayTitle = record.DisplayTitle,
            ItemType = record.ItemType,
            ScopeKind = record.GetEffectiveScopeKind().ToString(),
            CreatedByUsername = record.CreatedByUsername,
            CreatedAtUtc = record.CreatedAtUtc,
            ExpiresAtUtc = record.ExpiresAtUtc,
            Status = record.GetStatus(utcNow, itemExists).ToString(),
            HasPassword = record.HasPassword,
            MaxViews = record.MaxViews,
            CurrentViews = record.CurrentViews,
            Note = record.Note
        };
    }
}
