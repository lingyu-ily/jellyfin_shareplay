using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.SharePlay.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.SharePlay.Services;

/// <summary>
/// Decorates Jellyfin's <see cref="IMediaSourceManager"/> so requests made on behalf of the managed
/// SharePlay account apply the configured ordered multi-language subtitle fallback chain.
/// All non-SharePlay users pass straight through unchanged.
/// </summary>
public sealed class SharePlayMediaSourceManagerDecorator : IMediaSourceManager, IDisposable
{
    private const string DefaultShareUsername = "jellyfin-shareplay";

    private readonly IMediaSourceManager _inner;
    private readonly ISharePlayConfigurationProvider _configProvider;
    private readonly ILocalizationManager? _localizationManager;
    private readonly bool _ownsInner;

    /// <summary>
    /// Initializes a new instance of the <see cref="SharePlayMediaSourceManagerDecorator"/> class.
    /// </summary>
    public SharePlayMediaSourceManagerDecorator(
        IMediaSourceManager inner,
        ISharePlayConfigurationProvider configProvider,
        ILocalizationManager? localizationManager = null,
        bool ownsInner = false)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        _localizationManager = localizationManager;
        _ownsInner = ownsInner;
    }

    /// <inheritdoc />
    public void AddParts(IEnumerable<IMediaSourceProvider> providers) =>
        _inner.AddParts(providers);

    /// <inheritdoc />
    public IReadOnlyList<MediaStream> GetMediaStreams(Guid itemId) =>
        _inner.GetMediaStreams(itemId);

    /// <inheritdoc />
    public IReadOnlyList<MediaStream> GetMediaStreams(MediaStreamQuery query) =>
        _inner.GetMediaStreams(query);

    /// <inheritdoc />
    public IReadOnlyList<MediaAttachment> GetMediaAttachments(Guid itemId) =>
        _inner.GetMediaAttachments(itemId);

    /// <inheritdoc />
    public IReadOnlyList<MediaAttachment> GetMediaAttachments(MediaAttachmentQuery query) =>
        _inner.GetMediaAttachments(query);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MediaSourceInfo>> GetPlaybackMediaSources(
        BaseItem item,
        User user,
        bool allowMediaProbe,
        bool enablePathSubstitution,
        CancellationToken cancellationToken)
    {
        var sources = await _inner.GetPlaybackMediaSources(
            item,
            user,
            allowMediaProbe,
            enablePathSubstitution,
            cancellationToken).ConfigureAwait(false);

        ApplySubtitleFallbackIfShareUser(item, sources, user);
        return sources;
    }

    /// <inheritdoc />
    public IReadOnlyList<MediaSourceInfo> GetStaticMediaSources(
        BaseItem item,
        bool enablePathSubstitution,
        User? user = null)
    {
        var sources = _inner.GetStaticMediaSources(item, enablePathSubstitution, user);
        ApplySubtitleFallbackIfShareUser(item, sources, user);
        return sources;
    }

    /// <inheritdoc />
    public Task<MediaSourceInfo> GetMediaSource(
        BaseItem item,
        string mediaSourceId,
        string liveStreamId,
        bool enablePathSubstitution,
        CancellationToken cancellationToken) =>
        _inner.GetMediaSource(item, mediaSourceId, liveStreamId, enablePathSubstitution, cancellationToken);

    /// <inheritdoc />
    public Task<LiveStreamResponse> OpenLiveStream(
        LiveStreamRequest request,
        CancellationToken cancellationToken) =>
        _inner.OpenLiveStream(request, cancellationToken);

    /// <inheritdoc />
    public Task<Tuple<LiveStreamResponse, IDirectStreamProvider>> OpenLiveStreamInternal(
        LiveStreamRequest request,
        CancellationToken cancellationToken) =>
        _inner.OpenLiveStreamInternal(request, cancellationToken);

    /// <inheritdoc />
    public Task<MediaSourceInfo> GetLiveStream(string id, CancellationToken cancellationToken) =>
        _inner.GetLiveStream(id, cancellationToken);

    /// <inheritdoc />
    public Task<Tuple<MediaSourceInfo, IDirectStreamProvider>> GetLiveStreamWithDirectStreamProvider(
        string id,
        CancellationToken cancellationToken) =>
        _inner.GetLiveStreamWithDirectStreamProvider(id, cancellationToken);

    /// <inheritdoc />
    public ILiveStream GetLiveStreamInfo(string id) =>
        _inner.GetLiveStreamInfo(id);

    /// <inheritdoc />
    public ILiveStream GetLiveStreamInfoByUniqueId(string uniqueId) =>
        _inner.GetLiveStreamInfoByUniqueId(uniqueId);

    /// <inheritdoc />
    public Task<IReadOnlyList<MediaSourceInfo>> GetRecordingStreamMediaSources(
        ActiveRecordingInfo info,
        CancellationToken cancellationToken) =>
        _inner.GetRecordingStreamMediaSources(info, cancellationToken);

    /// <inheritdoc />
    public Task CloseLiveStream(string id) =>
        _inner.CloseLiveStream(id);

    /// <inheritdoc />
    public Task<MediaSourceInfo> GetLiveStreamMediaInfo(string id, CancellationToken cancellationToken) =>
        _inner.GetLiveStreamMediaInfo(id, cancellationToken);

    /// <inheritdoc />
    public bool SupportsDirectStream(string path, MediaProtocol protocol) =>
        _inner.SupportsDirectStream(path, protocol);

    /// <inheritdoc />
    public MediaProtocol GetPathProtocol(string path) =>
        _inner.GetPathProtocol(path);

    /// <inheritdoc />
    public void SetDefaultAudioAndSubtitleStreamIndices(BaseItem item, MediaSourceInfo source, User user)
    {
        _inner.SetDefaultAudioAndSubtitleStreamIndices(item, source, user);
        ApplySubtitleFallbackIfShareUser(item, source, user);
    }

    /// <inheritdoc />
    public Task AddMediaInfoWithProbe(
        MediaSourceInfo mediaSource,
        bool isAudio,
        string cacheKey,
        bool addProbeDelay,
        bool isLiveStream,
        CancellationToken cancellationToken) =>
        _inner.AddMediaInfoWithProbe(mediaSource, isAudio, cacheKey, addProbeDelay, isLiveStream, cancellationToken);

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsInner && _inner is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private void ApplySubtitleFallbackIfShareUser(
        BaseItem? item,
        IReadOnlyList<MediaSourceInfo>? sources,
        User? user)
    {
        if (sources is null || sources.Count == 0 || !TryGetActiveConfig(item, user, out var config))
        {
            return;
        }

        var preferences = SharePlaySubtitleSelector.ParseLanguagePreferences(config.DefaultSubtitleLanguagePreference);
        foreach (var source in sources)
        {
            if (source is not null)
            {
                SharePlaySubtitleSelector.Apply(source, config.DefaultSubtitleMode, preferences, _localizationManager);
            }
        }
    }

    private void ApplySubtitleFallbackIfShareUser(
        BaseItem? item,
        MediaSourceInfo? source,
        User? user)
    {
        if (source is null || !TryGetActiveConfig(item, user, out var config))
        {
            return;
        }

        var preferences = SharePlaySubtitleSelector.ParseLanguagePreferences(config.DefaultSubtitleLanguagePreference);
        SharePlaySubtitleSelector.Apply(source, config.DefaultSubtitleMode, preferences, _localizationManager);
    }

    private bool TryGetActiveConfig(BaseItem? item, User? user, out PluginConfiguration config)
    {
        config = _configProvider.Current;
        if (user is null || !config.EnableSharePlay)
        {
            return false;
        }

        var mediaType = item?.MediaType ?? MediaType.Video;
        if (mediaType != MediaType.Video)
        {
            return false;
        }

        var expectedUsername = string.IsNullOrWhiteSpace(config.ShareUsername)
            ? DefaultShareUsername
            : config.ShareUsername.Trim();

        return string.Equals(user.Username, expectedUsername, StringComparison.OrdinalIgnoreCase);
    }
}
