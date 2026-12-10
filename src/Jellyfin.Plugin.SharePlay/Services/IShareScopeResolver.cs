using Jellyfin.Plugin.SharePlay.Models;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.SharePlay.Services;

/// <summary>
/// Resolves the authorized playback, container browsing, navigation, metadata, and image scope
/// for SharePlay links and active viewer grants.
/// </summary>
public interface IShareScopeResolver
{
    /// <summary>
    /// Resolves the active authorization scope for a viewer grant.
    /// </summary>
    ResolvedShareScope ResolveScope(ShareLinkRecord link, ShareGrantRecord grant);

    /// <summary>
    /// Resolves the share scope summary for a target library item (used by creator UI and redemption handoff).
    /// </summary>
    ResolvedShareScope ResolveScopeForItem(BaseItem item);

    /// <summary>
    /// Invalidates any cached scope entry for the specified root item ID.
    /// </summary>
    void Invalidate(Guid rootItemId);
}
