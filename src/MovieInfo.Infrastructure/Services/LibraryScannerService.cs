using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;
using MovieInfo.Core.Utilities;
using MovieInfo.Infrastructure.Data;

namespace MovieInfo.Infrastructure.Services;

public class LibraryScannerService(
    IDbContextFactory<MovieInfoDbContext> dbFactory,
    ISettingsService settingsService,
    IMediaInspector mediaInspector,
    ITmdbClient tmdbClient,
    AppDataPaths dataPaths,
    ILogger<LibraryScannerService> logger) : ILibraryScanner
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".avi"
    };

    private static readonly string[] SubtitleSubfolderNames = ["Subs", "Subtitles", "Sub"];

    public async Task<(List<string> AddedFiles, List<int> DeletedMovieIds)> DetectLibraryChangesAsync(
        CancellationToken cancellationToken = default)
    {
        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        var libraryPaths = (await settingsService.GetLibraryPathsAsync(cancellationToken))
            .Where(p => p.Enabled)
            .ToList();

        if (libraryPaths.Count == 0)
            return ([], []);

        var ignoredFolders = settings.GetIgnoredFolderList().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var minBytes = (long)settings.MinimumFileSizeMb * 1024L * 1024L;

        var discoveredFiles = new List<string>();
        var accessibleRoots = new List<string>();

        foreach (var lib in libraryPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(lib.Path))
                continue;

            accessibleRoots.Add(NormalizeDirPrefix(lib.Path));
            DiscoverFilesInRoot(lib.Path, lib.RecursiveScan, ignoredFolders, minBytes, discoveredFiles, cancellationToken);
        }

        if (accessibleRoots.Count == 0)
            return ([], []);

        var discoveredSet = discoveredFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var existingMovies = await db.Movies
            .AsNoTracking()
            .Select(m => new { m.Id, m.FilePath })
            .ToListAsync(cancellationToken);

        var existingSet = existingMovies
            .Select(m => m.FilePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var added = discoveredSet
            .Where(f => !existingSet.Contains(f))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var deleted = existingMovies
            .Where(m => accessibleRoots.Any(r => IsUnderRoot(m.FilePath, r)) &&
                        !discoveredSet.Contains(m.FilePath) &&
                        !File.Exists(m.FilePath))
            .Select(m => m.Id)
            .ToList();

        return (added, deleted);
    }

    public async Task ScanAllLibrariesAsync(
        Guid jobId,
        IProgress<(int Percent, string Message)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        var libraryPaths = (await settingsService.GetLibraryPathsAsync(cancellationToken))
            .Where(p => p.Enabled)
            .ToList();

        logger.LogInformation("[Scanner] Starting library scan (JobId={JobId}). Enabled paths: {Paths}",
            jobId, string.Join(", ", libraryPaths.Select(p => p.Path)));

        if (libraryPaths.Count == 0)
        {
            progress?.Report((100, "No enabled media library paths configured. Add one in Settings."));
            return;
        }

        var ignoredFolders = settings.GetIgnoredFolderList().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var minBytes = (long)settings.MinimumFileSizeMb * 1024L * 1024L;

        progress?.Report((2, "Discovering video files across configured library paths..."));

        var discoveredFiles = new List<string>();
        var accessibleRoots = new List<string>();

        foreach (var lib in libraryPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(lib.Path))
            {
                logger.LogWarning("Configured media path does not exist or is unmounted: {Path}", lib.Path);
                continue;
            }

            accessibleRoots.Add(lib.Path);
            DiscoverFilesInRoot(lib.Path, lib.RecursiveScan, ignoredFolders, minBytes, discoveredFiles, cancellationToken);
        }

        var uniqueFiles = discoveredFiles
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        logger.LogInformation("Discovered {Count} video files across {Roots} accessible library roots.", uniqueFiles.Count, accessibleRoots.Count);

        if (uniqueFiles.Count == 0)
        {
            await PruneRemovedMoviesAsync(accessibleRoots, [], cancellationToken);
            progress?.Report((100, "Scan complete. No matching video files found."));
            return;
        }

        for (var i = 0; i < uniqueFiles.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var filePath = uniqueFiles[i];
            var fileName = Path.GetFileName(filePath);
            var startPct = (int)Math.Round((i / (double)uniqueFiles.Count) * 95.0);
            progress?.Report((Math.Max(2, startPct), $"Scanning ({i + 1}/{uniqueFiles.Count}): {fileName}"));

            try
            {
                var scanned = await UpsertAndInspectFileAsync(filePath, settings, fetchTmdbIfMissing: true, cancellationToken);
                var donePct = (int)Math.Round(((i + 1) / (double)uniqueFiles.Count) * 95.0);
                progress?.Report((donePct, $"Indexed ({i + 1}/{uniqueFiles.Count}): {scanned.Title}"));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error scanning file '{FilePath}'", filePath);
            }
        }

        await PruneRemovedMoviesAsync(accessibleRoots, uniqueFiles, cancellationToken);
        progress?.Report((100, $"Library scan complete. Processed {uniqueFiles.Count} movie{(uniqueFiles.Count == 1 ? "" : "s")}."));
    }

    public async Task<Movie?> InspectMovieAsync(
        int movieId,
        bool fetchTmdbIfMissing = true,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var movie = await db.Movies.AsNoTracking().FirstOrDefaultAsync(m => m.Id == movieId, cancellationToken);
        if (movie is null || !File.Exists(movie.FilePath))
            return null;

        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        return await UpsertAndInspectFileAsync(movie.FilePath, settings, fetchTmdbIfMissing, cancellationToken, forceReinspect: true);
    }

    private async Task<Movie> UpsertAndInspectFileAsync(
        string filePath,
        AppSettings settings,
        bool fetchTmdbIfMissing,
        CancellationToken cancellationToken,
        bool forceReinspect = false)
    {
        var fi = new FileInfo(filePath);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);

        var movie = await db.Movies
            .AsSplitQuery()
            .Include(m => m.VideoTracks)
            .Include(m => m.AudioTracks)
            .Include(m => m.SubtitleTracks)
            .FirstOrDefaultAsync(m => m.FilePath == filePath, cancellationToken);

        var isNew = movie is null;
        if (movie is null)
        {
            var parsed = MovieFilenameParser.Parse(filePath);
            movie = new Movie
            {
                FilePath = filePath,
                DirectoryPath = fi.DirectoryName ?? string.Empty,
                FileName = fi.Name,
                Container = fi.Extension.TrimStart('.').ToLowerInvariant(),
                FileSizeBytes = fi.Length,
                FileLastWriteUtc = fi.LastWriteTimeUtc,
                Title = parsed.Title,
                Year = parsed.Year,
                AddedAtUtc = DateTime.UtcNow,
                LastScannedAtUtc = DateTime.UtcNow
            };
            db.Movies.Add(movie);
            await db.SaveChangesAsync(cancellationToken);
        }

        var fileChanged = isNew ||
                          forceReinspect ||
                          movie.FileSizeBytes != fi.Length ||
                          movie.FileLastWriteUtc != fi.LastWriteTimeUtc ||
                          movie.LastInspectedAtUtc is null;

        movie.DirectoryPath = fi.DirectoryName ?? string.Empty;
        movie.FileName = fi.Name;
        movie.Container = fi.Extension.TrimStart('.').ToLowerInvariant();
        movie.FileSizeBytes = fi.Length;
        movie.FileLastWriteUtc = fi.LastWriteTimeUtc;
        movie.LastScannedAtUtc = DateTime.UtcNow;

        if (string.IsNullOrWhiteSpace(movie.OpenSubtitlesHash) || fileChanged)
        {
            movie.OpenSubtitlesHash = await OpenSubtitlesHasher.ComputeHashAsync(filePath, cancellationToken);
        }

        if (fileChanged)
        {
            var inspection = await mediaInspector.InspectAsync(filePath, cancellationToken);
            if (inspection.Success)
            {
                logger.LogInformation(
                    "[Scanner] Inspected '{File}': Video={V}, Audio={A}, EmbeddedSubs={S}, EmbeddedCover={HasCover}, Duration={Dur:0}s",
                    fi.Name, inspection.VideoStreams.Count, inspection.AudioStreams.Count,
                    inspection.SubtitleStreams.Count, inspection.CoverAttachment is not null, inspection.DurationSeconds ?? 0);
                movie.DurationSeconds = inspection.DurationSeconds;
                movie.LastError = null;
                movie.LastInspectedAtUtc = DateTime.UtcNow;

                // Replace Video Tracks
                db.MovieVideoTracks.RemoveRange(movie.VideoTracks);
                movie.VideoTracks.Clear();
                foreach (var v in inspection.VideoStreams)
                {
                    movie.VideoTracks.Add(new MovieVideoTrack
                    {
                        MovieId = movie.Id,
                        StreamIndex = v.StreamIndex,
                        Codec = v.Codec,
                        Profile = v.Profile,
                        Width = v.Width,
                        Height = v.Height,
                        FrameRate = v.FrameRate,
                        PixelFormat = v.PixelFormat,
                        Title = v.Title,
                        IsDefault = v.IsDefault
                    });
                }

                var primaryVideo = inspection.VideoStreams.FirstOrDefault();
                if (primaryVideo is not null)
                {
                    movie.Width = primaryVideo.Width;
                    movie.Height = primaryVideo.Height;
                    movie.VideoCodec = primaryVideo.Codec;
                    movie.ResolutionLabel = FormatHelper.GetResolutionLabel(primaryVideo.Width, primaryVideo.Height);
                }

                // Replace Audio Tracks
                db.MovieAudioTracks.RemoveRange(movie.AudioTracks);
                movie.AudioTracks.Clear();
                foreach (var a in inspection.AudioStreams)
                {
                    movie.AudioTracks.Add(new MovieAudioTrack
                    {
                        MovieId = movie.Id,
                        StreamIndex = a.StreamIndex,
                        Codec = a.Codec,
                        LanguageCode = a.LanguageCode,
                        LanguageName = LanguageCodes.GetDisplayName(a.LanguageCode),
                        Channels = a.Channels,
                        ChannelLayout = a.ChannelLayout,
                        Title = a.Title,
                        IsDefault = a.IsDefault
                    });
                }

                // Replace Embedded Subtitle Tracks (preserve external tracks)
                var oldEmbedded = movie.SubtitleTracks.Where(s => s.SourceType == SubtitleSourceType.Embedded).ToList();
                db.MovieSubtitleTracks.RemoveRange(oldEmbedded);
                foreach (var old in oldEmbedded) movie.SubtitleTracks.Remove(old);

                foreach (var s in inspection.SubtitleStreams)
                {
                    movie.SubtitleTracks.Add(new MovieSubtitleTrack
                    {
                        MovieId = movie.Id,
                        SourceType = SubtitleSourceType.Embedded,
                        StreamIndex = s.StreamIndex,
                        TrackOrder = s.SubtitleOrder,
                        Codec = s.Codec,
                        LanguageCode = s.LanguageCode,
                        LanguageName = LanguageCodes.GetDisplayName(s.LanguageCode),
                        Title = s.Title,
                        IsDefault = s.IsDefault,
                        IsForced = s.IsForced,
                        IncludeInMux = true,
                        SyncState = SubtitleSyncState.Synced
                    });
                }

                // Extract Embedded Cover Attachment if present
                if (inspection.CoverAttachment is not null)
                {
                    var ext = GetPosterExt(inspection.CoverAttachment.MimeType, inspection.CoverAttachment.FileName);
                    var embeddedPath = dataPaths.GetEmbeddedPosterPath(movie.Id, ext);
                    var extracted = await mediaInspector.ExtractCoverAttachmentAsync(
                        filePath,
                        inspection.CoverAttachment.StreamIndex,
                        embeddedPath,
                        cancellationToken);

                    if (extracted)
                    {
                        movie.EmbeddedPosterCachePath = embeddedPath;
                        movie.PosterStatus = PosterStatus.Embedded;
                        movie.PosterUpdatedAtUtc = DateTime.UtcNow;
                    }
                }
                else
                {
                    movie.EmbeddedPosterCachePath = null;
                    movie.PosterStatus = !string.IsNullOrWhiteSpace(movie.TmdbPosterCachePath) && File.Exists(movie.TmdbPosterCachePath)
                        ? PosterStatus.TmdbCached
                        : PosterStatus.None;
                }
            }
            else
            {
                movie.LastError = inspection.Error;
            }
        }

        // Always sync companion external .srt files in folder and Subs/ subfolders
        SyncExternalSubtitles(db, movie);

        // Fetch TMDB metadata & poster if TMDB is enabled and we need metadata or a poster
        if (fetchTmdbIfMissing && settings.TmdbEnabled && !string.IsNullOrWhiteSpace(settings.TmdbReadAccessToken))
        {
            var needsMetadata = movie.TmdbId is null || string.IsNullOrWhiteSpace(movie.ImdbId);
            var needsPoster = !movie.HasAnyPoster;

            if (needsMetadata || needsPoster)
            {
                await EnrichFromTmdbAsync(movie, settings.TmdbReadAccessToken, cancellationToken);
            }
        }

        // Ensure PosterStatus reflects actual cached files
        if (!string.IsNullOrWhiteSpace(movie.EmbeddedPosterCachePath) && File.Exists(movie.EmbeddedPosterCachePath))
            movie.PosterStatus = PosterStatus.Embedded;
        else if (!string.IsNullOrWhiteSpace(movie.TmdbPosterCachePath) && File.Exists(movie.TmdbPosterCachePath))
            movie.PosterStatus = PosterStatus.TmdbCached;
        else
            movie.PosterStatus = PosterStatus.None;

        await db.SaveChangesAsync(cancellationToken);
        return movie;
    }

    private void SyncExternalSubtitles(MovieInfoDbContext db, Movie movie)
    {
        var discoveredSrtFiles = DiscoverCompanionSrtFiles(movie.FilePath);
        var discoveredSet = discoveredSrtFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Remove stale external subtitles no longer on disk
        var stale = movie.SubtitleTracks
            .Where(s => s.SourceType != SubtitleSourceType.Embedded &&
                        (string.IsNullOrWhiteSpace(s.ExternalFilePath) || !discoveredSet.Contains(s.ExternalFilePath)))
            .ToList();

        if (stale.Count > 0)
        {
            db.MovieSubtitleTracks.RemoveRange(stale);
            foreach (var s in stale) movie.SubtitleTracks.Remove(s);
        }

        var existingPaths = movie.SubtitleTracks
            .Where(s => s.SourceType != SubtitleSourceType.Embedded && !string.IsNullOrWhiteSpace(s.ExternalFilePath))
            .Select(s => s.ExternalFilePath!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var movieBaseName = Path.GetFileNameWithoutExtension(movie.FilePath);

        foreach (var srtPath in discoveredSrtFiles)
        {
            if (existingPaths.Contains(srtPath))
                continue;

            var lang = LanguageCodes.DetectLanguageFromSubtitleFileName(srtPath, movieBaseName);
            movie.SubtitleTracks.Add(new MovieSubtitleTrack
            {
                MovieId = movie.Id,
                SourceType = SubtitleSourceType.ExternalLocal,
                ExternalFilePath = srtPath,
                Codec = "subrip",
                LanguageCode = lang,
                LanguageName = LanguageCodes.GetDisplayName(lang),
                Title = Path.GetFileName(srtPath),
                IncludeInMux = true,
                SyncState = SubtitleSyncState.Unknown
            });
        }
    }

    public static List<string> DiscoverCompanionSrtFiles(string movieFilePath)
    {
        var results = new List<string>();
        var dir = Path.GetDirectoryName(movieFilePath);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return results;

        var movieBaseName = Path.GetFileNameWithoutExtension(movieFilePath);

        // Check how many video files live in this same folder:
        // If it's a dedicated movie folder (1 video file), all .srt files in folder and Subs/ belong to it.
        // If it's a shared folder (multiple video files), only match .srt files starting with movieBaseName (or inside Subs/<movieBaseName>/).
        var siblingVideos = Directory.EnumerateFiles(dir)
            .Count(f => VideoExtensions.Contains(Path.GetExtension(f)));
        var isDedicatedFolder = siblingVideos <= 1;

        foreach (var file in Directory.EnumerateFiles(dir, "*.srt", SearchOption.TopDirectoryOnly))
        {
            var srtName = Path.GetFileNameWithoutExtension(file);
            if (isDedicatedFolder || srtName.StartsWith(movieBaseName, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(file);
            }
        }

        foreach (var subDirName in SubtitleSubfolderNames)
        {
            var subDir = Path.Combine(dir, subDirName);
            if (!Directory.Exists(subDir))
                continue;

            if (isDedicatedFolder)
            {
                results.AddRange(Directory.EnumerateFiles(subDir, "*.srt", SearchOption.AllDirectories));
            }
            else
            {
                // Match files matching movie base name or subfolder named after the movie
                foreach (var file in Directory.EnumerateFiles(subDir, "*.srt", SearchOption.AllDirectories))
                {
                    var srtName = Path.GetFileNameWithoutExtension(file);
                    var parentFolder = Path.GetFileName(Path.GetDirectoryName(file) ?? "");
                    if (srtName.StartsWith(movieBaseName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(parentFolder, movieBaseName, StringComparison.OrdinalIgnoreCase))
                    {
                        results.Add(file);
                    }
                }
            }
        }

        return results.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
    }

    private async Task EnrichFromTmdbAsync(Movie movie, string token, CancellationToken cancellationToken)
    {
        TmdbMovieMatch? match = null;

        if (movie.TmdbId is > 0)
        {
            match = await tmdbClient.GetMovieDetailsAsync(token, movie.TmdbId.Value, cancellationToken);
        }
        else
        {
            var results = await tmdbClient.SearchMoviesAsync(token, movie.Title, movie.Year, cancellationToken);
            if (results.Count == 0 && movie.Year is not null)
            {
                results = await tmdbClient.SearchMoviesAsync(token, movie.Title, null, cancellationToken);
            }

            var top = results.FirstOrDefault();
            if (top is not null)
            {
                match = await tmdbClient.GetMovieDetailsAsync(token, top.TmdbId, cancellationToken) ?? top;
            }
        }

        if (match is null)
        {
            logger.LogInformation("[TMDB] No match found for '{Title}' ({Year})", movie.Title, movie.Year);
            return;
        }

        logger.LogInformation("[TMDB] Matched '{Title}' ({Year}) -> TMDB #{TmdbId}, IMDb={ImdbId}",
            movie.Title, movie.Year, match.TmdbId, match.ImdbId ?? "n/a");

        movie.TmdbId = match.TmdbId;
        if (!string.IsNullOrWhiteSpace(match.ImdbId))
            movie.ImdbId = match.ImdbId;
        if (!string.IsNullOrWhiteSpace(match.Overview))
            movie.Overview = match.Overview;
        if (match.Rating > 0)
            movie.Rating = Math.Round(match.Rating, 1);
        if (movie.Year is null && match.Year is not null)
            movie.Year = match.Year;

        if (!string.IsNullOrWhiteSpace(match.PosterPath) &&
            (string.IsNullOrWhiteSpace(movie.TmdbPosterCachePath) || !File.Exists(movie.TmdbPosterCachePath)))
        {
            var localPath = dataPaths.GetTmdbPosterPath(movie.Id, ".jpg");
            var saved = await tmdbClient.DownloadPosterAsync(match.PosterPath, localPath, cancellationToken);
            if (saved is not null)
            {
                movie.TmdbPosterRemotePath = match.PosterPath;
                movie.TmdbPosterCachePath = saved;
                movie.PosterUpdatedAtUtc = DateTime.UtcNow;
                if (!movie.HasEmbeddedCover)
                    movie.PosterStatus = PosterStatus.TmdbCached;
            }
        }
    }

    private async Task PruneRemovedMoviesAsync(
        List<string> accessibleRoots,
        List<string> discoveredFiles,
        CancellationToken cancellationToken)
    {
        if (accessibleRoots.Count == 0)
            return;

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var discoveredSet = discoveredFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allMovies = await db.Movies.ToListAsync(cancellationToken);

        var normalizedRoots = accessibleRoots.Select(NormalizeDirPrefix).ToList();
        var toRemove = new List<Movie>();
        foreach (var movie in allMovies)
        {
            var belongsToAccessibleRoot = normalizedRoots.Any(root => IsUnderRoot(movie.FilePath, root));

            if (belongsToAccessibleRoot && !discoveredSet.Contains(movie.FilePath) && !File.Exists(movie.FilePath))
            {
                toRemove.Add(movie);
            }
        }

        if (toRemove.Count > 0)
        {
            foreach (var movie in toRemove)
            {
                TryDeleteFile(movie.EmbeddedPosterCachePath);
                TryDeleteFile(movie.TmdbPosterCachePath);
            }

            db.Movies.RemoveRange(toRemove);
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("[Scanner] Pruned {Count} removed movie(s) from database.", toRemove.Count);
        }
    }

    private static string NormalizeDirPrefix(string path)
    {
        try
        {
            var full = Path.GetFullPath(path.Trim());
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        }
        catch
        {
            return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        }
    }

    private static bool IsUnderRoot(string filePath, string normalizedRoot)
    {
        try
        {
            return Path.GetFullPath(filePath).StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return filePath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void DiscoverFilesInRoot(
        string rootDir,
        bool recursive,
        HashSet<string> ignoredFolders,
        long minBytes,
        List<string> output,
        CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = stack.Pop();

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(current);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                if (!VideoExtensions.Contains(Path.GetExtension(file)))
                    continue;

                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Length >= minBytes)
                        output.Add(fi.FullName);
                }
                catch
                {
                    // skip inaccessible file
                }
            }

            if (!recursive)
                continue;

            IEnumerable<string> dirs;
            try
            {
                dirs = Directory.EnumerateDirectories(current);
            }
            catch
            {
                continue;
            }

            foreach (var subDir in dirs)
            {
                var dirName = Path.GetFileName(subDir);
                if (ignoredFolders.Contains(dirName))
                    continue;

                stack.Push(subDir);
            }
        }
    }

    private static string GetPosterExt(string mimeType, string fileName)
    {
        if (mimeType.Contains("png", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            return ".png";
        if (mimeType.Contains("webp", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
            return ".webp";
        return ".jpg";
    }
}
