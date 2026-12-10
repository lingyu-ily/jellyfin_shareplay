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
    [InlineData("GET", "/Items/11111111222233334444555566667777/File")]
    [InlineData("GET", "/Items/11111111222233334444555566667777/Download")]
    [InlineData("POST", "/UserFavoriteItems/11111111222233334444555566667777")]
    [InlineData("DELETE", "/Items/11111111222233334444555566667777")]
    [InlineData("GET", "/Users")]
    [InlineData("GET", "/Audio/11111111222233334444555566667777/stream")]
    [InlineData("POST", "/LiveStreams/Open")]
    public void Classify_SensitiveAndDownloadRoutes_AlwaysForbidden(string method, string path)
    {
        var result = SharePlayRequestClassifier.Classify(method, path);
        Assert.Equal(SharePlayRequestCategory.Forbidden, result.Category);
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

    [Theory]
    [InlineData("/UserViews", SharePlayRequestCategory.EmptyQueryResult)]
    [InlineData("/Items/11111111222233334444555566667777/Similar", SharePlayRequestCategory.EmptyQueryResult)]
    [InlineData("/Shows/11111111222233334444555566667777/Episodes", SharePlayRequestCategory.EmptyQueryResult)]
    [InlineData("/Items/Latest", SharePlayRequestCategory.EmptyArrayResult)]
    [InlineData("/Items/11111111222233334444555566667777/SpecialFeatures", SharePlayRequestCategory.EmptyArrayResult)]
    [InlineData("/Items/11111111222233334444555566667777/ThemeMedia", SharePlayRequestCategory.EmptyThemeMediaResult)]
    public void Classify_CollectionEndpoints_ReturnMatchingEmptyCategory(string path, SharePlayRequestCategory expected)
    {
        var result = SharePlayRequestClassifier.Classify("GET", path);
        Assert.Equal(expected, result.Category);
    }
}
