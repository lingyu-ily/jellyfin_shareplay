using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.SharePlay.Configuration;
using Jellyfin.Plugin.SharePlay.Services;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.SharePlay.Middleware;

/// <summary>
/// Injects SharePlay's lightweight bootstrap configuration, stylesheet, and client script into
/// Jellyfin Web's <c>index.html</c> without modifying any files on disk.
/// </summary>
public sealed class SharePlayWebInjectionMiddleware
{
    private const string ScriptMarker = "id=\"jellyfin-shareplay-bootstrap\"";
    private static readonly string AssetVersion = typeof(SharePlayWebInjectionMiddleware).Assembly.GetName().Version?.ToString() ?? "1.0.0.0";

    private readonly RequestDelegate _next;
    private readonly ILogger<SharePlayWebInjectionMiddleware> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SharePlayWebInjectionMiddleware"/> class.
    /// </summary>
    public SharePlayWebInjectionMiddleware(
        RequestDelegate next,
        ILogger<SharePlayWebInjectionMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    /// <summary>
    /// Intercepts Jellyfin Web <c>index.html</c> responses and injects SharePlay assets.
    /// </summary>
    public async Task InvokeAsync(
        HttpContext context,
        IShareAccountService accountService,
        ISharePlayConfigurationProvider configProvider,
        IServerConfigurationManager serverConfigurationManager,
        IServerApplicationHost applicationHost)
    {
        if (!accountService.IsSharePlayActive)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var baseUrl = serverConfigurationManager.GetNetworkConfiguration().BaseUrl ?? string.Empty;
        var classification = SharePlayRequestClassifier.Classify(
            context.Request.Method,
            context.Request.Path.Value,
            context.Request.Query,
            baseUrl);

        if (classification.Category != SharePlayRequestCategory.WebIndexHtml)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        Guid? shareUserId = accountService.CachedShareUserId;
        if (!shareUserId.HasValue)
        {
            try
            {
                var identity = await accountService.EnsureShareUserAsync(context.RequestAborted).ConfigureAwait(false);
                shareUserId = identity?.UserId;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "SharePlay user warm-up skipped during index.html injection.");
            }
        }

        // Prevent downstream compression or 304 Not Modified so we always receive plain HTML to inject into.
        context.Request.Headers.Remove(HeaderNames.AcceptEncoding);
        context.Request.Headers.Remove(HeaderNames.IfNoneMatch);
        context.Request.Headers.Remove(HeaderNames.IfModifiedSince);

        var originalBody = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;

        try
        {
            await _next(context).ConfigureAwait(false);

            buffer.Seek(0, SeekOrigin.Begin);

            if (context.Response.StatusCode == StatusCodes.Status200OK
                && IsHtmlResponse(context.Response.ContentType))
            {
                using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                var html = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);

                var injectedHtml = InjectAssets(
                    html,
                    baseUrl,
                    applicationHost.SystemId,
                    shareUserId,
                    configProvider.Current.AllowBrowseOtherItems);
                var outputBytes = Encoding.UTF8.GetBytes(injectedHtml);

                context.Response.Headers.Remove(HeaderNames.ETag);
                context.Response.Headers.Remove(HeaderNames.ContentEncoding);
                context.Response.Headers[HeaderNames.CacheControl] = "no-cache, no-store, must-revalidate";
                context.Response.ContentLength = outputBytes.Length;

                context.Response.Body = originalBody;
                await originalBody.WriteAsync(outputBytes, context.RequestAborted).ConfigureAwait(false);
                return;
            }

            context.Response.Body = originalBody;
            await buffer.CopyToAsync(originalBody, context.RequestAborted).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = originalBody;
        }
    }

    internal static string InjectAssets(
        string html,
        string baseUrl,
        string serverId,
        Guid? shareUserId,
        bool allowBrowseOtherItems = true)
    {
        if (string.IsNullOrEmpty(html) || html.Contains(ScriptMarker, StringComparison.OrdinalIgnoreCase))
        {
            return html;
        }

        var normalizedBaseUrl = NormalizeBaseUrlPrefix(baseUrl);
        var bootstrapPayload = new
        {
            enabled = true,
            serverId = serverId ?? string.Empty,
            shareUserId = shareUserId.HasValue && shareUserId.Value != Guid.Empty ? shareUserId.Value.ToString("N") : string.Empty,
            baseUrl = normalizedBaseUrl,
            allowBrowseOtherItems
        };

        var json = JsonSerializer.Serialize(bootstrapPayload)
            .Replace("</", "<\\/", StringComparison.Ordinal);

        var snippet = $$"""
<link rel="stylesheet" href="{{normalizedBaseUrl}}/SharePlay/client.css?v={{AssetVersion}}" />
<script {{ScriptMarker}}>
(function () {
  window.__JELLYFIN_SHAREPLAY_CONFIG__ = {{json}};
})();
</script>
<script src="{{normalizedBaseUrl}}/SharePlay/client.js?v={{AssetVersion}}" defer></script>
""";

        var headCloseIndex = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (headCloseIndex >= 0)
        {
            return html.Insert(headCloseIndex, snippet + "\n");
        }

        var bodyCloseIndex = html.IndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        if (bodyCloseIndex >= 0)
        {
            return html.Insert(bodyCloseIndex, snippet + "\n");
        }

        return html + "\n" + snippet;
    }

    private static string NormalizeBaseUrlPrefix(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return string.Empty;
        }

        var trimmed = baseUrl.Trim().Trim('/');
        return string.IsNullOrEmpty(trimmed) ? string.Empty : "/" + trimmed;
    }

    private static bool IsHtmlResponse(string? contentType)
    {
        return !string.IsNullOrWhiteSpace(contentType)
               && contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }
}
