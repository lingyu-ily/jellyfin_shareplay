using Jellyfin.Plugin.SharePlay.Api;
using Jellyfin.Plugin.SharePlay.Configuration;
using Jellyfin.Plugin.SharePlay.Models;
using Jellyfin.Plugin.SharePlay.Services;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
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
