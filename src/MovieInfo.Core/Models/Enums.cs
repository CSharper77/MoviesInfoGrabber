namespace MovieInfo.Core.Models;

public enum PosterStatus
{
    None = 0,
    TmdbCached = 1,
    Embedded = 2
}

public enum SyncEnginePreference
{
    Auto = 0,
    Alass = 1,
    Ffsubsync = 2
}

public enum SubtitleSourceType
{
    Embedded = 0,
    ExternalLocal = 1,
    Downloaded = 2,
    AiTranscribed = 3,
    AiTranslated = 4
}

public enum SubtitleSyncState
{
    Unknown = 0,
    Synced = 1,
    NeedsSync = 2,
    SyncFailed = 3
}

public enum BackgroundJobType
{
    LibraryScan = 0,
    MovieInspect = 1,
    SubtitleFetch = 2,
    SubtitleSync = 3,
    MkvCompile = 4,
    PosterFetch = 5,
    VideoTranscode = 6,
    SceneCut = 7,
    AiTranscribe = 8,
    AiTranslate = 9
}

public enum BackgroundJobStatus
{
    Queued = 0,
    Running = 1,
    Completed = 2,
    Failed = 3,
    Cancelled = 4
}

public enum MovieFilterType
{
    All = 0,
    MissingSubtitles = 1,
    MissingPoster = 2,
    NeedsMuxing = 3,
    Complete = 4
}

public enum MovieSortOption
{
    TitleAsc = 0,
    TitleDesc = 1,
    YearDesc = 2,
    YearAsc = 3,
    RecentlyAdded = 4,
    FileSizeDesc = 5
}

public enum PreviewHardwareAccel
{
    Auto = 0,
    Cpu = 1,
    NvidiaNvenc = 2,
    Vaapi = 3
}

public enum TranscodeResolution
{
    Original = 0,
    P1080 = 1080,
    P720 = 720,
    P480 = 480
}

public enum TranscodeVideoCodec
{
    H264Nvenc = 0,
    HevcNvenc = 1,
    H264Cpu = 2,
    HevcCpu = 3,
    Av1Cpu = 4
}

public enum TranscodeRateControlMode
{
    ConstantQuality = 0,
    TargetBitrate = 1
}

public enum TranscodeAudioMode
{
    CopyOriginal = 0,
    AacStereo192 = 1,
    Eac3Surround384 = 2
}
