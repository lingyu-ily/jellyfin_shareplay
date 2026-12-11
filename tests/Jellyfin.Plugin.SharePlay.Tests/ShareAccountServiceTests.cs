using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SharePlay.Configuration;
using Jellyfin.Plugin.SharePlay.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.SharePlay.Tests;

public sealed class ShareAccountServiceTests
{
    [Fact]
    public async Task EnsureShareUserAsync_AppliesDefaultSubtitlePreferencesAndDisablesRememberSelection()
    {
        var config = new PluginConfiguration
        {
            EnableSharePlay = true,
            ShareUsername = "jellyfin-shareplay"
        };

        var managedUser = new User("jellyfin-shareplay", "default", "default")
        {
            Id = Guid.NewGuid(),
            SubtitleMode = SubtitlePlaybackMode.Default,
            SubtitleLanguagePreference = string.Empty,
            RememberSubtitleSelections = true
        };

        var userManager = new Mock<IUserManager>();
        userManager.Setup(u => u.GetUserByName("jellyfin-shareplay")).Returns(managedUser);
        userManager.Setup(u => u.GetUserById(managedUser.Id)).Returns(managedUser);
        userManager.Setup(u => u.UpdateUserAsync(managedUser)).Returns(Task.CompletedTask);

        using var service = CreateService(config, userManager);

        var identity = await service.EnsureShareUserAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(identity);
        Assert.Equal(SubtitlePlaybackMode.Always, managedUser.SubtitleMode);
        Assert.Equal("zh-tw", managedUser.SubtitleLanguagePreference);
        Assert.False(managedUser.RememberSubtitleSelections);
        userManager.Verify(u => u.UpdateUserAsync(managedUser), Times.Once);
    }

    [Fact]
    public async Task EnsureShareUserAsync_ReappliesSubtitlePreferencesWhenConfigChanges()
    {
        var config = new PluginConfiguration
        {
            EnableSharePlay = true,
            ShareUsername = "jellyfin-shareplay",
            DefaultSubtitleMode = SubtitlePlaybackMode.Always,
            DefaultSubtitleLanguagePreference = "chi"
        };

        var managedUser = new User("jellyfin-shareplay", "default", "default")
        {
            Id = Guid.NewGuid()
        };

        var userManager = new Mock<IUserManager>();
        userManager.Setup(u => u.GetUserByName("jellyfin-shareplay")).Returns(managedUser);
        userManager.Setup(u => u.GetUserById(managedUser.Id)).Returns(managedUser);
        userManager.Setup(u => u.UpdateUserAsync(managedUser)).Returns(Task.CompletedTask);

        using var service = CreateService(config, userManager);

        await service.EnsureShareUserAsync(TestContext.Current.CancellationToken);
        Assert.Equal(SubtitlePlaybackMode.Always, managedUser.SubtitleMode);
        Assert.Equal("chi", managedUser.SubtitleLanguagePreference);

        // Update configuration and ensure ShareAccountService detects the change without stale cache.
        config.DefaultSubtitleMode = SubtitlePlaybackMode.Smart;
        config.DefaultSubtitleLanguagePreference = "  eng , jpn  ";

        await service.EnsureShareUserAsync(TestContext.Current.CancellationToken);

        Assert.Equal(SubtitlePlaybackMode.Smart, managedUser.SubtitleMode);
        Assert.Equal("eng", managedUser.SubtitleLanguagePreference);
        Assert.False(managedUser.RememberSubtitleSelections);
        userManager.Verify(u => u.UpdateUserAsync(managedUser), Times.Exactly(2));
    }

    private static ShareAccountService CreateService(
        PluginConfiguration config,
        Mock<IUserManager> userManager)
    {
        var sessionManager = new Mock<ISessionManager>();
        var deviceManager = new Mock<IDeviceManager>();
        var transcodeManager = new Mock<ITranscodeManager>();

        var serverConfig = new Mock<IServerConfigurationManager>();
        serverConfig.SetupGet(s => s.Configuration).Returns(new ServerConfiguration
        {
            IsStartupWizardCompleted = true
        });

        var appHost = new Mock<IServerApplicationHost>();
        appHost.SetupGet(a => a.SystemId).Returns("test-server-id");

        var configProvider = new Mock<ISharePlayConfigurationProvider>();
        configProvider.SetupGet(c => c.Current).Returns(config);

        return new ShareAccountService(
            userManager.Object,
            sessionManager.Object,
            deviceManager.Object,
            transcodeManager.Object,
            serverConfig.Object,
            appHost.Object,
            configProvider.Object,
            NullLogger<ShareAccountService>.Instance);
    }
}
