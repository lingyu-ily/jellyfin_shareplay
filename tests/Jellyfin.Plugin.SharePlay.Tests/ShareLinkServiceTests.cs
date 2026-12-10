using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SharePlay.Configuration;
using Jellyfin.Plugin.SharePlay.Models;
using Jellyfin.Plugin.SharePlay.Services;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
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

    [Fact]
    public void IsItemShareable_AllowsSeriesAndSeason_RejectsBoxSetAndGenericFolders()
    {
        using var store = new JsonShareLinkStore(_storePath, NullLogger<JsonShareLinkStore>.Instance);
        using var service = CreateService(store, new PluginConfiguration(), out _, out _);

        Assert.True(service.IsItemShareable(new Movie { Id = Guid.NewGuid(), Name = "Dune" }));
        Assert.True(service.IsItemShareable(new Episode { Id = Guid.NewGuid(), Name = "Pilot" }));
        Assert.True(service.IsItemShareable(new Series { Id = Guid.NewGuid(), Name = "Breaking Bad" }));
        Assert.True(service.IsItemShareable(new Season { Id = Guid.NewGuid(), Name = "Season 1" }));

        Assert.False(service.IsItemShareable(new BoxSet { Id = Guid.NewGuid(), Name = "Marvel Collection" }));
        Assert.False(service.IsItemShareable(new Folder { Id = Guid.NewGuid(), Name = "Random Folder" }));
        Assert.False(service.IsItemShareable(new CollectionFolder { Id = Guid.NewGuid(), Name = "TV Shows" }));
        Assert.False(service.IsItemShareable(new Playlist { Id = Guid.NewGuid(), Name = "Favorites" }));
    }

    [Fact]
    public async Task SeriesLink_CreateRedeemAndResolveScope_AuthorizesSeasonsEpisodesAndCast_AndInvalidatesOnDelete()
    {
        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var admin = CreateUser("admin", isAdmin: true);
        var seriesId = Guid.NewGuid();
        var season1Id = Guid.NewGuid();
        var ep1Id = Guid.NewGuid();
        var ep2Id = Guid.NewGuid();
        var personId = Guid.NewGuid();

        var series = new Series { Id = seriesId, Name = "Breaking Bad" };
        var season1 = new Season { Id = season1Id, Name = "Season 1", SeriesId = seriesId, SeriesName = "Breaking Bad", IndexNumber = 1 };
        var ep1 = new Episode { Id = ep1Id, Name = "Pilot", SeriesId = seriesId, SeasonId = season1Id, ParentIndexNumber = 1, IndexNumber = 1 };
        var ep2 = new Episode { Id = ep2Id, Name = "Cat's in the Bag", SeriesId = seriesId, SeasonId = season1Id, ParentIndexNumber = 1, IndexNumber = 2 };

        using var store = new JsonShareLinkStore(_storePath, NullLogger<JsonShareLinkStore>.Instance);
        using var service = CreateService(store, new PluginConfiguration(), out _, out var libraryMock, () => now);

        var seriesPresent = true;
        libraryMock.Setup(l => l.GetItemById<BaseItem>(seriesId, admin)).Returns(() => seriesPresent ? series : null);
        libraryMock.Setup(l => l.GetItemById(seriesId)).Returns(() => seriesPresent ? series : null);
        libraryMock.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { season1, ep1, ep2 });
        libraryMock.Setup(l => l.GetPeopleByItems(It.IsAny<IReadOnlyList<Guid>>()))
            .Returns(new Dictionary<Guid, IReadOnlyList<PersonInfo>>
            {
                [seriesId] = new[] { new PersonInfo { Name = "Bryan Cranston" } }
            });
        libraryMock.Setup(l => l.GetPersonId("Bryan Cranston")).Returns(personId);

        var link = await service.CreateLinkAsync(
            admin,
            new CreateShareLinkRequest { ItemId = seriesId, ExpirationHours = 24 },
            TestContext.Current.CancellationToken);

        Assert.Equal(ShareScopeKind.Series, link.ScopeKind);
        Assert.Equal("Series", link.ItemType);
        Assert.Equal("Breaking Bad", link.DisplayTitle);

        var redeemed = await service.RedeemAsync(link.Code, null, null, "127.0.0.1", TestContext.Current.CancellationToken);
        Assert.Equal(ShareRedeemStatus.Success, redeemed.Status);
        Assert.Equal(ShareScopeKind.Series, redeemed.Grant!.ScopeKind);

        var active = service.TryResolveActiveGrant(redeemed.Grant.AccessToken);
        Assert.NotNull(active);
        var scope = active!.GetEffectiveScope();
        Assert.Equal(ShareScopeKind.Series, scope.ScopeKind);
        Assert.Equal(1, scope.SeasonCount);
        Assert.Equal(2, scope.EpisodeCount);
        Assert.True(scope.AllowsPlayback(ep1Id));
        Assert.True(scope.AllowsPlayback(ep2Id));
        Assert.False(scope.AllowsPlayback(seriesId));
        Assert.False(scope.AllowsPlayback(season1Id));
        Assert.True(scope.AllowsBrowseContainer(seriesId));
        Assert.True(scope.AllowsBrowseContainer(season1Id));
        Assert.True(scope.AllowsImage(personId));
        Assert.True(scope.AllowsShowSeasons(seriesId));
        Assert.True(scope.AllowsShowEpisodes(seriesId, season1Id, null));
        Assert.True(scope.AllowsShowNextUp(seriesId, null));

        // Simulate Series deleted from Jellyfin and cache TTL expiring -> grant must stop resolving
        seriesPresent = false;
        now = now.AddMinutes(2);
        Assert.Null(service.TryResolveActiveGrant(redeemed.Grant.AccessToken));
    }

    [Fact]
    public async Task SeasonLink_CreateRedeemAndResolveScope_IncludesSpecialsWithinSeasonWhenConfigured()
    {
        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var admin = CreateUser("admin", isAdmin: true);
        var seriesId = Guid.NewGuid();
        var season1Id = Guid.NewGuid();
        var ep1Id = Guid.NewGuid();
        var specialInS1Id = Guid.NewGuid();
        var specialInS2Id = Guid.NewGuid();

        var series = new Series { Id = seriesId, Name = "Doctor Who" };
        var season1 = new Season { Id = season1Id, Name = "Season 1", SeriesId = seriesId, IndexNumber = 1 };
        var ep1 = new Episode { Id = ep1Id, Name = "Rose", SeriesId = seriesId, SeasonId = season1Id, ParentIndexNumber = 1, IndexNumber = 1 };
        var specialInS1 = new Episode { Id = specialInS1Id, Name = "S1 Special", SeriesId = seriesId, ParentIndexNumber = 0, AirsAfterSeasonNumber = 1 };
        var specialInS2 = new Episode { Id = specialInS2Id, Name = "S2 Special", SeriesId = seriesId, ParentIndexNumber = 0, AirsAfterSeasonNumber = 2 };

        var serverConfigMock = new Mock<IServerConfigurationManager>();
        serverConfigMock.SetupGet(c => c.Configuration).Returns(new ServerConfiguration
        {
            DisplaySpecialsWithinSeasons = true
        });

        var libraryMock = new Mock<ILibraryManager>();
        libraryMock.Setup(l => l.GetItemById<BaseItem>(season1Id, admin)).Returns(season1);
        libraryMock.Setup(l => l.GetItemById(season1Id)).Returns(season1);
        libraryMock.Setup(l => l.GetItemById(seriesId)).Returns(series);
        libraryMock.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.ParentIndexNumber == null)))
            .Returns(new List<BaseItem> { ep1 });
        libraryMock.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.ParentIndexNumber == 0)))
            .Returns(new List<BaseItem> { specialInS1, specialInS2 });
        libraryMock.Setup(l => l.GetPeopleByItems(It.IsAny<IReadOnlyList<Guid>>()))
            .Returns(new Dictionary<Guid, IReadOnlyList<PersonInfo>>());

        var scopeResolver = new ShareScopeResolver(
            libraryMock.Object,
            serverConfigMock.Object,
            NullLogger<ShareScopeResolver>.Instance,
            () => now);

        using var store = new JsonShareLinkStore(_storePath, NullLogger<JsonShareLinkStore>.Instance);
        var config = new PluginConfiguration();
        var accountMock = new Mock<IShareAccountService>();
        var shareUserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        accountMock.SetupGet(a => a.IsSharePlayActive).Returns(true);
        accountMock.Setup(a => a.EnsureShareUserAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShareUserIdentity("srv-1", shareUserId, "jellyfin-shareplay"));
        accountMock.Setup(a => a.CreateScopedDeviceTokenAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token-season");

        var configProvider = new Mock<ISharePlayConfigurationProvider>();
        configProvider.SetupGet(c => c.Current).Returns(config);

        using var service = new ShareLinkService(
            store,
            accountMock.Object,
            configProvider.Object,
            libraryMock.Object,
            scopeResolver,
            new SlidingWindowPasswordRateLimiter(),
            NullLogger<ShareLinkService>.Instance,
            () => now);

        var link = await service.CreateLinkAsync(
            admin,
            new CreateShareLinkRequest { ItemId = season1Id, ExpirationHours = 24 },
            TestContext.Current.CancellationToken);

        Assert.Equal(ShareScopeKind.Season, link.ScopeKind);
        Assert.Equal("Doctor Who - Season 1", link.DisplayTitle);

        var redeemed = await service.RedeemAsync(link.Code, null, null, "127.0.0.1", TestContext.Current.CancellationToken);
        var active = service.TryResolveActiveGrant(redeemed.Grant!.AccessToken);
        Assert.NotNull(active);
        var scope = active!.GetEffectiveScope();

        Assert.Equal(ShareScopeKind.Season, scope.ScopeKind);
        Assert.True(scope.AllowsPlayback(ep1Id));
        Assert.True(scope.AllowsPlayback(specialInS1Id));
        Assert.False(scope.AllowsPlayback(specialInS2Id));
        Assert.True(scope.AllowsMetadata(seriesId));
        Assert.False(scope.AllowsBrowseContainer(seriesId));
        Assert.DoesNotContain(seriesId, scope.NavigationItemIds);
        Assert.True(scope.AllowsShowEpisodes(seriesId, season1Id, null));
        Assert.False(scope.AllowsShowSeasons(seriesId));
        Assert.False(scope.AllowsShowNextUp(seriesId, null));
    }

    [Fact]
    public async Task SingleItemShare_WithLinkedAlternateVersions_AllowsAlternateVersionPlaybackAndSubtitles()
    {
        var store = new JsonShareLinkStore(_storePath, NullLogger<JsonShareLinkStore>.Instance);
        var config = new PluginConfiguration { EnableSharePlay = true };
        var service = CreateService(store, config, out _, out var libraryMock);

        var admin = CreateUser("admin", isAdmin: true);
        var primaryMovieId = Guid.NewGuid();
        var altMovieId = Guid.NewGuid();
        var otherMovieId = Guid.NewGuid();

        var movie = new Movie
        {
            Id = primaryMovieId,
            Name = "Interstellar",
            LinkedAlternateVersions =
            [
                new LinkedChild { ItemId = altMovieId }
            ]
        };

        libraryMock.Setup(l => l.GetItemById<BaseItem>(primaryMovieId, admin)).Returns(movie);
        libraryMock.Setup(l => l.GetItemById(primaryMovieId)).Returns(movie);

        var link = await service.CreateLinkAsync(
            admin,
            new CreateShareLinkRequest { ItemId = primaryMovieId, ExpirationHours = 24 },
            TestContext.Current.CancellationToken);

        var redeemed = await service.RedeemAsync(link.Code, null, null, "127.0.0.1", TestContext.Current.CancellationToken);
        var active = service.TryResolveActiveGrant(redeemed.Grant!.AccessToken);
        Assert.NotNull(active);
        var scope = active!.GetEffectiveScope();

        Assert.True(scope.AllowsPlayback(primaryMovieId));
        Assert.True(scope.AllowsPlayback(altMovieId));
        Assert.True(scope.AllowsMetadata(altMovieId));
        Assert.True(scope.AllowsImage(altMovieId));
        Assert.False(scope.AllowsPlayback(otherMovieId));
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
