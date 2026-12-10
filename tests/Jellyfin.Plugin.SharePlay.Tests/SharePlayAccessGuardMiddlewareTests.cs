using System.Text;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.SharePlay.Middleware;
using Jellyfin.Plugin.SharePlay.Models;
using Jellyfin.Plugin.SharePlay.Services;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.SharePlay.Tests;

public sealed class SharePlayAccessGuardMiddlewareTests
{
    private static readonly Guid ShareUserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid RealUserId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid AllowedItemId = Guid.Parse("11111111-2222-3333-4444-555566667777");
    private static readonly Guid OtherItemId = Guid.Parse("99999999-8888-7777-6666-555544443333");
    private static readonly Guid SeriesId = Guid.Parse("22222222-3333-4444-5555-666677778888");
    private static readonly Guid PersonId = Guid.Parse("33333333-4444-5555-6666-777788889999");

    [Fact]
    public async Task InvokeAsync_ActiveGrantRequestsAllowedVideoStream_PassesThrough()
    {
        var nextCalled = false;
        var middleware = CreateMiddleware(() => nextCalled = true);
        var context = CreateContext("GET", $"/Videos/{AllowedItemId:N}/master.m3u8");

        await InvokeAsync(middleware, context, ShareAuth(), CreateActiveGrant());

        Assert.True(nextCalled);
    }

    [Fact]
    public async Task InvokeAsync_ActiveGrantRequestsDifferentVideoStream_Returns403Blocked()
    {
        var nextCalled = false;
        var middleware = CreateMiddleware(() => nextCalled = true);
        var context = CreateContext("GET", $"/Videos/{OtherItemId:N}/stream");

        await InvokeAsync(middleware, context, ShareAuth(), CreateActiveGrant());

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.Equal("true", context.Response.Headers[SharePlayAccessGuardMiddleware.BlockedHeader]);
    }

    [Fact]
    public async Task InvokeAsync_ActiveGrantRequestsDownloadOfAllowedVideo_Returns403Blocked()
    {
        var nextCalled = false;
        var middleware = CreateMiddleware(() => nextCalled = true);
        var context = CreateContext("GET", $"/Items/{AllowedItemId:N}/Download");

        await InvokeAsync(middleware, context, ShareAuth(), CreateActiveGrant());

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_ExpiredShareToken_Returns401WithExpiredHeader()
    {
        var nextCalled = false;
        var middleware = CreateMiddleware(() => nextCalled = true);
        var context = CreateContext("GET", $"/Videos/{AllowedItemId:N}/hls1/main/1.ts");

        await InvokeAsync(middleware, context, ShareAuth(), activeGrant: null, isKnownShareToken: true);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        Assert.Equal("true", context.Response.Headers[SharePlayAccessGuardMiddleware.ExpiredHeader]);
    }

    [Fact]
    public async Task InvokeAsync_EpisodeGrantAllowsParentSeriesMetadataAndPersonImage_BlocksParentPlayback()
    {
        var grant = CreateActiveGrant();

        // Series metadata -> allowed
        var seriesMetaNext = false;
        var ctx1 = CreateContext("GET", $"/Users/{ShareUserId:N}/Items/{SeriesId:N}");
        await InvokeAsync(CreateMiddleware(() => seriesMetaNext = true), ctx1, ShareAuth(), grant);
        Assert.True(seriesMetaNext);

        // Cast person portrait -> allowed
        var personImgNext = false;
        var ctx2 = CreateContext("GET", $"/Items/{PersonId:N}/Images/Primary");
        await InvokeAsync(CreateMiddleware(() => personImgNext = true), ctx2, ShareAuth(), grant);
        Assert.True(personImgNext);

        // Unrelated item image -> blocked
        var otherImgNext = false;
        var ctx3 = CreateContext("GET", $"/Items/{OtherItemId:N}/Images/Primary");
        await InvokeAsync(CreateMiddleware(() => otherImgNext = true), ctx3, ShareAuth(), grant);
        Assert.False(otherImgNext);
        Assert.Equal(StatusCodes.Status403Forbidden, ctx3.Response.StatusCode);

        // Parent series PlaybackInfo -> blocked (playback strictly AllowedItemId only)
        var seriesPlayNext = false;
        var ctx4 = CreateContext("POST", $"/Items/{SeriesId:N}/PlaybackInfo");
        await InvokeAsync(CreateMiddleware(() => seriesPlayNext = true), ctx4, ShareAuth(), grant);
        Assert.False(seriesPlayNext);
        Assert.Equal(StatusCodes.Status403Forbidden, ctx4.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_SimilarItemsQuery_ReturnsEmptyQueryResultJson()
    {
        var nextCalled = false;
        var context = CreateContext("GET", $"/Items/{AllowedItemId:N}/Similar");

        await InvokeAsync(CreateMiddleware(() => nextCalled = true), context, ShareAuth(), CreateActiveGrant());

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync(TestContext.Current.CancellationToken);
        Assert.Contains("\"Items\":[]", body);
    }

    [Fact]
    public async Task InvokeAsync_PlaybackProgress_PingsTranscoderAndReturns204WithoutCallingNext()
    {
        var nextCalled = false;
        var transcodeManager = new Mock<ITranscodeManager>();
        var context = CreateContext("POST", "/Sessions/Playing/Progress");
        var payload = Encoding.UTF8.GetBytes("{\"PlaySessionId\":\"ps-123\",\"IsPaused\":false}");
        context.Request.Body = new MemoryStream(payload);
        context.Request.ContentLength = payload.Length;

        await InvokeAsync(CreateMiddleware(() => nextCalled = true), context, ShareAuth(), CreateActiveGrant(), transcodeManager: transcodeManager);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status204NoContent, context.Response.StatusCode);
        transcodeManager.Verify(t => t.PingTranscodingJob("ps-123", false), Times.Once);
    }

    [Fact]
    public async Task InvokeAsync_ActiveEncodingsDeleteForAnotherDevice_Returns403()
    {
        var nextCalled = false;
        var context = CreateContext("DELETE", "/Videos/ActiveEncodings", "?deviceId=some-other-device");

        await InvokeAsync(CreateMiddleware(() => nextCalled = true), context, ShareAuth(), CreateActiveGrant());

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_RealAuthenticatedUser_PassesThroughUntouched()
    {
        var nextCalled = false;
        var context = CreateContext("DELETE", $"/Items/{OtherItemId:N}");
        var realAuth = new AuthorizationInfo
        {
            IsAuthenticated = true,
            User = new User("realuser", "default", "default") { Id = RealUserId },
            Token = "real-user-token"
        };

        await InvokeAsync(CreateMiddleware(() => nextCalled = true), context, realAuth, activeGrant: null);

        Assert.True(nextCalled);
    }

    private static SharePlayAccessGuardMiddleware CreateMiddleware(Action onNext)
    {
        return new SharePlayAccessGuardMiddleware(
            _ =>
            {
                onNext();
                return Task.CompletedTask;
            },
            NullLogger<SharePlayAccessGuardMiddleware>.Instance);
    }

    private static DefaultHttpContext CreateContext(string method, string path, string queryString = "")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(queryString);
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static AuthorizationInfo ShareAuth()
    {
        return new AuthorizationInfo
        {
            IsAuthenticated = true,
            User = new User("jellyfin-shareplay", "default", "default") { Id = ShareUserId },
            Token = "share-grant-token"
        };
    }

    private static ActiveShareGrantContext CreateActiveGrant()
    {
        var link = new ShareLinkRecord
        {
            Id = Guid.NewGuid(),
            Code = "abc123XYZ789",
            ItemId = AllowedItemId,
            ItemName = "Episode 1",
            ExpiresAtUtc = DateTime.UtcNow.AddHours(2)
        };
        var grant = new ShareGrantRecord
        {
            GrantId = Guid.NewGuid(),
            ShareLinkId = link.Id,
            ShareCode = link.Code,
            AccessToken = "share-grant-token",
            DeviceId = "shareplay-device-1",
            AllowedItemId = AllowedItemId,
            AllowedMetadataItemIds = [AllowedItemId, SeriesId],
            AllowedImageItemIds = [AllowedItemId, SeriesId, PersonId],
            ExpiresAtUtc = link.ExpiresAtUtc
        };
        return new ActiveShareGrantContext(grant, link);
    }

    private static async Task InvokeAsync(
        SharePlayAccessGuardMiddleware middleware,
        HttpContext context,
        AuthorizationInfo authInfo,
        ActiveShareGrantContext? activeGrant,
        bool isKnownShareToken = false,
        Mock<ITranscodeManager>? transcodeManager = null)
    {
        var accountService = new Mock<IShareAccountService>();
        accountService.Setup(a => a.IsShareUser(ShareUserId)).Returns(true);

        var linkService = new Mock<IShareLinkService>();
        linkService.Setup(l => l.TryResolveActiveGrant(authInfo.Token)).Returns(activeGrant);
        linkService.Setup(l => l.IsKnownShareToken(authInfo.Token)).Returns(activeGrant is not null || isKnownShareToken);

        var serverConfig = new Mock<IServerConfigurationManager>();
        serverConfig.Setup(s => s.GetConfiguration("network")).Returns(new NetworkConfiguration { BaseUrl = string.Empty });

        var authContext = new Mock<IAuthorizationContext>();
        authContext.Setup(a => a.GetAuthorizationInfo(context)).ReturnsAsync(authInfo);

        var transcode = transcodeManager ?? new Mock<ITranscodeManager>();

        await middleware.InvokeAsync(
            context,
            accountService.Object,
            linkService.Object,
            serverConfig.Object,
            authContext.Object,
            transcode.Object);
    }
}
