using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;
using MovieInfo.Core.Utilities;
using MovieInfo.Infrastructure.Data;
using MovieInfo.Infrastructure.Services;

namespace MovieInfo.Infrastructure.External;

public class SceneCutterService(
    IDbContextFactory<MovieInfoDbContext> dbFactory,
    ISettingsService settingsService,
    IMediaInspector mediaInspector,
    ISubtitleEncodingConverter encodingConverter,
    AppDataPaths dataPaths,
    ILogger<SceneCutterService> logger,
    IHttpClientFactory? httpClientFactory = null) : ISceneCutterService
{
    // Legacy Android WebKit User-Agent makes Google Fonts CSS2 API serve direct static .ttf URLs (required by libass)
    private const string GoogleFontsTtfUserAgent =
        "Mozilla/5.0 (Linux; U; Android 4.0.3; en-us; LG-L160L Build/IML74K) AppleWebKit/534.30 (KHTML, like Gecko) Version/4.0 Mobile Safari/534.30";

    private static readonly Dictionary<string, string> GoogleFontCssQueries = new(StringComparer.OrdinalIgnoreCase)
    {
        // Arabic Google Fonts
        ["Cairo"] = "Cairo:wght@400;700",
        ["Amiri"] = "Amiri:ital,wght@0,400;0,700;1,400;1,700",
        ["Tajawal"] = "Tajawal:wght@400;700",
        ["Almarai"] = "Almarai:wght@400;700",
        ["Noto Sans Arabic"] = "Noto+Sans+Arabic:wght@400;700",
        ["Readex Pro"] = "Readex+Pro:wght@400;700",

        // English / Latin Google Fonts
        ["Roboto"] = "Roboto:ital,wght@0,400;0,700;1,400;1,700",
        ["Montserrat"] = "Montserrat:ital,wght@0,400;0,700;1,400;1,700",
        ["Poppins"] = "Poppins:ital,wght@0,400;0,700;1,400;1,700",
        ["Oswald"] = "Oswald:wght@400;700"
    };

    private static readonly SemaphoreSlim FontDownloadLock = new(1, 1);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ExportedClipInfo> ClipMetadataCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly IReadOnlyList<FontOption> BuiltInFonts =
    [
        // English / Latin Fonts
        new("Arial", "Arial (Clean Sans)", "English", "'Arial', 'Liberation Sans', sans-serif", "The quick brown fox jumps over the lazy dog", false, false),
        new("Roboto", "Roboto (Modern Cinema)", "English", "'Roboto', 'Liberation Sans', sans-serif", "Every frame tells a story worth keeping", false, false),
        new("Montserrat", "Montserrat (Geometric Bold)", "English", "'Montserrat', 'Arial', sans-serif", "DIRECTOR'S CUT — SCENE PREVIEW", false, false),
        new("Poppins", "Poppins (Contemporary)", "English", "'Poppins', 'Segoe UI', sans-serif", "Clean modern subtitles for streaming clips", false, false),
        new("Oswald", "Oswald (Condensed Poster)", "English", "'Oswald', 'Impact', sans-serif", "DRAMATIC CONDENSED CINEMA TITLES", false, false),
        new("Trebuchet MS", "Trebuchet MS (Classic Subtitle)", "English", "'Trebuchet MS', 'DejaVu Sans', sans-serif", "Classic broadcast & DVD subtitle clarity", false, false),
        new("Georgia", "Georgia (Editorial Serif)", "English", "'Georgia', 'Liberation Serif', serif", "A timeless literary serif for drama", false, false),
        new("Impact", "Impact (Heavy Viral)", "English", "'Impact', 'Oswald', sans-serif", "BOLD SOCIAL REELS & SHORTS", false, false),
        new("Courier New", "Courier New (Screenplay Mono)", "English", "'Courier New', 'Liberation Mono', monospace", "INT. STUDIO - NIGHT - FADE IN:", false, false),
        new("Segoe UI", "Segoe UI (Bilingual EN/AR)", "English", "'Segoe UI', 'Noto Sans', sans-serif", "Clean bilingual UI & subtitle typeface", false, false),

        // Arabic Fonts
        new("Cairo", "Cairo — القاهرة (Modern Geometric)", "Arabic", "'Cairo', 'Noto Sans Arabic', 'Tahoma', sans-serif", "مشهد سينمائي بترجمة عربية واضحة وأنيقة", true, false),
        new("Amiri", "Amiri — أميري (Classic Naskh)", "Arabic", "'Amiri', 'Traditional Arabic', serif", "أهلاً بك في استوديو قص المشاهد والترجمة", true, false),
        new("Tajawal", "Tajawal — تجوال (Clean Modern)", "Arabic", "'Tajawal', 'Cairo', 'Tahoma', sans-serif", "ترجمة احترافية متناسقة لجميع الأفلام", true, false),
        new("Almarai", "Almarai — المرعي (Bold Social)", "Arabic", "'Almarai', 'Cairo', sans-serif", "مقطع مميز جاهز للمشاركة بجودة عالية", true, false),
        new("Noto Sans Arabic", "Noto Sans Arabic — نوتو عربي", "Arabic", "'Noto Sans Arabic', 'DejaVu Sans', sans-serif", "خط عربي شامل ومتوازن للقراءة السريعة", true, false),
        new("Readex Pro", "Readex Pro — ريدكس برو", "Arabic", "'Readex Pro', 'Cairo', sans-serif", "تصميم عصري للترجمة والمقاطع القصيرة", true, false),
        new("Tahoma", "Tahoma — تاهوما (Classic Arabic)", "Arabic", "'Tahoma', 'Arial', sans-serif", "الخط الكلاسيكي الشهير لترجمة الأفلام", true, false)
    ];

    public IReadOnlyList<FontOption> GetAvailableFonts()
    {
        var list = new List<FontOption>(BuiltInFonts);

        try
        {
            if (Directory.Exists(dataPaths.FontsDirectory))
            {
                var customFiles = Directory.EnumerateFiles(dataPaths.FontsDirectory)
                    .Where(f => f.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".otf", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);

                foreach (var file in customFiles)
                {
                    var fileName = Path.GetFileName(file);
                    var fontName = Path.GetFileNameWithoutExtension(file);
                    var isAr = AssSubtitleGenerator.ContainsArabic(fontName) ||
                               fontName.Contains("arabic", StringComparison.OrdinalIgnoreCase) ||
                               fontName.Contains("cairo", StringComparison.OrdinalIgnoreCase) ||
                               fontName.Contains("amiri", StringComparison.OrdinalIgnoreCase);

                    list.Add(new FontOption(
                        Name: fontName,
                        DisplayLabel: $"{fontName} (Custom Upload)",
                        Category: "Custom Uploaded",
                        CssFamily: $"'{fontName}', sans-serif",
                        SampleText: isAr ? "معاينة الخط العربي المخصص" : "Custom uploaded font preview — معاينة",
                        IsArabic: isAr,
                        IsCustomUploaded: true,
                        FileName: fileName));
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[SceneCutter] Could not enumerate custom fonts directory");
        }

        return list;
    }

    public async Task<FontOption> SaveCustomFontAsync(
        string fileName,
        Stream fontStream,
        CancellationToken cancellationToken = default)
    {
        var ext = Path.GetExtension(fileName)?.ToLowerInvariant();
        if (ext is not ".ttf" and not ".otf")
            throw new ArgumentException("Only .ttf and .otf font files are supported.");

        var baseName = SanitizeFileName(Path.GetFileNameWithoutExtension(fileName));
        if (string.IsNullOrWhiteSpace(baseName))
            baseName = $"CustomFont_{DateTime.UtcNow:yyyyMMddHHmmss}";

        var safeFileName = $"{baseName}{ext}";
        Directory.CreateDirectory(dataPaths.FontsDirectory);
        var fullPath = Path.Combine(dataPaths.FontsDirectory, safeFileName);

        await using var fs = File.Create(fullPath);
        await fontStream.CopyToAsync(fs, cancellationToken);

        logger.LogInformation("[SceneCutter] Saved custom font '{File}' to {Path}", safeFileName, fullPath);

        return new FontOption(
            Name: baseName,
            DisplayLabel: $"{baseName} (Custom Upload)",
            Category: "Custom Uploaded",
            CssFamily: $"'{baseName}', sans-serif",
            SampleText: "Custom font preview — معاينة الخط",
            IsArabic: false,
            IsCustomUploaded: true,
            FileName: safeFileName);
    }

    public string? ResolveCustomFontFilePath(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        var clean = Path.GetFileName(fileName);
        var full = Path.Combine(dataPaths.FontsDirectory, clean);
        return File.Exists(full) ? full : null;
    }

    public async Task<List<SubtitleCueItem>> GetSubtitleCuesAsync(
        int subtitleTrackId,
        CancellationToken cancellationToken = default)
    {
        var rawText = await LoadRawSubtitleTextAsync(subtitleTrackId, cancellationToken);
        if (string.IsNullOrWhiteSpace(rawText))
            return [];

        return AssSubtitleGenerator.ParseCues(rawText);
    }

    private async Task<string?> LoadRawSubtitleTextAsync(int subtitleTrackId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var track = await db.MovieSubtitleTracks.AsNoTracking().FirstOrDefaultAsync(s => s.Id == subtitleTrackId, ct);
        if (track is null)
            return null;

        if (track.SourceType == SubtitleSourceType.Embedded)
        {
            var movie = await db.Movies.AsNoTracking().FirstOrDefaultAsync(m => m.Id == track.MovieId, ct);
            if (movie is null || track.StreamIndex is null || !File.Exists(movie.FilePath))
                return null;

            var cacheFile = Path.Combine(
                dataPaths.TempDirectory,
                $"vtt_m{movie.Id}_s{track.StreamIndex.Value}_{movie.FileLastWriteUtc.Ticks}.vtt");

            if (File.Exists(cacheFile) && new FileInfo(cacheFile).Length > 0)
            {
                return await File.ReadAllTextAsync(cacheFile, Encoding.UTF8, ct);
            }

            var extracted = await mediaInspector.ExtractSubtitleAsVttAsync(
                movie.FilePath,
                track.StreamIndex.Value,
                ct,
                subtitleTrackOrder: track.TrackOrder);
            if (!string.IsNullOrWhiteSpace(extracted))
            {
                try
                {
                    Directory.CreateDirectory(dataPaths.TempDirectory);
                    var tmpCache = $"{cacheFile}.{Guid.NewGuid():N}.tmp";
                    await File.WriteAllTextAsync(tmpCache, extracted, new UTF8Encoding(false), ct);
                    File.Move(tmpCache, cacheFile, overwrite: true);
                }
                catch { }
            }
            return extracted;
        }

        if (string.IsNullOrWhiteSpace(track.ExternalFilePath) || !File.Exists(track.ExternalFilePath))
            return null;

        var bytes = await File.ReadAllBytesAsync(track.ExternalFilePath, ct);
        var (utf8, _) = encodingConverter.ConvertToUtf8(bytes, track.LanguageCode);
        return utf8;
    }

    public async Task<SceneCutResult> CutSceneAsync(
        SceneCutRequest request,
        IProgress<int>? progressPercent = null,
        IProgress<string>? statusMessage = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(request.SourceMediaPath))
            return new SceneCutResult(false, null, null, 0, 0, $"Source movie file not found: {request.SourceMediaPath}");

        var startSec = Math.Max(0, request.StartSeconds);
        var durationSec = request.EndSeconds - startSec;
        if (durationSec < 0.2)
            return new SceneCutResult(false, null, null, 0, 0, "Selected scene duration must be at least 0.2 seconds.");

        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        var ffmpeg = ToolPathResolver.Resolve(settings.FfmpegPath);

        string? tempAssPath = null;
        string? tempOutputPath = null;
        string? tempJobFontsDir = null;

        try
        {
            progressPercent?.Report(4);
            var (outWidth, outHeight) = ComputeOutputDimensions(
                request.SourceWidth,
                request.SourceHeight,
                request.TargetResolution,
                request.AspectRatio);

            string? fontsDir = null;
            if (request.SubtitleTrackId is > 0)
            {
                var effectiveStyle = request.SubtitleStyle.CloneForEdit();

                // Ensure the selected English/Arabic or custom font's .ttf/.otf files exist locally for FFmpeg libass!
                tempJobFontsDir = Path.Combine(dataPaths.TempDirectory, $"fonts_{Guid.NewGuid():N}");
                var (resolvedFontName, resolvedFontsDir) = await EnsureFontReadyForBurnInAsync(
                    effectiveStyle.FontFamily,
                    tempJobFontsDir,
                    statusMessage,
                    cancellationToken);

                effectiveStyle.FontFamily = resolvedFontName;
                fontsDir = resolvedFontsDir;

                statusMessage?.Report($"Extracting & styling burned-in subtitle ({resolvedFontName})...");
                var cues = await GetSubtitleCuesAsync(request.SubtitleTrackId.Value, cancellationToken);
                var assContent = AssSubtitleGenerator.GenerateAss(
                    cues,
                    startSec,
                    request.EndSeconds,
                    request.SubtitleOffsetMs,
                    effectiveStyle,
                    playResX: outWidth,
                    playResY: outHeight);

                Directory.CreateDirectory(dataPaths.TempDirectory);
                tempAssPath = Path.Combine(dataPaths.TempDirectory, $"burn_{Guid.NewGuid():N}.ass");
                // Write UTF-8 with BOM so libass unambiguously detects UTF-8 (critical for Arabic script)
                await File.WriteAllTextAsync(tempAssPath, assContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), cancellationToken);
            }

            var plannedPath = GetTargetOutputPath(
                request.SaveLocation,
                request.SourceMediaPath,
                request.OutputFileName,
                request.MovieTitle,
                startSec,
                request.EndSeconds,
                request.OutputFormat,
                request.ConfiguredOutputDirectory);
            var ext = Path.GetExtension(plannedPath);
            var targetDir = Path.GetDirectoryName(plannedPath)
                            ?? throw new InvalidOperationException("Cannot resolve target output directory for cut scene.");

            Directory.CreateDirectory(targetDir);
            var finalOutputPath = GetUniquePath(plannedPath);
            tempOutputPath = Path.Combine(dataPaths.TempDirectory, $"cut_{Guid.NewGuid():N}{ext}");

            var hasPosterOutro = request.AppendEmbeddedPosterOutro &&
                                 !string.IsNullOrWhiteSpace(request.EmbeddedPosterPath) &&
                                 File.Exists(request.EmbeddedPosterPath) &&
                                 request.PosterOutroDurationSeconds >= 0.5;
            var posterDurSec = hasPosterOutro ? Math.Clamp(request.PosterOutroDurationSeconds, 0.5, 15.0) : 0.0;
            var posterFadeSec = hasPosterOutro && request.PosterOutroFade != PosterOutroFadeEffect.None
                ? Math.Clamp(request.PosterOutroFadeSeconds, 0.1, Math.Max(0.1, Math.Min(posterDurSec * 0.48, durationSec * 0.48)))
                : 0.0;
            var useCrossfade = hasPosterOutro &&
                               request.PosterOutroFade == PosterOutroFadeEffect.CrossfadeFromScene &&
                               durationSec > posterFadeSec + 0.25 &&
                               posterDurSec > posterFadeSec + 0.25;
            var expectedTotalSec = durationSec + posterDurSec - (useCrossfade ? posterFadeSec : 0.0);

            async Task<(bool Ok, string Error)> RunEncodeAsync(TranscodeVideoCodec codec)
            {
                var effectiveReq = request with { VideoCodec = codec };
                var args = BuildCutArguments(effectiveReq, tempAssPath, fontsDir, tempOutputPath, outWidth, outHeight);

                logger.LogInformation(
                    "[SceneCutter] Rendering clip '{Name}' ({Start:0.00}s -> {End:0.00}s, {Dur:0.00}s, Audio=0:a:{Audio}, SubBurn={Sub}, PosterOutro={Poster} ({PosterDur:0.#}s/{PosterFade}), Codec={Codec}, Aspect={Aspect})",
                    Path.GetFileName(finalOutputPath), startSec, request.EndSeconds, durationSec,
                    request.AudioTrackOrder, tempAssPath is not null, hasPosterOutro, posterDurSec, request.PosterOutroFade, codec, request.AspectRatio);

                var totalDurationUs = Math.Max(1.0, expectedTotalSec * 1_000_000.0);
                long currentOutUs = 0;
                string currentSpeed = "";
                var lastReportUtc = DateTime.MinValue;

                var res = await ProcessRunner.RunAsync(
                    ffmpeg,
                    args,
                    onStdOutLine: line =>
                    {
                        var eq = line.IndexOf('=');
                        if (eq <= 0) return;
                        var key = line[..eq].Trim();
                        var val = line[(eq + 1)..].Trim();

                        if (key == "out_time_us" && long.TryParse(val, out var us) && us > 0)
                            currentOutUs = us;
                        else if (key == "speed")
                            currentSpeed = val;
                        else if (key == "progress")
                        {
                            var now = DateTime.UtcNow;
                            if ((now - lastReportUtc).TotalMilliseconds < 350 && val != "end")
                                return;
                            lastReportUtc = now;

                            var ratio = Math.Clamp(currentOutUs / totalDurationUs, 0.0, 1.0);
                            var pct = Math.Clamp((int)Math.Round(8 + ratio * 86.0), 8, 94);
                            progressPercent?.Report(pct);
                            var speedText = !string.IsNullOrWhiteSpace(currentSpeed) ? $" · {currentSpeed}" : "";
                            statusMessage?.Report($"Rendering & burning subtitles {pct}%{speedText}");
                        }
                    },
                    cancellationToken: cancellationToken);

                if (!res.StartedSuccessfully)
                    return (false, res.StartError ?? "Could not start ffmpeg.");

                if (res.ExitCode != 0 || !File.Exists(tempOutputPath) || new FileInfo(tempOutputPath).Length == 0)
                {
                    var err = string.IsNullOrWhiteSpace(res.StandardError)
                        ? $"ffmpeg exited with code {res.ExitCode}"
                        : res.StandardError.Trim();
                    return (false, err);
                }

                return (true, string.Empty);
            }

            progressPercent?.Report(8);
            statusMessage?.Report($"Encoding cut scene ({FormatHelper.FormatDuration(durationSec)})...");

            var (ok, error) = await RunEncodeAsync(request.VideoCodec);

            // Automatic CPU fallback if hardware GPU encoder failed
            if (!ok && request.VideoCodec is TranscodeVideoCodec.H264Nvenc or TranscodeVideoCodec.HevcNvenc &&
                !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("[SceneCutter] GPU encode ({Codec}) failed ({Err}); falling back to CPU libx264...", request.VideoCodec, error);
                statusMessage?.Report("GPU encoder unavailable for filter chain — retrying with CPU H.264...");
                try { if (File.Exists(tempOutputPath)) File.Delete(tempOutputPath); } catch { }
                (ok, error) = await RunEncodeAsync(TranscodeVideoCodec.H264Cpu);
            }

            if (!ok)
                return new SceneCutResult(false, null, null, 0, durationSec, $"Scene cut failed: {error}");

            progressPercent?.Report(96);
            statusMessage?.Report("Finalizing clip file...");

            File.Move(tempOutputPath, finalOutputPath, overwrite: false);
            var sizeBytes = new FileInfo(finalOutputPath).Length;
            var finalFileName = Path.GetFileName(finalOutputPath);

            var msg = $"Exported '{finalFileName}' ({FormatHelper.FormatDuration(expectedTotalSec)} · {FormatHelper.FormatFileSize(sizeBytes)})";
            progressPercent?.Report(100);
            statusMessage?.Report(msg);
            logger.LogInformation("[SceneCutter] {Message}", msg);

            return new SceneCutResult(true, finalOutputPath, finalFileName, sizeBytes, expectedTotalSec, msg);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("[SceneCutter] Scene cut cancelled for movie #{MovieId}", request.MovieId);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[SceneCutter] Scene cut error for '{Source}'", request.SourceMediaPath);
            return new SceneCutResult(false, null, null, 0, durationSec, $"Scene cut failed: {ex.Message}");
        }
        finally
        {
            try
            {
                if (tempAssPath is not null && File.Exists(tempAssPath)) File.Delete(tempAssPath);
                if (tempOutputPath is not null && File.Exists(tempOutputPath)) File.Delete(tempOutputPath);
                if (tempJobFontsDir is not null && Directory.Exists(tempJobFontsDir)) Directory.Delete(tempJobFontsDir, recursive: true);
            }
            catch { }
        }
    }

    private async Task<(string EffectiveFontName, string? FontsDir)> EnsureFontReadyForBurnInAsync(
        string requestedFontFamily,
        string tempJobFontsDir,
        IProgress<string>? statusMessage,
        CancellationToken ct)
    {
        var requested = string.IsNullOrWhiteSpace(requestedFontFamily) ? "Arial" : requestedFontFamily.Trim();
        var collectedFiles = new List<string>();

        // 1. Check user-uploaded custom fonts in <DataDirectory>/fonts/ (top-level only)
        if (Directory.Exists(dataPaths.FontsDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(dataPaths.FontsDirectory))
            {
                if (!file.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) &&
                    !file.EndsWith(".otf", StringComparison.OrdinalIgnoreCase))
                    continue;

                var stem = Path.GetFileNameWithoutExtension(file);
                var internalName = TrueTypeFontHelper.TryReadFontFamilyNameFromFile(file);
                if (stem.Equals(requested, StringComparison.OrdinalIgnoreCase) ||
                    (internalName is not null && internalName.Equals(requested, StringComparison.OrdinalIgnoreCase)))
                {
                    collectedFiles.Add(file);
                }
            }
        }

        // 2. If it's a built-in Google Font (e.g. Cairo, Amiri, Tajawal, Almarai, Roboto, Montserrat...), ensure TTFs are cached locally!
        if (collectedFiles.Count == 0 && GoogleFontCssQueries.TryGetValue(requested, out var cssQuery))
        {
            var cachedFiles = await EnsureGoogleFontCachedAsync(requested, cssQuery, statusMessage, ct);
            collectedFiles.AddRange(cachedFiles);
        }

        if (collectedFiles.Count == 0)
        {
            logger.LogInformation("[SceneCutter] Using system font '{Font}' (no local TTF override needed)", requested);
            return (requested, null);
        }

        // Stage ONLY the matched font files into a tiny per-job fontsdir so libass loads them instantly and deterministically
        Directory.CreateDirectory(tempJobFontsDir);
        string? detectedInternalFamily = null;
        foreach (var srcFile in collectedFiles)
        {
            var destFile = Path.Combine(tempJobFontsDir, Path.GetFileName(srcFile));
            File.Copy(srcFile, destFile, overwrite: true);
            detectedInternalFamily ??= TrueTypeFontHelper.TryReadFontFamilyNameFromFile(destFile);
        }

        var effectiveName = !string.IsNullOrWhiteSpace(detectedInternalFamily) ? detectedInternalFamily : requested;
        logger.LogInformation(
            "[SceneCutter] Staged {Count} TTF/OTF file(s) for burn-in font requested='{Requested}' -> ASS Fontname='{Effective}' in '{Dir}'",
            collectedFiles.Count, requested, effectiveName, tempJobFontsDir);

        return (effectiveName, tempJobFontsDir);
    }

    private async Task<List<string>> EnsureGoogleFontCachedAsync(
        string fontFamily,
        string cssQuery,
        IProgress<string>? statusMessage,
        CancellationToken ct)
    {
        var slug = SanitizeFileName(fontFamily).Replace(' ', '_');
        var cacheDir = Path.Combine(dataPaths.FontsDirectory, "_google_cache", slug);

        List<string> GetExistingCached() =>
            Directory.Exists(cacheDir)
                ? Directory.EnumerateFiles(cacheDir)
                    .Where(f => (f.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".otf", StringComparison.OrdinalIgnoreCase)) &&
                                new FileInfo(f).Length > 1024)
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToList()
                : [];

        var existing = GetExistingCached();
        if (existing.Count > 0)
            return existing;

        // Also check pre-bundled Docker system font directory if present
        const string dockerFontDir = "/usr/share/fonts/truetype/movieinfo";
        if (Directory.Exists(dockerFontDir))
        {
            var prefix = slug + "_";
            var prebundled = Directory.EnumerateFiles(dockerFontDir)
                .Where(f => Path.GetFileName(f).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                            (f.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".otf", StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (prebundled.Count > 0)
                return prebundled;
        }

        if (httpClientFactory is null)
            return [];

        await FontDownloadLock.WaitAsync(ct);
        try
        {
            existing = GetExistingCached();
            if (existing.Count > 0)
                return existing;

            statusMessage?.Report($"Downloading '{fontFamily}' font files for exact subtitle burn-in...");
            logger.LogInformation("[SceneCutter] Downloading Google Font TTF files for '{Font}' ({Query})...", fontFamily, cssQuery);

            var client = httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(20);

            using var cssReq = new HttpRequestMessage(HttpMethod.Get, $"https://fonts.googleapis.com/css2?family={cssQuery}");
            cssReq.Headers.TryAddWithoutValidation("User-Agent", GoogleFontsTtfUserAgent);

            using var cssResp = await client.SendAsync(cssReq, ct);
            if (!cssResp.IsSuccessStatusCode)
            {
                logger.LogWarning("[SceneCutter] Google Fonts CSS fetch returned HTTP {Code} for '{Font}'", (int)cssResp.StatusCode, fontFamily);
                return [];
            }

            var cssText = await cssResp.Content.ReadAsStringAsync(ct);
            var faces = TrueTypeFontHelper.ParseGoogleCssFontUrls(cssText);
            if (faces.Count == 0)
            {
                logger.LogWarning("[SceneCutter] No TTF/OTF URLs parsed from Google Fonts CSS for '{Font}'", fontFamily);
                return [];
            }

            Directory.CreateDirectory(cacheDir);
            var downloaded = new List<string>();
            var index = 0;

            foreach (var face in faces)
            {
                var ext = face.Url.Contains(".otf", StringComparison.OrdinalIgnoreCase) ? ".otf" : ".ttf";
                var styleTag = face.Italic ? "italic" : "normal";
                var outFile = Path.Combine(cacheDir, $"{slug}_{face.Weight}_{styleTag}_{index++}{ext}");

                using var fontResp = await client.GetAsync(face.Url, ct);
                if (!fontResp.IsSuccessStatusCode)
                    continue;

                var bytes = await fontResp.Content.ReadAsByteArrayAsync(ct);
                if (bytes.Length < 1024)
                    continue;

                await File.WriteAllBytesAsync(outFile, bytes, ct);
                downloaded.Add(outFile);
            }

            logger.LogInformation("[SceneCutter] Cached {Count} TTF file(s) for '{Font}' in '{CacheDir}'", downloaded.Count, fontFamily, cacheDir);
            return downloaded;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[SceneCutter] Could not download Google Font '{Font}' — falling back to installed system fonts", fontFamily);
            return [];
        }
        finally
        {
            FontDownloadLock.Release();
        }
    }

    public (int Width, int Height) GetOutputDimensions(
        int sourceWidth,
        int sourceHeight,
        TranscodeResolution targetResolution,
        SceneAspectRatio aspectRatio) =>
        ComputeOutputDimensions(sourceWidth, sourceHeight, targetResolution, aspectRatio);

    public static (int Width, int Height) ComputeOutputDimensions(
        int sourceWidth,
        int sourceHeight,
        TranscodeResolution targetResolution,
        SceneAspectRatio aspectRatio)
    {
        var srcW = sourceWidth > 0 ? sourceWidth : 1920;
        var srcH = sourceHeight > 0 ? sourceHeight : 1080;

        switch (aspectRatio)
        {
            case SceneAspectRatio.Vertical9x16Blur:
            case SceneAspectRatio.Vertical9x16Crop:
                return targetResolution switch
                {
                    TranscodeResolution.P480 => (480, 854),
                    TranscodeResolution.P720 => (720, 1280),
                    _ => (1080, 1920)
                };

            case SceneAspectRatio.Square1x1:
                return targetResolution switch
                {
                    TranscodeResolution.P480 => (480, 480),
                    TranscodeResolution.P720 => (720, 720),
                    _ => (1080, 1080)
                };

            case SceneAspectRatio.Cinema21x9:
                return targetResolution switch
                {
                    TranscodeResolution.P480 => (854, 366),
                    TranscodeResolution.P720 => (1280, 548),
                    _ => (1920, 822)
                };

            default:
                var maxW = targetResolution switch
                {
                    TranscodeResolution.P1080 => 1920,
                    TranscodeResolution.P720 => 1280,
                    TranscodeResolution.P480 => 854,
                    _ => srcW
                };
                var outW = Math.Min(srcW, maxW);
                var outH = (int)Math.Round(srcH * (outW / (double)srcW));
                outW = MakeEven(Math.Max(2, outW));
                outH = MakeEven(Math.Max(2, outH));
                return (outW, outH);
        }
    }

    public static List<string> BuildCutArguments(
        SceneCutRequest request,
        string? assSubtitlePath,
        string? fontsDirectory,
        string outputPath,
        int outWidth,
        int outHeight)
    {
        var startSec = Math.Max(0, request.StartSeconds);
        var durationSec = Math.Max(0.2, request.EndSeconds - startSec);
        var audioIdx = Math.Max(0, request.AudioTrackOrder);

        var hasPosterOutro = request.AppendEmbeddedPosterOutro &&
                             !string.IsNullOrWhiteSpace(request.EmbeddedPosterPath) &&
                             request.PosterOutroDurationSeconds >= 0.5;
        var posterDurSec = hasPosterOutro ? Math.Clamp(request.PosterOutroDurationSeconds, 0.5, 15.0) : 0.0;
        var posterFadeSec = hasPosterOutro && request.PosterOutroFade != PosterOutroFadeEffect.None
            ? Math.Clamp(request.PosterOutroFadeSeconds, 0.1, Math.Max(0.1, Math.Min(posterDurSec * 0.48, durationSec * 0.48)))
            : 0.0;
        var useCrossfade = hasPosterOutro &&
                           request.PosterOutroFade == PosterOutroFadeEffect.CrossfadeFromScene &&
                           durationSec > posterFadeSec + 0.25 &&
                           posterDurSec > posterFadeSec + 0.25;
        var expectedTotalSec = durationSec + posterDurSec - (useCrossfade ? posterFadeSec : 0.0);

        var args = new List<string>
        {
            "-hide_banner",
            "-loglevel", "error",
            "-progress", "pipe:1",
            "-nostats",
            "-y",
            "-threads", "0",
            "-ss", startSec.ToString("0.###", CultureInfo.InvariantCulture),
            "-t", durationSec.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", request.SourceMediaPath
        };

        var assFilter = BuildAssFilterClause(assSubtitlePath, fontsDirectory);
        var skipSceneFadeOut = useCrossfade;
        var fadeFilters = BuildVideoFadeClauses(durationSec, request.FadeDurationSeconds, includeFadeOut: !skipSceneFadeOut);

        if (hasPosterOutro)
        {
            // Input 1: Embedded poster image looped for posterDurSec at 30fps
            var pDurStr = posterDurSec.ToString("0.###", CultureInfo.InvariantCulture);
            args.Add("-loop"); args.Add("1");
            args.Add("-framerate"); args.Add("30");
            args.Add("-t"); args.Add(pDurStr);
            args.Add("-i"); args.Add(request.EmbeddedPosterPath!);

            // Input 2: Silent stereo audio tail for the poster card so audio stream stays synchronized to the end
            var audioTailSec = Math.Max(0.1, useCrossfade ? posterDurSec - posterFadeSec : posterDurSec);
            args.Add("-f"); args.Add("lavfi");
            args.Add("-t"); args.Add(audioTailSec.ToString("0.###", CultureInfo.InvariantCulture));
            args.Add("-i"); args.Add("anullsrc=channel_layout=stereo:sample_rate=48000");

            // Build scene video filter chain -> [vscene] (normalized to exact outWidth x outHeight, 30fps, SAR 1:1)
            var fcParts = new List<string>();
            if (request.AspectRatio == SceneAspectRatio.Vertical9x16Blur)
            {
                var postChain = new List<string>();
                if (!string.IsNullOrEmpty(assFilter)) postChain.Add(assFilter);
                postChain.AddRange(fadeFilters);
                postChain.Add("fps=30");
                postChain.Add("setsar=1");
                postChain.Add("format=yuv420p");
                postChain.Add("setpts=PTS-STARTPTS");

                fcParts.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "[0:v:0]setpts=PTS-STARTPTS,split=2[bg][fg];" +
                    "[bg]scale={0}:{1}:force_original_aspect_ratio=increase,crop={0}:{1},boxblur=24:6,eq=brightness=-0.12:saturation=0.85[bgblur];" +
                    "[fg]scale={0}:-2:force_original_aspect_ratio=decrease[fgscaled];" +
                    "[bgblur][fgscaled]overlay=(W-w)/2:(H-h)/2,{2}[vscene]",
                    outWidth, outHeight, string.Join(",", postChain)));
            }
            else
            {
                var sceneChain = new List<string> { "setpts=PTS-STARTPTS" };
                if (request.AspectRatio is SceneAspectRatio.Vertical9x16Crop or SceneAspectRatio.Square1x1 or SceneAspectRatio.Cinema21x9)
                {
                    sceneChain.Add($"scale={outWidth}:{outHeight}:force_original_aspect_ratio=increase");
                    sceneChain.Add($"crop={outWidth}:{outHeight}");
                }
                else
                {
                    sceneChain.Add($"scale={outWidth}:{outHeight}:force_original_aspect_ratio=decrease");
                    sceneChain.Add($"pad={outWidth}:{outHeight}:(ow-iw)/2:(oh-ih)/2:black");
                }

                if (!string.IsNullOrEmpty(assFilter)) sceneChain.Add(assFilter);
                sceneChain.AddRange(fadeFilters);
                sceneChain.Add("fps=30");
                sceneChain.Add("setsar=1");
                sceneChain.Add("format=yuv420p");
                sceneChain.Add("setpts=PTS-STARTPTS");

                fcParts.Add($"[0:v:0]{string.Join(",", sceneChain)}[vscene]");
            }

            // Build cinema poster end-card: blurred ambient poster backdrop + crisp centered 2:3 embedded poster
            var fgMaxH = MakeEven(Math.Max(64, (int)Math.Round(outHeight * 0.88)));
            var fgMaxW = MakeEven(Math.Max(64, (int)Math.Round(outWidth * 0.88)));
            var posterPost = new List<string> { "fps=30", "setsar=1", "format=yuv420p", "setpts=PTS-STARTPTS" };
            var pfStr = posterFadeSec.ToString("0.###", CultureInfo.InvariantCulture);
            var pOutStart = Math.Max(0, posterDurSec - posterFadeSec).ToString("0.###", CultureInfo.InvariantCulture);

            switch (request.PosterOutroFade)
            {
                case PosterOutroFadeEffect.FadeInOnly:
                    posterPost.Add($"fade=t=in:st=0:d={pfStr}");
                    break;
                case PosterOutroFadeEffect.FadeOutOnly:
                    posterPost.Add($"fade=t=out:st={pOutStart}:d={pfStr}");
                    break;
                case PosterOutroFadeEffect.FadeInAndOut:
                    posterPost.Add($"fade=t=in:st=0:d={pfStr}");
                    posterPost.Add($"fade=t=out:st={pOutStart}:d={pfStr}");
                    break;
                case PosterOutroFadeEffect.CrossfadeFromScene:
                    // Crossfade handles entry smoothly; fade smoothly to black at the very end of the poster card
                    posterPost.Add($"fade=t=out:st={pOutStart}:d={pfStr}");
                    break;
            }

            fcParts.Add(string.Format(
                CultureInfo.InvariantCulture,
                "[1:v]split=2[pbg][pfg];" +
                "[pbg]scale={0}:{1}:force_original_aspect_ratio=increase,crop={0}:{1},boxblur=28:8,eq=brightness=-0.22:saturation=0.9[pbgblur];" +
                "[pfg]scale={2}:{3}:force_original_aspect_ratio=decrease[pfgscaled];" +
                "[pbgblur][pfgscaled]overlay=(W-w)/2:(H-h)/2,{4}[vposter]",
                outWidth, outHeight, fgMaxW, fgMaxH, string.Join(",", posterPost)));

            if (useCrossfade)
            {
                var xfadeOffset = Math.Max(0, durationSec - posterFadeSec).ToString("0.###", CultureInfo.InvariantCulture);
                fcParts.Add($"[vscene][vposter]xfade=transition=fade:duration={pfStr}:offset={xfadeOffset},format=yuv420p,setpts=PTS-STARTPTS[vout]");
            }
            else
            {
                fcParts.Add("[vscene][vposter]concat=n=2:v=1:a=0,format=yuv420p,setpts=PTS-STARTPTS[vout]");
            }

            // Build scene audio + silent poster outro tail -> [aout]
            var sceneAudioFilters = new List<string>();
            if (request.NormalizeAudio)
                sceneAudioFilters.Add("loudnorm=I=-16:TP=-1.5:LRA=11");

            if (request.FadeDurationSeconds > 0.05 && durationSec > request.FadeDurationSeconds * 2.2)
            {
                var fd = request.FadeDurationSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                var fadeOutStart = (durationSec - request.FadeDurationSeconds).ToString("0.###", CultureInfo.InvariantCulture);
                sceneAudioFilters.Add($"afade=t=in:st=0:d={fd}");
                sceneAudioFilters.Add($"afade=t=out:st={fadeOutStart}:d={fd}");
            }
            else if (useCrossfade)
            {
                // Smoothly fade out scene audio during crossfade into the silent poster card
                var audioFadeStart = Math.Max(0, durationSec - posterFadeSec).ToString("0.###", CultureInfo.InvariantCulture);
                sceneAudioFilters.Add($"afade=t=out:st={audioFadeStart}:d={pfStr}");
            }

            sceneAudioFilters.Add("aresample=48000");
            sceneAudioFilters.Add("aformat=sample_fmts=fltp:channel_layouts=stereo");
            sceneAudioFilters.Add("asetpts=PTS-STARTPTS");

            fcParts.Add($"[0:a:{audioIdx}]{string.Join(",", sceneAudioFilters)}[ascene]");
            fcParts.Add("[2:a]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo,asetpts=PTS-STARTPTS[aposter]");
            fcParts.Add("[ascene][aposter]concat=n=2:v=0:a=1[aout]");

            args.Add("-filter_complex");
            args.Add(string.Join(";", fcParts));
            args.Add("-map"); args.Add("[vout]");
            args.Add("-map"); args.Add("[aout]");
            args.Add("-sn");
            args.Add("-dn");
        }
        else if (request.AspectRatio == SceneAspectRatio.Vertical9x16Blur)
        {
            // Blurred vertical background + crisp centered foreground + burned-in ASS subtitles
            var postChain = new List<string>();
            if (!string.IsNullOrEmpty(assFilter)) postChain.Add(assFilter);
            postChain.AddRange(fadeFilters);
            postChain.Add("format=yuv420p");
            postChain.Add("setpts=PTS-STARTPTS");

            var fc = string.Format(
                CultureInfo.InvariantCulture,
                "[0:v:0]setpts=PTS-STARTPTS,split=2[bg][fg];" +
                "[bg]scale={0}:{1}:force_original_aspect_ratio=increase,crop={0}:{1},boxblur=24:6,eq=brightness=-0.12:saturation=0.85[bgblur];" +
                "[fg]scale={0}:-2:force_original_aspect_ratio=decrease[fgscaled];" +
                "[bgblur][fgscaled]overlay=(W-w)/2:(H-h)/2,{2}[vout]",
                outWidth, outHeight, string.Join(",", postChain));

            args.Add("-filter_complex");
            args.Add(fc);
            args.Add("-map");
            args.Add("[vout]");
            args.Add("-map");
            args.Add($"0:a:{audioIdx}?");
            args.Add("-sn");
            args.Add("-dn");
        }
        else
        {
            var vFilters = new List<string> { "setpts=PTS-STARTPTS" };
            switch (request.AspectRatio)
            {
                case SceneAspectRatio.Vertical9x16Crop:
                case SceneAspectRatio.Square1x1:
                case SceneAspectRatio.Cinema21x9:
                    vFilters.Add($"scale={outWidth}:{outHeight}:force_original_aspect_ratio=increase");
                    vFilters.Add($"crop={outWidth}:{outHeight}");
                    break;

                default:
                    if (request.TargetResolution != TranscodeResolution.Original)
                    {
                        var maxW = request.TargetResolution switch
                        {
                            TranscodeResolution.P1080 => 1920,
                            TranscodeResolution.P720 => 1280,
                            TranscodeResolution.P480 => 854,
                            _ => outWidth
                        };
                        vFilters.Add($"scale=min({maxW}\\,iw):-2");
                    }
                    break;
            }

            if (!string.IsNullOrEmpty(assFilter))
                vFilters.Add(assFilter);

            vFilters.AddRange(fadeFilters);
            vFilters.Add("format=yuv420p");

            args.Add("-map");
            args.Add("0:v:0");
            args.Add("-vf");
            args.Add(string.Join(",", vFilters));
            args.Add("-map");
            args.Add($"0:a:{audioIdx}?");
            args.Add("-sn");
            args.Add("-dn");
        }

        // Video encoder & quality
        var quality = Math.Clamp(request.QualityValue, 15, 34);
        var preset = string.IsNullOrWhiteSpace(request.Preset) ? "medium" : request.Preset.Trim().ToLowerInvariant();

        switch (request.VideoCodec)
        {
            case TranscodeVideoCodec.H264Nvenc:
                args.Add("-c:v"); args.Add("h264_nvenc");
                args.Add("-preset"); args.Add(preset switch { "fast" => "p2", "slow" => "p6", _ => "p4" });
                args.Add("-cq"); args.Add(quality.ToString(CultureInfo.InvariantCulture));
                args.Add("-b:v"); args.Add("0");
                break;

            case TranscodeVideoCodec.HevcNvenc:
                args.Add("-c:v"); args.Add("hevc_nvenc");
                args.Add("-preset"); args.Add(preset switch { "fast" => "p2", "slow" => "p6", _ => "p4" });
                args.Add("-cq"); args.Add(quality.ToString(CultureInfo.InvariantCulture));
                args.Add("-b:v"); args.Add("0");
                break;

            case TranscodeVideoCodec.HevcCpu:
                args.Add("-c:v"); args.Add("libx265");
                args.Add("-preset"); args.Add(preset);
                args.Add("-crf"); args.Add(quality.ToString(CultureInfo.InvariantCulture));
                break;

            default:
                args.Add("-c:v"); args.Add("libx264");
                args.Add("-preset"); args.Add(preset);
                args.Add("-crf"); args.Add(quality.ToString(CultureInfo.InvariantCulture));
                break;
        }

        args.Add("-pix_fmt");
        args.Add("yuv420p");

        // Regular keyframe interval so short clips seek smoothly & accurately in VLC and web players
        args.Add("-g");
        args.Add("48");

        // Strip all inherited source container/stream metadata & movie chapters
        // (prevents source movie chapter tracks from reporting wrong total length / breaking VLC seekbar,
        //  and removes release-group titles from the source file)
        var cleanTitle = BuildCleanClipTitle(request.OutputFileName, request.MovieTitle);
        args.Add("-map_metadata"); args.Add("-1");
        args.Add("-map_metadata:s"); args.Add("-1");
        args.Add("-map_chapters"); args.Add("-1");
        args.Add("-metadata"); args.Add($"title={cleanTitle}");

        // Audio filter chain when not already routed inside filter_complex (poster outro)
        if (!hasPosterOutro)
        {
            var aFilters = new List<string> { "asetpts=PTS-STARTPTS" };
            if (request.NormalizeAudio)
                aFilters.Add("loudnorm=I=-16:TP=-1.5:LRA=11");

            if (request.FadeDurationSeconds > 0.05 && durationSec > request.FadeDurationSeconds * 2.2)
            {
                var fd = request.FadeDurationSeconds.ToString("0.###", CultureInfo.InvariantCulture);
                var fadeOutStart = (durationSec - request.FadeDurationSeconds).ToString("0.###", CultureInfo.InvariantCulture);
                aFilters.Add($"afade=t=in:st=0:d={fd}");
                aFilters.Add($"afade=t=out:st={fadeOutStart}:d={fd}");
            }

            args.Add("-af");
            args.Add(string.Join(",", aFilters));
        }

        args.Add("-c:a");
        args.Add("aac");
        args.Add("-b:a");
        args.Add("192k");
        args.Add("-ac");
        args.Add("2");

        // Normalize output timestamps to zero and clamp exact container duration
        args.Add("-avoid_negative_ts");
        args.Add("make_zero");
        args.Add("-t");
        args.Add(expectedTotalSec.ToString("0.###", CultureInfo.InvariantCulture));

        if (request.OutputFormat == SceneOutputFormat.Mp4)
        {
            args.Add("-movflags");
            args.Add("+faststart");
            args.Add("-f");
            args.Add("mp4");
        }
        else
        {
            args.Add("-f");
            args.Add("matroska");
        }

        args.Add(outputPath);
        return args;
    }

    private static string BuildCleanClipTitle(string? outputFileName, string? movieTitle)
    {
        var candidate = !string.IsNullOrWhiteSpace(outputFileName)
            ? Path.GetFileNameWithoutExtension(outputFileName.Trim())
            : movieTitle?.Trim();

        if (string.IsNullOrWhiteSpace(candidate))
            candidate = movieTitle?.Trim();

        if (string.IsNullOrWhiteSpace(candidate))
            return "Cut Scene";

        var cleaned = candidate.Replace('_', ' ').Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "Cut Scene" : cleaned;
    }

    public string GetTargetOutputPath(
        SceneSaveLocation saveLocation,
        string sourceMediaPath,
        string outputFileName,
        string movieTitle,
        double startSeconds,
        double endSeconds,
        SceneOutputFormat outputFormat,
        string? configuredOutputDirectory = null)
    {
        var ext = outputFormat == SceneOutputFormat.Mkv ? ".mkv" : ".mp4";
        var cleanBase = SanitizeFileName(Path.GetFileNameWithoutExtension(outputFileName));
        if (string.IsNullOrWhiteSpace(cleanBase))
        {
            cleanBase = $"{SanitizeFileName(movieTitle)}_{FormatSlugTime(Math.Max(0, startSeconds))}_to_{FormatSlugTime(Math.Max(0, endSeconds))}";
        }

        var movieDir = Path.GetDirectoryName(sourceMediaPath) ?? string.Empty;
        var targetDir = saveLocation == SceneSaveLocation.ConfiguredOutputDirectory &&
                        !string.IsNullOrWhiteSpace(configuredOutputDirectory)
            ? configuredOutputDirectory.Trim()
            : movieDir;

        return Path.Combine(targetDir, $"{cleanBase}{ext}");
    }

    public IReadOnlyList<ExportedClipInfo> GetExportedClips(string? configuredOutputDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(configuredOutputDirectory))
            return [];

        var dir = configuredOutputDirectory.Trim();
        if (!Directory.Exists(dir))
            return [];

        var clips = new List<ExportedClipInfo>();
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                if (!IsSupportedClipFile(f))
                    continue;

                var fi = new FileInfo(f);
                clips.Add(new ExportedClipInfo(
                    FileName: fi.Name,
                    FullPath: fi.FullName,
                    FileSizeBytes: fi.Length,
                    CreatedAtUtc: fi.LastWriteTimeUtc,
                    Container: fi.Extension.TrimStart('.').ToUpperInvariant()));
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "[SceneCutter] Could not enumerate clips in '{Dir}'", dir);
        }

        return clips.OrderByDescending(c => c.CreatedAtUtc).ToList();
    }

    public async Task<IReadOnlyList<ExportedClipInfo>> ScanExportedClipsDetailedAsync(
        string? configuredOutputDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(configuredOutputDirectory))
            return [];

        var basic = GetExportedClips(configuredOutputDirectory);
        if (basic.Count == 0)
            return [];

        var results = new ExportedClipInfo[basic.Count];
        using var gate = new SemaphoreSlim(4, 4);

        var tasks = basic.Select(async (clip, index) =>
        {
            var cacheKey = $"{clip.FullPath}|{clip.CreatedAtUtc.Ticks}|{clip.FileSizeBytes}";
            if (ClipMetadataCache.TryGetValue(cacheKey, out var cached))
            {
                results[index] = cached;
                return;
            }

            await gate.WaitAsync(cancellationToken);
            try
            {
                if (ClipMetadataCache.TryGetValue(cacheKey, out cached))
                {
                    results[index] = cached;
                    return;
                }

                var inspected = await mediaInspector.InspectAsync(clip.FullPath, cancellationToken);
                var v = inspected.Success ? inspected.VideoStreams.FirstOrDefault() : null;
                var a = inspected.Success ? inspected.AudioStreams.FirstOrDefault() : null;

                var enriched = clip with
                {
                    DurationSeconds = inspected.Success ? inspected.DurationSeconds : null,
                    Width = v?.Width,
                    Height = v?.Height,
                    VideoCodec = v?.Codec,
                    AudioCodec = a?.Codec
                };

                ClipMetadataCache[cacheKey] = enriched;
                results[index] = enriched;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "[SceneCutter] Failed to inspect exported clip '{File}'", clip.FileName);
                results[index] = clip;
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
        return results;
    }

    public async Task<string?> GetOrCreateClipThumbnailAsync(
        string fileName,
        string? configuredOutputDirectory,
        CancellationToken cancellationToken = default)
    {
        var clipPath = ResolveClipFilePath(fileName, configuredOutputDirectory);
        if (clipPath is null)
            return null;

        var fi = new FileInfo(clipPath);
        var thumbDir = Path.Combine(dataPaths.TempDirectory, "clip_thumbs");
        Directory.CreateDirectory(thumbDir);

        var safeStem = SanitizeFileName(Path.GetFileNameWithoutExtension(fi.Name));
        var thumbPath = Path.Combine(thumbDir, $"{safeStem}_{fi.LastWriteTimeUtc.Ticks}_{fi.Length}.jpg");
        if (File.Exists(thumbPath) && new FileInfo(thumbPath).Length > 0)
            return thumbPath;

        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        var ffmpeg = ToolPathResolver.Resolve(settings.FfmpegPath);

        // Extract frame at ~20% into the clip (clamped to 1..15s) so fade-ins don't produce black thumbnails
        double seekSec = 1.0;
        var cacheKey = $"{clipPath}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}";
        if (ClipMetadataCache.TryGetValue(cacheKey, out var cached) && cached.DurationSeconds is > 0.5)
        {
            seekSec = Math.Clamp(cached.DurationSeconds.Value * 0.22, 0.2, Math.Min(15.0, cached.DurationSeconds.Value * 0.5));
        }

        var args = new[]
        {
            "-hide_banner", "-v", "error", "-y",
            "-ss", seekSec.ToString("0.##", CultureInfo.InvariantCulture),
            "-i", clipPath,
            "-frames:v", "1",
            "-vf", "scale='min(640,iw)':-2",
            "-q:v", "3",
            thumbPath
        };

        var res = await ProcessRunner.RunAsync(ffmpeg, args, cancellationToken: cancellationToken);
        if (res.StartedSuccessfully && res.ExitCode == 0 && File.Exists(thumbPath) && new FileInfo(thumbPath).Length > 0)
            return thumbPath;

        // Fallback at t=0 for ultra-short clips
        var fallbackArgs = new[]
        {
            "-hide_banner", "-v", "error", "-y",
            "-i", clipPath,
            "-frames:v", "1",
            "-vf", "scale='min(640,iw)':-2",
            "-q:v", "3",
            thumbPath
        };
        var fb = await ProcessRunner.RunAsync(ffmpeg, fallbackArgs, cancellationToken: cancellationToken);
        return fb.StartedSuccessfully && fb.ExitCode == 0 && File.Exists(thumbPath) && new FileInfo(thumbPath).Length > 0
            ? thumbPath
            : null;
    }

    public (bool Success, string? NewFileName, string Message) RenameExportedClip(
        string fileName,
        string newBaseName,
        string? configuredOutputDirectory)
    {
        var currentPath = ResolveClipFilePath(fileName, configuredOutputDirectory);
        if (currentPath is null)
            return (false, null, "Clip file was not found.");

        var sanitized = SanitizeFileName(Path.GetFileNameWithoutExtension(newBaseName));
        if (string.IsNullOrWhiteSpace(sanitized))
            return (false, null, "Please enter a valid clip name.");

        var dir = Path.GetDirectoryName(currentPath)!;
        var ext = Path.GetExtension(currentPath);
        var desiredPath = Path.Combine(dir, $"{sanitized}{ext}");

        if (string.Equals(currentPath, desiredPath, StringComparison.OrdinalIgnoreCase))
            return (true, Path.GetFileName(currentPath), "Name unchanged.");

        if (File.Exists(desiredPath))
            return (false, null, $"A clip named '{sanitized}{ext}' already exists.");

        try
        {
            File.Move(currentPath, desiredPath);
            var newName = Path.GetFileName(desiredPath);
            logger.LogInformation("[SceneCutter] Renamed clip '{Old}' -> '{New}'", fileName, newName);
            return (true, newName, $"Renamed to '{newName}'.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[SceneCutter] Failed to rename clip '{File}'", fileName);
            return (false, null, $"Rename failed: {ex.Message}");
        }
    }

    private static bool IsSupportedClipFile(string path) =>
        path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".mov", StringComparison.OrdinalIgnoreCase);

    public string? ResolveClipFilePath(string fileName, string? configuredOutputDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(configuredOutputDirectory))
            return null;

        var safeName = Path.GetFileName(fileName);
        var customFull = Path.Combine(configuredOutputDirectory.Trim(), safeName);
        return File.Exists(customFull) ? customFull : null;
    }

    public bool DeleteExportedClip(string fileName, string? configuredOutputDirectory = null)
    {
        var full = ResolveClipFilePath(fileName, configuredOutputDirectory);
        if (full is null) return false;
        try
        {
            File.Delete(full);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[SceneCutter] Failed to delete clip '{File}'", fileName);
            return false;
        }
    }

    private static string? BuildAssFilterClause(string? assSubtitlePath, string? fontsDirectory)
    {
        if (string.IsNullOrWhiteSpace(assSubtitlePath))
            return null;

        var escapedAss = AssSubtitleGenerator.EscapeFfmpegFilterPath(assSubtitlePath);
        if (!string.IsNullOrWhiteSpace(fontsDirectory))
        {
            var escapedFonts = AssSubtitleGenerator.EscapeFfmpegFilterPath(fontsDirectory);
            return $"ass=filename='{escapedAss}':fontsdir='{escapedFonts}'";
        }

        return $"ass=filename='{escapedAss}'";
    }

    private static List<string> BuildVideoFadeClauses(double durationSec, double fadeSeconds, bool includeFadeOut = true)
    {
        var list = new List<string>();
        if (fadeSeconds <= 0.05 || durationSec <= fadeSeconds * 2.2)
            return list;

        var fd = fadeSeconds.ToString("0.###", CultureInfo.InvariantCulture);
        list.Add($"fade=t=in:st=0:d={fd}");
        if (includeFadeOut)
        {
            var fadeOutStart = (durationSec - fadeSeconds).ToString("0.###", CultureInfo.InvariantCulture);
            list.Add($"fade=t=out:st={fadeOutStart}:d={fd}");
        }
        return list;
    }

    private static int MakeEven(int val) => val % 2 == 0 ? val : val - 1;

    private static string FormatSlugTime(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)ts.TotalHours:00}-{ts.Minutes:00}-{ts.Seconds:00}";
    }

    private static string SanitizeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name.Trim())
        {
            sb.Append(invalid.Contains(ch) ? '_' : ch);
        }
        return sb.ToString().Trim(' ', '.', '_');
    }

    private static string GetUniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{stem}_{i}{ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{stem}_{DateTime.UtcNow:yyyyMMddHHmmss}{ext}");
    }
}
