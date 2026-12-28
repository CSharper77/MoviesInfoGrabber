namespace MovieInfo.Core.Models;

public class Movie
{
    public int Id { get; set; }
    public string FilePath { get; set; } = string.Empty;
    public string DirectoryPath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string Container { get; set; } = string.Empty; // mkv, mp4, avi
    public long FileSizeBytes { get; set; }
    public DateTime FileLastWriteUtc { get; set; }
    public string? OpenSubtitlesHash { get; set; }

    // Parsed / Metadata Info
    public string Title { get; set; } = string.Empty;
    public int? Year { get; set; }
    public int? TmdbId { get; set; }
    public string? ImdbId { get; set; }
    public string? Overview { get; set; }
    public double? Rating { get; set; }

    // Video Summary
    public int? Width { get; set; }
    public int? Height { get; set; }
    public double? DurationSeconds { get; set; }
    public string? VideoCodec { get; set; }
    public string? ResolutionLabel { get; set; }

    // Poster Info
    public PosterStatus PosterStatus { get; set; } = PosterStatus.None;
    public string? EmbeddedPosterCachePath { get; set; }
    public string? TmdbPosterCachePath { get; set; }
    public string? TmdbPosterRemotePath { get; set; }
    public DateTime? PosterUpdatedAtUtc { get; set; }

    // Scan / Inspection Tracking
    public DateTime AddedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastScannedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LastInspectedAtUtc { get; set; }
    public DateTime? LastMuxedAtUtc { get; set; }
    public string? LastError { get; set; }

    // Navigation properties
    public List<MovieVideoTrack> VideoTracks { get; set; } = new();
    public List<MovieAudioTrack> AudioTracks { get; set; } = new();
    public List<MovieSubtitleTrack> SubtitleTracks { get; set; } = new();

    public string? EffectivePosterPath =>
        !string.IsNullOrWhiteSpace(EmbeddedPosterCachePath) && File.Exists(EmbeddedPosterCachePath)
            ? EmbeddedPosterCachePath
            : !string.IsNullOrWhiteSpace(TmdbPosterCachePath) && File.Exists(TmdbPosterCachePath)
                ? TmdbPosterCachePath
                : null;

    public bool HasAnyPoster => EffectivePosterPath != null;

    public bool HasEmbeddedCover =>
        PosterStatus == PosterStatus.Embedded &&
        !string.IsNullOrWhiteSpace(EmbeddedPosterCachePath) &&
        File.Exists(EmbeddedPosterCachePath);

    public bool HasExternalSubtitles =>
        SubtitleTracks.Any(s => s.SourceType != SubtitleSourceType.Embedded);

    public bool NeedsMuxing(IReadOnlyCollection<string> requiredLanguages)
    {
        if (!string.Equals(Container, "mkv", StringComparison.OrdinalIgnoreCase))
            return true;

        if (HasExternalSubtitles)
            return true;

        if (!HasEmbeddedCover && HasAnyPoster)
            return true;

        return false;
    }

    public List<string> GetMissingLanguages(IReadOnlyCollection<string> requiredLanguages)
    {
        var present = SubtitleTracks
            .Select(s => s.LanguageCode.ToLowerInvariant())
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return requiredLanguages
            .Where(req => !present.Contains(req.ToLowerInvariant()))
            .ToList();
    }

    public bool IsComplete(IReadOnlyCollection<string> requiredLanguages)
    {
        var missingSubs = GetMissingLanguages(requiredLanguages);
        return missingSubs.Count == 0
               && HasEmbeddedCover
               && string.Equals(Container, "mkv", StringComparison.OrdinalIgnoreCase)
               && !HasExternalSubtitles;
    }
}

public class MovieVideoTrack
{
    public int Id { get; set; }
    public int MovieId { get; set; }
    public int StreamIndex { get; set; }
    public string Codec { get; set; } = string.Empty;
    public string? Profile { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string? FrameRate { get; set; }
    public string? PixelFormat { get; set; }
    public string? Title { get; set; }
    public bool IsDefault { get; set; }
}

public class MovieAudioTrack
{
    public int Id { get; set; }
    public int MovieId { get; set; }
    public int StreamIndex { get; set; }
    public string Codec { get; set; } = string.Empty;
    public string LanguageCode { get; set; } = "und";
    public string LanguageName { get; set; } = "Unknown";
    public int Channels { get; set; }
    public string? ChannelLayout { get; set; }
    public string? Title { get; set; }
    public bool IsDefault { get; set; }
}

public class MovieSubtitleTrack
{
    public int Id { get; set; }
    public int MovieId { get; set; }
    public SubtitleSourceType SourceType { get; set; }
    public int? StreamIndex { get; set; } // ffprobe stream index for embedded tracks
    public int? TrackOrder { get; set; }  // 0-based subtitle track index
    public string? ExternalFilePath { get; set; }
    public string Codec { get; set; } = "subrip";
    public string LanguageCode { get; set; } = "und"; // ISO-639-1 normalized when known
    public string LanguageName { get; set; } = "Unknown";
    public string? Title { get; set; }
    public string? ProviderName { get; set; }
    public string? ReleaseName { get; set; }
    public string? DetectedEncoding { get; set; }
    public bool IsDefault { get; set; }
    public bool IsForced { get; set; }
    public bool IncludeInMux { get; set; } = true;
    public SubtitleSyncState SyncState { get; set; } = SubtitleSyncState.Unknown;
    public string? LastSyncEngine { get; set; }
    public string? LastSyncMessage { get; set; }
    public DateTime? LastSyncedAtUtc { get; set; }
    public long Revision { get; set; } = 1;
}

public class BackgroundJobRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public BackgroundJobType JobType { get; set; }
    public BackgroundJobStatus Status { get; set; } = BackgroundJobStatus.Queued;
    public int? MovieId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public int ProgressPercent { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public string? ErrorDetails { get; set; }
}
