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
    public double AddHours { get; set; } = 24;
}

/// <summary>
/// Public/admin representation of a share link returned to the UI.
/// </summary>
public sealed class ShareLinkDto
{
    /// <summary>
    /// Gets or sets the link ID.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Gets or sets the short share code.
    /// </summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the full share URL.
    /// </summary>
    public string ShareUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the target Jellyfin item ID.
    /// </summary>
    public Guid ItemId { get; set; }

    /// <summary>
    /// Gets or sets the display title of the shared video.
    /// </summary>
    public string DisplayTitle { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the item kind (Movie, Episode, Video, MusicVideo).
    /// </summary>
    public string ItemType { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the creator's username.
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
    /// Gets or sets the computed status string.
    /// </summary>
    public string Status { get; set; } = nameof(ShareLinkStatus.Active);

    /// <summary>
    /// Gets or sets a value indicating whether the link is password-protected.
    /// </summary>
    public bool HasPassword { get; set; }

    /// <summary>
    /// Gets or sets the optional maximum view count.
    /// </summary>
    public int? MaxViews { get; set; }

    /// <summary>
    /// Gets or sets the recorded view count.
    /// </summary>
    public int CurrentViews { get; set; }

    /// <summary>
    /// Gets or sets the optional note.
    /// </summary>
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
