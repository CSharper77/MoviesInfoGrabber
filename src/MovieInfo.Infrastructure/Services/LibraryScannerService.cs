using System.Diagnostics;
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

    // Serialize short SQLite commits across parallel scanner workers so we never hit SQLITE_BUSY
    private static readonly SemaphoreSlim SqliteWriteGate = new(1, 1);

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

    public async Task SyncLibraryChangesAsync(
        Guid jobId,
        IReadOnlyList<string> addedFiles,
        IReadOnlyList<int> deletedMovieIds,
        IProgress<(int Percent, string Message)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        var maxParallel = Math.Clamp(settings.ScannerMaxParallelism, 1, 16);

        logger.LogInformation("[Scanner] Starting incremental sync (JobId={JobId}, +{Added} new, -{Deleted} removed, workers={Workers})",
            jobId, addedFiles.Count, deletedMovieIds.Count, maxParallel);

        if (deletedMovieIds.Count > 0)
        {
            progress?.Report((10, $"Removing {deletedMovieIds.Count} deleted movie(s) from database..."));
            await DeleteMoviesByIdsAsync(deletedMovieIds, cancellationToken);
        }

        if (addedFiles.Count == 0)
        {
            progress?.Report((100, $"Auto-scan complete. Removed {deletedMovieIds.Count} deleted movie(s)."));
            return;
        }

        await ProcessFilesInParallelAsync(addedFiles, settings, maxParallel, progress, cancellationToken);

        sw.Stop();
        logger.LogInformation("[Scanner] Incremental sync completed in {ElapsedMs} ms (+{Added}, -{Deleted}).",
            sw.ElapsedMilliseconds, addedFiles.Count, deletedMovieIds.Count);
        progress?.Report((100, $"Auto-scan complete (+{addedFiles.Count} new, -{deletedMovieIds.Count} removed in {sw.Elapsed.TotalSeconds:0.0}s)."));
    }

    public async Task ScanAllLibrariesAsync(
        Guid jobId,
        IProgress<(int Percent, string Message)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        var maxParallel = Math.Clamp(settings.ScannerMaxParallelism, 1, 16);
        var libraryPaths = (await settingsService.GetLibraryPathsAsync(cancellationToken))
            .Where(p => p.Enabled)
            .ToList();

        logger.LogInformation("[Scanner] Starting full library scan (JobId={JobId}, workers={Workers}). Enabled paths: {Paths}",
            jobId, maxParallel, string.Join(", ", libraryPaths.Select(p => p.Path)));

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
                logger.LogWarning("[Scanner] Configured media path does not exist or is unmounted: {Path}", lib.Path);
                continue;
            }

            accessibleRoots.Add(lib.Path);
            DiscoverFilesInRoot(lib.Path, lib.RecursiveScan, ignoredFolders, minBytes, discoveredFiles, cancellationToken);
        }

        var uniqueFiles = discoveredFiles
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        logger.LogInformation("[Scanner] Discovered {Count} video files across {Roots} accessible root(s) in {Ms} ms.",
            uniqueFiles.Count, accessibleRoots.Count, sw.ElapsedMilliseconds);

        if (uniqueFiles.Count == 0)
        {
            await PruneRemovedMoviesAsync(accessibleRoots, [], cancellationToken);
            progress?.Report((100, "Scan complete. No matching video files found."));
            return;
        }

        await ProcessFilesInParallelAsync(uniqueFiles, settings, maxParallel, progress, cancellationToken);
        await PruneRemovedMoviesAsync(accessibleRoots, uniqueFiles, cancellationToken);

        sw.Stop();
        logger.LogInformation("[Scanner] Full library scan finished {Count} movie(s) in {Sec:0.00}s using {Workers} worker(s).",
            uniqueFiles.Count, sw.Elapsed.TotalSeconds, maxParallel);
        progress?.Report((100, $"Library scan complete. Processed {uniqueFiles.Count} movie{(uniqueFiles.Count == 1 ? "" : "s")} in {sw.Elapsed.TotalSeconds:0.0}s."));
    }

    private async Task ProcessFilesInParallelAsync(
        IReadOnlyList<string> files,
        AppSettings settings,
        int maxParallelism,
        IProgress<(int Percent, string Message)>? progress,
        CancellationToken cancellationToken)
    {
        var total = files.Count;
        var completed = 0;

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxParallelism,
            CancellationToken = cancellationToken
        };

        await Parallel.ForEachAsync(files, parallelOptions, async (filePath, ct) =>
        {
            var fileName = Path.GetFileName(filePath);
            try
            {
                var scanned = await UpsertAndInspectFileAsync(filePath, settings, fetchTmdbIfMissing: true, ct);
                var doneCount = Interlocked.Increment(ref completed);
                var pct = (int)Math.Round((doneCount / (double)total) * 95.0);
                progress?.Report((Math.Max(2, pct), $"Indexed ({doneCount}/{total}): {scanned.Title}"));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var doneCount = Interlocked.Increment(ref completed);
                logger.LogError(ex, "[Scanner] Error scanning file '{FilePath}' ({Done}/{Total})", filePath, doneCount, total);
                var pct = (int)Math.Round((doneCount / (double)total) * 95.0);
                progress?.Report((Math.Max(2, pct), $"Error scanning ({doneCount}/{total}): {fileName}"));
            }
        });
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

        // Step 1: Fast read of existing movie snapshot (no lock needed under WAL)
        Movie? snapshot;
        await using (var readDb = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            snapshot = await readDb.Movies
                .AsNoTracking()
                .FirstOrDefaultAsync(m => m.FilePath == filePath, cancellationToken);
        }

        var isNew = snapshot is null;
        var parsedTitle = isNew ? MovieFilenameParser.Parse(filePath) : new ParsedMovieTitle(snapshot!.Title, snapshot.Year);

        // Ensure new movie row exists first so we have a stable Movie.Id for poster cache filenames
        int movieId;
        if (isNew)
        {
            await SqliteWriteGate.WaitAsync(cancellationToken);
            try
            {
                await using var insertDb = await dbFactory.CreateDbContextAsync(cancellationToken);
                var raceCheck = await insertDb.Movies.FirstOrDefaultAsync(m => m.FilePath == filePath, cancellationToken);
                if (raceCheck is not null)
                {
                    movieId = raceCheck.Id;
                    snapshot = raceCheck;
                    isNew = false;
                }
                else
                {
                    var newEntity = new Movie
                    {
                        FilePath = filePath,
                        DirectoryPath = fi.DirectoryName ?? string.Empty,
                        FileName = fi.Name,
                        Container = fi.Extension.TrimStart('.').ToLowerInvariant(),
                        FileSizeBytes = fi.Length,
                        FileLastWriteUtc = fi.LastWriteTimeUtc,
                        Title = parsedTitle.Title,
                        Year = parsedTitle.Year,
                        AddedAtUtc = DateTime.UtcNow,
                        LastScannedAtUtc = DateTime.UtcNow
                    };
                    insertDb.Movies.Add(newEntity);
                    await insertDb.SaveChangesAsync(cancellationToken);
                    movieId = newEntity.Id;
                    snapshot = newEntity;
                }
            }
            finally
            {
                SqliteWriteGate.Release();
            }
        }
        else
        {
            movieId = snapshot!.Id;
        }

        var fileChanged = isNew ||
                          forceReinspect ||
                          snapshot!.FileSizeBytes != fi.Length ||
                          snapshot.FileLastWriteUtc != fi.LastWriteTimeUtc ||
                          snapshot.LastInspectedAtUtc is null;

        // Step 2: Run ALL heavy I/O, CLI (mkvmerge/ffprobe/mkvextract), hashing, and TMDB HTTP calls in parallel (outside DB lock!)
        string? computedHash = snapshot!.OpenSubtitlesHash;
        if (string.IsNullOrWhiteSpace(computedHash) || fileChanged)
        {
            computedHash = await OpenSubtitlesHasher.ComputeHashAsync(filePath, cancellationToken);
        }

        MediaInspectionResult? inspection = null;
        string? extractedEmbeddedPosterPath = snapshot.EmbeddedPosterCachePath;
        bool embeddedPosterUpdated = false;

        if (fileChanged)
        {
            inspection = await mediaInspector.InspectAsync(filePath, cancellationToken);
            if (inspection.Success)
            {
                logger.LogInformation(
                    "[Scanner] Inspected '{File}': Video={V}, Audio={A}, EmbeddedSubs={S}, EmbeddedCover={HasCover}, Duration={Dur:0}s",
                    fi.Name, inspection.VideoStreams.Count, inspection.AudioStreams.Count,
                    inspection.SubtitleStreams.Count, inspection.CoverAttachment is not null, inspection.DurationSeconds ?? 0);

                if (inspection.CoverAttachment is not null)
                {
                    var ext = GetPosterExt(inspection.CoverAttachment.MimeType, inspection.CoverAttachment.FileName);
                    var embeddedPath = dataPaths.GetEmbeddedPosterPath(movieId, ext);
                    var extracted = await mediaInspector.ExtractCoverAttachmentAsync(
                        filePath,
                        inspection.CoverAttachment.StreamIndex,
                        embeddedPath,
                        inspection.CoverAttachment.MkvAttachmentId,
                        cancellationToken);

                    if (extracted)
                    {
                        extractedEmbeddedPosterPath = embeddedPath;
                        embeddedPosterUpdated = true;
                    }
                    else
                    {
                        extractedEmbeddedPosterPath = null;
                    }
                }
                else
                {
                    extractedEmbeddedPosterPath = null;
                }
            }
        }

        var companionSrts = DiscoverCompanionSrtFiles(filePath);

        // TMDB lookup only when enabled AND (new/forced OR missing metadata/poster on first check)
        TmdbMovieMatch? tmdbMatch = null;
        string? downloadedTmdbPosterPath = snapshot.TmdbPosterCachePath;
        string? tmdbRemotePosterPath = snapshot.TmdbPosterRemotePath;
        bool tmdbPosterUpdated = false;

        var hasEmbeddedNow = !string.IsNullOrWhiteSpace(extractedEmbeddedPosterPath) && File.Exists(extractedEmbeddedPosterPath);
        var hasTmdbPosterNow = !string.IsNullOrWhiteSpace(downloadedTmdbPosterPath) && File.Exists(downloadedTmdbPosterPath);

        if (fetchTmdbIfMissing && settings.TmdbEnabled && !string.IsNullOrWhiteSpace(settings.TmdbReadAccessToken))
        {
            var shouldQueryTmdb = isNew || forceReinspect ||
                                  (snapshot.TmdbId is > 0 && (string.IsNullOrWhiteSpace(snapshot.ImdbId) || (!hasEmbeddedNow && !hasTmdbPosterNow)));

            if (shouldQueryTmdb)
            {
                (tmdbMatch, var savedPath, var remotePath) = await FetchTmdbInfoAsync(
                    movieId,
                    snapshot.TmdbId,
                    parsedTitle.Title,
                    parsedTitle.Year,
                    hasTmdbPosterNow,
                    settings.TmdbReadAccessToken,
                    cancellationToken);

                if (!string.IsNullOrWhiteSpace(savedPath))
                {
                    downloadedTmdbPosterPath = savedPath;
                    tmdbRemotePosterPath = remotePath;
                    tmdbPosterUpdated = true;
                }
            }
        }

        // Step 3: Fast serialized SQLite commit (~2ms)
        await SqliteWriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var movie = await db.Movies
                .AsSplitQuery()
                .Include(m => m.VideoTracks)
                .Include(m => m.AudioTracks)
                .Include(m => m.SubtitleTracks)
                .FirstOrDefaultAsync(m => m.Id == movieId, cancellationToken);

            if (movie is null)
                return snapshot;

            movie.DirectoryPath = fi.DirectoryName ?? string.Empty;
            movie.FileName = fi.Name;
            movie.Container = fi.Extension.TrimStart('.').ToLowerInvariant();
            movie.FileSizeBytes = fi.Length;
            movie.FileLastWriteUtc = fi.LastWriteTimeUtc;
            movie.LastScannedAtUtc = DateTime.UtcNow;
            movie.OpenSubtitlesHash = computedHash;

            if (inspection is not null)
            {
                if (inspection.Success)
                {
                    movie.DurationSeconds = inspection.DurationSeconds;
                    movie.LastError = null;
                    movie.LastInspectedAtUtc = DateTime.UtcNow;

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

                    movie.EmbeddedPosterCachePath = extractedEmbeddedPosterPath;
                    if (embeddedPosterUpdated)
                        movie.PosterUpdatedAtUtc = DateTime.UtcNow;
                }
                else
                {
                    movie.LastError = inspection.Error;
                }
            }

            SyncExternalSubtitles(db, movie, companionSrts);

            if (tmdbMatch is not null)
            {
                movie.TmdbId = tmdbMatch.TmdbId;
                if (!string.IsNullOrWhiteSpace(tmdbMatch.ImdbId))
                    movie.ImdbId = tmdbMatch.ImdbId;
                if (!string.IsNullOrWhiteSpace(tmdbMatch.Overview))
                    movie.Overview = tmdbMatch.Overview;
                if (tmdbMatch.Rating > 0)
                    movie.Rating = Math.Round(tmdbMatch.Rating, 1);
                if (movie.Year is null && tmdbMatch.Year is not null)
                    movie.Year = tmdbMatch.Year;
            }

            if (tmdbPosterUpdated)
            {
                movie.TmdbPosterRemotePath = tmdbRemotePosterPath;
                movie.TmdbPosterCachePath = downloadedTmdbPosterPath;
                movie.PosterUpdatedAtUtc = DateTime.UtcNow;
            }

            if (!string.IsNullOrWhiteSpace(movie.EmbeddedPosterCachePath) && File.Exists(movie.EmbeddedPosterCachePath))
                movie.PosterStatus = PosterStatus.Embedded;
            else if (!string.IsNullOrWhiteSpace(movie.TmdbPosterCachePath) && File.Exists(movie.TmdbPosterCachePath))
                movie.PosterStatus = PosterStatus.TmdbCached;
            else
                movie.PosterStatus = PosterStatus.None;

            await db.SaveChangesAsync(cancellationToken);
            return movie;
        }
        finally
        {
            SqliteWriteGate.Release();
        }
    }

    private async Task<(TmdbMovieMatch? Match, string? LocalPosterPath, string? RemotePosterPath)> FetchTmdbInfoAsync(
        int movieId,
        int? existingTmdbId,
        string title,
        int? year,
        bool alreadyHasTmdbPoster,
        string token,
        CancellationToken cancellationToken)
    {
        TmdbMovieMatch? match = null;

        if (existingTmdbId is > 0)
        {
            match = await tmdbClient.GetMovieDetailsAsync(token, existingTmdbId.Value, cancellationToken);
        }
        else
        {
            var results = await tmdbClient.SearchMoviesAsync(token, title, year, cancellationToken);
            if (results.Count == 0 && year is not null)
            {
                results = await tmdbClient.SearchMoviesAsync(token, title, null, cancellationToken);
            }

            var top = results.FirstOrDefault();
            if (top is not null)
            {
                match = await tmdbClient.GetMovieDetailsAsync(token, top.TmdbId, cancellationToken) ?? top;
            }
        }

        if (match is null)
        {
            logger.LogInformation("[TMDB] No match found for '{Title}' ({Year})", title, year);
            return (null, null, null);
        }

        logger.LogInformation("[TMDB] Matched '{Title}' ({Year}) -> TMDB #{TmdbId}, IMDb={ImdbId}",
            title, year, match.TmdbId, match.ImdbId ?? "n/a");

        if (!alreadyHasTmdbPoster && !string.IsNullOrWhiteSpace(match.PosterPath))
        {
            var localPath = dataPaths.GetTmdbPosterPath(movieId, ".jpg");
            var saved = await tmdbClient.DownloadPosterAsync(match.PosterPath, localPath, cancellationToken);
            if (saved is not null)
            {
                return (match, saved, match.PosterPath);
            }
        }

        return (match, null, null);
    }

    private static void SyncExternalSubtitles(MovieInfoDbContext db, Movie movie, List<string> discoveredSrtFiles)
    {
        var discoveredSet = discoveredSrtFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);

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
            var fileName = Path.GetFileName(srtPath);
            var isAiNamed = System.Text.RegularExpressions.Regex.IsMatch(
                fileName,
                @"\.[A-Za-z]{2,3}-AI(?:\.\d+)?\.srt$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            movie.SubtitleTracks.Add(new MovieSubtitleTrack
            {
                MovieId = movie.Id,
                SourceType = isAiNamed ? SubtitleSourceType.AiTranslated : SubtitleSourceType.ExternalLocal,
                ExternalFilePath = srtPath,
                Codec = "subrip",
                LanguageCode = lang,
                LanguageName = LanguageCodes.GetDisplayName(lang),
                Title = isAiNamed && lang != "und" ? LanguageCodes.FormatAiTrackLabel(lang) : fileName,
                ProviderName = isAiNamed ? "AI Subtitle" : null,
                IncludeInMux = true,
                SyncState = isAiNamed ? SubtitleSyncState.Synced : SubtitleSyncState.Unknown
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

    private async Task DeleteMoviesByIdsAsync(IReadOnlyList<int> movieIds, CancellationToken cancellationToken)
    {
        if (movieIds.Count == 0)
            return;

        await SqliteWriteGate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var toRemove = await db.Movies.Where(m => movieIds.Contains(m.Id)).ToListAsync(cancellationToken);
            if (toRemove.Count == 0)
                return;

            foreach (var movie in toRemove)
            {
                TryDeleteFile(movie.EmbeddedPosterCachePath);
                TryDeleteFile(movie.TmdbPosterCachePath);
            }

            db.Movies.RemoveRange(toRemove);
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("[Scanner] Deleted {Count} removed movie(s) from database.", toRemove.Count);
        }
        finally
        {
            SqliteWriteGate.Release();
        }
    }

    private async Task PruneRemovedMoviesAsync(
        List<string> accessibleRoots,
        List<string> discoveredFiles,
        CancellationToken cancellationToken)
    {
        if (accessibleRoots.Count == 0)
            return;

        await SqliteWriteGate.WaitAsync(cancellationToken);
        try
        {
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
        finally
        {
            SqliteWriteGate.Release();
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
