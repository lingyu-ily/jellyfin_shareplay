using System.Security.Cryptography;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SharePlay.Configuration;
using Jellyfin.Plugin.SharePlay.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.SharePlay.Services;

/// <summary>
/// Core SharePlay service handling link creation, password verification, view limiting, grant issuance, and revocation.
/// </summary>
public sealed class ShareLinkService : IShareLinkService, IDisposable
{
    private const string CodeAlphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
    private const int CodeLength = 12;
    private const int Pbkdf2Iterations = 100_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    private const double MinExpirationHours = 1.0 / 12.0; // 5 minutes

    private readonly IShareLinkStore _store;
    private readonly IShareAccountService _accountService;
    private readonly ISharePlayConfigurationProvider _configProvider;
    private readonly ILibraryManager _libraryManager;
    private readonly IShareScopeResolver _scopeResolver;
    private readonly IPasswordRateLimiter _rateLimiter;
    private readonly ILogger<ShareLinkService> _logger;
    private readonly Func<DateTime> _utcNowProvider;
    private readonly SemaphoreSlim _redeemLock = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="ShareLinkService"/> class.
    /// </summary>
    public ShareLinkService(
        IShareLinkStore store,
        IShareAccountService accountService,
        ISharePlayConfigurationProvider configProvider,
        ILibraryManager libraryManager,
        IShareScopeResolver scopeResolver,
        IPasswordRateLimiter rateLimiter,
        ILogger<ShareLinkService> logger)
        : this(store, accountService, configProvider, libraryManager, scopeResolver, rateLimiter, logger, () => DateTime.UtcNow)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ShareLinkService"/> class with an injectable clock (for unit tests).
    /// </summary>
    internal ShareLinkService(
        IShareLinkStore store,
        IShareAccountService accountService,
        ISharePlayConfigurationProvider configProvider,
        ILibraryManager libraryManager,
        IPasswordRateLimiter rateLimiter,
        ILogger<ShareLinkService> logger,
        Func<DateTime> utcNowProvider)
        : this(
            store,
            accountService,
            configProvider,
            libraryManager,
            new ShareScopeResolver(libraryManager, null, NullLogger<ShareScopeResolver>.Instance, utcNowProvider),
            rateLimiter,
            logger,
            utcNowProvider)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ShareLinkService"/> class with explicit scope resolver and clock (for unit tests).
    /// </summary>
    internal ShareLinkService(
        IShareLinkStore store,
        IShareAccountService accountService,
        ISharePlayConfigurationProvider configProvider,
        ILibraryManager libraryManager,
        IShareScopeResolver scopeResolver,
        IPasswordRateLimiter rateLimiter,
        ILogger<ShareLinkService> logger,
        Func<DateTime> utcNowProvider)
    {
        _store = store;
        _accountService = accountService;
        _configProvider = configProvider;
        _libraryManager = libraryManager;
        _scopeResolver = scopeResolver;
        _rateLimiter = rateLimiter;
        _logger = logger;
        _utcNowProvider = utcNowProvider;
    }

    /// <inheritdoc />
    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        return _store.EnsureLoadedAsync(cancellationToken);
    }

    /// <inheritdoc />
    public bool CanUserCreateShareLinks(User? user)
    {
        if (user is null || !_accountService.IsSharePlayActive)
        {
            return false;
        }

        if (user.HasPermission(PermissionKind.IsDisabled))
        {
            return false;
        }

        if (_accountService.IsShareUser(user.Id))
        {
            return false;
        }

        var config = _configProvider.Current;
        if (IsExcludedCreatorUsername(user.Username, config))
        {
            return false;
        }

        if (user.HasPermission(PermissionKind.IsAdministrator))
        {
            return true;
        }

        return config.AllowNonAdminUsersToCreateLinks;
    }

    /// <inheritdoc />
    public bool IsItemShareable(BaseItem? item)
    {
        if (item is null)
        {
            return false;
        }

        var kind = item.GetBaseItemKind();
        if (kind is BaseItemKind.Series or BaseItemKind.Season)
        {
            return true;
        }

        if (item.IsFolder)
        {
            return false;
        }

        return kind is BaseItemKind.Movie
            or BaseItemKind.Episode
            or BaseItemKind.Video
            or BaseItemKind.MusicVideo;
    }

    /// <inheritdoc />
    public ShareScopeKind GetScopeKind(BaseItem item)
    {
        return item.GetBaseItemKind() switch
        {
            BaseItemKind.Series => ShareScopeKind.Series,
            BaseItemKind.Season => ShareScopeKind.Season,
            _ => ShareScopeKind.SingleItem
        };
    }

    /// <inheritdoc />
    public ResolvedShareScope ResolveScopeForItem(BaseItem item)
    {
        return _scopeResolver.ResolveScopeForItem(item);
    }

    /// <inheritdoc />
    public async Task<ShareLinkRecord> CreateLinkAsync(
        User creator,
        CreateShareLinkRequest request,
        CancellationToken cancellationToken = default)
    {
        await _store.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        if (!CanUserCreateShareLinks(creator))
        {
            throw new UnauthorizedAccessException("Current user is not permitted to create share links.");
        }

        if (request.ItemId == Guid.Empty)
        {
            throw new ArgumentException("ItemId is required.", nameof(request));
        }

        var item = _libraryManager.GetItemById<BaseItem>(request.ItemId, creator);
        if (item is null)
        {
            throw new KeyNotFoundException("The requested item was not found or is not accessible to this user.");
        }

        if (!IsItemShareable(item))
        {
            throw new InvalidOperationException(
                "Only playable video items (Movie, Episode, Video, MusicVideo), Seasons, or TV Series can be shared.");
        }

        var config = _configProvider.Current;
        var now = _utcNowProvider();
        var isAdmin = creator.HasPermission(PermissionKind.IsAdministrator);

        if (!isAdmin && config.MaxActiveLinksPerUser > 0)
        {
            var activeByUser = _store.GetAllLinks().Count(l =>
                l.CreatedByUserId == creator.Id
                && !l.IsRevoked
                && l.ExpiresAtUtc > now);

            if (activeByUser >= config.MaxActiveLinksPerUser)
            {
                throw new InvalidOperationException(
                    $"Active share link limit reached ({config.MaxActiveLinksPerUser}). Please revoke an existing link first.");
            }
        }

        var maxHours = Math.Max(1.0, config.MaxExpirationHours);
        var defaultHours = Math.Clamp(config.DefaultExpirationHours <= 0 ? 24.0 : config.DefaultExpirationHours, MinExpirationHours, maxHours);
        var requestedHours = request.ExpirationHours ?? defaultHours;
        if (double.IsNaN(requestedHours) || double.IsInfinity(requestedHours) || requestedHours <= 0)
        {
            requestedHours = defaultHours;
        }

        var clampedHours = Math.Clamp(requestedHours, MinExpirationHours, maxHours);

        if (request.MaxViews.HasValue && request.MaxViews.Value <= 0)
        {
            throw new ArgumentException("MaxViews must be greater than zero when specified.", nameof(request));
        }

        string? passwordHash = null;
        string? passwordSalt = null;
        if (!string.IsNullOrEmpty(request.Password))
        {
            (passwordHash, passwordSalt) = HashPassword(request.Password);
        }

        var code = GenerateUniqueCode();
        var scopeKind = GetScopeKind(item);
        string? seriesName = null;
        int? seasonNumber = null;
        int? episodeNumber = null;

        if (item is Episode episode)
        {
            seriesName = episode.SeriesName;
            seasonNumber = episode.ParentIndexNumber;
            episodeNumber = episode.IndexNumber;
        }
        else if (item is Season season)
        {
            seriesName = ResolveSeasonSeriesName(season);
            seasonNumber = season.IndexNumber;
        }

        var record = new ShareLinkRecord
        {
            Id = Guid.NewGuid(),
            Code = code,
            ItemId = item.Id,
            ItemName = item.Name ?? item.Id.ToString("N"),
            ItemType = item.GetBaseItemKind().ToString(),
            ScopeKind = scopeKind,
            SeriesName = seriesName,
            SeasonNumber = seasonNumber,
            EpisodeNumber = episodeNumber,
            CreatedByUserId = creator.Id,
            CreatedByUsername = creator.Username ?? string.Empty,
            CreatedAtUtc = now,
            ExpiresAtUtc = now.AddHours(clampedHours),
            IsRevoked = false,
            PasswordHash = passwordHash,
            PasswordSalt = passwordSalt,
            MaxViews = request.MaxViews,
            CurrentViews = 0,
            Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim()
        };

        await _store.UpsertLinkAsync(record, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation(
            "User {Username} created SharePlay link {Code} for item {ItemName} ({ItemId}), expires at {ExpiresAtUtc:O}.",
            creator.Username,
            record.Code,
            record.DisplayTitle,
            record.ItemId,
            record.ExpiresAtUtc);

        return record;
    }

    /// <inheritdoc />
    public ShareLinkRecord? GetLinkByCode(string code)
    {
        return _store.GetLinkByCode(code);
    }

    /// <inheritdoc />
    public ShareLinkRecord? GetLinkById(Guid linkId)
    {
        return _store.GetLinkById(linkId);
    }

    /// <inheritdoc />
    public IReadOnlyList<ShareLinkRecord> GetAllLinks()
    {
        return _store.GetAllLinks();
    }

    /// <inheritdoc />
    public IReadOnlyList<ShareLinkRecord> GetLinksForItem(Guid itemId, User requestor)
    {
        var isAdmin = requestor.HasPermission(PermissionKind.IsAdministrator);
        return _store.GetAllLinks()
            .Where(l => l.ItemId == itemId && (isAdmin || l.CreatedByUserId == requestor.Id))
            .OrderByDescending(l => l.CreatedAtUtc)
            .ToList();
    }

    /// <inheritdoc />
    public (int ActiveLinks, int ActiveGrants) GetActiveCounts()
    {
        var now = _utcNowProvider();
        var activeLinks = _store.GetAllLinks().Count(l => !l.IsRevoked && l.ExpiresAtUtc > now);
        var activeGrants = _store.GetAllGrants().Count(g =>
        {
            if (g.IsRevoked || g.ExpiresAtUtc <= now)
            {
                return false;
            }

            var link = _store.GetLinkById(g.ShareLinkId);
            return link is not null && !link.IsRevoked && link.ExpiresAtUtc > now;
        });

        return (activeLinks, activeGrants);
    }

    /// <inheritdoc />
    public ActiveShareGrantContext? TryResolveActiveGrant(string? accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken) || !_accountService.IsSharePlayActive)
        {
            return null;
        }

        var active = _store.TryGetActiveGrantByToken(accessToken, _utcNowProvider());
        if (active is null)
        {
            return null;
        }

        var scope = _scopeResolver.ResolveScope(active.Link, active.Grant);
        if (!scope.IsAvailable)
        {
            return null;
        }

        return active with { Scope = scope };
    }

    /// <inheritdoc />
    public bool IsKnownShareToken(string? accessToken)
    {
        return !string.IsNullOrWhiteSpace(accessToken) && _store.IsKnownShareToken(accessToken);
    }

    /// <inheritdoc />
    public bool HasValidGrantCookie(string shareCode, string? cookieSecret)
    {
        if (string.IsNullOrWhiteSpace(shareCode) || string.IsNullOrWhiteSpace(cookieSecret))
        {
            return false;
        }

        return _store.TryGetActiveGrantByCookieSecret(shareCode, cookieSecret, _utcNowProvider()) is not null;
    }

    /// <inheritdoc />
    public async Task<ShareRedeemResult> RedeemAsync(
        string code,
        string? password,
        string? existingCookieSecret,
        string? clientIp,
        CancellationToken cancellationToken = default)
    {
        await _store.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        if (!_accountService.IsSharePlayActive)
        {
            return new ShareRedeemResult(ShareRedeemStatus.Disabled, Message: "SharePlay 目前未啟用。");
        }

        await _redeemLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _utcNowProvider();
            var link = _store.GetLinkByCode(code);
            if (link is null)
            {
                return new ShareRedeemResult(ShareRedeemStatus.NotFound, Message: "找不到此分享連結。");
            }

            if (link.IsRevoked)
            {
                return new ShareRedeemResult(ShareRedeemStatus.Revoked, Link: link, Message: "此分享連結已被撤銷。");
            }

            if (link.ExpiresAtUtc <= now)
            {
                return new ShareRedeemResult(ShareRedeemStatus.Expired, Link: link, Message: "此分享連結已過期。");
            }

            var item = _libraryManager.GetItemById(link.ItemId);
            if (item is null || !IsItemShareable(item))
            {
                return new ShareRedeemResult(ShareRedeemStatus.ItemUnavailable, Link: link, Message: "此分享影片已不存在或無法播放。");
            }

            var identity = await _accountService.EnsureShareUserAsync(cancellationToken).ConfigureAwait(false);
            if (identity is null)
            {
                return new ShareRedeemResult(ShareRedeemStatus.Disabled, Link: link, Message: "SharePlay 服務尚未就緒。");
            }

            // Reuse existing viewer grant cookie so page refreshes in the same browser never burn extra views.
            if (!string.IsNullOrWhiteSpace(existingCookieSecret))
            {
                var existingGrant = _store.TryGetActiveGrantByCookieSecret(link.Code, existingCookieSecret, now);
                if (existingGrant is not null)
                {
                    existingGrant.ExpiresAtUtc = link.ExpiresAtUtc;
                    return new ShareRedeemResult(
                        ShareRedeemStatus.Success,
                        Link: link,
                        Grant: existingGrant,
                        ServerId: identity.ServerId,
                        ShareUserId: identity.UserId);
                }
            }

            if (link.MaxViews.HasValue && link.CurrentViews >= link.MaxViews.Value)
            {
                return new ShareRedeemResult(
                    ShareRedeemStatus.ViewLimitReached,
                    Link: link,
                    Message: "此分享連結已達觀看次數上限。");
            }

            if (link.HasPassword)
            {
                if (string.IsNullOrEmpty(password))
                {
                    return new ShareRedeemResult(
                        ShareRedeemStatus.PasswordRequired,
                        Link: link,
                        Message: "請輸入觀看密碼。");
                }

                var rateKey = $"{link.Code}:{clientIp ?? "unknown"}";
                if (_rateLimiter.TryGetRetryAfterSeconds(rateKey, now, out var retryAfter))
                {
                    return new ShareRedeemResult(
                        ShareRedeemStatus.RateLimited,
                        Link: link,
                        RetryAfterSeconds: retryAfter,
                        Message: $"密碼嘗試次數過多，請於 {retryAfter} 秒後再試。");
                }

                if (!VerifyPassword(password, link.PasswordHash!, link.PasswordSalt!))
                {
                    _rateLimiter.RecordFailure(rateKey, now);
                    return new ShareRedeemResult(
                        ShareRedeemStatus.InvalidPassword,
                        Link: link,
                        Message: "密碼錯誤，請再試一次。");
                }

                _rateLimiter.Reset(rateKey);
            }

            var grantId = Guid.NewGuid();
            var deviceId = $"shareplay-{grantId:N}";
            var accessToken = await _accountService.CreateScopedDeviceTokenAsync(
                deviceId,
                link.Code,
                cancellationToken).ConfigureAwait(false);

            var scopeKind = link.GetEffectiveScopeKind();
            var (metadataIds, imageIds) = scopeKind == ShareScopeKind.SingleItem
                ? BuildAllowedScopeIds(item)
                : BuildCompactCollectionScopeIds(item);
            var grant = new ShareGrantRecord
            {
                GrantId = grantId,
                ShareLinkId = link.Id,
                ShareCode = link.Code,
                AccessToken = accessToken,
                DeviceId = deviceId,
                GrantCookieSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                AllowedItemId = item.Id,
                ScopeKind = scopeKind,
                ItemDisplayTitle = link.DisplayTitle,
                AllowedMetadataItemIds = metadataIds,
                AllowedImageItemIds = imageIds,
                CreatedAtUtc = now,
                ExpiresAtUtc = link.ExpiresAtUtc,
                IsRevoked = false,
                IsDeviceCleanedUp = false
            };

            link.CurrentViews++;
            await _store.SaveLinkAndGrantAsync(link, grant, cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "Issued SharePlay grant {GrantId} for link {Code} (view {CurrentViews}/{MaxViews}).",
                grant.GrantId,
                link.Code,
                link.CurrentViews,
                link.MaxViews?.ToString() ?? "unlimited");

            return new ShareRedeemResult(
                ShareRedeemStatus.Success,
                Link: link,
                Grant: grant,
                ServerId: identity.ServerId,
                ShareUserId: identity.UserId);
        }
        finally
        {
            _redeemLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> RevokeLinkAsync(Guid linkId, User actor, CancellationToken cancellationToken = default)
    {
        await _store.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        var link = _store.GetLinkById(linkId);
        if (link is null)
        {
            return false;
        }

        var isAdmin = actor.HasPermission(PermissionKind.IsAdministrator);
        if (!isAdmin && link.CreatedByUserId != actor.Id)
        {
            throw new UnauthorizedAccessException("You are not authorized to revoke this share link.");
        }

        var now = _utcNowProvider();
        link.IsRevoked = true;
        link.RevokedAtUtc = now;

        var affectedGrants = _store.GetAllGrants()
            .Where(g => g.ShareLinkId == linkId && !g.IsRevoked)
            .ToList();

        foreach (var grant in affectedGrants)
        {
            grant.IsRevoked = true;
        }

        await _store.UpsertLinkAsync(link, cancellationToken).ConfigureAwait(false);

        foreach (var grant in affectedGrants)
        {
            await _accountService.RevokeDeviceTokenAsync(grant.DeviceId, cancellationToken).ConfigureAwait(false);
            grant.IsDeviceCleanedUp = true;
        }

        if (affectedGrants.Count > 0)
        {
            await _store.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        _logger.LogInformation(
            "Revoked SharePlay link {Code} ({LinkId}) and invalidated {GrantCount} grants.",
            link.Code,
            link.Id,
            affectedGrants.Count);

        return true;
    }

    /// <inheritdoc />
    public async Task<ShareLinkRecord?> ExtendLinkAsync(
        Guid linkId,
        double addHours,
        CancellationToken cancellationToken = default)
    {
        await _store.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        var link = _store.GetLinkById(linkId);
        if (link is null || link.IsRevoked)
        {
            return null;
        }

        var config = _configProvider.Current;
        var now = _utcNowProvider();
        var maxHours = Math.Max(1.0, config.MaxExpirationHours);
        var increment = Math.Clamp(addHours <= 0 ? 24.0 : addHours, MinExpirationHours, maxHours);
        var baseTime = link.ExpiresAtUtc > now ? link.ExpiresAtUtc : now;
        var newExpiry = baseTime.AddHours(increment);
        var maxExpiry = now.AddHours(maxHours);
        if (newExpiry > maxExpiry)
        {
            newExpiry = maxExpiry;
        }

        link.ExpiresAtUtc = newExpiry;

        // Also extend active grants belonging to this link so current viewers stay synced.
        foreach (var grant in _store.GetAllGrants().Where(g => g.ShareLinkId == linkId && !g.IsRevoked && !g.IsDeviceCleanedUp))
        {
            grant.ExpiresAtUtc = newExpiry;
        }

        await _store.UpsertLinkAsync(link, cancellationToken).ConfigureAwait(false);
        return link;
    }

    /// <inheritdoc />
    public async Task<bool> DeleteLinkAsync(Guid linkId, CancellationToken cancellationToken = default)
    {
        await _store.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        if (_store.GetLinkById(linkId) is null)
        {
            return false;
        }

        var removedGrants = await _store.DeleteLinkAsync(linkId, cancellationToken).ConfigureAwait(false);
        foreach (var grant in removedGrants)
        {
            await _accountService.RevokeDeviceTokenAsync(grant.DeviceId, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <inheritdoc />
    public async Task<int> PurgeInactiveLinksAsync(CancellationToken cancellationToken = default)
    {
        await _store.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        var (removedLinks, removedGrants) = await _store.PurgeInactiveLinksAsync(_utcNowProvider(), cancellationToken).ConfigureAwait(false);
        foreach (var grant in removedGrants.Where(g => !g.IsDeviceCleanedUp))
        {
            await _accountService.RevokeDeviceTokenAsync(grant.DeviceId, cancellationToken).ConfigureAwait(false);
        }

        return removedLinks;
    }

    /// <inheritdoc />
    public async Task<int> CleanupExpiredGrantsAsync(CancellationToken cancellationToken = default)
    {
        await _store.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        var now = _utcNowProvider();
        var staleGrants = _store.GetAllGrants()
            .Where(g =>
            {
                if (g.IsDeviceCleanedUp)
                {
                    return false;
                }

                if (g.IsRevoked || g.ExpiresAtUtc <= now)
                {
                    return true;
                }

                var link = _store.GetLinkById(g.ShareLinkId);
                return link is null || link.IsRevoked || link.ExpiresAtUtc <= now;
            })
            .ToList();

        if (staleGrants.Count == 0)
        {
            return 0;
        }

        foreach (var grant in staleGrants)
        {
            grant.IsRevoked = true;
            await _accountService.RevokeDeviceTokenAsync(grant.DeviceId, cancellationToken).ConfigureAwait(false);
            grant.IsDeviceCleanedUp = true;
        }

        await _store.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Cleaned up {Count} expired/revoked SharePlay device grants.", staleGrants.Count);
        return staleGrants.Count;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _redeemLock.Dispose();
    }

    private (List<Guid> MetadataIds, List<Guid> ImageIds) BuildAllowedScopeIds(BaseItem item)
    {
        var metadataIds = new HashSet<Guid> { item.Id };
        var imageIds = new HashSet<Guid> { item.Id };

        if (item is Episode episode)
        {
            if (episode.SeasonId != Guid.Empty)
            {
                metadataIds.Add(episode.SeasonId);
                imageIds.Add(episode.SeasonId);
            }

            if (episode.SeriesId != Guid.Empty)
            {
                metadataIds.Add(episode.SeriesId);
                imageIds.Add(episode.SeriesId);
            }
        }

        try
        {
            var people = _libraryManager.GetPeople(item);
            if (people is not null)
            {
                foreach (var person in people)
                {
                    if (!string.IsNullOrWhiteSpace(person.Name))
                    {
                        var personId = _libraryManager.GetPersonId(person.Name);
                        if (personId != Guid.Empty)
                        {
                            imageIds.Add(personId);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to enumerate cast/crew person IDs for item {ItemId}.", item.Id);
        }

        return (metadataIds.ToList(), imageIds.ToList());
    }

    private static (List<Guid> MetadataIds, List<Guid> ImageIds) BuildCompactCollectionScopeIds(BaseItem item)
    {
        var metadataIds = new List<Guid> { item.Id };
        var imageIds = new List<Guid> { item.Id };

        if (item is Season season && season.SeriesId != Guid.Empty)
        {
            metadataIds.Add(season.SeriesId);
            imageIds.Add(season.SeriesId);
        }

        return (metadataIds, imageIds);
    }

    private string? ResolveSeasonSeriesName(Season season)
    {
        if (!string.IsNullOrWhiteSpace(season.SeriesName))
        {
            return season.SeriesName;
        }

        var parentSeriesId = season.SeriesId != Guid.Empty ? season.SeriesId : season.ParentId;
        if (parentSeriesId != Guid.Empty)
        {
            var series = _libraryManager.GetItemById(parentSeriesId);
            if (!string.IsNullOrWhiteSpace(series?.Name))
            {
                return series.Name;
            }
        }

        return null;
    }

    private static bool IsExcludedCreatorUsername(string? username, PluginConfiguration config)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return true;
        }

        if (string.Equals(username.Trim(), config.ShareUsername?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(config.ExcludedCreatorUsernames))
        {
            return false;
        }

        var excluded = config.ExcludedCreatorUsernames
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return excluded.Any(e => string.Equals(e, username.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private string GenerateUniqueCode()
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var chars = new char[CodeLength];
            var bytes = RandomNumberGenerator.GetBytes(CodeLength);
            for (var i = 0; i < CodeLength; i++)
            {
                chars[i] = CodeAlphabet[bytes[i] % CodeAlphabet.Length];
            }

            var candidate = new string(chars);
            if (_store.GetLinkByCode(candidate) is null)
            {
                return candidate;
            }
        }

        return Guid.NewGuid().ToString("N")[..CodeLength];
    }

    internal static (string HashBase64, string SaltBase64) HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            HashBytes);

        return (Convert.ToBase64String(hash), Convert.ToBase64String(salt));
    }

    internal static bool VerifyPassword(string password, string expectedHashBase64, string saltBase64)
    {
        try
        {
            var salt = Convert.FromBase64String(saltBase64);
            var expectedHash = Convert.FromBase64String(expectedHashBase64);
            var actualHash = Rfc2898DeriveBytes.Pbkdf2(
                password,
                salt,
                Pbkdf2Iterations,
                HashAlgorithmName.SHA256,
                expectedHash.Length);

            return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
