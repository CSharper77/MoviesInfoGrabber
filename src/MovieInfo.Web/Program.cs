using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;
using MovieInfo.Core.Utilities;
using MovieInfo.Infrastructure;
using MovieInfo.Infrastructure.Data;
using MovieInfo.Infrastructure.External;
using MovieInfo.Infrastructure.Services;
using MovieInfo.Web.Components;
using MovieInfo.Web.Hubs;
using MovieInfo.Web.Services;

var builder = WebApplication.CreateBuilder(args);

// Clean timestamped console logs ideal for `docker logs -f` + in-memory ring buffer for /logs UI
var appLogStore = new InMemoryAppLogStore(capacity: 2500);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options =>
{
    options.TimestampFormat = "[yyyy-MM-dd HH:mm:ss] ";
    options.SingleLine = true;
    options.IncludeScopes = false;
});
builder.Logging.AddProvider(appLogStore.CreateLoggerProvider());
builder.Services.AddSingleton<IAppLogStore>(appLogStore);

var dataPaths = new AppDataPaths(builder.Configuration);
var keysDir = Path.Combine(dataPaths.DataDirectory, "keys");
Directory.CreateDirectory(keysDir);

builder.Services.AddDataProtection()
    .SetApplicationName("MovieInfo")
    .PersistKeysToFileSystem(new DirectoryInfo(keysDir));

// Support reverse proxies (ZimaOS, Nginx, Traefik, Caddy) for WebSockets & SignalR
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor |
                               ForwardedHeaders.XForwardedProto |
                               ForwardedHeaders.XForwardedHost;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents(options =>
    {
        options.DetailedErrors = true;
        options.DisconnectedCircuitRetentionPeriod = TimeSpan.FromMinutes(5);
    });

builder.Services.AddScoped<CircuitHandler, LoggingCircuitHandler>();

builder.Services.AddSignalR(options =>
{
    options.EnableDetailedErrors = true;
    options.KeepAliveInterval = TimeSpan.FromSeconds(15);
    options.ClientTimeoutInterval = TimeSpan.FromSeconds(60);
});

builder.Services.AddSingleton<IJobProgressNotifier, SignalRJobProgressNotifier>();
builder.Services.AddMovieInfoInfrastructure(builder.Configuration);
builder.Services.AddScoped<MovieQueryService>();

var app = builder.Build();

var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MovieInfo.Startup");
startupLogger.LogInformation(
    "Starting MovieInfo | OS={OS} | Runtime={Runtime} | Env={Env} | DataDir={DataDir} | KeysDir={KeysDir}",
    RuntimeInformation.OSDescription,
    RuntimeInformation.FrameworkDescription,
    app.Environment.EnvironmentName,
    dataPaths.DataDirectory,
    keysDir);

// Ensure SQLite database is created and seeded before serving requests
using (var scope = app.Services.CreateScope())
{
    var initializer = scope.ServiceProvider.GetRequiredService<DatabaseInitializer>();
    await initializer.InitializeAsync();

    // Log external CLI tool availability on startup so Docker/host setup is immediately visible in logs
    var settingsSvc = scope.ServiceProvider.GetRequiredService<ISettingsService>();
    var appSettings = await settingsSvc.GetAppSettingsAsync();
    var toolChecks = new (string Name, string Configured, string Arg)[]
    {
        ("ffmpeg", appSettings.FfmpegPath, "-version"),
        ("ffprobe", appSettings.FfprobePath, "-version"),
        ("mkvmerge", appSettings.MkvMergePath, "--version"),
        ("alass", appSettings.AlassPath, "--version"),
        ("ffsubsync", appSettings.FfsubsyncPath, "--version")
    };

    foreach (var (name, configured, arg) in toolChecks)
    {
        var resolved = ToolPathResolver.Resolve(configured);
        var available = await ProcessRunner.IsExecutableAvailableAsync(resolved, arg);
        startupLogger.LogInformation(
            "[CLI Check] {Tool}: {Status} (configured='{Configured}', resolved='{Resolved}')",
            name, available ? "FOUND" : "MISSING", configured, resolved);
    }

    var gpuProbe = await FfmpegPreviewBuilder.ProbeGpuEncodersAsync(appSettings.FfmpegPath, forceRefresh: true);
    startupLogger.LogInformation(
        "[GPU Check] NVIDIA NVENC (h264_nvenc): {Nvenc} (preset={Preset}, detail='{NvencDetail}') | VAAPI: {Vaapi} | Setting={Pref}",
        gpuProbe.NvencAvailable ? "AVAILABLE" : "UNAVAILABLE",
        gpuProbe.NvencPreset ?? "none",
        gpuProbe.NvencDiagnostic ?? "ok",
        gpuProbe.VaapiAvailable ? "AVAILABLE" : "UNAVAILABLE",
        appSettings.PreviewHardwareAcceleration);
}

app.UseForwardedHeaders();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

// Request logging for API, Blazor SignalR, and page navigations
var httpLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MovieInfo.Http");
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? "/";
    var isStaticAsset = path.StartsWith("/css/", StringComparison.OrdinalIgnoreCase) ||
                        path.StartsWith("/js/", StringComparison.OrdinalIgnoreCase) ||
                        path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) ||
                        path.EndsWith(".map", StringComparison.OrdinalIgnoreCase);

    if (isStaticAsset || path == "/api/health")
    {
        await next();
        return;
    }

    var sw = Stopwatch.StartNew();
    try
    {
        await next();
        sw.Stop();
        httpLogger.LogInformation(
            "[HTTP] {Method} {Path}{Query} -> {StatusCode} ({ElapsedMs} ms)",
            context.Request.Method,
            path,
            context.Request.QueryString.Value,
            context.Response.StatusCode,
            sw.ElapsedMilliseconds);
    }
    catch (Exception ex)
    {
        sw.Stop();
        httpLogger.LogError(
            ex,
            "[HTTP] {Method} {Path}{Query} -> EXCEPTION after {ElapsedMs} ms",
            context.Request.Method,
            path,
            context.Request.QueryString.Value,
            sw.ElapsedMilliseconds);
        throw;
    }
});

app.UseStaticFiles();
app.UseAntiforgery();

// Health check endpoint
app.MapGet("/api/health", () => Results.Ok(new { status = "ok", timestampUtc = DateTime.UtcNow }));

// Export captured in-memory application logs as plain text
app.MapGet("/api/logs/export", (IAppLogStore logStore, string? levels, string? errorType, string? exceptionClass, string? search) =>
{
    var entries = logStore.GetEntries().AsEnumerable();
    if (!string.IsNullOrWhiteSpace(levels))
    {
        var allowed = levels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => Enum.TryParse<AppLogLevel>(s, true, out var lvl) ? (AppLogLevel?)lvl : null)
            .Where(l => l.HasValue)
            .Select(l => l!.Value)
            .ToHashSet();
        if (allowed.Count > 0)
            entries = entries.Where(e => allowed.Contains(e.Level));
    }
    if (!string.IsNullOrWhiteSpace(errorType) && !string.Equals(errorType, "All", StringComparison.OrdinalIgnoreCase))
    {
        entries = string.Equals(errorType, "Exceptions", StringComparison.OrdinalIgnoreCase)
            ? entries.Where(e => !string.IsNullOrWhiteSpace(e.ExceptionType))
            : entries.Where(e => string.Equals(e.ErrorType, errorType, StringComparison.OrdinalIgnoreCase));
    }
    if (!string.IsNullOrWhiteSpace(exceptionClass) && !string.Equals(exceptionClass, "All", StringComparison.OrdinalIgnoreCase))
    {
        entries = entries.Where(e => string.Equals(e.ExceptionType, exceptionClass, StringComparison.OrdinalIgnoreCase));
    }
    if (!string.IsNullOrWhiteSpace(search))
    {
        var q = search.Trim();
        entries = entries.Where(e =>
            e.Message.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            e.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            e.ErrorType.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            (e.ExceptionType?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (e.ExceptionDetails?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false));
    }

    var sb = new StringBuilder();
    foreach (var e in entries)
    {
        sb.Append('[').Append(e.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff")).Append("] ");
        sb.Append('[').Append(e.Level.ToString().ToUpperInvariant()).Append("] ");
        sb.Append('[').Append(e.ErrorType).Append("] ");
        sb.Append(e.Category).Append(": ").AppendLine(e.Message);
        if (!string.IsNullOrWhiteSpace(e.ExceptionDetails))
        {
            sb.AppendLine(e.ExceptionDetails);
        }
    }

    var fileName = $"movieinfo-logs-{DateTime.Now:yyyyMMdd-HHmmss}.log";
    return Results.File(Encoding.UTF8.GetBytes(sb.ToString()), "text/plain; charset=utf-8", fileName);
});

// Poster serving endpoint (Priority: 1. Embedded extracted cover -> 2. Cached TMDB poster -> 404)
app.MapGet("/api/posters/{movieId:int}", async (
    int movieId,
    IDbContextFactory<MovieInfoDbContext> dbFactory,
    HttpContext httpContext,
    CancellationToken ct) =>
{
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var movie = await db.Movies.AsNoTracking().FirstOrDefaultAsync(m => m.Id == movieId, ct);
    var posterPath = movie?.EffectivePosterPath;

    if (string.IsNullOrWhiteSpace(posterPath) || !File.Exists(posterPath))
        return Results.NotFound();

    var contentType = Path.GetExtension(posterPath).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".webp" => "image/webp",
        _ => "image/jpeg"
    };

    httpContext.Response.Headers.CacheControl = "no-cache";
    return Results.File(posterPath, contentType);
});

// On-the-fly SRT/Embedded -> WebVTT endpoint for HTML5 <track> subtitle preview
app.MapGet("/api/subtitles/{subtitleId:int}/vtt", async (
    int subtitleId,
    int? offsetMs,
    double? startSec,
    IDbContextFactory<MovieInfoDbContext> dbFactory,
    IMediaInspector mediaInspector,
    ISubtitleEncodingConverter encodingConverter,
    AppDataPaths paths,
    ILoggerFactory loggerFactory,
    HttpContext httpContext,
    CancellationToken ct) =>
{
    var log = loggerFactory.CreateLogger("MovieInfo.SubtitlesApi");
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var track = await db.MovieSubtitleTracks.AsNoTracking().FirstOrDefaultAsync(s => s.Id == subtitleId, ct);
    if (track is null)
        return Results.NotFound();

    var totalOffsetMs = (offsetMs ?? 0) - (int)Math.Round((startSec ?? 0) * 1000.0);
    string rawSubtitleText;

    if (track.SourceType == SubtitleSourceType.Embedded)
    {
        var movie = await db.Movies.AsNoTracking().FirstOrDefaultAsync(m => m.Id == track.MovieId, ct);
        if (movie is null || track.StreamIndex is null || !File.Exists(movie.FilePath))
            return Results.NotFound();

        // Cache extracted embedded WebVTT so seeking across the timeline is instant (<5ms)
        var cacheFile = Path.Combine(
            paths.TempDirectory,
            $"vtt_m{movie.Id}_s{track.StreamIndex.Value}_{movie.FileLastWriteUtc.Ticks}.vtt");

        if (File.Exists(cacheFile) && new FileInfo(cacheFile).Length > 0)
        {
            rawSubtitleText = await File.ReadAllTextAsync(cacheFile, Encoding.UTF8, ct);
        }
        else
        {
            log.LogInformation("Extracting embedded subtitle stream #{Stream} from '{File}' to VTT cache...", track.StreamIndex.Value, movie.FileName);
            var extractedVtt = await mediaInspector.ExtractSubtitleAsVttAsync(movie.FilePath, track.StreamIndex.Value, ct);
            if (string.IsNullOrWhiteSpace(extractedVtt))
            {
                log.LogWarning("Failed to extract embedded subtitle stream #{Stream} from '{File}'", track.StreamIndex.Value, movie.FileName);
                return Results.NotFound("Could not extract embedded text subtitle track.");
            }

            rawSubtitleText = extractedVtt;
            try
            {
                await File.WriteAllTextAsync(cacheFile, rawSubtitleText, new UTF8Encoding(false), ct);
            }
            catch (Exception ex)
            {
                log.LogDebug(ex, "Could not write VTT cache file '{CacheFile}'", cacheFile);
            }
        }
    }
    else
    {
        if (string.IsNullOrWhiteSpace(track.ExternalFilePath) || !File.Exists(track.ExternalFilePath))
            return Results.NotFound();

        var bytes = await File.ReadAllBytesAsync(track.ExternalFilePath, ct);
        var (utf8, _) = encodingConverter.ConvertToUtf8(bytes, track.LanguageCode);
        rawSubtitleText = utf8;
    }

    var vtt = SrtToVttConverter.ConvertToVtt(rawSubtitleText, totalOffsetMs);
    httpContext.Response.Headers.CacheControl = "no-store, no-cache";
    return Results.Text(vtt, "text/vtt; charset=utf-8", Encoding.UTF8);
});

// Structured subtitle cue list for Scene Cutter timeline visualization & live WYSIWYG subtitle overlay
app.MapGet("/api/subtitles/{subtitleId:int}/cues", async (
    int subtitleId,
    ISceneCutterService sceneCutter,
    HttpContext httpContext,
    CancellationToken ct) =>
{
    var cues = await sceneCutter.GetSubtitleCuesAsync(subtitleId, ct);
    httpContext.Response.Headers.CacheControl = "no-store, no-cache";
    return Results.Ok(cues);
});

// Stream or download exported scene clips (served from configured Scene Cutter output directory)
app.MapGet("/api/clips/{fileName}", async (
    string fileName,
    bool? download,
    ISceneCutterService sceneCutter,
    ISettingsService settingsService,
    HttpContext httpContext,
    CancellationToken ct) =>
{
    var settings = await settingsService.GetAppSettingsAsync(ct);
    var fullPath = sceneCutter.ResolveClipFilePath(fileName, settings.SceneCutterOutputDirectory);
    if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
        return Results.NotFound();

    var contentType = Path.GetExtension(fullPath).ToLowerInvariant() switch
    {
        ".mkv" => "video/x-matroska",
        ".webm" => "video/webm",
        ".mov" => "video/quicktime",
        _ => "video/mp4"
    };

    if (download == true)
    {
        return Results.File(fullPath, contentType, Path.GetFileName(fullPath), enableRangeProcessing: true);
    }

    httpContext.Response.Headers.CacheControl = "no-cache";
    return Results.File(fullPath, contentType, enableRangeProcessing: true);
});

// Extracted frame thumbnail for Cut Scenes Gallery cards
app.MapGet("/api/clips/{fileName}/thumb", async (
    string fileName,
    ISceneCutterService sceneCutter,
    ISettingsService settingsService,
    HttpContext httpContext,
    CancellationToken ct) =>
{
    var settings = await settingsService.GetAppSettingsAsync(ct);
    var thumbPath = await sceneCutter.GetOrCreateClipThumbnailAsync(fileName, settings.SceneCutterOutputDirectory, ct);
    if (string.IsNullOrWhiteSpace(thumbPath) || !File.Exists(thumbPath))
        return Results.NotFound();

    httpContext.Response.Headers.CacheControl = "public, max-age=86400";
    return Results.File(thumbPath, "image/jpeg");
});

// Serve custom uploaded .ttf/.otf fonts for browser live WYSIWYG preview
app.MapGet("/api/cutter/fonts/{fileName}", (
    string fileName,
    ISceneCutterService sceneCutter) =>
{
    var fullPath = sceneCutter.ResolveCustomFontFilePath(fileName);
    if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
        return Results.NotFound();

    var contentType = fullPath.EndsWith(".otf", StringComparison.OrdinalIgnoreCase)
        ? "font/otf"
        : "font/ttf";

    return Results.File(fullPath, contentType);
});

// Browser-compatible video preview stream endpoint
app.MapGet("/api/media/{movieId:int}/stream", async (
    int movieId,
    double? start,
    int? audioTrack,
    IDbContextFactory<MovieInfoDbContext> dbFactory,
    ISettingsService settingsService,
    IMediaStreamRegistry streamRegistry,
    ILoggerFactory loggerFactory,
    HttpContext httpContext,
    CancellationToken ct) =>
{
    var log = loggerFactory.CreateLogger("MovieInfo.MediaStream");
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var movie = await db.Movies
        .AsNoTracking()
        .Include(m => m.AudioTracks)
        .FirstOrDefaultAsync(m => m.Id == movieId, ct);
    if (movie is null || !File.Exists(movie.FilePath))
    {
        log.LogWarning("Stream requested for missing movie #{MovieId}", movieId);
        httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var streamToken = linkedCts.Token;
    var startSeconds = Math.Max(0, start ?? 0);
    var audioIdx = Math.Max(0, audioTrack ?? 0);

    // Direct range streaming only for single-audio browser-native MP4/H.264 when starting at 0
    if (startSeconds == 0 &&
        audioIdx == 0 &&
        movie.AudioTracks.Count <= 1 &&
        string.Equals(movie.Container, "mp4", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(movie.VideoCodec, "h264", StringComparison.OrdinalIgnoreCase))
    {
        log.LogInformation("Direct-streaming MP4 movie #{MovieId} ('{File}')", movieId, movie.FileName);
        using var reg = streamRegistry.Register(movieId, linkedCts);
        var fileResult = Results.File(movie.FilePath, "video/mp4", enableRangeProcessing: true);
        await fileResult.ExecuteAsync(httpContext);
        return;
    }

    // Lightweight on-the-fly fragmented MP4 preview via ffmpeg (uses NVIDIA NVENC / VAAPI when available, falls back to CPU)
    var settings = await settingsService.GetAppSettingsAsync(streamToken);
    var resolvedFfmpeg = ToolPathResolver.Resolve(settings.FfmpegPath);
    var (effectiveAccel, nvencPreset) = await FfmpegPreviewBuilder.ResolveEffectiveAccelAsync(
        settings.PreviewHardwareAcceleration, resolvedFfmpeg, streamToken);

    async Task<bool> TryStreamWithAccelAsync(PreviewHardwareAccel accel, string? preset)
    {
        var sw = Stopwatch.StartNew();
        log.LogInformation("Starting ffmpeg preview stream for movie #{MovieId} ('{File}', codec={Codec}, audio=0:a:{AudioIdx}) at {StartSec}s using '{Ffmpeg}' [Accel={Accel}, Preset={Preset}]",
            movieId, movie.FileName, movie.VideoCodec ?? "unknown", audioIdx, startSeconds, resolvedFfmpeg, accel, preset ?? "default");

        var psi = new ProcessStartInfo
        {
            FileName = resolvedFfmpeg,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        foreach (var arg in FfmpegPreviewBuilder.BuildArguments(movie.FilePath, startSeconds, accel, preset, movie.VideoCodec, audioIdx))
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
            {
                log.LogError("Failed to start ffmpeg preview process for movie #{MovieId}", movieId);
                return false;
            }
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Could not start ffmpeg ('{Ffmpeg}') for preview stream", resolvedFfmpeg);
            return false;
        }

        using var streamRegistration = streamRegistry.Register(movieId, linkedCts, process);
        var stderrTask = process.StandardError.ReadToEndAsync(streamToken);

        var buffer = new byte[65536];
        var wroteAnyBytes = false;
        try
        {
            var firstRead = await process.StandardOutput.BaseStream.ReadAsync(buffer, 0, buffer.Length, streamToken);
            if (firstRead <= 0)
            {
                // Process produced zero video bytes (e.g. GPU encoder rejected stream) -> allow CPU fallback
                var err = await stderrTask;
                if (!string.IsNullOrWhiteSpace(err))
                    log.LogWarning("ffmpeg preview ({Accel}) produced 0 bytes for movie #{MovieId} after {Ms} ms: {Stderr}", accel, movieId, sw.ElapsedMilliseconds, err.Trim());
                return false;
            }

            log.LogInformation("Preview stream first video chunk ready for movie #{MovieId} ({Bytes} bytes in {Ms} ms) [Accel={Accel}]",
                movieId, firstRead, sw.ElapsedMilliseconds, accel);

            httpContext.Response.ContentType = "video/mp4";
            httpContext.Response.Headers.CacheControl = "no-store";
            await httpContext.Response.Body.WriteAsync(buffer.AsMemory(0, firstRead), streamToken);
            await httpContext.Response.Body.FlushAsync(streamToken);
            wroteAnyBytes = true;

            int bytesRead;
            while ((bytesRead = await process.StandardOutput.BaseStream.ReadAsync(buffer, 0, buffer.Length, streamToken)) > 0)
            {
                await httpContext.Response.Body.WriteAsync(buffer.AsMemory(0, bytesRead), streamToken);
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            log.LogDebug("Preview stream stopped/seeked for movie #{MovieId}", movieId);
            return true;
        }
        catch (IOException)
        {
            log.LogDebug("Preview stream client disconnected for movie #{MovieId}", movieId);
            return true;
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(2000);
                }
            }
            catch { }

            if (wroteAnyBytes)
            {
                try
                {
                    var err = await stderrTask;
                    if (!string.IsNullOrWhiteSpace(err))
                        log.LogWarning("ffmpeg preview stderr (movie #{MovieId}): {Stderr}", movieId, err.Trim());
                }
                catch { }
            }
        }
    }

    var streamed = await TryStreamWithAccelAsync(effectiveAccel, nvencPreset);
    if (!streamed && effectiveAccel != PreviewHardwareAccel.Cpu && !streamToken.IsCancellationRequested)
    {
        log.LogWarning("GPU preview failed for movie #{MovieId}; retrying automatically with CPU libx264...", movieId);
        streamed = await TryStreamWithAccelAsync(PreviewHardwareAccel.Cpu, null);
    }

    if (!streamed && !httpContext.Response.HasStarted)
    {
        httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await httpContext.Response.WriteAsync("Preview transcoding failed. Check server logs for ffmpeg details.", ct);
    }
});

app.MapStaticAssets();
app.MapHub<JobProgressHub>("/hubs/jobs");

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
