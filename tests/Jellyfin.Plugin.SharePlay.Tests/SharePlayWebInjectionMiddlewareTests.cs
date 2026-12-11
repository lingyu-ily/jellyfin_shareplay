using Jellyfin.Plugin.SharePlay.Middleware;
using Xunit;

namespace Jellyfin.Plugin.SharePlay.Tests;

public sealed class SharePlayWebInjectionMiddlewareTests
{
    [Fact]
    public void InjectAssets_InsertsBootstrapAndScriptsBeforeClosingHead_AndIsIdempotent()
    {
        var shareUserId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var html = "<!DOCTYPE html><html><head><title>Jellyfin</title></head><body></body></html>";

        var injected = SharePlayWebInjectionMiddleware.InjectAssets(html, "/jf", "server-123", shareUserId);
        var injectedAgain = SharePlayWebInjectionMiddleware.InjectAssets(injected, "/jf", "server-123", shareUserId);

        Assert.Contains("id=\"jellyfin-shareplay-bootstrap\"", injected);
        Assert.Contains("/jf/SharePlay/client.css", injected);
        Assert.Contains("/jf/SharePlay/client.js", injected);
        Assert.Contains(shareUserId.ToString("N"), injected);
        Assert.True(injected.IndexOf("jellyfin-shareplay-bootstrap", StringComparison.Ordinal) < injected.IndexOf("</head>", StringComparison.Ordinal));
        Assert.Equal(injected, injectedAgain);
    }

    [Fact]
    public void InjectAssets_CoexistsCleanlyWithGuestVisitInjectedHtml()
    {
        var htmlWithGuest =
            "<!DOCTYPE html><html><head><title>Jellyfin</title>"
            + "<script id=\"jellyfin-guest-visit-bootstrap\">window.__JELLYFIN_GUEST_CONFIG__={};</script>"
            + "</head><body></body></html>";

        var result = SharePlayWebInjectionMiddleware.InjectAssets(htmlWithGuest, "", "server-123", Guid.NewGuid());

        Assert.Contains("id=\"jellyfin-guest-visit-bootstrap\"", result);
        Assert.Contains("id=\"jellyfin-shareplay-bootstrap\"", result);
    }

    [Theory]
    [InlineData(true, "\"allowBrowseOtherItems\":true")]
    [InlineData(false, "\"allowBrowseOtherItems\":false")]
    public void InjectAssets_EmitsAllowBrowseOtherItemsFlag(bool allowBrowse, string expectedFragment)
    {
        var html = "<!DOCTYPE html><html><head></head><body></body></html>";
        var result = SharePlayWebInjectionMiddleware.InjectAssets(
            html,
            string.Empty,
            "server-123",
            Guid.NewGuid(),
            allowBrowse);

        Assert.Contains(expectedFragment, result);
    }
}
