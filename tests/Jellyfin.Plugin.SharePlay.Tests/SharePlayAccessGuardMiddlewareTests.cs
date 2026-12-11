using System.Text;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.SharePlay.Configuration;
using Jellyfin.Plugin.SharePlay.Middleware;
using Jellyfin.Plugin.SharePlay.Models;
using Jellyfin.Plugin.SharePlay.Services;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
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
    public async Task InvokeAsync_ActiveEncodingsDeleteWithPlaySessionAndCallerBrowserDevice_KillsJobAndReturns204()
    {
        var nextCalled = false;
        var transcodeManager = new Mock<ITranscodeManager>();
        var browserDeviceId = "browser-device-abc123";
        var playSessionId = "1234567890abcdef1234567890abcdef";
        var context = CreateContext(
            "DELETE",
            "/Videos/ActiveEncodings",
            $"?deviceId={browserDeviceId}&playSessionId={playSessionId}");

        var auth = ShareAuth();
        auth.DeviceId = browserDeviceId;

        await InvokeAsync(
            CreateMiddleware(() => nextCalled = true),
            context,
            auth,
            CreateActiveGrant(),
            transcodeManager: transcodeManager);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status204NoContent, context.Response.StatusCode);
        transcodeManager.Verify(
            t => t.KillTranscodingJobs(browserDeviceId, playSessionId, It.IsAny<Func<string, bool>>()),
            Times.Once);
    }

    [Fact]
    public async Task InvokeAsync_EncodingConfigurationRead_ReturnsSanitizedSubtitleFlagsOnly()
    {
        var nextCalled = false;
        var context = CreateContext("GET", "/System/Configuration/encoding");
        var encodingOptions = new EncodingOptions
        {
            EnableFallbackFont = true,
            EnableSubtitleExtraction = true,
            FallbackFontPath = "/secret/fonts/path",
            TranscodingTempPath = "/secret/transcodes",
            EncoderAppPath = "/usr/bin/ffmpeg"
        };

        await InvokeAsync(
            CreateMiddleware(() => nextCalled = true),
            context,
            ShareAuth(),
            CreateActiveGrant(),
            encodingOptions: encodingOptions);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync(TestContext.Current.CancellationToken);
        Assert.Contains("\"EnableFallbackFont\":true", body);
        Assert.Contains("\"EnableSubtitleExtraction\":true", body);
        Assert.DoesNotContain("/secret/fonts/path", body);
        Assert.DoesNotContain("/secret/transcodes", body);
        Assert.DoesNotContain("/usr/bin/ffmpeg", body);
    }

    [Fact]
    public async Task InvokeAsync_SingleItemGrant_ShowAndChildrenRoutesReturnEmptyQueryResult()
    {
        var grant = CreateActiveGrant();

        foreach (var (path, query) in new[]
        {
            ($"/Shows/{SeriesId:N}/Seasons", ""),
            ($"/Shows/{SeriesId:N}/Episodes", ""),
            ("/Shows/NextUp", $"?SeriesId={SeriesId:N}"),
            ($"/Users/{ShareUserId:N}/Items", $"?ParentId={SeriesId:N}")
        })
        {
            var nextCalled = false;
            var ctx = CreateContext("GET", path, query);
            await InvokeAsync(CreateMiddleware(() => nextCalled = true), ctx, ShareAuth(), grant);

            Assert.False(nextCalled);
            Assert.Equal(StatusCodes.Status200OK, ctx.Response.StatusCode);
            ctx.Response.Body.Seek(0, SeekOrigin.Begin);
            var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync(TestContext.Current.CancellationToken);
            Assert.Contains("\"Items\":[]", body);
        }
    }

    [Fact]
    public async Task InvokeAsync_SeriesGrant_AllowsInScopeBrowsingAndPlayback_BlocksCrossSeriesAndBypassVectors()
    {
        var season1Id = Guid.Parse("44444444-1111-1111-1111-111111111111");
        var ep1Id = Guid.Parse("55555555-1111-1111-1111-111111111111");
        var ep2Id = Guid.Parse("55555555-2222-2222-2222-222222222222");
        var foreignSeriesId = Guid.Parse("77777777-1111-1111-1111-111111111111");
        var foreignSeasonId = Guid.Parse("88888888-1111-1111-1111-111111111111");

        var active = CreateSeriesGrant(SeriesId, season1Id, ep1Id, ep2Id, PersonId);

        // Allowed: Seasons, Episodes (all & scoped season), NextUp, Children, Multi-ID, Playback, Cast image
        foreach (var (method, path, query) in new[]
        {
            ("GET", $"/Shows/{SeriesId:N}/Seasons", $"?userId={ShareUserId:N}"),
            ("GET", $"/Shows/{SeriesId:N}/Episodes", $"?seasonId={season1Id:N}&userId={ShareUserId:N}"),
            ("GET", $"/Shows/{SeriesId:N}/Episodes", ""),
            ("GET", "/Shows/NextUp", $"?SeriesId={SeriesId:N}&UserId={ShareUserId:N}"),
            ("GET", $"/Users/{ShareUserId:N}/Items", $"?ParentId={SeriesId:N}&Recursive=true&IncludeItemTypes=Episode"),
            ("GET", "/Items", $"?ParentId={season1Id:N}"),
            ("GET", "/Items", $"?Ids={ep1Id:N},{ep2Id:N}"),
            ("POST", $"/Items/{ep1Id:N}/PlaybackInfo", ""),
            ("GET", $"/Videos/{ep2Id:N}/master.m3u8", ""),
            ("GET", $"/Items/{PersonId:N}/Images/Primary", "")
        })
        {
            var nextCalled = false;
            var ctx = CreateContext(method, path, query);
            await InvokeAsync(CreateMiddleware(() => nextCalled = true), ctx, ShareAuth(), active);
            Assert.True(nextCalled, $"Expected {method} {path}{query} to be allowed for Series grant");
        }

        // Blocked (403): Foreign seasonId bypass on allowed series, foreign series, mixed Ids, foreign video, download, folder playback
        foreach (var (method, path, query) in new[]
        {
            ("GET", $"/Shows/{SeriesId:N}/Episodes", $"?seasonId={foreignSeasonId:N}"),
            ("GET", $"/Shows/{foreignSeriesId:N}/Seasons", ""),
            ("GET", "/Items", $"?Ids={ep1Id:N},{OtherItemId:N}"),
            ("GET", "/Items", $"?ParentId={foreignSeriesId:N}"),
            ("GET", $"/Videos/{OtherItemId:N}/stream", ""),
            ("POST", $"/Items/{SeriesId:N}/PlaybackInfo", ""),
            ("GET", $"/Items/{ep1Id:N}/Download", "")
        })
        {
            var nextCalled = false;
            var ctx = CreateContext(method, path, query);
            await InvokeAsync(CreateMiddleware(() => nextCalled = true), ctx, ShareAuth(), active);
            Assert.False(nextCalled, $"Expected {method} {path}{query} to be blocked for Series grant");
            Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
        }

        // BoxSet bypass on Items?ParentId=... and NextUp without SeriesId degrade safely to empty QueryResult
        foreach (var (path, query) in new[]
        {
            ("/Items", $"?ParentId={SeriesId:N}&IncludeItemTypes=BoxSet"),
            ("/Shows/NextUp", $"?SeriesId={foreignSeriesId:N}"),
            ("/Shows/NextUp", "")
        })
        {
            var nextCalled = false;
            var ctx = CreateContext("GET", path, query);
            await InvokeAsync(CreateMiddleware(() => nextCalled = true), ctx, ShareAuth(), active);
            Assert.False(nextCalled);
            Assert.Equal(StatusCodes.Status200OK, ctx.Response.StatusCode);
            ctx.Response.Body.Seek(0, SeekOrigin.Begin);
            var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync(TestContext.Current.CancellationToken);
            Assert.Contains("\"Items\":[]", body);
        }
    }

    [Fact]
    public async Task InvokeAsync_SeasonGrant_RestrictsToSingleSeason_ProtectsOtherSeasonsAndParentBrowse()
    {
        var season1Id = Guid.Parse("44444444-1111-1111-1111-111111111111");
        var season2Id = Guid.Parse("44444444-2222-2222-2222-222222222222");
        var ep1Id = Guid.Parse("55555555-1111-1111-1111-111111111111");

        var active = CreateSeasonGrant(SeriesId, season1Id, seasonNumber: 1, ep1Id, PersonId);

        // Allowed: season1 episodes (by seasonId or season number), season1 children, ep1 playback, parent series read-only metadata/image
        foreach (var (method, path, query) in new[]
        {
            ("GET", $"/Shows/{SeriesId:N}/Episodes", $"?seasonId={season1Id:N}"),
            ("GET", $"/Shows/{SeriesId:N}/Episodes", "?season=1"),
            ("GET", "/Items", $"?ParentId={season1Id:N}"),
            ("GET", $"/Videos/{ep1Id:N}/master.m3u8", ""),
            ("GET", $"/Users/{ShareUserId:N}/Items/{SeriesId:N}", ""),
            ("GET", $"/Items/{SeriesId:N}/Images/Backdrop", "")
        })
        {
            var nextCalled = false;
            var ctx = CreateContext(method, path, query);
            await InvokeAsync(CreateMiddleware(() => nextCalled = true), ctx, ShareAuth(), active);
            Assert.True(nextCalled, $"Expected {method} {path}{query} to be allowed for Season grant");
        }

        // Blocked (403): Season 2 episodes, Season 2 number, browsing parent Series children, playing Season/Series directly
        foreach (var (method, path, query) in new[]
        {
            ("GET", $"/Shows/{SeriesId:N}/Episodes", $"?seasonId={season2Id:N}"),
            ("GET", $"/Shows/{SeriesId:N}/Episodes", "?season=2"),
            ("GET", "/Items", $"?ParentId={SeriesId:N}"),
            ("POST", $"/Items/{season1Id:N}/PlaybackInfo", ""),
            ("GET", $"/Videos/{OtherItemId:N}/stream", "")
        })
        {
            var nextCalled = false;
            var ctx = CreateContext(method, path, query);
            await InvokeAsync(CreateMiddleware(() => nextCalled = true), ctx, ShareAuth(), active);
            Assert.False(nextCalled, $"Expected {method} {path}{query} to be blocked for Season grant");
            Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
        }

        // Degraded to empty QueryResult: Shows/{series}/Seasons, Shows/NextUp, and unfiltered Shows/{series}/Episodes
        foreach (var (path, query) in new[]
        {
            ($"/Shows/{SeriesId:N}/Seasons", ""),
            ("/Shows/NextUp", $"?SeriesId={SeriesId:N}"),
            ($"/Shows/{SeriesId:N}/Episodes", "")
        })
        {
            var nextCalled = false;
            var ctx = CreateContext("GET", path, query);
            await InvokeAsync(CreateMiddleware(() => nextCalled = true), ctx, ShareAuth(), active);
            Assert.False(nextCalled);
            Assert.Equal(StatusCodes.Status200OK, ctx.Response.StatusCode);
            ctx.Response.Body.Seek(0, SeekOrigin.Begin);
            var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync(TestContext.Current.CancellationToken);
            Assert.Contains("\"Items\":[]", body);
        }
    }

    [Fact]
    public async Task InvokeAsync_BrowseModeEnabled_AllowsReadOnlyLibraryAndItemBrowsing_BlocksOtherPlaybackDownloadsAndWrites()
    {
        var grant = CreateActiveGrant();
        var otherSeriesId = Guid.Parse("77777777-1111-1111-1111-111111111111");
        var otherPlaylistId = Guid.Parse("66666666-1111-1111-1111-111111111111");

        // Allowed read-only browse + auth flow + in-scope playback
        foreach (var (method, path, query) in new[]
        {
            ("GET", "/UserViews", $"?userId={ShareUserId:N}"),
            ("GET", $"/Users/{ShareUserId:N}/Views", ""),
            ("GET", $"/Users/{ShareUserId:N}/Items", "?IncludeItemTypes=Movie&Recursive=true"),
            ("GET", "/Items", $"?ParentId={otherSeriesId:N}&IncludeItemTypes=Movie"),
            ("GET", "/Items", "?searchTerm=inception"),
            ("GET", "/Search/Hints", "?searchTerm=dune"),
            ("GET", "/Items/Latest", $"?userId={ShareUserId:N}"),
            ("GET", $"/Users/{ShareUserId:N}/Items/{OtherItemId:N}", ""),
            ("GET", $"/Items/{OtherItemId:N}/Images/Primary", ""),
            ("GET", "/Persons/Keanu%20Reeves/Images/Primary", ""),
            ("GET", $"/Items/{OtherItemId:N}/Similar", ""),
            ("GET", $"/Shows/{otherSeriesId:N}/Seasons", $"?userId={ShareUserId:N}"),
            ("GET", $"/Shows/{otherSeriesId:N}/Episodes", ""),
            ("GET", "/Shows/NextUp", $"?userId={ShareUserId:N}"),
            ("GET", "/Genres", ""),
            ("GET", "/Genres/Action", ""),
            ("GET", $"/Playlists/{otherPlaylistId:N}/Items", ""),
            ("GET", "/Users/Public", ""),
            ("POST", "/Users/AuthenticateByName", ""),
            ("POST", "/QuickConnect/Initiate", ""),
            ("GET", "/QuickConnect/Connect", ""),
            ("POST", $"/Items/{AllowedItemId:N}/PlaybackInfo", ""),
            ("GET", $"/Videos/{AllowedItemId:N}/master.m3u8", "")
        })
        {
            var nextCalled = false;
            var ctx = CreateContext(method, path, query);
            await InvokeAsync(CreateMiddleware(() => nextCalled = true), ctx, ShareAuth(), grant, allowBrowseOtherItems: true);
            Assert.True(nextCalled, $"Expected {method} {path}{query} to be allowed in browse mode");
        }

        // Blocked primary playback of non-shared items (403 + BlockedHeader + PlaybackBlockedHeader)
        foreach (var (method, path) in new[]
        {
            ("POST", $"/Items/{OtherItemId:N}/PlaybackInfo"),
            ("GET", $"/Videos/{OtherItemId:N}/stream"),
            ("GET", $"/Videos/{OtherItemId:N}/master.m3u8"),
            ("GET", $"/Audio/{OtherItemId:N}/stream"),
            ("POST", "/LiveStreams/Open")
        })
        {
            var nextCalled = false;
            var ctx = CreateContext(method, path);
            await InvokeAsync(CreateMiddleware(() => nextCalled = true), ctx, ShareAuth(), grant, allowBrowseOtherItems: true);
            Assert.False(nextCalled, $"Expected {method} {path} to be blocked in browse mode");
            Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
            Assert.Equal("true", ctx.Response.Headers[SharePlayAccessGuardMiddleware.BlockedHeader]);
            Assert.Equal("true", ctx.Response.Headers[SharePlayAccessGuardMiddleware.PlaybackBlockedHeader]);
        }

        // Blocked downloads, cross-user spoofing, sensitive admin/user routes, and writes (403 without PlaybackBlockedHeader)
        foreach (var (method, path, query) in new[]
        {
            ("GET", $"/Items/{AllowedItemId:N}/Download", ""),
            ("GET", $"/Items/{OtherItemId:N}/File", ""),
            ("GET", $"/Users/{RealUserId:N}/Views", ""),
            ("GET", $"/Users/{RealUserId:N}/Items", ""),
            ("GET", "/Items", $"?userId={RealUserId:N}"),
            ("GET", "/Users", ""),
            ("GET", "/System/Configuration", ""),
            ("GET", "/Sessions", ""),
            ("GET", $"/Playlists/{otherPlaylistId:N}/Users", ""),
            ("POST", "/QuickConnect/Authorize", ""),
            ("POST", $"/UserFavoriteItems/{OtherItemId:N}", ""),
            ("DELETE", $"/Items/{OtherItemId:N}", "")
        })
        {
            var nextCalled = false;
            var ctx = CreateContext(method, path, query);
            await InvokeAsync(CreateMiddleware(() => nextCalled = true), ctx, ShareAuth(), grant, allowBrowseOtherItems: true);
            Assert.False(nextCalled, $"Expected {method} {path}{query} to be blocked in browse mode");
            Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
            Assert.Equal("true", ctx.Response.Headers[SharePlayAccessGuardMiddleware.BlockedHeader]);
            Assert.False(ctx.Response.Headers.ContainsKey(SharePlayAccessGuardMiddleware.PlaybackBlockedHeader));
        }

        // ThemeMedia and Resume stay empty even in browse mode
        foreach (var path in new[]
        {
            $"/Items/{OtherItemId:N}/ThemeMedia",
            "/UserItems/Resume",
            $"/Items/{OtherItemId:N}/ThemeSongs"
        })
        {
            var nextCalled = false;
            var ctx = CreateContext("GET", path);
            await InvokeAsync(CreateMiddleware(() => nextCalled = true), ctx, ShareAuth(), grant, allowBrowseOtherItems: true);
            Assert.False(nextCalled);
            Assert.Equal(StatusCodes.Status200OK, ctx.Response.StatusCode);
        }
    }

    [Fact]
    public async Task InvokeAsync_BrowseModeEnabled_ExpiredTokenStillReturns401OnBrowseRoutes()
    {
        var nextCalled = false;
        var ctx = CreateContext("GET", "/UserViews");
        await InvokeAsync(
            CreateMiddleware(() => nextCalled = true),
            ctx,
            ShareAuth(),
            activeGrant: null,
            isKnownShareToken: true,
            allowBrowseOtherItems: true);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, ctx.Response.StatusCode);
        Assert.Equal("true", ctx.Response.Headers[SharePlayAccessGuardMiddleware.ExpiredHeader]);
    }

    [Fact]
    public async Task InvokeAsync_StrictMode_BlocksAuthenticationFlowAndBrowseCatalog()
    {
        var grant = CreateActiveGrant();
        foreach (var (method, path) in new[]
        {
            ("GET", "/Users/Public"),
            ("POST", "/Users/AuthenticateByName"),
            ("GET", "/Search/Hints")
        })
        {
            var nextCalled = false;
            var ctx = CreateContext(method, path);
            await InvokeAsync(CreateMiddleware(() => nextCalled = true), ctx, ShareAuth(), grant, allowBrowseOtherItems: false);
            Assert.False(nextCalled);
            Assert.Equal(StatusCodes.Status403Forbidden, ctx.Response.StatusCode);
        }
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

    private static ActiveShareGrantContext CreateSeriesGrant(
        Guid seriesId,
        Guid season1Id,
        Guid ep1Id,
        Guid ep2Id,
        Guid personId)
    {
        var link = new ShareLinkRecord
        {
            Id = Guid.NewGuid(),
            Code = "SeriesCode12",
            ItemId = seriesId,
            ItemName = "Breaking Bad",
            ItemType = "Series",
            ScopeKind = ShareScopeKind.Series,
            ExpiresAtUtc = DateTime.UtcNow.AddHours(2)
        };
        var grant = new ShareGrantRecord
        {
            GrantId = Guid.NewGuid(),
            ShareLinkId = link.Id,
            ShareCode = link.Code,
            AccessToken = "share-grant-token",
            DeviceId = "shareplay-device-series",
            AllowedItemId = seriesId,
            ScopeKind = ShareScopeKind.Series,
            ExpiresAtUtc = link.ExpiresAtUtc
        };
        var scope = new ResolvedShareScope
        {
            ScopeKind = ShareScopeKind.Series,
            RootItemId = seriesId,
            SeriesId = seriesId,
            PlayableItemIds = new HashSet<Guid> { ep1Id, ep2Id },
            ContainerItemIds = new HashSet<Guid> { seriesId, season1Id },
            NavigationItemIds = new HashSet<Guid> { seriesId, season1Id, ep1Id, ep2Id },
            MetadataItemIds = new HashSet<Guid> { seriesId, season1Id, ep1Id, ep2Id },
            ImageItemIds = new HashSet<Guid> { seriesId, season1Id, ep1Id, ep2Id, personId },
            SeasonCount = 1,
            EpisodeCount = 2,
            IsAvailable = true
        };
        return new ActiveShareGrantContext(grant, link, scope);
    }

    private static ActiveShareGrantContext CreateSeasonGrant(
        Guid seriesId,
        Guid seasonId,
        int seasonNumber,
        Guid ep1Id,
        Guid personId)
    {
        var link = new ShareLinkRecord
        {
            Id = Guid.NewGuid(),
            Code = "SeasonCode12",
            ItemId = seasonId,
            ItemName = "Season 1",
            SeriesName = "Breaking Bad",
            SeasonNumber = seasonNumber,
            ItemType = "Season",
            ScopeKind = ShareScopeKind.Season,
            ExpiresAtUtc = DateTime.UtcNow.AddHours(2)
        };
        var grant = new ShareGrantRecord
        {
            GrantId = Guid.NewGuid(),
            ShareLinkId = link.Id,
            ShareCode = link.Code,
            AccessToken = "share-grant-token",
            DeviceId = "shareplay-device-season",
            AllowedItemId = seasonId,
            ScopeKind = ShareScopeKind.Season,
            ExpiresAtUtc = link.ExpiresAtUtc
        };
        var scope = new ResolvedShareScope
        {
            ScopeKind = ShareScopeKind.Season,
            RootItemId = seasonId,
            SeriesId = seriesId,
            SeasonNumber = seasonNumber,
            PlayableItemIds = new HashSet<Guid> { ep1Id },
            ContainerItemIds = new HashSet<Guid> { seasonId },
            NavigationItemIds = new HashSet<Guid> { seasonId, ep1Id },
            MetadataItemIds = new HashSet<Guid> { seriesId, seasonId, ep1Id },
            ImageItemIds = new HashSet<Guid> { seriesId, seasonId, ep1Id, personId },
            SeasonCount = 1,
            EpisodeCount = 1,
            IsAvailable = true
        };
        return new ActiveShareGrantContext(grant, link, scope);
    }

    [Fact]
    public async Task InvokeAsync_ThemeControlStrictScope_AllowsInScopeThemeAndBlocksOutOfScope()
    {
        var grant = CreateActiveGrant();
        var inScopeThemeId = Guid.Parse("44444444-5555-6666-7777-888899990001");
        var outOfScopeThemeId = Guid.Parse("44444444-5555-6666-7777-888899990002");
        var nonThemeAudioId = Guid.Parse("44444444-5555-6666-7777-888899990003");

        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(inScopeThemeId)).Returns(new Audio
        {
            Id = inScopeThemeId,
            ExtraType = ExtraType.ThemeSong,
            OwnerId = SeriesId
        });
        library.Setup(l => l.GetItemById(outOfScopeThemeId)).Returns(new Audio
        {
            Id = outOfScopeThemeId,
            ExtraType = ExtraType.ThemeSong,
            OwnerId = OtherItemId
        });
        library.Setup(l => l.GetItemById(nonThemeAudioId)).Returns(new Audio
        {
            Id = nonThemeAudioId,
            ExtraType = null,
            OwnerId = SeriesId
        });

        // In-scope item themes query -> allowed
        var inScopeQueryNext = false;
        await InvokeAsync(
            CreateMiddleware(() => inScopeQueryNext = true),
            CreateContext("GET", $"/ThemeControl/Items/{AllowedItemId:N}/Themes"),
            ShareAuth(),
            grant,
            libraryManager: library);
        Assert.True(inScopeQueryNext);

        // Out-of-scope item themes query -> blocked in strict mode
        var outScopeQueryNext = false;
        var outCtx = CreateContext("GET", $"/ThemeControl/Items/{OtherItemId:N}/Themes");
        await InvokeAsync(CreateMiddleware(() => outScopeQueryNext = true), outCtx, ShareAuth(), grant, libraryManager: library);
        Assert.False(outScopeQueryNext);
        Assert.Equal(StatusCodes.Status403Forbidden, outCtx.Response.StatusCode);

        // In-scope theme stream -> allowed
        var inScopeStreamNext = false;
        await InvokeAsync(
            CreateMiddleware(() => inScopeStreamNext = true),
            CreateContext("GET", $"/ThemeControl/Stream/{inScopeThemeId:N}"),
            ShareAuth(),
            grant,
            libraryManager: library);
        Assert.True(inScopeStreamNext);

        // Out-of-scope theme stream -> blocked in strict mode, allowed in browse mode
        var outScopeStreamNext = false;
        await InvokeAsync(
            CreateMiddleware(() => outScopeStreamNext = true),
            CreateContext("GET", $"/ThemeControl/Stream/{outOfScopeThemeId:N}"),
            ShareAuth(),
            grant,
            libraryManager: library);
        Assert.False(outScopeStreamNext);

        var browseStreamNext = false;
        await InvokeAsync(
            CreateMiddleware(() => browseStreamNext = true),
            CreateContext("GET", $"/ThemeControl/Stream/{outOfScopeThemeId:N}"),
            ShareAuth(),
            grant,
            allowBrowseOtherItems: true,
            libraryManager: library);
        Assert.True(browseStreamNext);

        // Non-ThemeSong audio -> always blocked even in browse mode
        var nonThemeNext = false;
        await InvokeAsync(
            CreateMiddleware(() => nonThemeNext = true),
            CreateContext("GET", $"/ThemeControl/Stream/{nonThemeAudioId:N}"),
            ShareAuth(),
            grant,
            allowBrowseOtherItems: true,
            libraryManager: library);
        Assert.False(nonThemeNext);
    }

    private static async Task InvokeAsync(
        SharePlayAccessGuardMiddleware middleware,
        HttpContext context,
        AuthorizationInfo authInfo,
        ActiveShareGrantContext? activeGrant,
        bool isKnownShareToken = false,
        Mock<ITranscodeManager>? transcodeManager = null,
        EncodingOptions? encodingOptions = null,
        bool allowBrowseOtherItems = false,
        Mock<ILibraryManager>? libraryManager = null)
    {
        var accountService = new Mock<IShareAccountService>();
        accountService.Setup(a => a.IsShareUser(ShareUserId)).Returns(true);

        var linkService = new Mock<IShareLinkService>();
        linkService.Setup(l => l.TryResolveActiveGrant(authInfo.Token)).Returns(activeGrant);
        linkService.Setup(l => l.IsKnownShareToken(authInfo.Token)).Returns(activeGrant is not null || isKnownShareToken);

        var configProvider = new Mock<ISharePlayConfigurationProvider>();
        configProvider.SetupGet(c => c.Current).Returns(new PluginConfiguration
        {
            AllowBrowseOtherItems = allowBrowseOtherItems
        });

        var serverConfig = new Mock<IServerConfigurationManager>();
        serverConfig.Setup(s => s.GetConfiguration("network")).Returns(new NetworkConfiguration { BaseUrl = string.Empty });
        serverConfig.Setup(s => s.GetConfiguration("encoding")).Returns(encodingOptions ?? new EncodingOptions());

        var authContext = new Mock<IAuthorizationContext>();
        authContext.Setup(a => a.GetAuthorizationInfo(context)).ReturnsAsync(authInfo);

        var transcode = transcodeManager ?? new Mock<ITranscodeManager>();
        var library = libraryManager ?? new Mock<ILibraryManager>();

        await middleware.InvokeAsync(
            context,
            accountService.Object,
            linkService.Object,
            configProvider.Object,
            serverConfig.Object,
            authContext.Object,
            transcode.Object,
            library.Object);
    }
}
