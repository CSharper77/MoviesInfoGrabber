namespace MovieInfo.Core.Models;

public class AppSettings
{
    public int Id { get; set; } = 1;

    // Ignore rules for library scanning
    public string IgnoredFoldersCsv { get; set; } = "Sample,Extras,Featurettes,@eaDir,#recycle";
    public int MinimumFileSizeMb { get; set; } = 50;

    // Periodic Auto-Scan for new/deleted files
    public bool AutoScanEnabled { get; set; } = true;
    public int AutoScanIntervalSeconds { get; set; } = 300; // default: every 5 minutes
    public int ScannerMaxParallelism { get; set; } = 4;     // concurrent workers during scan (1..16)

    // TMDB Configuration
    public bool TmdbEnabled { get; set; } = false;
    public string TmdbReadAccessToken { get; set; } = string.Empty;

    // AI Subtitles (TinyASR Local Transcription & Gemini Translation)
    public string GeminiApiKey { get; set; } = string.Empty;
    public string GeminiModel { get; set; } = "gemini-3.5-flash";
    public string GeminiFallbackModelsCsv { get; set; } = "gemini-3.5-flash-lite, gemini-3-flash-preview, gemini-2.5-flash, gemini-2.5-flash-lite";
    public int TinyAsrThreads { get; set; } = 4;

    // Subtitle Preferences
    public string DefaultSubtitleLanguageCode { get; set; } = "en";
    public bool AutoConvertEncodingToUtf8 { get; set; } = true;

    // Sync, Preview & MKV Build Preferences
    public PreviewHardwareAccel PreviewHardwareAcceleration { get; set; } = PreviewHardwareAccel.Auto;
    public SyncEnginePreference DefaultSyncEngine { get; set; } = SyncEnginePreference.Alass;
    public bool KeepOriginalBackup { get; set; } = false;
    public bool DeleteLooseSrtAfterMux { get; set; } = true;

    // Scene Cutter Studio Defaults
    public string SceneCutterDefaultAudioLanguageCode { get; set; } = string.Empty;    // "" = movie default
    public string SceneCutterDefaultSubtitleLanguageCode { get; set; } = string.Empty; // "" = movie default, "none" = clean cut
    public int? SceneCutterDefaultSubtitleTemplateId { get; set; }                     // null = auto (Cinema Classic / Arabic Cinema)
    public string SceneCutterOutputDirectory { get; set; } = string.Empty;             // "" = save alongside the movie

    // Optional CLI overrides (empty = resolve from PATH)
    public string FfmpegPath { get; set; } = "ffmpeg";
    public string FfprobePath { get; set; } = "ffprobe";
    public string MkvMergePath { get; set; } = "mkvmerge";
    public string AlassPath { get; set; } = "alass";
    public string FfsubsyncPath { get; set; } = "ffsubsync";

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public List<string> GetIgnoredFolderList() =>
        IgnoredFoldersCsv
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}

public class MediaLibraryPath
{
    public int Id { get; set; }
    public string Path { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public bool RecursiveScan { get; set; } = true;
    public bool Enabled { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public class SubtitleProviderConfig
{
    public int Id { get; set; }
    public string ProviderKey { get; set; } = string.Empty; // "opensubtitles", "subdl", "subsource"
    public string DisplayName { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public int Priority { get; set; }
    public string ApiKey { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string BaseUrlOverride { get; set; } = string.Empty;
}

public class RequiredLanguage
{
    public int Id { get; set; }
    public string Code { get; set; } = string.Empty; // ISO-639-1 e.g. "en", "fr", "ar"
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public int SortOrder { get; set; }
}
