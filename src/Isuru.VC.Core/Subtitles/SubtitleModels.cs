namespace Isuru.VC.Core.Subtitles;

public sealed record SubtitleLanguage(string Code2, string Code3, string Name, string OpenSubtitlesCode, string SubDlCode)
{
    public override string ToString() => $"{Name} ({Code2})";

    public static readonly SubtitleLanguage[] All =
    [
        new("en", "eng", "English", "en", "EN"),
        new("si", "sin", "Sinhala (සිංහල)", "si", "SI"),
        new("ta", "tam", "Tamil (தமிழ்)", "ta", "TA"),
        new("hi", "hin", "Hindi (हिन्दी)", "hi", "HI"),
        new("es", "spa", "Spanish", "es", "ES"),
        new("fr", "fra", "French", "fr", "FR"),
        new("de", "deu", "German", "de", "DE"),
        new("it", "ita", "Italian", "it", "IT"),
        new("pt", "por", "Portuguese", "pt-pt", "PT"),
        new("ru", "rus", "Russian", "ru", "RU"),
        new("ja", "jpn", "Japanese", "ja", "JA"),
        new("ko", "kor", "Korean", "ko", "KO"),
        new("zh", "zho", "Chinese", "zh-cn", "ZH"),
        new("ar", "ara", "Arabic", "ar", "AR"),
        new("tr", "tur", "Turkish", "tr", "TR"),
        new("nl", "nld", "Dutch", "nl", "NL"),
        new("id", "ind", "Indonesian", "id", "ID")
    ];

    public static SubtitleLanguage FindByCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return All[0];
        var c = code.Trim().ToLowerInvariant();
        return All.FirstOrDefault(l =>
            l.Code2.Equals(c, StringComparison.OrdinalIgnoreCase) ||
            l.Code3.Equals(c, StringComparison.OrdinalIgnoreCase) ||
            l.OpenSubtitlesCode.Equals(c, StringComparison.OrdinalIgnoreCase) ||
            l.SubDlCode.Equals(c, StringComparison.OrdinalIgnoreCase) ||
            (c.StartsWith(l.Code2 + "-", StringComparison.OrdinalIgnoreCase)))
            ?? new SubtitleLanguage(c.Length >= 2 ? c[..2] : c, c.Length >= 3 ? c[..3] : c, c.ToUpperInvariant(), c, c.ToUpperInvariant());
    }
}

public enum MatchConfidence
{
    Exact,
    High,
    Possible,
    Low
}

public sealed record MediaStreamInfo(
    int Index,
    string CodecType,
    string CodecName,
    string? Language,
    string? Title,
    bool IsDefault,
    bool IsForced,
    int? Width = null,
    int? Height = null,
    double? Fps = null);

public sealed record ParsedMediaIdentity(
    string Title,
    int? Year,
    int? Season,
    int? Episode,
    string? ReleaseGroup,
    string? Resolution,
    string? Source,
    bool IsEpisode);

public sealed record MediaInspectionResult(
    string FilePath,
    string FileName,
    long FileSizeBytes,
    string? MovieHash,
    double DurationSeconds,
    double? FrameRate,
    int? Width,
    int? Height,
    int ChapterCount,
    string? ContainerFormat,
    ParsedMediaIdentity Parsed,
    IReadOnlyList<MediaStreamInfo> VideoStreams,
    IReadOnlyList<MediaStreamInfo> AudioStreams,
    IReadOnlyList<MediaStreamInfo> SubtitleStreams,
    IReadOnlyList<MediaStreamInfo> AttachmentStreams);

public sealed record SubtitleQuery(
    string? LocalVideoPath = null,
    string? MovieHash = null,
    string? Title = null,
    string? ImdbId = null,
    string? TmdbId = null,
    int? Year = null,
    int? Season = null,
    int? Episode = null,
    string? ReleaseName = null,
    double? Fps = null,
    IReadOnlyList<string>? Languages = null,
    bool? HearingImpaired = null,
    bool? ForcedOnly = null,
    bool ExactMatchOnly = false);

public sealed record SubtitleCandidate(
    string ProviderId,
    string ProviderName,
    string ExternalId,
    string Name,
    string LanguageCode,
    string LanguageName,
    string Format,
    string? ReleaseInfo,
    double? Fps,
    double Rating,
    int DownloadCount,
    bool IsHearingImpaired,
    bool IsForced,
    bool MovieHashMatched,
    string? ImdbId,
    string? TmdbId,
    int? Season,
    int? Episode,
    string? DownloadTokenOrUrl,
    string? LocalFilePath = null,
    MatchConfidence Confidence = MatchConfidence.Possible,
    double MatchScore = 0,
    string? MatchReason = null)
{
    public string ConfidenceLabel => Confidence switch
    {
        MatchConfidence.Exact => "Exact match",
        MatchConfidence.High => "High confidence",
        MatchConfidence.Possible => "Possible match",
        _ => "Low confidence"
    };
}

public sealed record ProviderStatus(
    string ProviderId,
    string ProviderName,
    bool Enabled,
    bool Configured,
    bool OnlineCapable,
    string Message);

public sealed record SubtitleCue(
    int Index,
    TimeSpan Start,
    TimeSpan End,
    string Text);

public enum SubtitleMuxMode
{
    InstantMkvSoft,
    InstantMp4Soft,
    PermanentBurnIn
}

public sealed record ExternalSubtitleTrack(
    string FilePath,
    string LanguageCode3,
    string Title,
    bool IsDefault = false,
    bool IsForced = false);

public sealed record SubtitleMuxRequest(
    string InputVideoPath,
    string OutputFolder,
    SubtitleMuxMode Mode,
    IReadOnlyList<ExternalSubtitleTrack> ExternalSubtitles,
    IReadOnlyList<int>? KeepExistingSubtitleIndices = null,
    ConversionOptions? BurnInOptions = null,
    string? CustomOutputName = null,
    bool ConfirmLossyMp4Changes = false);

public sealed record Mp4CompatibilityPlan(
    bool CanStreamCopyVideoAndAudio,
    bool RequiresConfirmation,
    IReadOnlyList<string> OmittedTracks,
    IReadOnlyList<string> LossyConversions,
    IReadOnlyList<string> Warnings,
    string Recommendation);

public sealed record SubtitleMuxResult(
    string OutputPath,
    SubtitleMuxMode Mode,
    int VideoStreamCount,
    int AudioStreamCount,
    int SubtitleStreamCount,
    IReadOnlyList<string> Warnings,
    int ChapterCount = 0,
    int AttachmentCount = 0);
