using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SharePlay.Services;

/// <summary>
/// Warms up the managed SharePlay account and loads persisted links on Jellyfin startup.
/// </summary>
public sealed class SharePlayStartupHostedService : IHostedService
{
    private readonly IShareAccountService _accountService;
    private readonly IShareLinkService _linkService;
    private readonly ILogger<SharePlayStartupHostedService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SharePlayStartupHostedService"/> class.
    /// </summary>
    public SharePlayStartupHostedService(
        IShareAccountService accountService,
        IShareLinkService linkService,
        ILogger<SharePlayStartupHostedService> logger)
    {
        _accountService = accountService;
        _linkService = linkService;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (Plugin.Instance is not null)
        {
            Plugin.Instance.ConfigurationChanged += OnPluginConfigurationChanged;
        }

        try
        {
            await _linkService.InitializeAsync(cancellationToken).ConfigureAwait(false);
            var identity = await _accountService.EnsureShareUserAsync(cancellationToken).ConfigureAwait(false);
            if (identity is not null)
            {
                _logger.LogInformation(
                    "SharePlay ready. Managed share user: {Username} ({UserId}).",
                    identity.Username,
                    identity.UserId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SharePlay startup warm-up skipped; will retry on first request.");
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (Plugin.Instance is not null)
        {
            Plugin.Instance.ConfigurationChanged -= OnPluginConfigurationChanged;
        }

        return Task.CompletedTask;
    }

    private void OnPluginConfigurationChanged(object? sender, BasePluginConfiguration e)
    {
        _accountService.InvalidateCache();
        _ = Task.Run(async () =>
        {
            try
            {
                await _accountService.EnsureShareUserAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to refresh SharePlay account after configuration update.");
            }
        });
    }
}
