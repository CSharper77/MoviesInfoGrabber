using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;
using MovieInfo.Core.Utilities;
using MovieInfo.Infrastructure.Data;

namespace MovieInfo.Infrastructure.Services;

public class SettingsService(
    IDbContextFactory<MovieInfoDbContext> dbFactory,
    AppDataPaths? dataPaths = null,
    ILogger<SettingsService>? logger = null) : ISettingsService
{
    private static readonly HashSet<string> SupportedVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".avi"
    };

    public async Task<AppSettings> GetAppSettingsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var settings = await db.AppSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, cancellationToken);
        return settings ?? new AppSettings();
    }

    public async Task SaveAppSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.AppSettings.FirstOrDefaultAsync(x => x.Id == 1, cancellationToken);
        settings.Id = 1;
        settings.UpdatedAtUtc = DateTime.UtcNow;

        if (existing is null)
        {
            settings.AutoScanIntervalSeconds = Math.Max(10, settings.AutoScanIntervalSeconds);
            settings.ScannerMaxParallelism = Math.Clamp(settings.ScannerMaxParallelism, 1, 16);
            settings.SceneCutterDefaultAudioLanguageCode = NormalizeOptionalLanguageCode(settings.SceneCutterDefaultAudioLanguageCode, allowNone: false);
            settings.SceneCutterDefaultSubtitleLanguageCode = NormalizeOptionalLanguageCode(settings.SceneCutterDefaultSubtitleLanguageCode, allowNone: true);
            settings.SceneCutterDefaultSubtitleTemplateId = settings.SceneCutterDefaultSubtitleTemplateId is > 0 ? settings.SceneCutterDefaultSubtitleTemplateId : null;
            settings.SceneCutterOutputDirectory = (settings.SceneCutterOutputDirectory ?? string.Empty).Trim();
            settings.GeminiApiKey = (settings.GeminiApiKey ?? string.Empty).Trim();
            settings.GeminiModel = string.IsNullOrWhiteSpace(settings.GeminiModel) ? "gemini-3.5-flash" : settings.GeminiModel.Trim();
            settings.GeminiFallbackModelsCsv = (settings.GeminiFallbackModelsCsv ?? string.Empty).Trim();
            settings.TinyAsrThreads = Math.Clamp(settings.TinyAsrThreads, 1, 16);
            db.AppSettings.Add(settings);
        }
        else
        {
            existing.IgnoredFoldersCsv = settings.IgnoredFoldersCsv.Trim();
            existing.MinimumFileSizeMb = Math.Max(0, settings.MinimumFileSizeMb);
            existing.AutoScanEnabled = settings.AutoScanEnabled;
            existing.AutoScanIntervalSeconds = Math.Max(10, settings.AutoScanIntervalSeconds);
            existing.ScannerMaxParallelism = Math.Clamp(settings.ScannerMaxParallelism, 1, 16);
            existing.TmdbEnabled = settings.TmdbEnabled;
            existing.TmdbReadAccessToken = settings.TmdbReadAccessToken.Trim();
            existing.GeminiApiKey = (settings.GeminiApiKey ?? string.Empty).Trim();
            existing.GeminiModel = string.IsNullOrWhiteSpace(settings.GeminiModel) ? "gemini-3.5-flash" : settings.GeminiModel.Trim();
            existing.GeminiFallbackModelsCsv = (settings.GeminiFallbackModelsCsv ?? string.Empty).Trim();
            existing.TinyAsrThreads = Math.Clamp(settings.TinyAsrThreads, 1, 16);
            existing.DefaultSubtitleLanguageCode = LanguageCodes.NormalizeToIso1(settings.DefaultSubtitleLanguageCode);
            existing.AutoConvertEncodingToUtf8 = settings.AutoConvertEncodingToUtf8;
            existing.PreviewHardwareAcceleration = settings.PreviewHardwareAcceleration;
            existing.DefaultSyncEngine = settings.DefaultSyncEngine;
            existing.KeepOriginalBackup = settings.KeepOriginalBackup;
            existing.DeleteLooseSrtAfterMux = settings.DeleteLooseSrtAfterMux;
            existing.SceneCutterDefaultAudioLanguageCode = NormalizeOptionalLanguageCode(settings.SceneCutterDefaultAudioLanguageCode, allowNone: false);
            existing.SceneCutterDefaultSubtitleLanguageCode = NormalizeOptionalLanguageCode(settings.SceneCutterDefaultSubtitleLanguageCode, allowNone: true);
            existing.SceneCutterDefaultSubtitleTemplateId = settings.SceneCutterDefaultSubtitleTemplateId is > 0 ? settings.SceneCutterDefaultSubtitleTemplateId : null;
            existing.SceneCutterOutputDirectory = (settings.SceneCutterOutputDirectory ?? string.Empty).Trim();
            existing.FfmpegPath = string.IsNullOrWhiteSpace(settings.FfmpegPath) ? "ffmpeg" : settings.FfmpegPath.Trim();
            existing.FfprobePath = string.IsNullOrWhiteSpace(settings.FfprobePath) ? "ffprobe" : settings.FfprobePath.Trim();
            existing.MkvMergePath = string.IsNullOrWhiteSpace(settings.MkvMergePath) ? "mkvmerge" : settings.MkvMergePath.Trim();
            existing.AlassPath = string.IsNullOrWhiteSpace(settings.AlassPath) ? "alass" : settings.AlassPath.Trim();
            existing.FfsubsyncPath = string.IsNullOrWhiteSpace(settings.FfsubsyncPath) ? "ffsubsync" : settings.FfsubsyncPath.Trim();
            existing.UpdatedAtUtc = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(cancellationToken);
        logger?.LogInformation("[Settings] Saved AppSettings (AutoScan={AutoScan}/{Interval}s, ParallelWorkers={Workers}, PreviewAccel={Accel}, TmdbEnabled={Tmdb}, DefaultSub={Sub}, SyncEngine={Engine}, MinSizeMb={MinMb})",
            settings.AutoScanEnabled, Math.Max(10, settings.AutoScanIntervalSeconds),
            Math.Clamp(settings.ScannerMaxParallelism, 1, 16),
            settings.PreviewHardwareAcceleration,
            settings.TmdbEnabled, settings.DefaultSubtitleLanguageCode, settings.DefaultSyncEngine, settings.MinimumFileSizeMb);
    }

    public async Task<List<MediaLibraryPath>> GetLibraryPathsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.MediaLibraryPaths
            .AsNoTracking()
            .OrderBy(p => p.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<MediaLibraryPath> AddOrUpdateLibraryPathAsync(MediaLibraryPath path, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var normalizedPath = path.Path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(normalizedPath))
            throw new ArgumentException("Library folder path cannot be empty.");

        // Preserve root paths like "/" or "C:\"
        if (path.Path.Trim() is "/" or @"\")
            normalizedPath = path.Path.Trim();
        else if (normalizedPath.Length == 2 && normalizedPath[1] == ':')
            normalizedPath += Path.DirectorySeparatorChar;

        if (path.Id == 0)
        {
            var duplicate = await db.MediaLibraryPaths.FirstOrDefaultAsync(x => x.Path == normalizedPath, cancellationToken);
            if (duplicate is not null)
                throw new InvalidOperationException($"Path '{normalizedPath}' is already configured.");

            var entity = new MediaLibraryPath
            {
                Path = normalizedPath,
                Label = string.IsNullOrWhiteSpace(path.Label) ? Path.GetFileName(normalizedPath) is { Length: > 0 } n ? n : normalizedPath : path.Label.Trim(),
                RecursiveScan = path.RecursiveScan,
                Enabled = path.Enabled,
                CreatedAtUtc = DateTime.UtcNow
            };
            db.MediaLibraryPaths.Add(entity);
            await db.SaveChangesAsync(cancellationToken);
            logger?.LogInformation("[Settings] Added media library path #{Id}: '{Path}' (label='{Label}', recursive={Recursive})",
                entity.Id, entity.Path, entity.Label, entity.RecursiveScan);
            return entity;
        }
        else
        {
            var existing = await db.MediaLibraryPaths.FirstOrDefaultAsync(x => x.Id == path.Id, cancellationToken)
                           ?? throw new InvalidOperationException("Library path not found.");
            existing.Path = normalizedPath;
            existing.Label = string.IsNullOrWhiteSpace(path.Label) ? normalizedPath : path.Label.Trim();
            existing.RecursiveScan = path.RecursiveScan;
            existing.Enabled = path.Enabled;
            await db.SaveChangesAsync(cancellationToken);
            logger?.LogInformation("[Settings] Updated media library path #{Id}: '{Path}' (recursive={Recursive}, enabled={Enabled})",
                existing.Id, existing.Path, existing.RecursiveScan, existing.Enabled);
            return existing;
        }
    }

    public async Task<int> DeleteLibraryPathAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var entity = await db.MediaLibraryPaths.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (entity is null)
            return 0;

        var removedRoot = NormalizeDirectoryPrefix(entity.Path);
        db.MediaLibraryPaths.Remove(entity);

        // Keep movies that are still covered by another remaining library path
        var remainingRoots = (await db.MediaLibraryPaths
                .AsNoTracking()
                .Where(p => p.Id != id)
                .Select(p => p.Path)
                .ToListAsync(cancellationToken))
            .Select(NormalizeDirectoryPrefix)
            .ToList();

        var allMovies = await db.Movies.ToListAsync(cancellationToken);
        var moviesToRemove = allMovies
            .Where(m => IsPathUnderRoot(m.FilePath, removedRoot) &&
                        !remainingRoots.Any(other => IsPathUnderRoot(m.FilePath, other)))
            .ToList();

        foreach (var movie in moviesToRemove)
        {
            TryDeleteCachedFile(movie.EmbeddedPosterCachePath);
            TryDeleteCachedFile(movie.TmdbPosterCachePath);
        }

        if (moviesToRemove.Count > 0)
        {
            db.Movies.RemoveRange(moviesToRemove);
        }

        await db.SaveChangesAsync(cancellationToken);
        logger?.LogInformation("[Settings] Deleted media library path #{Id} ('{Path}') and purged {MovieCount} movie(s) from database.",
            id, entity.Path, moviesToRemove.Count);
        return moviesToRemove.Count;
    }

    private static string NormalizeOptionalLanguageCode(string? raw, bool allowNone)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var trimmed = raw.Trim();
        if (allowNone && string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
            return "none";

        var iso = LanguageCodes.NormalizeToIso1(trimmed);
        return iso == "und" ? string.Empty : iso;
    }

    private static string NormalizeDirectoryPrefix(string path)
    {
        var full = Path.GetFullPath(path.Trim());
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
    }

    private static bool IsPathUnderRoot(string filePath, string normalizedRootWithTrailingSep)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        try
        {
            var fullFile = Path.GetFullPath(filePath);
            return fullFile.StartsWith(normalizedRootWithTrailingSep, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return filePath.StartsWith(normalizedRootWithTrailingSep, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void TryDeleteCachedFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // ignore non-fatal cache cleanup errors
        }
    }

    public async Task<PathTestResult> TestLibraryPathAsync(string folderPath, bool recursive, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            return new PathTestResult(false, false, false, 0, "Please enter a folder path.");

        var trimmed = folderPath.Trim();
        if (!Directory.Exists(trimmed))
            return new PathTestResult(false, false, false, 0, $"Directory does not exist: {trimmed}");

        var settings = await GetAppSettingsAsync(cancellationToken);
        var ignoredFolders = settings.GetIgnoredFolderList().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var minBytes = (long)settings.MinimumFileSizeMb * 1024L * 1024L;

        bool canRead = false;
        bool canWrite = false;
        int videoCount = 0;
        var issues = new List<string>();

        // Test Read + Count Video Files (run off UI thread and gracefully skip inaccessible system subfolders)
        try
        {
            videoCount = await Task.Run(
                () => CountVideoFilesSafe(trimmed, recursive, ignoredFolders, minBytes, cancellationToken),
                cancellationToken);
            canRead = true;
        }
        catch (Exception ex)
        {
            issues.Add($"Read failed: {ex.Message}");
            logger?.LogWarning(ex, "[Settings] Path read test failed for '{Path}'", trimmed);
        }

        // Test Write permissions via temporary probe file
        var probeFile = Path.Combine(trimmed, $".movieinfo_write_probe_{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(probeFile, "ok", cancellationToken);
            File.Delete(probeFile);
            canWrite = true;
        }
        catch (Exception ex)
        {
            issues.Add($"Write permission denied: {ex.Message}");
            logger?.LogWarning(ex, "[Settings] Path write test failed for '{Path}'", trimmed);
            try
            {
                if (File.Exists(probeFile)) File.Delete(probeFile);
            }
            catch
            {
                // ignore cleanup failure
            }
        }

        logger?.LogInformation("[Settings] TestLibraryPath '{Path}' (recursive={Rec}): Exists=True, Read={Read}, Write={Write}, Videos={Count}",
            trimmed, recursive, canRead, canWrite, videoCount);

        if (canRead && canWrite)
        {
            return new PathTestResult(
                true, true, true, videoCount,
                $"Folder accessible (Read + Write OK). Found {videoCount} video file{(videoCount == 1 ? "" : "s")} matching rules.");
        }

        return new PathTestResult(true, canRead, canWrite, videoCount, string.Join(" | ", issues));
    }

    private static int CountVideoFilesSafe(
        string rootDir,
        bool recursive,
        HashSet<string> ignoredFolders,
        long minBytes,
        CancellationToken ct)
    {
        var count = 0;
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
            catch (UnauthorizedAccessException) when (!string.Equals(current, rootDir, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var file in files)
            {
                var ext = Path.GetExtension(file);
                if (!SupportedVideoExtensions.Contains(ext))
                    continue;

                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Length >= minBytes)
                        count++;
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
            catch (UnauthorizedAccessException) when (!string.Equals(current, rootDir, StringComparison.OrdinalIgnoreCase))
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

        return count;
    }

    public async Task<List<SubtitleProviderConfig>> GetSubtitleProvidersAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.SubtitleProviders
            .AsNoTracking()
            .OrderBy(p => p.Priority)
            .ThenBy(p => p.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task SaveSubtitleProvidersAsync(IEnumerable<SubtitleProviderConfig> providers, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.SubtitleProviders.ToListAsync(cancellationToken);
        var byKey = existing.ToDictionary(x => x.ProviderKey, StringComparer.OrdinalIgnoreCase);

        var priority = 1;
        foreach (var item in providers.OrderBy(p => p.Priority))
        {
            if (byKey.TryGetValue(item.ProviderKey, out var target))
            {
                target.Enabled = item.Enabled;
                target.Priority = priority++;
                target.ApiKey = item.ApiKey.Trim();
                target.Username = item.Username.Trim();
                target.Password = item.Password;
                target.BaseUrlOverride = item.BaseUrlOverride.Trim();
            }
            else
            {
                db.SubtitleProviders.Add(new SubtitleProviderConfig
                {
                    ProviderKey = item.ProviderKey.Trim().ToLowerInvariant(),
                    DisplayName = item.DisplayName.Trim(),
                    Enabled = item.Enabled,
                    Priority = priority++,
                    ApiKey = item.ApiKey.Trim(),
                    Username = item.Username.Trim(),
                    Password = item.Password,
                    BaseUrlOverride = item.BaseUrlOverride.Trim()
                });
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        logger?.LogInformation("[Settings] Saved {Count} subtitle provider configuration(s).", priority - 1);
    }

    public async Task<List<RequiredLanguage>> GetRequiredLanguagesAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.RequiredLanguages
            .AsNoTracking()
            .OrderBy(l => l.SortOrder)
            .ThenBy(l => l.Code)
            .ToListAsync(cancellationToken);
    }

    public async Task SaveRequiredLanguagesAsync(IEnumerable<RequiredLanguage> languages, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.RequiredLanguages.ToListAsync(cancellationToken);
        db.RequiredLanguages.RemoveRange(existing);
        await db.SaveChangesAsync(cancellationToken);

        var order = 1;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var lang in languages)
        {
            var iso1 = LanguageCodes.NormalizeToIso1(lang.Code);
            if (iso1 == "und" || !seen.Add(iso1))
                continue;

            db.RequiredLanguages.Add(new RequiredLanguage
            {
                Code = iso1,
                Name = string.IsNullOrWhiteSpace(lang.Name) ? LanguageCodes.GetDisplayName(iso1) : lang.Name.Trim(),
                Enabled = lang.Enabled,
                SortOrder = order++
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        logger?.LogInformation("[Settings] Saved {Count} required subtitle language(s): {Langs}",
            seen.Count, string.Join(", ", seen));
    }

    public async Task<int> ResetScannedMediaAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);

        var movies = await db.Movies.ToListAsync(cancellationToken);
        var count = movies.Count;

        foreach (var movie in movies)
        {
            TryDeleteCachedFile(movie.EmbeddedPosterCachePath);
            TryDeleteCachedFile(movie.TmdbPosterCachePath);
        }

        if (count > 0)
        {
            db.Movies.RemoveRange(movies);
        }

        var jobs = await db.BackgroundJobs.ToListAsync(cancellationToken);
        if (jobs.Count > 0)
        {
            db.BackgroundJobs.RemoveRange(jobs);
        }

        await db.SaveChangesAsync(cancellationToken);

        // Also clean any leftover cached posters or temporary extracted VTT files
        if (dataPaths is not null)
        {
            CleanDirectoryFiles(dataPaths.PostersDirectory);
            CleanDirectoryFiles(dataPaths.TempDirectory);
        }

        logger?.LogInformation("[Settings] Reset scanned media database: removed {Count} movie(s) and cleared poster/temp caches.", count);
        return count;
    }

    private static void CleanDirectoryFiles(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            return;

        foreach (var file in Directory.EnumerateFiles(directoryPath))
        {
            TryDeleteCachedFile(file);
        }
    }
}
