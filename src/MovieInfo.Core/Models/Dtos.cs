namespace MovieInfo.Core.Models;

public record PathTestResult(
    bool Exists,
    bool CanRead,
    bool CanWrite,
    int VideoFileCount,
    string Message);

public record ProviderTestResult(
    bool Success,
    string Message,
    string? QuotaSummary = null);

public record MediaInspectionResult(
    bool Success,
    string? Error,
    double? DurationSeconds,
    List<InspectedVideoStream> VideoStreams,
    List<InspectedAudioStream> AudioStreams,
    List<InspectedSubtitleStream> SubtitleStreams,
    InspectedAttachmentStream? CoverAttachment);

public record InspectedVideoStream(
    int StreamIndex,
    string Codec,
    string? Profile,
    int Width,
    int Height,
    string? FrameRate,
    string? PixelFormat,
    string? Title,
    bool IsDefault);

public record InspectedAudioStream(
    int StreamIndex,
    string Codec,
    string LanguageCode,
    int Channels,
    string? ChannelLayout,
    string? Title,
    bool IsDefault);

public record InspectedSubtitleStream(
    int StreamIndex,
    int SubtitleOrder,
    string Codec,
    string LanguageCode,
    string? Title,
    bool IsDefault,
    bool IsForced);

public record InspectedAttachmentStream(
    int StreamIndex,
    string FileName,
    string MimeType,
    int? MkvAttachmentId = null);

public record SubtitleSearchQuery(
    int MovieId,
    string Title,
    int? Year,
    string? ImdbId,
    int? TmdbId,
    string? MovieHash,
    long? FileSizeBytes,
    string LanguageCode);

public record SubtitleSearchResult(
    string ProviderKey,
    string ProviderDisplayName,
    string ExternalId,
    string LanguageCode,
    string ReleaseName,
    string FileName,
    bool MatchedByHash,
    int DownloadCount,
    double? Rating,
    bool HearingImpaired,
    string? DownloadUrl = null);

public record SubtitleSyncResult(
    bool Success,
    string EngineUsed,
    string Message,
    string? RawOutput = null);

public record MkvMuxSubtitleInput(
    bool IsEmbedded,
    int? EmbeddedStreamIndex,
    string? ExternalFilePath,
    string LanguageCode,
    string TrackName,
    bool IsDefault,
    bool IsForced);

public record MkvMuxRequest(
    int MovieId,
    string SourceMediaPath,
    string? CoverImagePath,
    List<int> KeepEmbeddedSubtitleStreamIndices,
    List<MkvMuxSubtitleInput> ExternalSubtitles,
    string DefaultSubtitleLanguageCode,
    bool KeepOriginalBackup,
    bool DeleteLooseSrtAfterMux,
    List<MkvMuxSubtitleInput>? EmbeddedSubtitles = null);

public record MkvMuxResult(
    bool Success,
    string? OutputFilePath,
    string Message,
    string? BackupFilePath = null,
    int DeletedSrtCount = 0);

public record TmdbMovieMatch(
    int TmdbId,
    string Title,
    int? Year,
    string? Overview,
    string? PosterPath,
    double Rating,
    string? ImdbId = null);

public record TmdbPosterOption(
    string FilePath,
    string PreviewUrl,
    string FullUrl,
    int Width,
    int Height,
    string? Language,
    double VoteAverage);

public record JobProgressUpdate(
    Guid JobId,
    BackgroundJobType JobType,
    BackgroundJobStatus Status,
    int? MovieId,
    string Title,
    string Message,
    int ProgressPercent,
    DateTime TimestampUtc,
    DateTime? StartedAtUtc = null,
    DateTime? CompletedAtUtc = null,
    VideoTranscodeRequest? TranscodeRequest = null,
    string? OutputClipFileName = null);

public record DashboardSummary(
    int TotalMovies,
    int CompleteCount,
    int MissingSubtitlesCount,
    int MissingPostersCount,
    int NeedsMuxingCount);

public record VideoTranscodeRequest(
    int MovieId,
    string SourceMediaPath,
    double DurationSeconds,
    long OriginalFileSizeBytes,
    string? SourceVideoCodec,
    string? CoverImagePath,
    bool HasEmbeddedCover,
    TranscodeResolution TargetResolution,
    TranscodeVideoCodec VideoCodec,
    TranscodeRateControlMode RateControlMode,
    int QualityValue,          // CRF/CQ (16..34)
    int TargetBitrateKbps,     // used when RateControlMode == TargetBitrate
    string Preset,             // e.g. "p4", "medium", "fast", "slow"
    TranscodeAudioMode AudioMode,
    bool EmbedPosterIfAvailable,
    bool ReplaceOriginal,
    bool KeepOriginalBackup);

public record TranscodeEstimateResult(
    bool Success,
    bool IsSampleBased,
    long OriginalSizeBytes,
    long EstimatedFinalSizeBytes,
    double EstimatedSavingsPercent,
    double? MeasuredSpeedFactor,
    TimeSpan? EstimatedDuration,
    double EstimatedVideoBitrateKbps,
    string Summary,
    string? Error = null);

public record TranscodeCodecAvailability(
    TranscodeVideoCodec Codec,
    string DisplayName,
    bool IsHardware,
    bool Available,
    string StatusNote);

public record VideoTranscodeResult(
    bool Success,
    string? OutputFilePath,
    long OutputFileSizeBytes,
    string Message,
    string? BackupFilePath = null);

public record TimedWord(
    string Text,
    double StartSeconds,
    double EndSeconds,
    bool Joined = false);

public record SubtitleSegmentOptions(
    int MaxCharsPerLine = 42,
    int MaxLines = 2,
    double MinDurationSeconds = 1.0,
    double MaxDurationSeconds = 6.0,
    double NaturalPauseSeconds = 0.45,
    double HardPauseSeconds = 0.85,
    double MinGapSeconds = 0.04,
    double MaxCharsPerSecond = 21.0)
{
    public static SubtitleSegmentOptions Default { get; } = new();
}

public record SubtitleCue(
    int Index,
    double StartSeconds,
    double EndSeconds,
    string Text);

public record AiTranscribeRequest(
    int MovieId,
    int AudioTrackIndex,
    string AudioLanguageCode,
    List<string>? AutoTranslateTargetLanguages = null,
    bool UseBeamSearch = true);

public record AiTranslateRequest(
    int MovieId,
    int SourceSubtitleTrackId,
    string TargetLanguageCode);

public record AiTranscribeResult(
    bool Success,
    MovieSubtitleTrack? CreatedTrack,
    int CueCount,
    string Message);

public record AiTranslateResult(
    bool Success,
    MovieSubtitleTrack? CreatedTrack,
    int CueCount,
    string Message);

public record TinyAsrLanguageOption(
    string Iso1Code,
    string ModelLanguageCode,
    string DisplayName,
    string PackName,
    long ApproxSizeBytes,
    bool IsCachedLocally);

public record TinyAsrCachedModelInfo(
    string FileName,
    long SizeBytes,
    DateTime LastModifiedUtc);
