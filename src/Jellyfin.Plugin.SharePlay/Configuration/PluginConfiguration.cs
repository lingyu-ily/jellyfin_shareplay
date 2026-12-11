using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.SharePlay.Configuration;

/// <summary>
/// Persistent plugin configuration for Jellyfin SharePlay.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether SharePlay is enabled.
    /// </summary>
    public bool EnableSharePlay { get; set; } = true;

    /// <summary>
    /// Gets or sets the username of the managed hidden SharePlay account.
    /// </summary>
    public string ShareUsername { get; set; } = "jellyfin-shareplay";

    /// <summary>
    /// Gets or sets a value indicating whether share recipients from remote networks can stream videos.
    /// </summary>
    public bool AllowRemoteShareAccess { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether SharePlay viewers can read-only browse other libraries,
    /// movie/TV lists, search results, and item detail pages while playback remains restricted to the shared scope.
    /// </summary>
    public bool AllowBrowseOtherItems { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether non-administrator logged-in users can create share links.
    /// </summary>
    public bool AllowNonAdminUsersToCreateLinks { get; set; }

    /// <summary>
    /// Gets or sets the default expiration duration in hours when creating a share link.
    /// </summary>
    public double DefaultExpirationHours { get; set; } = 24;

    /// <summary>
    /// Gets or sets the maximum allowed expiration duration in hours.
    /// </summary>
    public double MaxExpirationHours { get; set; } = 168;

    /// <summary>
    /// Gets or sets the maximum number of concurrent active links a non-admin user may maintain.
    /// </summary>
    public int MaxActiveLinksPerUser { get; set; } = 50;

    /// <summary>
    /// Gets or sets an optional public base URL (e.g. https://media.example.com) used when generating share links
    /// and Open Graph preview URLs. Leave empty to auto-detect from incoming requests.
    /// </summary>
    public string PublicBaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether Open Graph preview metadata is emitted on share entry pages.
    /// </summary>
    public bool EnableOpenGraphPreview { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether title, overview, and poster are hidden from Open Graph previews
    /// when a share link is password-protected.
    /// </summary>
    public bool HidePreviewMetadataWhenPasswordProtected { get; set; } = true;

    /// <summary>
    /// Gets or sets a comma-separated list of usernames explicitly disallowed from creating share links
    /// (for example, managed guest accounts such as <c>jellyfin-guest</c>).
    /// </summary>
    public string ExcludedCreatorUsernames { get; set; } = "jellyfin-guest";

    /// <summary>
    /// Default ordered fallback list of preferred subtitle language codes:
    /// Traditional Chinese (zh-tw, zh-hant, zh-hk) -> Simplified Chinese (zh-cn, zh-hans) -> other Chinese (chi, zho).
    /// </summary>
    public const string DefaultSubtitleLanguageFallbackPreference = "zh-tw, zh-hant, zh-hk, zh-cn, zh-hans, chi, zho";

    /// <summary>
    /// Gets or sets the default subtitle playback mode applied to the managed SharePlay account.
    /// Defaults to <see cref="SubtitlePlaybackMode.Always"/> so shared videos automatically display subtitles when available.
    /// </summary>
    public SubtitlePlaybackMode DefaultSubtitleMode { get; set; } = SubtitlePlaybackMode.Always;

    /// <summary>
    /// Gets or sets a comma-separated fallback list of preferred subtitle language codes
    /// (BCP-47 or ISO 639-2, e.g. <c>zh-tw, zh-hant, zh-hk, zh-cn, zh-hans, chi, zho</c>)
    /// applied in priority order to the managed SharePlay account. Leave empty to allow any language,
    /// or append <c>*</c> as a final wildcard fallback.
    /// </summary>
    public string DefaultSubtitleLanguagePreference { get; set; } = DefaultSubtitleLanguageFallbackPreference;
}
