using System.Text.RegularExpressions;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;

namespace Jellyfin.Plugin.SharePlay.Services;

/// <summary>
/// Evaluates ordered multi-language subtitle fallback preferences (with Traditional/Simplified Chinese
/// script and track-title awareness) and updates <see cref="MediaSourceInfo.DefaultSubtitleStreamIndex"/>
/// and subtitle <see cref="MediaStream.Score"/> values.
/// </summary>
public static partial class SharePlaySubtitleSelector
{
    private static readonly char[] PreferenceSeparators = [',', ';', '，', '、', '|', '\r', '\n'];

    private static readonly HashSet<string> UndefinedLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        "und",
        "unknown",
        "undetermined",
        "mul",
        "zxx",
        "mis"
    };

    private static readonly HashSet<string> GenericChineseLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        "chi",
        "zho",
        "zh",
        "ze",
        "cmn",
        "yue",
        "wuu",
        "nan",
        "hak",
        "cdo",
        "cjy",
        "gan",
        "hsn",
        "lzh",
        "mnp"
    };

    private static readonly HashSet<string> TraditionalPreferenceTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "zh-hant",
        "zh-tw",
        "zh-hk",
        "zh-mo",
        "cht",
        "zht"
    };

    private static readonly HashSet<string> SimplifiedPreferenceTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "zh-hans",
        "zh-cn",
        "zh-sg",
        "chs",
        "zhs"
    };

    /// <summary>
    /// Parses a configured fallback preference string into an ordered, deduplicated list of normalized codes.
    /// </summary>
    public static IReadOnlyList<string> ParseLanguagePreferences(string? configuredPreference)
    {
        if (string.IsNullOrWhiteSpace(configuredPreference))
        {
            return Array.Empty<string>();
        }

        var parts = configuredPreference.Split(
            PreferenceSeparators,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (parts.Length == 0)
        {
            return Array.Empty<string>();
        }

        var result = new List<string>(parts.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var part in parts)
        {
            var normalized = NormalizeTag(part);
            if (string.IsNullOrEmpty(normalized))
            {
                continue;
            }

            if (seen.Add(normalized))
            {
                result.Add(normalized);
            }
        }

        return result;
    }

    /// <summary>
    /// Resolves a single Jellyfin-compatible primary language code from a fallback list to store on
    /// <c>User.SubtitleLanguagePreference</c>.
    /// </summary>
    public static string ResolvePrimaryJellyfinLanguageCode(string? configuredPreference)
    {
        var parsed = ParseLanguagePreferences(configuredPreference);
        foreach (var token in parsed)
        {
            if (IsWildcardToken(token))
            {
                continue;
            }

            return token switch
            {
                "cht" or "zht" => "zh-hant",
                "chs" or "zhs" => "zh-hans",
                _ => token
            };
        }

        return string.Empty;
    }

    /// <summary>
    /// Applies the ordered subtitle fallback preference to a <see cref="MediaSourceInfo"/>, updating
    /// <see cref="MediaSourceInfo.DefaultSubtitleStreamIndex"/> and every subtitle track's <see cref="MediaStream.Score"/>.
    /// </summary>
    public static void Apply(
        MediaSourceInfo source,
        SubtitlePlaybackMode mode,
        IReadOnlyList<string> preferences,
        ILocalizationManager? localizationManager = null)
    {
        ArgumentNullException.ThrowIfNull(source);

        var streams = source.MediaStreams;
        if (streams is null || streams.Count == 0)
        {
            source.DefaultSubtitleStreamIndex = null;
            return;
        }

        var subtitleStreams = new List<MediaStream>();
        foreach (var stream in streams)
        {
            if (stream.Type == MediaStreamType.Subtitle)
            {
                stream.Score = null;
                subtitleStreams.Add(stream);
            }
        }

        if (subtitleStreams.Count == 0 || mode == SubtitlePlaybackMode.None)
        {
            source.DefaultSubtitleStreamIndex = null;
            return;
        }

        var effectivePreferences = preferences ?? Array.Empty<string>();
        var explicitPrefs = new HashSet<string>(effectivePreferences, StringComparer.OrdinalIgnoreCase);

        var audioStream = source.DefaultAudioStreamIndex.HasValue
            ? streams.FirstOrDefault(s => s.Type == MediaStreamType.Audio && s.Index == source.DefaultAudioStreamIndex.Value)
            : null;

        List<(MediaStream Stream, int Score)> scored;

        switch (mode)
        {
            case SubtitlePlaybackMode.Default:
                scored = ScoreForDefaultMode(subtitleStreams, effectivePreferences, explicitPrefs, localizationManager);
                break;

            case SubtitlePlaybackMode.OnlyForced:
                scored = ScoreForOnlyForcedMode(subtitleStreams, effectivePreferences, explicitPrefs, localizationManager);
                break;

            case SubtitlePlaybackMode.Smart:
                scored = IsAudioMatchingPreferences(audioStream, effectivePreferences, localizationManager)
                    ? ScoreForOnlyForcedMode(subtitleStreams, effectivePreferences, explicitPrefs, localizationManager)
                    : ScoreForSmartNonMatchingAudio(subtitleStreams, effectivePreferences, explicitPrefs, localizationManager);
                break;

            case SubtitlePlaybackMode.Always:
            default:
                scored = ScoreForAlwaysMode(subtitleStreams, effectivePreferences, explicitPrefs, localizationManager);
                break;
        }

        if (scored.Count == 0)
        {
            source.DefaultSubtitleStreamIndex = null;
            return;
        }

        var bestStream = scored[0].Stream;
        var bestScore = scored[0].Score;

        foreach (var (stream, score) in scored)
        {
            stream.Score = score;
            if (score > bestScore)
            {
                bestScore = score;
                bestStream = stream;
            }
        }

        source.DefaultSubtitleStreamIndex = bestStream.Index;
    }

    private static List<(MediaStream Stream, int Score)> ScoreForAlwaysMode(
        IReadOnlyList<MediaStream> subtitleStreams,
        IReadOnlyList<string> preferences,
        HashSet<string> explicitPrefs,
        ILocalizationManager? localizationManager)
    {
        var fullMatches = new List<(MediaStream Stream, int Score)>();
        foreach (var stream in subtitleStreams)
        {
            if (stream.IsForced)
            {
                continue;
            }

            if (TryEvaluatePreference(stream, preferences, explicitPrefs, localizationManager, out var prefRank, out var matchQuality))
            {
                fullMatches.Add((stream, ComputeScore(prefRank, matchQuality, stream, preferNonForced: true)));
            }
        }

        if (fullMatches.Count > 0)
        {
            return fullMatches;
        }

        return ScoreForOnlyForcedMode(subtitleStreams, preferences, explicitPrefs, localizationManager);
    }

    private static List<(MediaStream Stream, int Score)> ScoreForSmartNonMatchingAudio(
        IReadOnlyList<MediaStream> subtitleStreams,
        IReadOnlyList<string> preferences,
        HashSet<string> explicitPrefs,
        ILocalizationManager? localizationManager)
    {
        var matches = new List<(MediaStream Stream, int Score)>();
        foreach (var stream in subtitleStreams)
        {
            if (TryEvaluatePreference(stream, preferences, explicitPrefs, localizationManager, out var prefRank, out var matchQuality))
            {
                matches.Add((stream, ComputeScore(prefRank, matchQuality, stream, preferNonForced: true)));
            }
        }

        return matches;
    }

    private static List<(MediaStream Stream, int Score)> ScoreForOnlyForcedMode(
        IReadOnlyList<MediaStream> subtitleStreams,
        IReadOnlyList<string> preferences,
        HashSet<string> explicitPrefs,
        ILocalizationManager? localizationManager)
    {
        var matches = new List<(MediaStream Stream, int Score)>();
        foreach (var stream in subtitleStreams)
        {
            if (!stream.IsForced)
            {
                continue;
            }

            if (TryEvaluatePreference(stream, preferences, explicitPrefs, localizationManager, out var prefRank, out var matchQuality))
            {
                matches.Add((stream, ComputeScore(prefRank, matchQuality, stream, preferNonForced: false)));
            }
            else if (IsLanguageUndefined(NormalizeTag(stream.Language)))
            {
                matches.Add((stream, ComputeScore(prefRank: 0, matchQuality: 1, stream, preferNonForced: false)));
            }
        }

        return matches;
    }

    private static List<(MediaStream Stream, int Score)> ScoreForDefaultMode(
        IReadOnlyList<MediaStream> subtitleStreams,
        IReadOnlyList<string> preferences,
        HashSet<string> explicitPrefs,
        ILocalizationManager? localizationManager)
    {
        var matches = new List<(MediaStream Stream, int Score)>();
        foreach (var stream in subtitleStreams)
        {
            if (!stream.IsExternal && !stream.IsDefault && !stream.IsForced)
            {
                continue;
            }

            if (TryEvaluatePreference(stream, preferences, explicitPrefs, localizationManager, out var prefRank, out var matchQuality))
            {
                matches.Add((stream, ComputeScore(prefRank, matchQuality, stream, preferNonForced: true)));
            }
            else
            {
                matches.Add((stream, ComputeScore(prefRank: 0, matchQuality: 0, stream, preferNonForced: true)));
            }
        }

        return matches;
    }

    private static int ComputeScore(int prefRank, int matchQuality, MediaStream stream, bool preferNonForced)
    {
        // Priority order (high -> low):
        // 1. Fallback preference rank (earlier in configured list strictly beats later entries)
        // 2. Match quality (3 = exact language tag, 2 = title/variant inference, 1 = broad family/wildcard, 0 = unmatched)
        // 3. Forced vs Non-Forced (non-forced beats forced unless in OnlyForced mode)
        // 4. External track preference
        // 5. Default track flag
        // 6. Text / external-deliverable tracks (prefer SRT/ASS over PGS/VobSub within the same language tier)
        var forcedScore = preferNonForced
            ? (stream.IsForced ? 1 : 2)
            : (stream.IsForced ? 2 : 1);

        return (prefRank * 100_000)
               + (matchQuality * 10_000)
               + (forcedScore * 1_000)
               + ((stream.IsExternal ? 2 : 1) * 100)
               + ((stream.IsDefault ? 2 : 1) * 10)
               + (stream.SupportsExternalStream ? 4 : 0)
               + (stream.IsTextSubtitleStream ? 2 : 0);
    }

    private static bool TryEvaluatePreference(
        MediaStream stream,
        IReadOnlyList<string> preferences,
        HashSet<string> explicitPrefs,
        ILocalizationManager? localizationManager,
        out int prefRank,
        out int matchQuality)
    {
        // Empty preference list behaves as wildcard (any language matches equally).
        if (preferences.Count == 0)
        {
            prefRank = 1;
            matchQuality = 1;
            return true;
        }

        var streamLang = NormalizeTag(stream.Language);
        var hintText = GetMetadataHintText(stream);

        for (var i = 0; i < preferences.Count; i++)
        {
            var quality = MatchStreamAgainstPreference(
                streamLang,
                hintText,
                preferences[i],
                explicitPrefs,
                localizationManager);

            if (quality > 0)
            {
                prefRank = Math.Max(1, 1000 - i);
                matchQuality = quality;
                return true;
            }
        }

        prefRank = 0;
        matchQuality = 0;
        return false;
    }

    private static int MatchStreamAgainstPreference(
        string streamLang,
        string hintText,
        string pref,
        HashSet<string> explicitPrefs,
        ILocalizationManager? localizationManager)
    {
        if (IsWildcardToken(pref))
        {
            return 1;
        }

        var isUndefined = IsLanguageUndefined(streamLang);
        var isGenericChinese = IsGenericChineseLanguage(streamLang);
        var allowChineseTitleInference = isGenericChinese || isUndefined;

        switch (pref)
        {
            case "zh-tw":
                if (streamLang is "zh-tw" or "zh-hant-tw")
                {
                    return 3;
                }

                if (allowChineseTitleInference && HasTaiwanTitleHint(hintText))
                {
                    return 2;
                }

                if (!HasExplicitGeneralTraditional(explicitPrefs))
                {
                    if (streamLang is "zh-hant" or "cht" or "zht")
                    {
                        return 2;
                    }

                    if (allowChineseTitleInference
                        && HasGeneralTraditionalTitleHint(hintText)
                        && !HasHongKongTitleHint(hintText)
                        && !HasMacauTitleHint(hintText))
                    {
                        return 2;
                    }
                }

                return 0;

            case "zh-hk":
                if (streamLang is "zh-hk" or "zh-hant-hk")
                {
                    return 3;
                }

                if (allowChineseTitleInference && HasHongKongTitleHint(hintText))
                {
                    return 2;
                }

                return 0;

            case "zh-mo":
                if (streamLang is "zh-mo" or "zh-hant-mo")
                {
                    return 3;
                }

                if (allowChineseTitleInference && HasMacauTitleHint(hintText))
                {
                    return 2;
                }

                return 0;

            case "zh-hant":
            case "cht":
            case "zht":
                if (streamLang is "zh-hant" or "cht" or "zht")
                {
                    return 3;
                }

                if (allowChineseTitleInference && HasGeneralTraditionalTitleHint(hintText))
                {
                    var isHkOnly = HasHongKongTitleHint(hintText) && !HasTaiwanTitleHint(hintText);
                    var isMoOnly = HasMacauTitleHint(hintText) && !HasTaiwanTitleHint(hintText);
                    if ((!isHkOnly || !explicitPrefs.Contains("zh-hk"))
                        && (!isMoOnly || !explicitPrefs.Contains("zh-mo")))
                    {
                        return 2;
                    }
                }

                if (IsTraditionalChineseLanguageTag(streamLang) && !IsRegionalChineseCoveredExplicitly(streamLang, explicitPrefs))
                {
                    return 1;
                }

                return 0;

            case "zh-cn":
                if (streamLang is "zh-cn" or "zh-hans-cn")
                {
                    return 3;
                }

                if (allowChineseTitleInference && HasMainlandTitleHint(hintText))
                {
                    return 2;
                }

                if (!HasExplicitGeneralSimplified(explicitPrefs))
                {
                    if (streamLang is "zh-hans" or "chs" or "zhs")
                    {
                        return 2;
                    }

                    if (allowChineseTitleInference
                        && HasGeneralSimplifiedTitleHint(hintText)
                        && !HasSingaporeTitleHint(hintText))
                    {
                        return 2;
                    }
                }

                return 0;

            case "zh-sg":
                if (streamLang is "zh-sg" or "zh-hans-sg")
                {
                    return 3;
                }

                if (allowChineseTitleInference && HasSingaporeTitleHint(hintText))
                {
                    return 2;
                }

                return 0;

            case "zh-hans":
            case "chs":
            case "zhs":
                if (streamLang is "zh-hans" or "chs" or "zhs")
                {
                    return 3;
                }

                if (allowChineseTitleInference && HasGeneralSimplifiedTitleHint(hintText))
                {
                    var isSgOnly = HasSingaporeTitleHint(hintText) && !HasMainlandTitleHint(hintText);
                    if (!isSgOnly || !explicitPrefs.Contains("zh-sg"))
                    {
                        return 2;
                    }
                }

                if (IsSimplifiedChineseLanguageTag(streamLang) && !IsRegionalChineseCoveredExplicitly(streamLang, explicitPrefs))
                {
                    return 1;
                }

                return 0;

            case "yue":
                if (streamLang == "yue")
                {
                    return 3;
                }

                if (allowChineseTitleInference && HasCantoneseTitleHint(hintText))
                {
                    return 2;
                }

                return 0;

            case "ze":
                if (streamLang == "ze")
                {
                    return 3;
                }

                if (allowChineseTitleInference && HasBilingualTitleHint(hintText))
                {
                    return 2;
                }

                return 0;

            case "chi":
            case "zho":
            case "zh":
            case "cmn":
                if (isGenericChinese)
                {
                    return 3;
                }

                if (isUndefined && HasAnyChineseTitleHint(hintText))
                {
                    return 2;
                }

                if (IsAnyChineseLanguage(streamLang))
                {
                    return 1;
                }

                return 0;
        }

        return MatchGeneralLanguage(streamLang, pref, localizationManager);
    }

    private static int MatchGeneralLanguage(
        string streamLang,
        string pref,
        ILocalizationManager? localizationManager)
    {
        if (string.IsNullOrEmpty(streamLang))
        {
            return 0;
        }

        if (string.Equals(streamLang, pref, StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        if (pref.Contains('-', StringComparison.Ordinal))
        {
            return streamLang.StartsWith(pref + "-", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
        }

        var culture = localizationManager?.FindLanguageInfo(pref);
        if (culture is not null)
        {
            if (culture.ThreeLetterISOLanguageNames.Any(code => string.Equals(code, streamLang, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(culture.TwoLetterISOLanguageName)
                    && string.Equals(culture.TwoLetterISOLanguageName, streamLang, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(culture.Name)
                    && string.Equals(culture.Name, streamLang, StringComparison.OrdinalIgnoreCase)))
            {
                return 3;
            }

            if (!string.IsNullOrEmpty(culture.TwoLetterISOLanguageName)
                && streamLang.StartsWith(culture.TwoLetterISOLanguageName + "-", StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }
        }

        if (streamLang.StartsWith(pref + "-", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return 0;
    }

    private static bool IsAudioMatchingPreferences(
        MediaStream? audioStream,
        IReadOnlyList<string> preferences,
        ILocalizationManager? localizationManager)
    {
        if (audioStream is null || preferences.Count == 0)
        {
            return false;
        }

        var audioLang = NormalizeTag(audioStream.Language);
        if (string.IsNullOrEmpty(audioLang) || IsLanguageUndefined(audioLang))
        {
            return false;
        }

        var audioIsChinese = IsAnyChineseLanguage(audioLang);

        foreach (var pref in preferences)
        {
            if (IsWildcardToken(pref))
            {
                continue;
            }

            if (audioIsChinese && IsAnyChinesePreferenceToken(pref))
            {
                return true;
            }

            if (MatchGeneralLanguage(audioLang, pref, localizationManager) > 0)
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeTag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        return raw.Trim().Replace('_', '-').ToLowerInvariant();
    }

    private static string GetMetadataHintText(MediaStream stream)
    {
        if (!string.IsNullOrWhiteSpace(stream.Title))
        {
            return stream.Title;
        }

        return stream.DisplayTitle ?? string.Empty;
    }

    private static bool IsWildcardToken(string token) => token is "*" or "any";

    private static bool IsLanguageUndefined(string normalizedLang) =>
        string.IsNullOrEmpty(normalizedLang) || UndefinedLanguages.Contains(normalizedLang);

    private static bool IsGenericChineseLanguage(string normalizedLang) =>
        GenericChineseLanguages.Contains(normalizedLang);

    private static bool IsTraditionalChineseLanguageTag(string normalizedLang) =>
        TraditionalPreferenceTokens.Contains(normalizedLang)
        || normalizedLang.StartsWith("zh-hant-", StringComparison.OrdinalIgnoreCase);

    private static bool IsSimplifiedChineseLanguageTag(string normalizedLang) =>
        SimplifiedPreferenceTokens.Contains(normalizedLang)
        || normalizedLang.StartsWith("zh-hans-", StringComparison.OrdinalIgnoreCase);

    private static bool IsAnyChineseLanguage(string normalizedLang) =>
        IsGenericChineseLanguage(normalizedLang)
        || IsTraditionalChineseLanguageTag(normalizedLang)
        || IsSimplifiedChineseLanguageTag(normalizedLang)
        || normalizedLang.StartsWith("zh-", StringComparison.OrdinalIgnoreCase);

    private static bool IsAnyChinesePreferenceToken(string pref) =>
        IsAnyChineseLanguage(pref);

    private static bool HasExplicitGeneralTraditional(HashSet<string> explicitPrefs) =>
        explicitPrefs.Contains("zh-hant") || explicitPrefs.Contains("cht") || explicitPrefs.Contains("zht");

    private static bool HasExplicitGeneralSimplified(HashSet<string> explicitPrefs) =>
        explicitPrefs.Contains("zh-hans") || explicitPrefs.Contains("chs") || explicitPrefs.Contains("zhs");

    private static bool IsRegionalChineseCoveredExplicitly(string streamLang, HashSet<string> explicitPrefs) =>
        streamLang switch
        {
            "zh-tw" or "zh-hant-tw" => explicitPrefs.Contains("zh-tw"),
            "zh-hk" or "zh-hant-hk" => explicitPrefs.Contains("zh-hk"),
            "zh-mo" or "zh-hant-mo" => explicitPrefs.Contains("zh-mo"),
            "zh-cn" or "zh-hans-cn" => explicitPrefs.Contains("zh-cn"),
            "zh-sg" or "zh-hans-sg" => explicitPrefs.Contains("zh-sg"),
            _ => false
        };

    private static bool HasTaiwanTitleHint(string text) =>
        !string.IsNullOrWhiteSpace(text) && TaiwanTitleRegex().IsMatch(text);

    private static bool HasHongKongTitleHint(string text) =>
        !string.IsNullOrWhiteSpace(text) && HongKongTitleRegex().IsMatch(text);

    private static bool HasMacauTitleHint(string text) =>
        !string.IsNullOrWhiteSpace(text) && MacauTitleRegex().IsMatch(text);

    private static bool HasCantoneseTitleHint(string text) =>
        !string.IsNullOrWhiteSpace(text) && CantoneseTitleRegex().IsMatch(text);

    private static bool HasGeneralTraditionalTitleHint(string text) =>
        !string.IsNullOrWhiteSpace(text)
        && (TraditionalTitleRegex().IsMatch(text)
            || HasTaiwanTitleHint(text)
            || HasHongKongTitleHint(text)
            || HasMacauTitleHint(text));

    private static bool HasMainlandTitleHint(string text) =>
        !string.IsNullOrWhiteSpace(text) && MainlandTitleRegex().IsMatch(text);

    private static bool HasSingaporeTitleHint(string text) =>
        !string.IsNullOrWhiteSpace(text) && SingaporeTitleRegex().IsMatch(text);

    private static bool HasGeneralSimplifiedTitleHint(string text) =>
        !string.IsNullOrWhiteSpace(text)
        && (SimplifiedTitleRegex().IsMatch(text)
            || HasMainlandTitleHint(text)
            || HasSingaporeTitleHint(text));

    private static bool HasBilingualTitleHint(string text) =>
        !string.IsNullOrWhiteSpace(text) && BilingualTitleRegex().IsMatch(text);

    private static bool HasAnyChineseTitleHint(string text) =>
        !string.IsNullOrWhiteSpace(text)
        && (AnyChineseTitleRegex().IsMatch(text)
            || HasGeneralTraditionalTitleHint(text)
            || HasGeneralSimplifiedTitleHint(text));

    [GeneratedRegex(@"(?:台灣|臺灣|台繁|(?<![a-z0-9])(?:zh[-_]tw|zh[-_]hant[-_]tw|taiwan|tw)(?![a-z0-9]))", RegexOptions.IgnoreCase)]
    private static partial Regex TaiwanTitleRegex();

    [GeneratedRegex(@"(?:香港|港繁|粵語|粤语|(?<![a-z0-9])(?:zh[-_]hk|zh[-_]hant[-_]hk|hong\s*kong|cantonese|hk)(?![a-z0-9]))", RegexOptions.IgnoreCase)]
    private static partial Regex HongKongTitleRegex();

    [GeneratedRegex(@"(?:澳門|澳门|(?<![a-z0-9])(?:zh[-_]mo|zh[-_]hant[-_]mo|macau|macao|mo)(?![a-z0-9]))", RegexOptions.IgnoreCase)]
    private static partial Regex MacauTitleRegex();

    [GeneratedRegex(@"(?:粵語|粤语|廣東話|广东话|(?<![a-z0-9])(?:cantonese|yue)(?![a-z0-9]))", RegexOptions.IgnoreCase)]
    private static partial Regex CantoneseTitleRegex();

    [GeneratedRegex(@"(?:繁體|繁体|繁中|正體|正体|繁日|日繁|繁英|英繁|中繁|(?<![\p{L}\p{N}])繁(?![\p{L}\p{N}])|(?<![a-z0-9])(?:traditional|zh[-_]hant|hant|cht|zht|big5|fanti|tc)(?![a-z0-9]))", RegexOptions.IgnoreCase)]
    private static partial Regex TraditionalTitleRegex();

    [GeneratedRegex(@"(?:大陸|大陆|中國|中国|(?<![a-z0-9])(?:zh[-_]cn|zh[-_]hans[-_]cn|mainland|prc|cn)(?![a-z0-9]))", RegexOptions.IgnoreCase)]
    private static partial Regex MainlandTitleRegex();

    [GeneratedRegex(@"(?:新加坡|(?<![a-z0-9])(?:zh[-_]sg|zh[-_]hans[-_]sg|singapore|sg)(?![a-z0-9]))", RegexOptions.IgnoreCase)]
    private static partial Regex SingaporeTitleRegex();

    [GeneratedRegex(@"(?:簡體|简体|簡中|简中|簡日|简日|日簡|日简|簡英|简英|英簡|英简|中簡|中简|(?<![\p{L}\p{N}])[簡简](?![\p{L}\p{N}])|(?<![a-z0-9])(?:simplified|zh[-_]hans|hans|chs|zhs|gbk|gb2312|gb|jianti|sc)(?![a-z0-9]))", RegexOptions.IgnoreCase)]
    private static partial Regex SimplifiedTitleRegex();

    [GeneratedRegex(@"(?:雙語|双语|(?<![a-z0-9])bilingual(?![a-z0-9]))", RegexOptions.IgnoreCase)]
    private static partial Regex BilingualTitleRegex();

    [GeneratedRegex(@"(?:中文|中字|國語|国语|華語|华语|粵語|粤语|雙語|双语|(?<![a-z0-9])(?:chinese|mandarin|cantonese|zh|chi|zho|cmn|yue)(?![a-z0-9]))", RegexOptions.IgnoreCase)]
    private static partial Regex AnyChineseTitleRegex();
}
