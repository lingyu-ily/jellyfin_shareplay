using Jellyfin.Plugin.SharePlay.Configuration;
using Jellyfin.Plugin.SharePlay.Middleware;
using Jellyfin.Plugin.SharePlay.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.SharePlay;

/// <summary>
/// Registers SharePlay services, background lifecycle workers, and ASP.NET Core middleware.
/// </summary>
public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<ISharePlayConfigurationProvider, PluginConfigurationProvider>();
        serviceCollection.AddSingleton<IPasswordRateLimiter, SlidingWindowPasswordRateLimiter>();
        serviceCollection.AddSingleton<IShareAccountService, ShareAccountService>();
        serviceCollection.AddSingleton<IShareScopeResolver, ShareScopeResolver>();
        serviceCollection.AddSingleton<IShareLinkStore, JsonShareLinkStore>();
        serviceCollection.AddSingleton<IShareLinkService, ShareLinkService>();
        serviceCollection.AddHostedService<SharePlayStartupHostedService>();
        serviceCollection.AddHostedService<SharePlayCleanupHostedService>();
        serviceCollection.AddTransient<IStartupFilter, SharePlayPipelineStartupFilter>();
    }
}
