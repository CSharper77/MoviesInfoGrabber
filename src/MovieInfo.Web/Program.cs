using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;
using MovieInfo.Core.Utilities;
using MovieInfo.Infrastructure;
using MovieInfo.Infrastructure.Data;
using MovieInfo.Infrastructure.Services;
using MovieInfo.Web.Components;
using MovieInfo.Web.Hubs;
using MovieInfo.Web.Services;

var builder = WebApplication.CreateBuilder(args);

var dataPaths = new AppDataPaths(builder.Configuration);
var keysDir = Path.Combine(dataPaths.DataDirectory, "keys");
Directory.CreateDirectory(keysDir);

builder.Services.AddDataProtection()
    .SetApplicationName("MovieInfo")
    .PersistKeysToFileSystem(new DirectoryInfo(keysDir));

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddSignalR();
builder.Services.AddSingleton<IJobProgressNotifier, SignalRJobProgressNotifier>();
builder.Services.AddMovieInfoInfrastructure(builder.Configuration);
builder.Services.AddScoped<MovieQueryService>();

var app = builder.Build();

// Ensure SQLite database is created and seeded before serving requests
using (var scope = app.Services.CreateScope())
{
    var initializer = scope.ServiceProvider.GetRequiredService<DatabaseInitializer>();
    await initializer.InitializeAsync();
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

app.UseStaticFiles();
app.UseAntiforgery();

// Health check endpoint
app.MapGet("/api/health", () => Results.Ok(new { status = "ok", timestampUtc = DateTime.UtcNow }));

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
    HttpContext httpContext,
    CancellationToken ct) =>
{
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
            var extractedVtt = await mediaInspector.ExtractSubtitleAsVttAsync(movie.FilePath, track.StreamIndex.Value, ct);
            if (string.IsNullOrWhiteSpace(extractedVtt))
                return Results.NotFound("Could not extract embedded text subtitle track.");

            rawSubtitleText = extractedVtt;
            try
            {
                await File.WriteAllTextAsync(cacheFile, rawSubtitleText, new UTF8Encoding(false), ct);
            }
            catch
            {
                // non-fatal cache write failure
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

// Browser-compatible video preview stream endpoint
app.MapGet("/api/media/{movieId:int}/stream", async (
    int movieId,
    double? start,
    IDbContextFactory<MovieInfoDbContext> dbFactory,
    ISettingsService settingsService,
    IMediaStreamRegistry streamRegistry,
    HttpContext httpContext,
    CancellationToken ct) =>
{
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var movie = await db.Movies.AsNoTracking().FirstOrDefaultAsync(m => m.Id == movieId, ct);
    if (movie is null || !File.Exists(movie.FilePath))
    {
        httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var streamToken = linkedCts.Token;
    var startSeconds = Math.Max(0, start ?? 0);

    // Direct range streaming for browser-native MP4/H.264 when starting at 0
    if (startSeconds == 0 &&
        string.Equals(movie.Container, "mp4", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(movie.VideoCodec, "h264", StringComparison.OrdinalIgnoreCase))
    {
        using var reg = streamRegistry.Register(movieId, linkedCts);
        var fileResult = Results.File(movie.FilePath, "video/mp4", enableRangeProcessing: true);
        await fileResult.ExecuteAsync(httpContext);
        return;
    }

    // Lightweight on-the-fly fragmented MP4 preview via ffmpeg for MKV/AVI/HEVC or seeked dialogue jumps
    var settings = await settingsService.GetAppSettingsAsync(streamToken);
    var psi = new ProcessStartInfo
    {
        FileName = MovieInfo.Infrastructure.External.ToolPathResolver.Resolve(settings.FfmpegPath),
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true
    };

    psi.ArgumentList.Add("-hide_banner");
    psi.ArgumentList.Add("-loglevel");
    psi.ArgumentList.Add("error");
    if (startSeconds > 0)
    {
        psi.ArgumentList.Add("-ss");
        psi.ArgumentList.Add(startSeconds.ToString("0.###", CultureInfo.InvariantCulture));
    }
    psi.ArgumentList.Add("-i");
    psi.ArgumentList.Add(movie.FilePath);
    psi.ArgumentList.Add("-map");
    psi.ArgumentList.Add("0:v:0");
    psi.ArgumentList.Add("-map");
    psi.ArgumentList.Add("0:a:0?");
    psi.ArgumentList.Add("-c:v");
    psi.ArgumentList.Add("libx264");
    psi.ArgumentList.Add("-preset");
    psi.ArgumentList.Add("ultrafast");
    psi.ArgumentList.Add("-tune");
    psi.ArgumentList.Add("zerolatency");
    psi.ArgumentList.Add("-crf");
    psi.ArgumentList.Add("26");
    psi.ArgumentList.Add("-vf");
    psi.ArgumentList.Add("scale='min(1280,iw)':-2");
    psi.ArgumentList.Add("-c:a");
    psi.ArgumentList.Add("aac");
    psi.ArgumentList.Add("-b:a");
    psi.ArgumentList.Add("128k");
    psi.ArgumentList.Add("-ac");
    psi.ArgumentList.Add("2");
    psi.ArgumentList.Add("-movflags");
    psi.ArgumentList.Add("frag_keyframe+empty_moov+default_base_moof");
    psi.ArgumentList.Add("-f");
    psi.ArgumentList.Add("mp4");
    psi.ArgumentList.Add("pipe:1");

    using var process = new Process { StartInfo = psi };
    try
    {
        if (!process.Start())
        {
            httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
    }
    catch
    {
        httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await httpContext.Response.WriteAsync("ffmpeg is not available for browser preview transcoding.", ct);
        return;
    }

    using var streamRegistration = streamRegistry.Register(movieId, linkedCts, process);

    httpContext.Response.ContentType = "video/mp4";
    httpContext.Response.Headers.CacheControl = "no-store";

    // Drain stderr asynchronously so ffmpeg never deadlocks on full stderr pipe
    var stderrTask = process.StandardError.ReadToEndAsync(streamToken);

    try
    {
        await process.StandardOutput.BaseStream.CopyToAsync(httpContext.Response.Body, 65536, streamToken);
    }
    catch (OperationCanceledException)
    {
        // Browser stopped, seeked, or MKV compilation released the preview stream
    }
    catch (IOException)
    {
        // Client disconnected or process killed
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
        catch
        {
            // ignore
        }
        try { await stderrTask; } catch { }
    }
});

app.MapHub<JobProgressHub>("/hubs/jobs");

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
