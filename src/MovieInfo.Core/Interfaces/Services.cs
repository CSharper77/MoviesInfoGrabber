using MovieInfo.Core.Models;

namespace MovieInfo.Core.Interfaces;

public interface ISubtitleProvider
{
    string ProviderKey { get; }
    string DisplayName { get; }

    Task<ProviderTestResult> TestConnectionAsync(
        SubtitleProviderConfig config,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubtitleSearchResult>> SearchAsync(
        SubtitleProviderConfig config,
        SubtitleSearchQuery query,
        CancellationToken cancellationToken = default);

    Task<byte[]> DownloadAsync(
        SubtitleProviderConfig config,
        SubtitleSearchResult result,
        CancellationToken cancellationToken = default);
}

public interface ISubtitleSyncEngine
{
    string EngineName { get; }

    Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default);

    Task<SubtitleSyncResult> SyncAsync(
        string mediaFilePath,
        string subtitleFilePath,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface ISubtitleSyncCoordinator
{
    Task<SubtitleSyncResult> SyncSubtitleTrackAsync(
        int movieId,
        int subtitleTrackId,
        SyncEnginePreference? overrideEngine = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface IMediaInspector
{
    Task<MediaInspectionResult> InspectAsync(
        string mediaFilePath,
        CancellationToken cancellationToken = default);

    Task<bool> ExtractCoverAttachmentAsync(
        string mediaFilePath,
        int streamIndex,
        string outputImagePath,
        int? mkvAttachmentId = null,
        CancellationToken cancellationToken = default);

    Task<string?> ExtractSubtitleAsVttAsync(
        string mediaFilePath,
        int subtitleStreamIndex,
        CancellationToken cancellationToken = default,
        int? subtitleTrackOrder = null);
}

public interface IMkvMuxer
{
    Task<MkvMuxResult> BuildAndReplaceAsync(
        MkvMuxRequest request,
        IProgress<int>? progressPercent = null,
        IProgress<string>? statusMessage = null,
        CancellationToken cancellationToken = default);
}

public interface ITmdbClient
{
    Task<ProviderTestResult> TestConnectionAsync(
        string readAccessToken,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TmdbMovieMatch>> SearchMoviesAsync(
        string readAccessToken,
        string query,
        int? year = null,
        CancellationToken cancellationToken = default);

    Task<TmdbMovieMatch?> GetMovieDetailsAsync(
        string readAccessToken,
        int tmdbId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TmdbPosterOption>> GetMoviePostersAsync(
        string readAccessToken,
        int tmdbId,
        CancellationToken cancellationToken = default);

    Task<string?> DownloadPosterAsync(
        string posterRemotePath,
        string destinationFilePath,
        CancellationToken cancellationToken = default);
}

public interface ISubtitleEncodingConverter
{
    (string Utf8Content, string DetectedEncoding) ConvertToUtf8(byte[] rawBytes, string? languageHint = null);
    Task<string> ConvertFileToUtf8InPlaceAsync(string filePath, string? languageHint = null, CancellationToken cancellationToken = default);
}

public interface ISettingsService
{
    Task<AppSettings> GetAppSettingsAsync(CancellationToken cancellationToken = default);
    Task SaveAppSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default);

    Task<List<MediaLibraryPath>> GetLibraryPathsAsync(CancellationToken cancellationToken = default);
    Task<MediaLibraryPath> AddOrUpdateLibraryPathAsync(MediaLibraryPath path, CancellationToken cancellationToken = default);
    Task<int> DeleteLibraryPathAsync(int id, CancellationToken cancellationToken = default);
    Task<PathTestResult> TestLibraryPathAsync(string folderPath, bool recursive, CancellationToken cancellationToken = default);

    Task<List<SubtitleProviderConfig>> GetSubtitleProvidersAsync(CancellationToken cancellationToken = default);
    Task SaveSubtitleProvidersAsync(IEnumerable<SubtitleProviderConfig> providers, CancellationToken cancellationToken = default);

    Task<List<RequiredLanguage>> GetRequiredLanguagesAsync(CancellationToken cancellationToken = default);
    Task SaveRequiredLanguagesAsync(IEnumerable<RequiredLanguage> languages, CancellationToken cancellationToken = default);

    Task<int> ResetScannedMediaAsync(CancellationToken cancellationToken = default);
}

public interface ILibraryScanner
{
    Task<(List<string> AddedFiles, List<int> DeletedMovieIds)> DetectLibraryChangesAsync(
        CancellationToken cancellationToken = default);

    Task ScanAllLibrariesAsync(
        Guid jobId,
        IProgress<(int Percent, string Message)>? progress = null,
        CancellationToken cancellationToken = default);

    Task SyncLibraryChangesAsync(
        Guid jobId,
        IReadOnlyList<string> addedFiles,
        IReadOnlyList<int> deletedMovieIds,
        IProgress<(int Percent, string Message)>? progress = null,
        CancellationToken cancellationToken = default);

    Task<Movie?> InspectMovieAsync(
        int movieId,
        bool fetchTmdbIfMissing = true,
        CancellationToken cancellationToken = default);
}

public interface ISubtitleWorkflowService
{
    Task<IReadOnlyList<SubtitleSearchResult>> SearchProvidersAsync(
        int movieId,
        string languageCode,
        CancellationToken cancellationToken = default);

    Task<MovieSubtitleTrack> DownloadAndAttachSubtitleAsync(
        int movieId,
        SubtitleSearchResult candidate,
        int? replaceSubtitleTrackId = null,
        CancellationToken cancellationToken = default);

    Task<int> FetchMissingSubtitlesAsync(
        int movieId,
        IProgress<(int Percent, string Message)>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface IBackgroundJobQueue
{
    ValueTask<Guid> EnqueueAsync(BackgroundJobRequest request, CancellationToken cancellationToken = default);
    IAsyncEnumerable<BackgroundJobRequest> DequeueAllAsync(CancellationToken cancellationToken);
    IReadOnlyList<JobProgressUpdate> GetRecentJobs();
    bool HasActiveJob(BackgroundJobType jobType, int? movieId = null);
    void ClearCompletedJobs();
    bool TryCancelJob(Guid jobId);
    bool IsJobCancelled(Guid jobId);
    void RegisterRunningJobCts(Guid jobId, CancellationTokenSource cts);
    void UnregisterRunningJobCts(Guid jobId);
}

public interface IVideoTranscoder
{
    Task<IReadOnlyList<TranscodeCodecAvailability>> ProbeAvailableCodecsAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);

    TranscodeEstimateResult ComputeInstantEstimate(VideoTranscodeRequest request, int audioTrackCount);

    Task<TranscodeEstimateResult> RunSampleEstimateAsync(
        VideoTranscodeRequest request,
        int audioTrackCount,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default);

    Task<VideoTranscodeResult> TranscodeAsync(
        VideoTranscodeRequest request,
        IProgress<int>? progressPercent = null,
        IProgress<string>? statusMessage = null,
        CancellationToken cancellationToken = default);
}

public interface ISubtitleTemplateService
{
    Task<List<SubtitleStyleTemplate>> GetTemplatesAsync(CancellationToken cancellationToken = default);
    Task<SubtitleStyleTemplate> SaveTemplateAsync(SubtitleStyleTemplate template, CancellationToken cancellationToken = default);
    Task<bool> DeleteTemplateAsync(int id, CancellationToken cancellationToken = default);
}

public interface ISceneCutterService
{
    IReadOnlyList<FontOption> GetAvailableFonts();
    Task<FontOption> SaveCustomFontAsync(string fileName, Stream fontStream, CancellationToken cancellationToken = default);
    Task<List<SubtitleCueItem>> GetSubtitleCuesAsync(int subtitleTrackId, CancellationToken cancellationToken = default);
    Task<SceneCutResult> CutSceneAsync(
        SceneCutRequest request,
        IProgress<int>? progressPercent = null,
        IProgress<string>? statusMessage = null,
        CancellationToken cancellationToken = default);
    IReadOnlyList<ExportedClipInfo> GetExportedClips(string? configuredOutputDirectory = null);
    Task<IReadOnlyList<ExportedClipInfo>> ScanExportedClipsDetailedAsync(
        string? configuredOutputDirectory,
        CancellationToken cancellationToken = default);
    Task<string?> GetOrCreateClipThumbnailAsync(
        string fileName,
        string? configuredOutputDirectory,
        CancellationToken cancellationToken = default);
    (bool Success, string? NewFileName, string Message) RenameExportedClip(
        string fileName,
        string newBaseName,
        string? configuredOutputDirectory);
    (int Width, int Height) GetOutputDimensions(
        int sourceWidth,
        int sourceHeight,
        TranscodeResolution targetResolution,
        SceneAspectRatio aspectRatio);
    string GetTargetOutputPath(
        SceneSaveLocation saveLocation,
        string sourceMediaPath,
        string outputFileName,
        string movieTitle,
        double startSeconds,
        double endSeconds,
        SceneOutputFormat outputFormat,
        string? configuredOutputDirectory = null);
    string? ResolveClipFilePath(string fileName, string? configuredOutputDirectory = null);
    bool DeleteExportedClip(string fileName, string? configuredOutputDirectory = null);
    string? ResolveCustomFontFilePath(string fileName);
}

public interface ISubtitleAiService
{
    Task<AiTranscribeResult> TranscribeMovieAudioAsync(
        AiTranscribeRequest request,
        IProgress<(int Percent, string Message)>? progress = null,
        CancellationToken cancellationToken = default);

    Task<AiTranslateResult> TranslateSubtitleTrackAsync(
        AiTranslateRequest request,
        IProgress<(int Percent, string Message)>? progress = null,
        CancellationToken cancellationToken = default);

    Task<ProviderTestResult> TestGeminiConnectionAsync(
        string apiKey,
        string model,
        CancellationToken cancellationToken = default);

    IReadOnlyList<TinyAsrLanguageOption> GetSupportedTranscriptionLanguages();
    IReadOnlyList<TinyAsrCachedModelInfo> GetCachedModels();
    bool DeleteCachedModel(string fileName);
}

public record BackgroundJobRequest(
    Guid JobId,
    BackgroundJobType JobType,
    string Title,
    int? MovieId = null,
    int? SubtitleTrackId = null,
    SyncEnginePreference? SyncEngineOverride = null,
    MkvMuxRequest? MuxRequest = null,
    List<string>? IncrementalAddedFiles = null,
    List<int>? IncrementalDeletedMovieIds = null,
    VideoTranscodeRequest? TranscodeRequest = null,
    SceneCutRequest? SceneCutRequest = null,
    AiTranscribeRequest? AiTranscribeRequest = null,
    AiTranslateRequest? AiTranslateRequest = null);

public interface IJobProgressNotifier
{
    event Action<JobProgressUpdate>? OnProgress;
    Task NotifyAsync(JobProgressUpdate update, CancellationToken cancellationToken = default);
}

public interface IMediaStreamRegistry
{
    IDisposable Register(int movieId, CancellationTokenSource cts, System.Diagnostics.Process? process = null);
    Task ReleaseMovieStreamsAsync(int movieId);
}
