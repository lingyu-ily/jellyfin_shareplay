using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SharePlay.Services;

/// <summary>
/// Periodically cleans up expired SharePlay device tokens and lingering FFmpeg transcoding jobs.
/// </summary>
public sealed class SharePlayCleanupHostedService : BackgroundService
{
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(2);

    private readonly IShareLinkService _linkService;
    private readonly ILogger<SharePlayCleanupHostedService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SharePlayCleanupHostedService"/> class.
    /// </summary>
    public SharePlayCleanupHostedService(
        IShareLinkService linkService,
        ILogger<SharePlayCleanupHostedService> logger)
    {
        _linkService = linkService;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(CleanupInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false);
                await _linkService.CleanupExpiredGrantsAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error during SharePlay expired grant cleanup cycle.");
            }
        }
    }
}
