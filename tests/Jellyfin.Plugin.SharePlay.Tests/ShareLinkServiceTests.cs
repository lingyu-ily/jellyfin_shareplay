using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SharePlay.Configuration;
using Jellyfin.Plugin.SharePlay.Models;
using Jellyfin.Plugin.SharePlay.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.SharePlay.Tests;

public sealed class ShareLinkServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _storePath;

    public ShareLinkServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "jellyfin-shareplay-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _storePath = Path.Combine(_tempDir, "store.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    [Fact]
    public void CanUserCreateShareLinks_RespectsAdminDefaultAndExcludesGuestAndShareUsers()
    {
        var config = new PluginConfiguration
        {
            EnableSharePlay = true,
            AllowNonAdminUsersToCreateLinks = false,
            ExcludedCreatorUsernames = "jellyfin-guest"
        };

        var admin = CreateUser("admin", isAdmin: true);
        var regular = CreateUser("alice", isAdmin: false);
        var guest = CreateUser("jellyfin-guest", isAdmin: false);

        using var store = new JsonShareLinkStore(_storePath, NullLogger<JsonShareLinkStore>.Instance);
        using var service = CreateService(store, config, out _, out _);

        Assert.True(service.CanUserCreateShareLinks(admin));
        Assert.False(service.CanUserCreateShareLinks(regular));
        Assert.False(service.CanUserCreateShareLinks(guest));

        config.AllowNonAdminUsersToCreateLinks = true;
        Assert.True(service.CanUserCreateShareLinks(regular));
        Assert.False(service.CanUserCreateShareLinks(guest));
    }

    [Fact]
    public async Task RedeemAsync_EnforcesPasswordRateLimitViewLimitCookieReuseAndRevocation()
    {
        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var config = new PluginConfiguration { DefaultExpirationHours = 24, MaxExpirationHours = 48 };
        var admin = CreateUser("admin", isAdmin: true);
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Inception" };

        using var store = new JsonShareLinkStore(_storePath, NullLogger<JsonShareLinkStore>.Instance);
        using var service = CreateService(
            store,
            config,
            out var accountMock,
            out var libraryMock,
            () => now,
            new SlidingWindowPasswordRateLimiter(maxAttempts: 2, window: TimeSpan.FromMinutes(5)));

        libraryMock.Setup(l => l.GetItemById<BaseItem>(movie.Id, admin)).Returns(movie);
        libraryMock.Setup(l => l.GetItemById(movie.Id)).Returns(movie);
        libraryMock.Setup(l => l.GetPeople(movie)).Returns(Array.Empty<PersonInfo>());

        var link = await service.CreateLinkAsync(
            admin,
            new CreateShareLinkRequest
            {
                ItemId = movie.Id,
                ExpirationHours = 999, // clamped to MaxExpirationHours (48)
                Password = "secret-pin",
                MaxViews = 1,
                Note = "For Alice"
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(now.AddHours(48), link.ExpiresAtUtc);
        Assert.True(link.HasPassword);

        // Missing password -> PasswordRequired
        var missingPwd = await service.RedeemAsync(link.Code, null, null, "10.0.0.1", TestContext.Current.CancellationToken);
        Assert.Equal(ShareRedeemStatus.PasswordRequired, missingPwd.Status);

        // Wrong passwords trigger sliding-window rate limit after 2 attempts
        var bad1 = await service.RedeemAsync(link.Code, "wrong1", null, "10.0.0.1", TestContext.Current.CancellationToken);
        var bad2 = await service.RedeemAsync(link.Code, "wrong2", null, "10.0.0.1", TestContext.Current.CancellationToken);
        var blocked = await service.RedeemAsync(link.Code, "secret-pin", null, "10.0.0.1", TestContext.Current.CancellationToken);
        Assert.Equal(ShareRedeemStatus.InvalidPassword, bad1.Status);
        Assert.Equal(ShareRedeemStatus.InvalidPassword, bad2.Status);
        Assert.Equal(ShareRedeemStatus.RateLimited, blocked.Status);

        // Different IP succeeds with right password
        var ok = await service.RedeemAsync(link.Code, "secret-pin", null, "10.0.0.2", TestContext.Current.CancellationToken);
        Assert.Equal(ShareRedeemStatus.Success, ok.Status);
        Assert.NotNull(ok.Grant);
        Assert.Equal(1, service.GetLinkByCode(link.Code)!.CurrentViews);
        Assert.NotNull(service.TryResolveActiveGrant(ok.Grant.AccessToken));

        // Same browser refreshing with valid HttpOnly cookie secret reuses grant without consuming another view
        var refresh = await service.RedeemAsync(link.Code, null, ok.Grant.GrantCookieSecret, "10.0.0.2", TestContext.Current.CancellationToken);
        Assert.Equal(ShareRedeemStatus.Success, refresh.Status);
        Assert.Equal(ok.Grant.GrantId, refresh.Grant!.GrantId);
        Assert.Equal(1, service.GetLinkByCode(link.Code)!.CurrentViews);

        // New viewer without cookie hits MaxViews = 1
        var secondViewer = await service.RedeemAsync(link.Code, "secret-pin", null, "10.0.0.3", TestContext.Current.CancellationToken);
        Assert.Equal(ShareRedeemStatus.ViewLimitReached, secondViewer.Status);

        // Revoking link immediately invalidates the active grant and revokes the Jellyfin device
        var revoked = await service.RevokeLinkAsync(link.Id, admin, TestContext.Current.CancellationToken);
        Assert.True(revoked);
        Assert.Null(service.TryResolveActiveGrant(ok.Grant.AccessToken));
        accountMock.Verify(a => a.RevokeDeviceTokenAsync(ok.Grant.DeviceId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TryResolveActiveGrant_ReturnsNullImmediatelyOnceClockPassesExpiry()
    {
        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var config = new PluginConfiguration();
        var admin = CreateUser("admin", isAdmin: true);
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Interstellar" };

        using var store = new JsonShareLinkStore(_storePath, NullLogger<JsonShareLinkStore>.Instance);
        using var service = CreateService(store, config, out _, out var libraryMock, () => now);
        libraryMock.Setup(l => l.GetItemById<BaseItem>(movie.Id, admin)).Returns(movie);
        libraryMock.Setup(l => l.GetItemById(movie.Id)).Returns(movie);
        libraryMock.Setup(l => l.GetPeople(movie)).Returns(Array.Empty<PersonInfo>());

        var link = await service.CreateLinkAsync(
            admin,
            new CreateShareLinkRequest { ItemId = movie.Id, ExpirationHours = 1 },
            TestContext.Current.CancellationToken);

        var ok = await service.RedeemAsync(link.Code, null, null, "127.0.0.1", TestContext.Current.CancellationToken);
        Assert.Equal(ShareRedeemStatus.Success, ok.Status);
        Assert.NotNull(service.TryResolveActiveGrant(ok.Grant!.AccessToken));

        // Advance clock past 1 hour
        now = now.AddHours(1).AddSeconds(1);
        Assert.Null(service.TryResolveActiveGrant(ok.Grant.AccessToken));

        var expiredRedeem = await service.RedeemAsync(link.Code, null, null, "127.0.0.1", TestContext.Current.CancellationToken);
        Assert.Equal(ShareRedeemStatus.Expired, expiredRedeem.Status);
    }

    private static User CreateUser(string username, bool isAdmin)
    {
        var user = new User(username, "default", "default") { Id = Guid.NewGuid() };
        user.SetPermission(PermissionKind.IsAdministrator, isAdmin);
        user.SetPermission(PermissionKind.IsDisabled, false);
        return user;
    }

    private static ShareLinkService CreateService(
        JsonShareLinkStore store,
        PluginConfiguration config,
        out Mock<IShareAccountService> accountMock,
        out Mock<ILibraryManager> libraryMock,
        Func<DateTime>? clock = null,
        IPasswordRateLimiter? limiter = null)
    {
        var shareUserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var tokenCounter = 0;

        accountMock = new Mock<IShareAccountService>();
        accountMock.SetupGet(a => a.IsSharePlayActive).Returns(() => config.EnableSharePlay);
        accountMock.Setup(a => a.IsShareUser(shareUserId)).Returns(true);
        accountMock.Setup(a => a.EnsureShareUserAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShareUserIdentity("srv-1", shareUserId, "jellyfin-shareplay"));
        accountMock.Setup(a => a.CreateScopedDeviceTokenAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => $"token-{Interlocked.Increment(ref tokenCounter)}");
        accountMock.Setup(a => a.RevokeDeviceTokenAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var configProvider = new Mock<ISharePlayConfigurationProvider>();
        configProvider.SetupGet(c => c.Current).Returns(config);

        libraryMock = new Mock<ILibraryManager>();

        return new ShareLinkService(
            store,
            accountMock.Object,
            configProvider.Object,
            libraryMock.Object,
            limiter ?? new SlidingWindowPasswordRateLimiter(),
            NullLogger<ShareLinkService>.Instance,
            clock ?? (() => DateTime.UtcNow));
    }
}
