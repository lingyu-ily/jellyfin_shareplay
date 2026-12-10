using System.Security.Cryptography;
using Jellyfin.Data;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SharePlay.Configuration;
using Jellyfin.Plugin.SharePlay.Models;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SharePlay.Services;

/// <summary>
/// Manages the dedicated hidden SharePlay account and per-grant Jellyfin device tokens.
/// </summary>
public sealed class ShareAccountService : IShareAccountService, IDisposable
{
    private const string DefaultShareUsername = "jellyfin-shareplay";
    private const string ShareAppName = "Jellyfin SharePlay";
    private const string ShareAppVersion = "1.0.0";

    private readonly IUserManager _userManager;
    private readonly ISessionManager _sessionManager;
    private readonly IDeviceManager _deviceManager;
    private readonly ITranscodeManager _transcodeManager;
    private readonly IServerConfigurationManager _serverConfigurationManager;
    private readonly IServerApplicationHost _applicationHost;
    private readonly ISharePlayConfigurationProvider _configProvider;
    private readonly ILogger<ShareAccountService> _logger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    private volatile ShareUserIdentity? _cachedIdentity;
    private string? _cachedUsername;
    private bool _cachedAllowRemoteAccess;
    private SubtitlePlaybackMode _cachedSubtitleMode;
    private string? _cachedSubtitleLanguagePreference;

    /// <summary>
    /// Initializes a new instance of the <see cref="ShareAccountService"/> class.
    /// </summary>
    public ShareAccountService(
        IUserManager userManager,
        ISessionManager sessionManager,
        IDeviceManager deviceManager,
        ITranscodeManager transcodeManager,
        IServerConfigurationManager serverConfigurationManager,
        IServerApplicationHost applicationHost,
        ISharePlayConfigurationProvider configProvider,
        ILogger<ShareAccountService> logger)
    {
        _userManager = userManager;
        _sessionManager = sessionManager;
        _deviceManager = deviceManager;
        _transcodeManager = transcodeManager;
        _serverConfigurationManager = serverConfigurationManager;
        _applicationHost = applicationHost;
        _configProvider = configProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public bool IsSharePlayActive =>
        _configProvider.Current.EnableSharePlay
        && _serverConfigurationManager.Configuration.IsStartupWizardCompleted;

    /// <inheritdoc />
    public Guid? CachedShareUserId => _cachedIdentity?.UserId;

    /// <inheritdoc />
    public async Task<ShareUserIdentity?> EnsureShareUserAsync(CancellationToken cancellationToken = default)
    {
        if (!IsSharePlayActive)
        {
            return null;
        }

        var config = _configProvider.Current;
        var username = NormalizeUsername(config.ShareUsername);
        var subtitleLanguage = NormalizeSubtitleLanguage(config.DefaultSubtitleLanguagePreference);

        var existing = _cachedIdentity;
        if (existing is not null
            && string.Equals(_cachedUsername, username, StringComparison.OrdinalIgnoreCase)
            && _cachedAllowRemoteAccess == config.AllowRemoteShareAccess
            && _cachedSubtitleMode == config.DefaultSubtitleMode
            && string.Equals(_cachedSubtitleLanguagePreference, subtitleLanguage, StringComparison.OrdinalIgnoreCase))
        {
            return existing;
        }

        await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsSharePlayActive)
            {
                return null;
            }

            config = _configProvider.Current;
            username = NormalizeUsername(config.ShareUsername);
            subtitleLanguage = NormalizeSubtitleLanguage(config.DefaultSubtitleLanguagePreference);

            existing = _cachedIdentity;
            if (existing is not null
                && string.Equals(_cachedUsername, username, StringComparison.OrdinalIgnoreCase)
                && _cachedAllowRemoteAccess == config.AllowRemoteShareAccess
                && _cachedSubtitleMode == config.DefaultSubtitleMode
                && string.Equals(_cachedSubtitleLanguagePreference, subtitleLanguage, StringComparison.OrdinalIgnoreCase))
            {
                return existing;
            }

            var shareUser = await EnsureManagedUserEntityAsync(
                username,
                config.AllowRemoteShareAccess,
                config.DefaultSubtitleMode,
                subtitleLanguage).ConfigureAwait(false);
            var identity = new ShareUserIdentity(
                ServerId: _applicationHost.SystemId,
                UserId: shareUser.Id,
                Username: shareUser.Username);

            _cachedIdentity = identity;
            _cachedUsername = username;
            _cachedAllowRemoteAccess = config.AllowRemoteShareAccess;
            _cachedSubtitleMode = config.DefaultSubtitleMode;
            _cachedSubtitleLanguagePreference = subtitleLanguage;
            return identity;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<string> CreateScopedDeviceTokenAsync(
        string deviceId,
        string shareCode,
        CancellationToken cancellationToken = default)
    {
        var identity = await EnsureShareUserAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("SharePlay is currently disabled or unavailable.");

        var authResult = await _sessionManager.AuthenticateDirect(new AuthenticationRequest
        {
            UserId = identity.UserId,
            Username = identity.Username,
            App = ShareAppName,
            AppVersion = ShareAppVersion,
            DeviceId = deviceId,
            DeviceName = $"SharePlay ({shareCode})",
            RemoteEndPoint = "127.0.0.1"
        }).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(authResult.AccessToken))
        {
            throw new InvalidOperationException("Failed to obtain scoped access token for SharePlay grant.");
        }

        return authResult.AccessToken;
    }

    /// <inheritdoc />
    public async Task RevokeDeviceTokenAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return;
        }

        try
        {
            await _transcodeManager.KillTranscodingJobs(deviceId, null, _ => true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to kill transcoding jobs for SharePlay device {DeviceId}.", deviceId);
        }

        try
        {
            var userId = ResolveShareUserId();
            var devices = _deviceManager.GetDevices(new DeviceQuery
            {
                UserId = userId,
                DeviceId = deviceId
            });

            foreach (var device in devices.Items)
            {
                await _deviceManager.DeleteDevice(device).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete SharePlay device {DeviceId}.", deviceId);
        }
    }

    /// <inheritdoc />
    public bool IsShareUser(Guid userId)
    {
        if (userId == Guid.Empty)
        {
            return false;
        }

        var shareUserId = ResolveShareUserId();
        return shareUserId.HasValue && shareUserId.Value == userId;
    }

    /// <inheritdoc />
    public void InvalidateCache()
    {
        _cachedIdentity = null;
        _cachedUsername = null;
        _cachedSubtitleLanguagePreference = null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _syncLock.Dispose();
    }

    private Guid? ResolveShareUserId()
    {
        var cached = _cachedIdentity;
        if (cached is not null)
        {
            return cached.UserId;
        }

        var username = NormalizeUsername(_configProvider.Current.ShareUsername);
        var user = _userManager.GetUserByName(username);
        return user?.Id;
    }

    private static string NormalizeUsername(string? configuredUsername)
    {
        return string.IsNullOrWhiteSpace(configuredUsername)
            ? DefaultShareUsername
            : configuredUsername.Trim();
    }

    private static string NormalizeSubtitleLanguage(string? configuredLanguage)
    {
        return string.IsNullOrWhiteSpace(configuredLanguage)
            ? string.Empty
            : configuredLanguage.Trim();
    }

    private async Task<User> EnsureManagedUserEntityAsync(
        string username,
        bool allowRemoteAccess,
        SubtitlePlaybackMode subtitleMode,
        string subtitleLanguagePreference)
    {
        var user = _userManager.GetUserByName(username);
        var created = false;

        if (user is null)
        {
            _logger.LogInformation("Creating managed hidden SharePlay user '{Username}'.", username);
            user = await _userManager.CreateUserAsync(username).ConfigureAwait(false);
            created = true;

            // Assign a random high-entropy password so no one can log in manually as this account.
            var randomPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            await _userManager.ChangePassword(user.Id, randomPassword).ConfigureAwait(false);
            user = _userManager.GetUserById(user.Id) ?? user;
        }

        var permissionsChanged = ApplyPermissions(user, allowRemoteAccess);
        var subtitlePrefsChanged = ApplySubtitlePreferences(user, subtitleMode, subtitleLanguagePreference);
        if (created || permissionsChanged || subtitlePrefsChanged)
        {
            await _userManager.UpdateUserAsync(user).ConfigureAwait(false);
            user = _userManager.GetUserById(user.Id) ?? user;
        }

        return user;
    }

    private static bool ApplySubtitlePreferences(
        User user,
        SubtitlePlaybackMode subtitleMode,
        string subtitleLanguagePreference)
    {
        var changed = false;

        if (user.SubtitleMode != subtitleMode)
        {
            user.SubtitleMode = subtitleMode;
            changed = true;
        }

        var currentLanguage = user.SubtitleLanguagePreference ?? string.Empty;
        if (!string.Equals(currentLanguage, subtitleLanguagePreference, StringComparison.Ordinal))
        {
            user.SubtitleLanguagePreference = subtitleLanguagePreference;
            changed = true;
        }

        // Disable remembering subtitle selections so one viewer's choice (or an accidental Off state)
        // never sticks in UserData for future SharePlay recipients.
        if (user.RememberSubtitleSelections)
        {
            user.RememberSubtitleSelections = false;
            changed = true;
        }

        return changed;
    }

    private static bool ApplyPermissions(User user, bool allowRemoteAccess)
    {
        var changed = false;

        void Ensure(PermissionKind kind, bool expected)
        {
            if (user.HasPermission(kind) != expected)
            {
                user.SetPermission(kind, expected);
                changed = true;
            }
        }

        Ensure(PermissionKind.IsAdministrator, false);
        Ensure(PermissionKind.IsHidden, true);
        Ensure(PermissionKind.IsDisabled, false);
        Ensure(PermissionKind.EnableRemoteAccess, allowRemoteAccess);

        // Full native playback + transcoding/remuxing so recipients enjoy the native Jellyfin player.
        // Single-item isolation is strictly enforced on every request by SharePlayAccessGuardMiddleware.
        Ensure(PermissionKind.EnableMediaPlayback, true);
        Ensure(PermissionKind.EnableAudioPlaybackTranscoding, true);
        Ensure(PermissionKind.EnableVideoPlaybackTranscoding, true);
        Ensure(PermissionKind.EnablePlaybackRemuxing, true);
        Ensure(PermissionKind.EnableAllFolders, true);
        Ensure(PermissionKind.EnableAllDevices, true);

        // Disable all downloading, mutation, deletion, management, casting, and live TV capabilities.
        Ensure(PermissionKind.EnableContentDownloading, false);
        Ensure(PermissionKind.EnableContentDeletion, false);
        Ensure(PermissionKind.EnableSyncTranscoding, false);
        Ensure(PermissionKind.EnableMediaConversion, false);
        Ensure(PermissionKind.EnableCollectionManagement, false);
        Ensure(PermissionKind.EnableSubtitleManagement, false);
        Ensure(PermissionKind.EnableLyricManagement, false);
        Ensure(PermissionKind.EnableLiveTvAccess, false);
        Ensure(PermissionKind.EnableLiveTvManagement, false);
        Ensure(PermissionKind.EnableSharedDeviceControl, false);
        Ensure(PermissionKind.EnableRemoteControlOfOtherUsers, false);
        Ensure(PermissionKind.EnablePublicSharing, false);

        return changed;
    }
}
