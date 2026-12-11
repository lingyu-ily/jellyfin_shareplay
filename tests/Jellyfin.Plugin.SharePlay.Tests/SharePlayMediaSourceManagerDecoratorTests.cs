using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SharePlay.Configuration;
using Jellyfin.Plugin.SharePlay.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.SharePlay.Tests;

public sealed class SharePlayMediaSourceManagerDecoratorTests
{
    [Fact]
    public async Task GetPlaybackMediaSources_ForShareUser_AppliesMultiFallbackSubtitleSelection()
    {
        var config = new PluginConfiguration
        {
            EnableSharePlay = true,
            ShareUsername = "jellyfin-shareplay",
            DefaultSubtitleMode = SubtitlePlaybackMode.Always,
            DefaultSubtitleLanguagePreference = PluginConfiguration.DefaultSubtitleLanguageFallbackPreference
        };

        var movie = new Movie { Id = Guid.NewGuid(), Name = "Test Movie" };
        var shareUser = new User("jellyfin-shareplay", "default", "default") { Id = Guid.NewGuid() };

        var source = CreateSourceWithSubtitles(defaultIndex: 1);

        var inner = new Mock<IMediaSourceManager>();
        inner
            .Setup(m => m.GetPlaybackMediaSources(movie, shareUser, true, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { source });

        var configProvider = new Mock<ISharePlayConfigurationProvider>();
        configProvider.SetupGet(c => c.Current).Returns(config);

        using var decorator = new SharePlayMediaSourceManagerDecorator(inner.Object, configProvider.Object);

        var result = await decorator.GetPlaybackMediaSources(movie, shareUser, true, true, TestContext.Current.CancellationToken);

        Assert.Single(result);
        Assert.Equal(2, result[0].DefaultSubtitleStreamIndex);
    }

    [Fact]
    public void GetStaticMediaSources_ForRegularUser_DoesNotAlterInnerSelection()
    {
        var config = new PluginConfiguration
        {
            EnableSharePlay = true,
            ShareUsername = "jellyfin-shareplay",
            DefaultSubtitleMode = SubtitlePlaybackMode.Always,
            DefaultSubtitleLanguagePreference = PluginConfiguration.DefaultSubtitleLanguageFallbackPreference
        };

        var movie = new Movie { Id = Guid.NewGuid(), Name = "Test Movie" };
        var normalUser = new User("alice", "default", "default") { Id = Guid.NewGuid() };

        var source = CreateSourceWithSubtitles(defaultIndex: 1);

        var inner = new Mock<IMediaSourceManager>();
        inner
            .Setup(m => m.GetStaticMediaSources(movie, true, normalUser))
            .Returns(new[] { source });

        var configProvider = new Mock<ISharePlayConfigurationProvider>();
        configProvider.SetupGet(c => c.Current).Returns(config);

        using var decorator = new SharePlayMediaSourceManagerDecorator(inner.Object, configProvider.Object);

        var result = decorator.GetStaticMediaSources(movie, true, normalUser);

        Assert.Single(result);
        Assert.Equal(1, result[0].DefaultSubtitleStreamIndex);
    }

    [Fact]
    public void SetDefaultAudioAndSubtitleStreamIndices_WhenDisabled_DoesNotAlterInnerSelection()
    {
        var config = new PluginConfiguration
        {
            EnableSharePlay = false,
            ShareUsername = "jellyfin-shareplay",
            DefaultSubtitleMode = SubtitlePlaybackMode.Always,
            DefaultSubtitleLanguagePreference = PluginConfiguration.DefaultSubtitleLanguageFallbackPreference
        };

        var movie = new Movie { Id = Guid.NewGuid(), Name = "Test Movie" };
        var shareUser = new User("jellyfin-shareplay", "default", "default") { Id = Guid.NewGuid() };
        var source = CreateSourceWithSubtitles(defaultIndex: 1);

        var inner = new Mock<IMediaSourceManager>();
        var configProvider = new Mock<ISharePlayConfigurationProvider>();
        configProvider.SetupGet(c => c.Current).Returns(config);

        using var decorator = new SharePlayMediaSourceManagerDecorator(inner.Object, configProvider.Object);

        decorator.SetDefaultAudioAndSubtitleStreamIndices(movie, source, shareUser);

        inner.Verify(m => m.SetDefaultAudioAndSubtitleStreamIndices(movie, source, shareUser), Times.Once);
        Assert.Equal(1, source.DefaultSubtitleStreamIndex);
    }

    [Fact]
    public void DecorateMediaSourceManager_WrapsExistingRegistrationWithoutCircularDependencies()
    {
        var services = new ServiceCollection();
        var innerMock = new Mock<IMediaSourceManager>();
        var config = new PluginConfiguration();
        var configProvider = new Mock<ISharePlayConfigurationProvider>();
        configProvider.SetupGet(c => c.Current).Returns(config);

        services.AddSingleton<IMediaSourceManager>(_ => innerMock.Object);
        services.AddSingleton<ISharePlayConfigurationProvider>(configProvider.Object);

        PluginServiceRegistrator.DecorateMediaSourceManager(services);

        using var provider = services.BuildServiceProvider();
        var resolved = provider.GetRequiredService<IMediaSourceManager>();

        Assert.IsType<SharePlayMediaSourceManagerDecorator>(resolved);
    }

    private static MediaSourceInfo CreateSourceWithSubtitles(int defaultIndex)
    {
        return new MediaSourceInfo
        {
            Id = Guid.NewGuid().ToString("N"),
            DefaultSubtitleStreamIndex = defaultIndex,
            MediaStreams =
            [
                new MediaStream
                {
                    Type = MediaStreamType.Subtitle,
                    Index = 1,
                    Language = "chi",
                    Title = "簡體中文",
                    IsDefault = true,
                    Codec = "subrip",
                    SupportsExternalStream = true
                },
                new MediaStream
                {
                    Type = MediaStreamType.Subtitle,
                    Index = 2,
                    Language = "chi",
                    Title = "繁體中文",
                    IsDefault = false,
                    Codec = "subrip",
                    SupportsExternalStream = true
                }
            ]
        };
    }
}
