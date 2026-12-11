using Jellyfin.Plugin.SharePlay.Configuration;
using Jellyfin.Plugin.SharePlay.Middleware;
using Jellyfin.Plugin.SharePlay.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Globalization;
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

        DecorateMediaSourceManager(serviceCollection);
    }

    internal static void DecorateMediaSourceManager(IServiceCollection serviceCollection)
    {
        var existingIndex = -1;
        for (var i = serviceCollection.Count - 1; i >= 0; i--)
        {
            if (serviceCollection[i].ServiceType == typeof(IMediaSourceManager))
            {
                existingIndex = i;
                break;
            }
        }

        if (existingIndex < 0)
        {
            return;
        }

        var original = serviceCollection[existingIndex];
        serviceCollection.RemoveAt(existingIndex);

        serviceCollection.Add(new ServiceDescriptor(
            typeof(IMediaSourceManager),
            sp =>
            {
                var inner = ResolveInnerMediaSourceManager(sp, original);
                var ownsInner = original.ImplementationInstance is null;
                return new SharePlayMediaSourceManagerDecorator(
                    inner,
                    sp.GetRequiredService<ISharePlayConfigurationProvider>(),
                    sp.GetService<ILocalizationManager>(),
                    ownsInner);
            },
            original.Lifetime));
    }

    private static IMediaSourceManager ResolveInnerMediaSourceManager(
        IServiceProvider serviceProvider,
        ServiceDescriptor original)
    {
        if (original.ImplementationInstance is IMediaSourceManager instance)
        {
            return instance;
        }

        if (original.ImplementationFactory is not null)
        {
            return (IMediaSourceManager)original.ImplementationFactory(serviceProvider);
        }

        if (original.ImplementationType is not null)
        {
            return (IMediaSourceManager)ActivatorUtilities.CreateInstance(
                serviceProvider,
                original.ImplementationType);
        }

        throw new InvalidOperationException("Unable to construct inner IMediaSourceManager from existing service descriptor.");
    }
}
