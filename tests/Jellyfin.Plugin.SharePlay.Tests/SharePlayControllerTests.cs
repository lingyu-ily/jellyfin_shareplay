using System.Text.Json;
using Jellyfin.Plugin.SharePlay.Api;
using Jellyfin.Plugin.SharePlay.Configuration;
using Jellyfin.Plugin.SharePlay.Models;
using Jellyfin.Plugin.SharePlay.Services;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.SharePlay.Tests;

public sealed class SharePlayControllerTests
{
    [Fact]
    public async Task GetShareEntryPage_UnprotectedActiveLink_EmitsOpenGraphTagsAndReadyState()
    {
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Spirited Away",
            Overview = "A young girl enters a magical world."
        };
        var link = new ShareLinkRecord
        {
            Id = Guid.NewGuid(),
            Code = "TestCode1234",
            ItemId = movie.Id,
            ItemName = movie.Name,
            ItemType = "Movie",
            ExpiresAtUtc = DateTime.UtcNow.AddHours(6)
        };

        var controller = CreateController(link, movie, new PluginConfiguration
        {
            EnableSharePlay = true,
            EnableOpenGraphPreview = true,
            PublicBaseUrl = "https://media.example.com"
        });

        var result = await controller.GetShareEntryPage(link.Code, TestContext.Current.CancellationToken);
        var content = Assert.IsType<ContentResult>(result);

        Assert.Equal(StatusCodes.Status200OK, content.StatusCode);
        Assert.Contains("og:title\" content=\"Spirited Away\"", content.Content);
        Assert.Contains("og:url\" content=\"https://media.example.com/SharePlay/s/TestCode1234\"", content.Content);
        Assert.Contains("\"state\":\"ready\"", content.Content);
    }

    [Fact]
    public async Task GetShareEntryPage_PasswordProtectedWithHideMetadata_HidesTitleInOpenGraph()
    {
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Top Secret Film",
            Overview = "Private plot."
        };
        var (hash, salt) = ShareLinkService.HashPassword("1234");
        var link = new ShareLinkRecord
        {
            Id = Guid.NewGuid(),
            Code = "SecretCode99",
            ItemId = movie.Id,
            ItemName = movie.Name,
            ItemType = "Movie",
            PasswordHash = hash,
            PasswordSalt = salt,
            ExpiresAtUtc = DateTime.UtcNow.AddHours(6)
        };

        var controller = CreateController(link, movie, new PluginConfiguration
        {
            EnableSharePlay = true,
            EnableOpenGraphPreview = true,
            HidePreviewMetadataWhenPasswordProtected = true
        });

        var result = await controller.GetShareEntryPage(link.Code, TestContext.Current.CancellationToken);
        var content = Assert.IsType<ContentResult>(result);

        Assert.Equal(StatusCodes.Status200OK, content.StatusCode);
        Assert.DoesNotContain("Top Secret Film", content.Content);
        Assert.Contains("\"state\":\"password_required\"", content.Content);
    }

    [Fact]
    public async Task GetShareEntryPage_ExpiredLink_Returns410Gone()
    {
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Old Movie" };
        var link = new ShareLinkRecord
        {
            Id = Guid.NewGuid(),
            Code = "ExpiredCode1",
            ItemId = movie.Id,
            ItemName = movie.Name,
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-10)
        };

        var controller = CreateController(link, movie, new PluginConfiguration());
        var result = await controller.GetShareEntryPage(link.Code, TestContext.Current.CancellationToken);
        var content = Assert.IsType<ContentResult>(result);

        Assert.Equal(StatusCodes.Status410Gone, content.StatusCode);
        Assert.Contains("\"state\":\"expired\"", content.Content);
    }

    [Fact]
    public void ShareLinkDto_SerializesCamelCaseUnderJellyfinPascalCaseJsonPolicy()
    {
        var dto = new ShareLinkDto
        {
            Id = Guid.NewGuid(),
            Code = "AbCdEf123456",
            ShareUrl = "https://media.example.com/SharePlay/s/AbCdEf123456",
            ItemId = Guid.NewGuid(),
            DisplayTitle = "Spirited Away",
            ItemType = "Movie",
            ScopeKind = "SingleItem",
            CreatedByUsername = "admin",
            CreatedAtUtc = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc),
            ExpiresAtUtc = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc),
            Status = "Active",
            HasPassword = true,
            MaxViews = 5,
            CurrentViews = 2,
            Note = "For Alice"
        };

        // Simulate Jellyfin's ASP.NET Core JSON options (PropertyNamingPolicy = null / PascalCase)
        var jellyfinOptions = new JsonSerializerOptions { PropertyNamingPolicy = null };
        var json = JsonSerializer.Serialize(dto, jellyfinOptions);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("AbCdEf123456", root.GetProperty("code").GetString());
        Assert.Equal("https://media.example.com/SharePlay/s/AbCdEf123456", root.GetProperty("shareUrl").GetString());
        Assert.Equal("Spirited Away", root.GetProperty("displayTitle").GetString());
        Assert.Equal("SingleItem", root.GetProperty("scopeKind").GetString());
        Assert.Equal("admin", root.GetProperty("createdByUsername").GetString());
        Assert.Equal("Active", root.GetProperty("status").GetString());
        Assert.True(root.GetProperty("hasPassword").GetBoolean());
        Assert.Equal(5, root.GetProperty("maxViews").GetInt32());
        Assert.Equal(2, root.GetProperty("currentViews").GetInt32());
        Assert.Equal("For Alice", root.GetProperty("note").GetString());
        Assert.True(root.TryGetProperty("id", out _));
        Assert.True(root.TryGetProperty("expiresAtUtc", out _));
    }

    [Fact]
    public async Task GetShareEntryPage_SeriesLink_EmitsTvShowOpenGraphType()
    {
        var series = new Series
        {
            Id = Guid.NewGuid(),
            Name = "Severance",
            Overview = "Mark leads a team of office workers."
        };
        var link = new ShareLinkRecord
        {
            Id = Guid.NewGuid(),
            Code = "SeriesCode01",
            ItemId = series.Id,
            ItemName = series.Name,
            ItemType = "Series",
            ScopeKind = ShareScopeKind.Series,
            ExpiresAtUtc = DateTime.UtcNow.AddHours(6)
        };

        var controller = CreateController(link, series, new PluginConfiguration
        {
            EnableSharePlay = true,
            EnableOpenGraphPreview = true,
            PublicBaseUrl = "https://media.example.com"
        });

        var result = await controller.GetShareEntryPage(link.Code, TestContext.Current.CancellationToken);
        var content = Assert.IsType<ContentResult>(result);

        Assert.Equal(StatusCodes.Status200OK, content.StatusCode);
        Assert.Contains("og:type\" content=\"video.tv_show\"", content.Content);
        Assert.Contains("og:title\" content=\"Severance\"", content.Content);
        Assert.Contains("\"state\":\"ready\"", content.Content);
    }

    [Fact]
    public async Task GetPublicSessionStatus_SeriesGrant_ReturnsScopeKindAndAllowedNavigationIds()
    {
        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var epId = Guid.NewGuid();
        var shareUserId = Guid.NewGuid();

        var link = new ShareLinkRecord
        {
            Id = Guid.NewGuid(),
            Code = "SeriesCode02",
            ItemId = seriesId,
            ItemName = "Severance",
            ItemType = "Series",
            ScopeKind = ShareScopeKind.Series,
            ExpiresAtUtc = DateTime.UtcNow.AddHours(6)
        };
        var grant = new ShareGrantRecord
        {
            GrantId = Guid.NewGuid(),
            ShareLinkId = link.Id,
            ShareCode = link.Code,
            AccessToken = "series-token",
            AllowedItemId = seriesId,
            ScopeKind = ShareScopeKind.Series,
            ExpiresAtUtc = link.ExpiresAtUtc
        };
        var scope = new ResolvedShareScope
        {
            ScopeKind = ShareScopeKind.Series,
            RootItemId = seriesId,
            SeriesId = seriesId,
            PlayableItemIds = new HashSet<Guid> { epId },
            NavigationItemIds = new HashSet<Guid> { seriesId, seasonId, epId },
            IsAvailable = true
        };

        var linkService = new Mock<IShareLinkService>();
        linkService.Setup(l => l.InitializeAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        linkService.Setup(l => l.TryResolveActiveGrant("series-token"))
            .Returns(new ActiveShareGrantContext(grant, link, scope));

        var accountService = new Mock<IShareAccountService>();
        accountService.SetupGet(a => a.IsSharePlayActive).Returns(true);

        var configProvider = new Mock<ISharePlayConfigurationProvider>();
        configProvider.SetupGet(c => c.Current).Returns(new PluginConfiguration());

        var serverConfig = new Mock<IServerConfigurationManager>();
        serverConfig.Setup(s => s.GetConfiguration("network")).Returns(new MediaBrowser.Common.Net.NetworkConfiguration { BaseUrl = string.Empty });

        var appHost = new Mock<IServerApplicationHost>();
        appHost.SetupGet(h => h.SystemId).Returns("srv-test");

        var authContext = new Mock<IAuthorizationContext>();
        authContext.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>()))
            .ReturnsAsync(new AuthorizationInfo
            {
                IsAuthenticated = true,
                Token = "series-token",
                User = new Jellyfin.Database.Implementations.Entities.User("jellyfin-shareplay", "default", "default") { Id = shareUserId }
            });

        var controller = new SharePlayController(
            linkService.Object,
            accountService.Object,
            configProvider.Object,
            serverConfig.Object,
            appHost.Object,
            authContext.Object,
            new Mock<IUserManager>().Object,
            new Mock<ILibraryManager>().Object);

        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var actionResult = await controller.GetPublicSessionStatus(TestContext.Current.CancellationToken);
        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var json = JsonSerializer.Serialize(ok.Value);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("active").GetBoolean());
        Assert.Equal("Series", root.GetProperty("scopeKind").GetString());
        Assert.True(root.GetProperty("allowBrowseOtherItems").GetBoolean());
        var navIds = root.GetProperty("allowedNavigationItemIds").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains(seriesId.ToString("N"), navIds);
        Assert.Contains(seasonId.ToString("N"), navIds);
        Assert.Contains(epId.ToString("N"), navIds);
        var playIds = root.GetProperty("allowedPlayableItemIds").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains(epId.ToString("N"), playIds);
    }

    private static SharePlayController CreateController(
        ShareLinkRecord? link,
        BaseItem? item,
        PluginConfiguration config)
    {
        var linkService = new Mock<IShareLinkService>();
        linkService.Setup(l => l.InitializeAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        if (link is not null)
        {
            linkService.Setup(l => l.GetLinkByCode(link.Code)).Returns(link);
        }

        linkService.Setup(l => l.IsItemShareable(item)).Returns(item is not null);

        var accountService = new Mock<IShareAccountService>();
        accountService.SetupGet(a => a.IsSharePlayActive).Returns(config.EnableSharePlay);

        var configProvider = new Mock<ISharePlayConfigurationProvider>();
        configProvider.SetupGet(c => c.Current).Returns(config);

        var serverConfig = new Mock<IServerConfigurationManager>();
        serverConfig.Setup(s => s.GetConfiguration("network")).Returns(new NetworkConfiguration { BaseUrl = string.Empty });

        var appHost = new Mock<IServerApplicationHost>();
        appHost.SetupGet(h => h.SystemId).Returns("srv-test");

        var authContext = new Mock<IAuthorizationContext>();
        var userManager = new Mock<IUserManager>();
        var libraryManager = new Mock<ILibraryManager>();
        if (item is not null)
        {
            libraryManager.Setup(l => l.GetItemById(item.Id)).Returns(item);
        }

        var controller = new SharePlayController(
            linkService.Object,
            accountService.Object,
            configProvider.Object,
            serverConfig.Object,
            appHost.Object,
            authContext.Object,
            userManager.Object,
            libraryManager.Object);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("localhost", 8096);
        return controller;
    }
}
