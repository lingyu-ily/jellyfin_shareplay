using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SharePlay.Configuration;
using Jellyfin.Plugin.SharePlay.Services;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.SharePlay.Tests;

public sealed class SharePlaySubtitleSelectorTests
{
    private static readonly IReadOnlyList<string> DefaultPrefs =
        SharePlaySubtitleSelector.ParseLanguagePreferences(PluginConfiguration.DefaultSubtitleLanguageFallbackPreference);

    [Fact]
    public void ParseLanguagePreferences_HandlesSeparatorsUnderscoresDuplicatesAndWhitespace()
    {
        var parsed = SharePlaySubtitleSelector.ParseLanguagePreferences(
            "  zh_TW , ZH-HANT; zh-hk，zh-cn、chi | zh-tw \n zho ");

        Assert.Equal(["zh-tw", "zh-hant", "zh-hk", "zh-cn", "chi", "zho"], parsed);
    }

    [Fact]
    public void ResolvePrimaryJellyfinLanguageCode_ExtractsFirstNonWildcardCode()
    {
        Assert.Equal("zh-tw", SharePlaySubtitleSelector.ResolvePrimaryJellyfinLanguageCode(PluginConfiguration.DefaultSubtitleLanguageFallbackPreference));
        Assert.Equal("zh-hant", SharePlaySubtitleSelector.ResolvePrimaryJellyfinLanguageCode("cht, chs, chi"));
        Assert.Equal("zh-hans", SharePlaySubtitleSelector.ResolvePrimaryJellyfinLanguageCode("chs, chi"));
        Assert.Equal("eng", SharePlaySubtitleSelector.ResolvePrimaryJellyfinLanguageCode("*, eng, jpn"));
        Assert.Equal(string.Empty, SharePlaySubtitleSelector.ResolvePrimaryJellyfinLanguageCode("   "));
        Assert.Equal(string.Empty, SharePlaySubtitleSelector.ResolvePrimaryJellyfinLanguageCode("*"));
    }

    [Fact]
    public void Apply_DefaultFallback_PrefersTraditionalOverSimplifiedEvenWhenSimplifiedIsDefaultOrExternal()
    {
        var source = CreateSource(
            Sub(index: 1, lang: "zh-cn", isDefault: true, isExternal: true),
            Sub(index: 2, lang: "zh-hk", isDefault: false, isExternal: false),
            Sub(index: 3, lang: "zh-tw", isDefault: false, isExternal: false),
            Sub(index: 4, lang: "chi", isDefault: false, isExternal: false));

        SharePlaySubtitleSelector.Apply(source, SubtitlePlaybackMode.Always, DefaultPrefs);

        Assert.Equal(3, source.DefaultSubtitleStreamIndex);
        Assert.True(GetScore(source, 3) > GetScore(source, 2));
        Assert.True(GetScore(source, 2) > GetScore(source, 1));
        Assert.True(GetScore(source, 1) > GetScore(source, 4));
    }

    [Fact]
    public void Apply_DefaultFallback_PrefersZhHantOverZhHkWhenZhTwMissing()
    {
        var source = CreateSource(
            Sub(index: 1, lang: "zh-hk"),
            Sub(index: 2, lang: "zh-hant"),
            Sub(index: 3, lang: "zh-cn"));

        SharePlaySubtitleSelector.Apply(source, SubtitlePlaybackMode.Always, DefaultPrefs);

        Assert.Equal(2, source.DefaultSubtitleStreamIndex);
    }

    [Fact]
    public void Apply_DefaultFallback_FallsBackToZhHkBeforeSimplified()
    {
        var source = CreateSource(
            Sub(index: 1, lang: "zh-cn", isDefault: true),
            Sub(index: 2, lang: "zh-hk"));

        SharePlaySubtitleSelector.Apply(source, SubtitlePlaybackMode.Always, DefaultPrefs);

        Assert.Equal(2, source.DefaultSubtitleStreamIndex);
    }

    [Fact]
    public void Apply_DefaultFallback_FallsBackToSimplifiedBeforeGenericChinese()
    {
        var source = CreateSource(
            Sub(index: 1, lang: "chi", isDefault: true),
            Sub(index: 2, lang: "zh-cn"),
            Sub(index: 3, lang: "eng"));

        SharePlaySubtitleSelector.Apply(source, SubtitlePlaybackMode.Always, DefaultPrefs);

        Assert.Equal(2, source.DefaultSubtitleStreamIndex);
    }

    [Theory]
    [InlineData("chi")]
    [InlineData("zho")]
    [InlineData("zh")]
    [InlineData("ze")]
    [InlineData("cmn")]
    [InlineData("yue")]
    public void Apply_DefaultFallback_FallsBackToOtherChineseVariantsWhenNoTradOrSimp(string chineseCode)
    {
        var source = CreateSource(
            Sub(index: 1, lang: "eng", isDefault: true),
            Sub(index: 2, lang: chineseCode));

        SharePlaySubtitleSelector.Apply(source, SubtitlePlaybackMode.Always, DefaultPrefs);

        Assert.Equal(2, source.DefaultSubtitleStreamIndex);
    }

    [Fact]
    public void Apply_MkvGenericChiTracks_DistinguishesTraditionalOverSimplifiedByTitle()
    {
        var source = CreateSource(
            Sub(index: 1, lang: "chi", title: "簡體中文", isDefault: true),
            Sub(index: 2, lang: "chi", title: "繁體中文", isDefault: false),
            Sub(index: 3, lang: "chi", title: "Chinese", isDefault: false));

        SharePlaySubtitleSelector.Apply(source, SubtitlePlaybackMode.Always, DefaultPrefs);

        Assert.Equal(2, source.DefaultSubtitleStreamIndex);
        Assert.True(GetScore(source, 2) > GetScore(source, 1));
        Assert.True(GetScore(source, 1) > GetScore(source, 3));
    }

    [Fact]
    public void Apply_MkvGenericChiTracks_DistinguishesTaiwanOverGenericTraditionalAndHongKongByTitle()
    {
        var source = CreateSource(
            Sub(index: 1, lang: "chi", title: "香港繁體"),
            Sub(index: 2, lang: "chi", title: "繁體中文"),
            Sub(index: 3, lang: "chi", title: "繁體 (台灣)"));

        SharePlaySubtitleSelector.Apply(source, SubtitlePlaybackMode.Always, DefaultPrefs);

        Assert.Equal(3, source.DefaultSubtitleStreamIndex);
        Assert.True(GetScore(source, 3) > GetScore(source, 2));
        Assert.True(GetScore(source, 2) > GetScore(source, 1));
    }

    [Fact]
    public void Apply_ExternalSubtitlesWithoutLanguageCode_MatchesChtOverChsByTitle()
    {
        var source = CreateSource(
            Sub(index: 1, lang: null, title: "chs", isExternal: true),
            Sub(index: 2, lang: null, title: "cht", isExternal: true));

        SharePlaySubtitleSelector.Apply(source, SubtitlePlaybackMode.Always, DefaultPrefs);

        Assert.Equal(2, source.DefaultSubtitleStreamIndex);
    }

    [Fact]
    public void Apply_NonChineseLanguageTrack_IsNeverMisclassifiedByTitleKeywords()
    {
        var source = CreateSource(
            Sub(index: 1, lang: "eng", title: "Director's Watch Commentary (SC / TC / TW)"),
            Sub(index: 2, lang: "jpn", title: "HK Edition"));

        SharePlaySubtitleSelector.Apply(source, SubtitlePlaybackMode.Always, DefaultPrefs);

        Assert.Null(source.DefaultSubtitleStreamIndex);
    }

    [Fact]
    public void Apply_ShortHandTraditionalSimplifiedList_StillCoversRegionalTags()
    {
        var shortPrefs = SharePlaySubtitleSelector.ParseLanguagePreferences("zh-hant, zh-hans, chi");
        var source = CreateSource(
            Sub(index: 1, lang: "zh-cn", isDefault: true),
            Sub(index: 2, lang: "zh-tw"));

        SharePlaySubtitleSelector.Apply(source, SubtitlePlaybackMode.Always, shortPrefs);

        Assert.Equal(2, source.DefaultSubtitleStreamIndex);
    }

    [Fact]
    public void Apply_CustomNonChineseFallbackListAndWildcard_UsesLocalizationAndWildcard()
    {
        var localization = new Mock<ILocalizationManager>();
        localization
            .Setup(l => l.FindLanguageInfo("jpn"))
            .Returns(new CultureDto("Japanese", "Japanese", "ja", ["jpn"]));
        localization
            .Setup(l => l.FindLanguageInfo("eng"))
            .Returns(new CultureDto("English", "English", "en", ["eng"]));

        var prefs = SharePlaySubtitleSelector.ParseLanguagePreferences("jpn, eng, *");

        var source1 = CreateSource(
            Sub(index: 1, lang: "en-us"),
            Sub(index: 2, lang: "ja"));
        SharePlaySubtitleSelector.Apply(source1, SubtitlePlaybackMode.Always, prefs, localization.Object);
        Assert.Equal(2, source1.DefaultSubtitleStreamIndex);

        var source2 = CreateSource(
            Sub(index: 1, lang: "fra"),
            Sub(index: 2, lang: "en-gb"));
        SharePlaySubtitleSelector.Apply(source2, SubtitlePlaybackMode.Always, prefs, localization.Object);
        Assert.Equal(2, source2.DefaultSubtitleStreamIndex);

        var source3 = CreateSource(
            Sub(index: 1, lang: "fra", isDefault: true),
            Sub(index: 2, lang: "deu"));
        SharePlaySubtitleSelector.Apply(source3, SubtitlePlaybackMode.Always, prefs, localization.Object);
        Assert.Equal(1, source3.DefaultSubtitleStreamIndex);
    }

    [Fact]
    public void Apply_SameFallbackTier_PrefersTextSubtitleOverPgsImageSubtitle()
    {
        var source = CreateSource(
            Sub(index: 1, lang: "zh-tw", codec: "pgssub", supportsExternal: false),
            Sub(index: 2, lang: "zh-tw", codec: "subrip", supportsExternal: true));

        SharePlaySubtitleSelector.Apply(source, SubtitlePlaybackMode.Always, DefaultPrefs);

        Assert.Equal(2, source.DefaultSubtitleStreamIndex);
        Assert.True(GetScore(source, 2) > GetScore(source, 1));
    }

    [Fact]
    public void Apply_ModeNone_ClearsDefaultSubtitleAndScores()
    {
        var source = CreateSource(
            Sub(index: 1, lang: "zh-tw", isDefault: true));
        source.DefaultSubtitleStreamIndex = 1;
        source.MediaStreams[0].Score = 999;

        SharePlaySubtitleSelector.Apply(source, SubtitlePlaybackMode.None, DefaultPrefs);

        Assert.Null(source.DefaultSubtitleStreamIndex);
        Assert.Null(source.MediaStreams[0].Score);
    }

    [Fact]
    public void Apply_ModeOnlyForced_SelectsOnlyForcedSubtitlesInFallbackOrder()
    {
        var source = CreateSource(
            Sub(index: 1, lang: "zh-tw", isForced: false),
            Sub(index: 2, lang: "zh-cn", isForced: true),
            Sub(index: 3, lang: "zh-hk", isForced: true));

        SharePlaySubtitleSelector.Apply(source, SubtitlePlaybackMode.OnlyForced, DefaultPrefs);

        Assert.Equal(3, source.DefaultSubtitleStreamIndex);
        Assert.Null(source.MediaStreams[0].Score);
    }

    [Fact]
    public void Apply_ModeSmart_SuppressesFullSubtitlesWhenAudioIsChineseAndLoadsWhenAudioIsForeign()
    {
        var chineseAudioSource = CreateSource(
            Audio(index: 0, lang: "chi"),
            Sub(index: 1, lang: "zh-tw", isForced: false),
            Sub(index: 2, lang: "zh-tw", isForced: true));
        chineseAudioSource.DefaultAudioStreamIndex = 0;

        SharePlaySubtitleSelector.Apply(chineseAudioSource, SubtitlePlaybackMode.Smart, DefaultPrefs);
        Assert.Equal(2, chineseAudioSource.DefaultSubtitleStreamIndex);

        var japaneseAudioSource = CreateSource(
            Audio(index: 0, lang: "jpn"),
            Sub(index: 1, lang: "zh-cn", isForced: false),
            Sub(index: 2, lang: "zh-tw", isForced: false));
        japaneseAudioSource.DefaultAudioStreamIndex = 0;

        SharePlaySubtitleSelector.Apply(japaneseAudioSource, SubtitlePlaybackMode.Smart, DefaultPrefs);
        Assert.Equal(2, japaneseAudioSource.DefaultSubtitleStreamIndex);
    }

    [Fact]
    public void Apply_ModeDefault_RestrictsToDefaultExternalOrForcedAndRanksByFallback()
    {
        var source = CreateSource(
            Sub(index: 1, lang: "zh-tw", isDefault: false, isExternal: false, isForced: false),
            Sub(index: 2, lang: "zh-cn", isDefault: true),
            Sub(index: 3, lang: "zh-hk", isExternal: true));

        SharePlaySubtitleSelector.Apply(source, SubtitlePlaybackMode.Default, DefaultPrefs);

        Assert.Equal(3, source.DefaultSubtitleStreamIndex);
        Assert.Null(source.MediaStreams[0].Score);
    }

    private static MediaSourceInfo CreateSource(params MediaStream[] streams)
    {
        return new MediaSourceInfo
        {
            Id = Guid.NewGuid().ToString("N"),
            MediaStreams = streams.ToList()
        };
    }

    private static MediaStream Audio(int index, string? lang)
    {
        return new MediaStream
        {
            Type = MediaStreamType.Audio,
            Index = index,
            Language = lang
        };
    }

    private static MediaStream Sub(
        int index,
        string? lang,
        string? title = null,
        bool isDefault = false,
        bool isForced = false,
        bool isExternal = false,
        string codec = "subrip",
        bool supportsExternal = true)
    {
        return new MediaStream
        {
            Type = MediaStreamType.Subtitle,
            Index = index,
            Language = lang,
            Title = title,
            IsDefault = isDefault,
            IsForced = isForced,
            IsExternal = isExternal,
            Codec = codec,
            SupportsExternalStream = supportsExternal
        };
    }

    private static int GetScore(MediaSourceInfo source, int streamIndex)
    {
        return source.MediaStreams.Single(s => s.Index == streamIndex).Score ?? int.MinValue;
    }
}
