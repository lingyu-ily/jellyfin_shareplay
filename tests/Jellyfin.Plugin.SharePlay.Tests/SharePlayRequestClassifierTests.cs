using Jellyfin.Plugin.SharePlay.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace Jellyfin.Plugin.SharePlay.Tests;

public sealed class SharePlayRequestClassifierTests
{
    private static readonly Guid SampleItemId = Guid.Parse("11111111-2222-3333-4444-555566667777");
    private static readonly Guid SampleUserId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

    [Theory]
    [InlineData("GET", "/web", null)]
    [InlineData("GET", "/web/", null)]
    [InlineData("GET", "/web/index.html", null)]
    [InlineData("GET", "/jellyfin/web/index.html", "/jellyfin")]
    public void Classify_WebIndexHtml_DetectedWithAndWithoutBaseUrl(string method, string path, string? baseUrl)
    {
        var result = SharePlayRequestClassifier.Classify(method, path, baseUrl: baseUrl);
        Assert.Equal(SharePlayRequestCategory.WebIndexHtml, result.Category);
    }

    [Theory]
    [InlineData("POST", "/Items/11111111222233334444555566667777/PlaybackInfo")]
    [InlineData("GET", "/Videos/11111111222233334444555566667777/stream")]
    [InlineData("HEAD", "/Videos/11111111222233334444555566667777/stream.mp4")]
    [InlineData("GET", "/Videos/11111111222233334444555566667777/master.m3u8")]
    [InlineData("GET", "/Videos/11111111222233334444555566667777/hls1/main/0.ts")]
    [InlineData("GET", "/Videos/11111111222233334444555566667777/src1/Subtitles/2/Stream.vtt")]
    [InlineData("GET", "/Videos/11111111222233334444555566667777/src1/Subtitles/2/0/Stream.ass")]
    [InlineData("GET", "/Videos/11111111222233334444555566667777/src1/Subtitles/2/0/Stream.js")]
    [InlineData("GET", "/Videos/11111111222233334444555566667777/src1/Subtitles/2/0/Stream.pgssub")]
    [InlineData("GET", "/Videos/11111111222233334444555566667777/src1/Subtitles/2/subtitles.m3u8")]
    [InlineData("GET", "/Videos/11111111222233334444555566667777/src1/Attachments/3")]
    [InlineData("GET", "/Videos/11111111222233334444555566667777/Trickplay/320/0.jpg")]
    [InlineData("GET", "/MediaSegments/11111111222233334444555566667777")]
    public void Classify_VideoPlaybackRoutes_ExtractsItemId(string method, string path)
    {
        var result = SharePlayRequestClassifier.Classify(method, path);
        Assert.Equal(SharePlayRequestCategory.ItemPlaybackOrStream, result.Category);
        Assert.Equal(SampleItemId, result.ItemId);
    }

    [Theory]
    [InlineData("GET", "/ThemeControl/client.js")]
    [InlineData("GET", "/ThemeControl/client.css")]
    [InlineData("GET", "/ThemeControl/Config")]
    public void Classify_ThemeControlPublicAssets_AllowedAsSystemBootstrap(string method, string path)
    {
        var result = SharePlayRequestClassifier.Classify(method, path);
        Assert.Equal(SharePlayRequestCategory.SystemBootstrapRead, result.Category);
    }

    [Fact]
    public void Classify_ThemeControlScopedRoutes_ExtractsItemId()
    {
        var themes = SharePlayRequestClassifier.Classify("GET", $"/ThemeControl/Items/{SampleItemId:N}/Themes");
        Assert.Equal(SharePlayRequestCategory.ThemeControlItemThemesRead, themes.Category);
        Assert.Equal(SampleItemId, themes.ItemId);

        var stream = SharePlayRequestClassifier.Classify("GET", $"/ThemeControl/Stream/{SampleItemId:N}");
        Assert.Equal(SharePlayRequestCategory.ThemeControlStreamRead, stream.Category);
        Assert.Equal(SampleItemId, stream.ItemId);

        var postBlocked = SharePlayRequestClassifier.Classify("POST", $"/ThemeControl/Items/{SampleItemId:N}/Themes");
        Assert.Equal(SharePlayRequestCategory.Forbidden, postBlocked.Category);
    }

    [Theory]
    [InlineData("GET", "/Items/11111111222233334444555566667777/File")]
    [InlineData("GET", "/Items/11111111222233334444555566667777/Download")]
    [InlineData("POST", "/UserFavoriteItems/11111111222233334444555566667777")]
    [InlineData("DELETE", "/Items/11111111222233334444555566667777")]
    [InlineData("GET", "/Users")]
    [InlineData("GET", "/System/Configuration")]
    [InlineData("GET", "/System/Configuration/network")]
    [InlineData("POST", "/System/Configuration/encoding")]
    [InlineData("GET", "/Audio/11111111222233334444555566667777/stream")]
    [InlineData("POST", "/LiveStreams/Open")]
    public void Classify_SensitiveAndDownloadRoutes_AlwaysForbidden(string method, string path)
    {
        var result = SharePlayRequestClassifier.Classify(method, path);
        Assert.Equal(SharePlayRequestCategory.Forbidden, result.Category);
    }

    [Theory]
    [InlineData("GET", "/System/Configuration/encoding", null)]
    [InlineData("HEAD", "/System/Configuration/encoding", null)]
    [InlineData("GET", "/jellyfin/System/Configuration/encoding", "/jellyfin")]
    public void Classify_EncodingConfigurationRead_ClassifiesAsEncodingSubtitleConfigRead(string method, string path, string? baseUrl)
    {
        var result = SharePlayRequestClassifier.Classify(method, path, baseUrl: baseUrl);
        Assert.Equal(SharePlayRequestCategory.EncodingSubtitleConfigRead, result.Category);
    }

    [Theory]
    [InlineData("GET", "/FallbackFont/Fonts")]
    [InlineData("GET", "/FallbackFont/Fonts/NotoSansTC.woff2")]
    public void Classify_FallbackFontRoutes_ClassifiesAsSystemBootstrapRead(string method, string path)
    {
        var result = SharePlayRequestClassifier.Classify(method, path);
        Assert.Equal(SharePlayRequestCategory.SystemBootstrapRead, result.Category);
    }

    [Fact]
    public void Classify_ItemsCollectionWithSingleIdsQuery_ClassifiesAsItemMetadataRead()
    {
        var query = new QueryCollection(new Dictionary<string, StringValues>
        {
            ["Ids"] = SampleItemId.ToString("N")
        });

        var result = SharePlayRequestClassifier.Classify("GET", $"/Users/{SampleUserId:N}/Items", query);
        Assert.Equal(SharePlayRequestCategory.ItemMetadataRead, result.Category);
        Assert.Equal(SampleItemId, result.ItemId);
        Assert.Equal(SampleUserId, result.RouteUserId);
    }

    [Fact]
    public void Classify_ItemsCollectionWithoutSingleIds_ClassifiesAsEmptyQueryResult()
    {
        var result = SharePlayRequestClassifier.Classify("GET", $"/Users/{SampleUserId:N}/Items");
        Assert.Equal(SharePlayRequestCategory.EmptyQueryResult, result.Category);
    }

    [Fact]
    public void Classify_ItemsCollectionWithMultipleIdsQuery_ClassifiesAsItemMetadataRead()
    {
        var secondId = Guid.Parse("22222222-3333-4444-5555-666677778888");
        var query = new QueryCollection(new Dictionary<string, StringValues>
        {
            ["Ids"] = $"{SampleItemId:N},{secondId:N}"
        });

        var result = SharePlayRequestClassifier.Classify("GET", $"/Users/{SampleUserId:N}/Items", query);
        Assert.Equal(SharePlayRequestCategory.ItemMetadataRead, result.Category);
        Assert.NotNull(result.ItemIds);
        Assert.Equal(2, result.ItemIds!.Count);
        Assert.Contains(SampleItemId, result.ItemIds);
        Assert.Contains(secondId, result.ItemIds);
    }

    [Fact]
    public void Classify_ItemsCollectionWithParentId_ClassifiesAsItemChildrenRead()
    {
        var query = new QueryCollection(new Dictionary<string, StringValues>
        {
            ["ParentId"] = SampleItemId.ToString("N"),
            ["IncludeItemTypes"] = "Episode"
        });

        var result = SharePlayRequestClassifier.Classify("GET", $"/Users/{SampleUserId:N}/Items", query);
        Assert.Equal(SharePlayRequestCategory.ItemChildrenRead, result.Category);
        Assert.Equal(SampleItemId, result.ParentId);
        Assert.Equal(SampleUserId, result.RouteUserId);
    }

    [Theory]
    [InlineData("BoxSet", null)]
    [InlineData("Playlist", null)]
    [InlineData("Episode", "breaking")]
    public void Classify_ItemsCollectionWithBoxSetPlaylistOrSearchTerm_DegradesToEmptyQueryResult(
        string includeItemTypes,
        string? searchTerm)
    {
        var dict = new Dictionary<string, StringValues>
        {
            ["ParentId"] = SampleItemId.ToString("N"),
            ["IncludeItemTypes"] = includeItemTypes
        };
        if (searchTerm is not null)
        {
            dict["searchTerm"] = searchTerm;
        }

        var result = SharePlayRequestClassifier.Classify("GET", "/Items", new QueryCollection(dict));
        Assert.Equal(SharePlayRequestCategory.EmptyQueryResult, result.Category);
    }

    [Fact]
    public void Classify_ShowRoutes_ExtractSeriesSeasonAndUserIds()
    {
        var seasonId = Guid.Parse("22222222-3333-4444-5555-666677778888");

        var seasonsResult = SharePlayRequestClassifier.Classify(
            "GET",
            $"/Shows/{SampleItemId:N}/Seasons",
            new QueryCollection(new Dictionary<string, StringValues> { ["userId"] = SampleUserId.ToString("N") }));
        Assert.Equal(SharePlayRequestCategory.ShowSeasonsRead, seasonsResult.Category);
        Assert.Equal(SampleItemId, seasonsResult.ItemId);
        Assert.Equal(SampleUserId, seasonsResult.QueryUserId);

        var episodesResult = SharePlayRequestClassifier.Classify(
            "GET",
            $"/Shows/{SampleItemId:N}/Episodes",
            new QueryCollection(new Dictionary<string, StringValues>
            {
                ["seasonId"] = seasonId.ToString("N"),
                ["season"] = "1",
                ["userId"] = SampleUserId.ToString("N")
            }));
        Assert.Equal(SharePlayRequestCategory.ShowEpisodesRead, episodesResult.Category);
        Assert.Equal(SampleItemId, episodesResult.ItemId);
        Assert.Equal(seasonId, episodesResult.SeasonId);
        Assert.Equal(1, episodesResult.SeasonNumber);
        Assert.Equal(SampleUserId, episodesResult.QueryUserId);

        var badSeasonIdResult = SharePlayRequestClassifier.Classify(
            "GET",
            $"/Shows/{SampleItemId:N}/Episodes",
            new QueryCollection(new Dictionary<string, StringValues> { ["seasonId"] = "not-a-guid" }));
        Assert.Equal(SharePlayRequestCategory.Forbidden, badSeasonIdResult.Category);

        var nextUpResult = SharePlayRequestClassifier.Classify(
            "GET",
            "/Shows/NextUp",
            new QueryCollection(new Dictionary<string, StringValues> { ["SeriesId"] = SampleItemId.ToString("N") }));
        Assert.Equal(SharePlayRequestCategory.ShowNextUpRead, nextUpResult.Category);
        Assert.Equal(SampleItemId, nextUpResult.ItemId);
    }

    [Theory]
    [InlineData("/UserViews", SharePlayRequestCategory.EmptyQueryResult)]
    [InlineData("/Items/11111111222233334444555566667777/Similar", SharePlayRequestCategory.EmptyQueryResult)]
    [InlineData("/Shows/Upcoming", SharePlayRequestCategory.EmptyQueryResult)]
    [InlineData("/Items/Latest", SharePlayRequestCategory.EmptyArrayResult)]
    [InlineData("/Items/11111111222233334444555566667777/SpecialFeatures", SharePlayRequestCategory.EmptyArrayResult)]
    [InlineData("/Items/11111111222233334444555566667777/ThemeMedia", SharePlayRequestCategory.EmptyThemeMediaResult)]
    public void Classify_CollectionEndpoints_ReturnMatchingEmptyCategory(string path, SharePlayRequestCategory expected)
    {
        var result = SharePlayRequestClassifier.Classify("GET", path);
        Assert.Equal(expected, result.Category);
    }

    [Theory]
    [InlineData("/Search/Hints")]
    [InlineData("/Items/Suggestions")]
    [InlineData("/Items/Counts")]
    [InlineData("/Items/Root")]
    [InlineData("/Items/11111111222233334444555566667777/Ancestors")]
    [InlineData("/Items/11111111222233334444555566667777/Collections")]
    [InlineData("/Movies/11111111222233334444555566667777/Similar")]
    [InlineData("/Genres/Action")]
    [InlineData("/Persons/Keanu%20Reeves")]
    [InlineData("/Persons/Keanu%20Reeves/Images/Primary")]
    [InlineData("/Years/2024")]
    [InlineData("/Artists/AlbumArtists")]
    [InlineData("/Playlists/11111111222233334444555566667777/Items")]
    [InlineData("/UserItems/11111111222233334444555566667777/UserData")]
    public void Classify_BrowseCatalogEndpoints_ClassifyAsBrowseCatalogRead(string path)
    {
        var result = SharePlayRequestClassifier.Classify("GET", path);
        Assert.Equal(SharePlayRequestCategory.BrowseCatalogRead, result.Category);
        Assert.True(result.AllowInBrowseMode);
    }

    [Theory]
    [InlineData("/UserViews", true)]
    [InlineData("/Items/Latest", true)]
    [InlineData("/Items/11111111222233334444555566667777/Similar", true)]
    [InlineData("/Items/11111111222233334444555566667777/ThemeMedia", false)]
    [InlineData("/Items/11111111222233334444555566667777/ThemeSongs", false)]
    [InlineData("/Items/11111111222233334444555566667777/ThemeVideos", false)]
    [InlineData("/Items/11111111222233334444555566667777/Intros", false)]
    [InlineData("/UserItems/Resume", false)]
    public void Classify_BrowseModeFlag_DistinguishesCatalogFromAlwaysEmptyEndpoints(string path, bool expectedAllowInBrowse)
    {
        var result = SharePlayRequestClassifier.Classify("GET", path);
        Assert.Equal(expectedAllowInBrowse, result.AllowInBrowseMode);
    }

    [Theory]
    [InlineData("GET", "/Users/Public")]
    [InlineData("POST", "/Users/AuthenticateByName")]
    [InlineData("POST", "/Users/AuthenticateWithQuickConnect")]
    [InlineData("POST", "/Users/ForgotPassword")]
    [InlineData("POST", "/QuickConnect/Initiate")]
    [InlineData("GET", "/QuickConnect/Connect")]
    public void Classify_AuthenticationFlowRoutes_ClassifyAsAuthenticationFlow(string method, string path)
    {
        var result = SharePlayRequestClassifier.Classify(method, path);
        Assert.Equal(SharePlayRequestCategory.AuthenticationFlow, result.Category);
        Assert.True(result.AllowInBrowseMode);
    }

    [Theory]
    [InlineData("POST", "/QuickConnect/Authorize")]
    [InlineData("GET", "/Playlists/11111111222233334444555566667777/Users")]
    [InlineData("GET", "/Playlists/11111111222233334444555566667777/Users/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")]
    public void Classify_SensitiveQuickConnectAuthorizeAndPlaylistUsers_RemainForbidden(string method, string path)
    {
        var result = SharePlayRequestClassifier.Classify(method, path);
        Assert.Equal(SharePlayRequestCategory.Forbidden, result.Category);
    }

    [Theory]
    [InlineData("POST", "/Items/11111111222233334444555566667777/PlaybackInfo", true)]
    [InlineData("GET", "/Videos/11111111222233334444555566667777/stream", true)]
    [InlineData("GET", "/Videos/11111111222233334444555566667777/master.m3u8", true)]
    [InlineData("GET", "/Audio/11111111222233334444555566667777/stream", true)]
    [InlineData("POST", "/LiveStreams/Open", true)]
    [InlineData("GET", "/MediaSegments/11111111222233334444555566667777", false)]
    [InlineData("GET", "/Videos/11111111222233334444555566667777/Trickplay/320/0.jpg", false)]
    [InlineData("GET", "/Videos/11111111222233334444555566667777/AdditionalParts", false)]
    public void Classify_PrimaryPlaybackFlag_OnlyTagsActualPlaybackTriggers(string method, string path, bool expectedPrimary)
    {
        var result = SharePlayRequestClassifier.Classify(method, path);
        Assert.Equal(expectedPrimary, result.IsPrimaryPlayback);
    }
}
