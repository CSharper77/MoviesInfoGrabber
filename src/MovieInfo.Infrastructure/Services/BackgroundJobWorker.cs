using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;
using MovieInfo.Infrastructure.Data;

namespace MovieInfo.Infrastructure.Services;

public class BackgroundJobWorker(
    BackgroundJobQueue jobQueue,
    IJobProgressNotifier notifier,
    IServiceScopeFactory scopeFactory,
    ILogger<BackgroundJobWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("MovieInfo BackgroundJobWorker started.");

        await foreach (var job in jobQueue.DequeueAllAsync(stoppingToken))
        {
            using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            jobQueue.RegisterRunningJobCts(job.JobId, jobCts);

            if (jobQueue.IsJobCancelled(job.JobId))
            {
                jobQueue.UnregisterRunningJobCts(job.JobId);
                logger.LogInformation("[JobWorker] Skipping already-cancelled job {JobId}: '{Title}'", job.JobId, job.Title);
                continue;
            }

            try
            {
                await ExecuteSingleJobAsync(job, jobCts.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                logger.LogWarning("[JobWorker] Job {JobId} ({JobType}) was cancelled by user.", job.JobId, job.JobType);
                await ReportAsync(job, BackgroundJobStatus.Cancelled, 0, "Cancelled by user.", stoppingToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unhandled exception in background job {JobId} ({JobType})", job.JobId, job.JobType);
                await ReportAsync(job, BackgroundJobStatus.Failed, 100, $"Error: {ex.Message}", stoppingToken);
            }
            finally
            {
                jobQueue.UnregisterRunningJobCts(job.JobId);
            }
        }
    }

    private async Task ExecuteSingleJobAsync(BackgroundJobRequest job, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        logger.LogInformation("[JobWorker] Starting {JobType} job {JobId}: '{Title}' (MovieId={MovieId})",
            job.JobType, job.JobId, job.Title, job.MovieId);

        using var scope = scopeFactory.CreateScope();
        await ReportAsync(job, BackgroundJobStatus.Running, 2, "Starting...", ct);

        switch (job.JobType)
        {
            case BackgroundJobType.LibraryScan:
            {
                var scanner = scope.ServiceProvider.GetRequiredService<ILibraryScanner>();
                var progress = new InlineProgress<(int Percent, string Message)>(p =>
                    ReportAsync(job, BackgroundJobStatus.Running, p.Percent, p.Message, ct).GetAwaiter().GetResult());

                if (job.IncrementalAddedFiles is not null || job.IncrementalDeletedMovieIds is not null)
                {
                    await scanner.SyncLibraryChangesAsync(
                        job.JobId,
                        job.IncrementalAddedFiles ?? [],
                        job.IncrementalDeletedMovieIds ?? [],
                        progress,
                        ct);
                    await ReportAsync(job, BackgroundJobStatus.Completed, 100, "Incremental auto-scan finished.", ct);
                }
                else
                {
                    await scanner.ScanAllLibrariesAsync(job.JobId, progress, ct);
                    await ReportAsync(job, BackgroundJobStatus.Completed, 100, "Library scan finished.", ct);
                }
                break;
            }

            case BackgroundJobType.MovieInspect when job.MovieId is > 0:
            {
                var scanner = scope.ServiceProvider.GetRequiredService<ILibraryScanner>();
                await scanner.InspectMovieAsync(job.MovieId.Value, fetchTmdbIfMissing: true, ct);
                await ReportAsync(job, BackgroundJobStatus.Completed, 100, "Movie inspection completed.", ct);
                break;
            }

            case BackgroundJobType.SubtitleFetch when job.MovieId is > 0:
            {
                var workflow = scope.ServiceProvider.GetRequiredService<ISubtitleWorkflowService>();
                var progress = new InlineProgress<(int Percent, string Message)>(p =>
                    ReportNonBlocking(job, BackgroundJobStatus.Running, p.Percent, p.Message));
                var count = await workflow.FetchMissingSubtitlesAsync(job.MovieId.Value, progress, ct);
                await ReportAsync(job, BackgroundJobStatus.Completed, 100, $"Fetched {count} missing subtitle track(s).", ct);
                break;
            }

            case BackgroundJobType.SubtitleSync when job.MovieId is > 0 && job.SubtitleTrackId is > 0:
            {
                var syncer = scope.ServiceProvider.GetRequiredService<ISubtitleSyncCoordinator>();
                var progress = new InlineProgress<string>(msg =>
                    ReportNonBlocking(job, BackgroundJobStatus.Running, 50, msg));
                var result = await syncer.SyncSubtitleTrackAsync(
                    job.MovieId.Value,
                    job.SubtitleTrackId.Value,
                    job.SyncEngineOverride,
                    progress,
                    ct);

                if (result.Success)
                    await ReportAsync(job, BackgroundJobStatus.Completed, 100, result.Message, ct);
                else
                    await ReportAsync(job, BackgroundJobStatus.Failed, 100, result.Message, ct);
                break;
            }

            case BackgroundJobType.MkvCompile when job.MuxRequest is not null:
            {
                var muxer = scope.ServiceProvider.GetRequiredService<IMkvMuxer>();
                var scanner = scope.ServiceProvider.GetRequiredService<ILibraryScanner>();
                var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<MovieInfoDbContext>>();

                var lastPct = 5;
                var pctProg = new InlineProgress<int>(p => Volatile.Write(ref lastPct, p));
                var msgProg = new InlineProgress<string>(msg =>
                    ReportNonBlocking(job, BackgroundJobStatus.Running, Volatile.Read(ref lastPct), msg));

                var result = await muxer.BuildAndReplaceAsync(job.MuxRequest, pctProg, msgProg, ct);
                if (!result.Success || string.IsNullOrWhiteSpace(result.OutputFilePath))
                {
                    await ReportAsync(job, BackgroundJobStatus.Failed, 100, result.Message, ct);
                    break;
                }

                // Update movie FilePath (in case container upgraded from .mp4/.avi -> .mkv) and re-inspect
                await using (var db = await dbFactory.CreateDbContextAsync(ct))
                {
                    var movie = await db.Movies.FirstOrDefaultAsync(m => m.Id == job.MuxRequest.MovieId, ct);
                    if (movie is not null)
                    {
                        movie.FilePath = result.OutputFilePath;
                        movie.FileName = Path.GetFileName(result.OutputFilePath);
                        movie.Container = "mkv";
                        movie.LastMuxedAtUtc = DateTime.UtcNow;
                        await db.SaveChangesAsync(ct);
                    }
                }

                await scanner.InspectMovieAsync(job.MuxRequest.MovieId, fetchTmdbIfMissing: false, ct);
                await ReportAsync(job, BackgroundJobStatus.Completed, 100, result.Message, ct);
                break;
            }

            case BackgroundJobType.VideoTranscode when job.TranscodeRequest is not null:
            {
                var transcoder = scope.ServiceProvider.GetRequiredService<IVideoTranscoder>();
                var scanner = scope.ServiceProvider.GetRequiredService<ILibraryScanner>();
                var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<MovieInfoDbContext>>();

                var lastPct = 2;
                var pctProg = new InlineProgress<int>(p => Volatile.Write(ref lastPct, p));
                var msgProg = new InlineProgress<string>(msg =>
                    ReportNonBlocking(job, BackgroundJobStatus.Running, Volatile.Read(ref lastPct), msg));

                var result = await transcoder.TranscodeAsync(job.TranscodeRequest, pctProg, msgProg, ct);
                if (!result.Success || string.IsNullOrWhiteSpace(result.OutputFilePath))
                {
                    await ReportAsync(job, BackgroundJobStatus.Failed, 100, result.Message, ct);
                    break;
                }

                if (job.TranscodeRequest.ReplaceOriginal)
                {
                    await using (var db = await dbFactory.CreateDbContextAsync(ct))
                    {
                        var movie = await db.Movies.FirstOrDefaultAsync(m => m.Id == job.TranscodeRequest.MovieId, ct);
                        if (movie is not null)
                        {
                            movie.FilePath = result.OutputFilePath;
                            movie.FileName = Path.GetFileName(result.OutputFilePath);
                            movie.Container = "mkv";
                            movie.LastMuxedAtUtc = DateTime.UtcNow;
                            await db.SaveChangesAsync(ct);
                        }
                    }

                    await scanner.InspectMovieAsync(job.TranscodeRequest.MovieId, fetchTmdbIfMissing: false, ct);
                }
                else
                {
                    // Index the newly saved sibling file immediately so it appears at the top of the Dashboard
                    await scanner.SyncLibraryChangesAsync(job.JobId, [result.OutputFilePath], [], null, ct);
                }

                await ReportAsync(job, BackgroundJobStatus.Completed, 100, result.Message, ct);
                break;
            }

            case BackgroundJobType.SceneCut when job.SceneCutRequest is not null:
            {
                var cutter = scope.ServiceProvider.GetRequiredService<ISceneCutterService>();
                var lastPct = 2;
                var pctProg = new InlineProgress<int>(p => Volatile.Write(ref lastPct, p));
                var msgProg = new InlineProgress<string>(msg =>
                    ReportNonBlocking(job, BackgroundJobStatus.Running, Volatile.Read(ref lastPct), msg));

                var result = await cutter.CutSceneAsync(job.SceneCutRequest, pctProg, msgProg, ct);
                if (!result.Success)
                {
                    await ReportAsync(job, BackgroundJobStatus.Failed, 100, result.Message, ct);
                    break;
                }

                await ReportAsync(
                    job,
                    BackgroundJobStatus.Completed,
                    100,
                    result.Message,
                    ct,
                    outputClipFileName: job.SceneCutRequest.SaveLocation == SceneSaveLocation.ConfiguredOutputDirectory &&
                                        !string.IsNullOrWhiteSpace(job.SceneCutRequest.ConfiguredOutputDirectory)
                        ? result.FileName
                        : null);
                break;
            }

            case BackgroundJobType.AiTranscribe when job.AiTranscribeRequest is not null:
            {
                var aiService = scope.ServiceProvider.GetRequiredService<ISubtitleAiService>();
                var progress = new InlineProgress<(int Percent, string Message)>(p =>
                    ReportNonBlocking(job, BackgroundJobStatus.Running, p.Percent, p.Message));

                var result = await aiService.TranscribeMovieAudioAsync(job.AiTranscribeRequest, progress, ct);
                if (!result.Success || result.CreatedTrack is null)
                {
                    await ReportAsync(job, BackgroundJobStatus.Failed, 100, result.Message, ct);
                    break;
                }

                await ReportAsync(job, BackgroundJobStatus.Completed, 100, result.Message, ct);

                // Automatically enqueue any requested Gemini translations using the freshly transcribed track
                var targets = job.AiTranscribeRequest.AutoTranslateTargetLanguages?
                    .Where(l => !string.IsNullOrWhiteSpace(l))
                    .Select(MovieInfo.Core.Utilities.LanguageCodes.NormalizeToIso1)
                    .Where(l => l != "und")
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (targets is { Count: > 0 })
                {
                    var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<MovieInfoDbContext>>();
                    await using var db = await dbFactory.CreateDbContextAsync(ct);
                    var movieTitle = await db.Movies
                        .AsNoTracking()
                        .Where(m => m.Id == job.AiTranscribeRequest.MovieId)
                        .Select(m => m.Title)
                        .FirstOrDefaultAsync(ct) ?? $"Movie #{job.AiTranscribeRequest.MovieId}";

                    foreach (var targetLang in targets)
                    {
                        var label = MovieInfo.Core.Utilities.LanguageCodes.FormatAiTrackLabel(targetLang);
                        await jobQueue.EnqueueAsync(new BackgroundJobRequest(
                            Guid.NewGuid(),
                            BackgroundJobType.AiTranslate,
                            $"AI Translate ({label}) — {movieTitle}",
                            MovieId: job.AiTranscribeRequest.MovieId,
                            SubtitleTrackId: result.CreatedTrack.Id,
                            AiTranslateRequest: new AiTranslateRequest(
                                job.AiTranscribeRequest.MovieId,
                                result.CreatedTrack.Id,
                                targetLang)), ct);
                    }
                }
                break;
            }

            case BackgroundJobType.AiTranslate when job.AiTranslateRequest is not null:
            {
                var aiService = scope.ServiceProvider.GetRequiredService<ISubtitleAiService>();
                var progress = new InlineProgress<(int Percent, string Message)>(p =>
                    ReportNonBlocking(job, BackgroundJobStatus.Running, p.Percent, p.Message));

                var result = await aiService.TranslateSubtitleTrackAsync(job.AiTranslateRequest, progress, ct);
                if (!result.Success)
                {
                    await ReportAsync(job, BackgroundJobStatus.Failed, 100, result.Message, ct);
                    break;
                }

                await ReportAsync(job, BackgroundJobStatus.Completed, 100, result.Message, ct);
                break;
            }

            default:
                await ReportAsync(job, BackgroundJobStatus.Failed, 100, "Invalid job payload.", ct);
                break;
        }

        sw.Stop();
        logger.LogInformation("[JobWorker] Finished {JobType} job {JobId} in {ElapsedMs} ms",
            job.JobType, job.JobId, sw.ElapsedMilliseconds);
    }

    private void ReportNonBlocking(
        BackgroundJobRequest job,
        BackgroundJobStatus status,
        int percent,
        string message)
    {
        var update = new JobProgressUpdate(
            job.JobId,
            job.JobType,
            status,
            job.MovieId,
            job.Title,
            message,
            Math.Clamp(percent, 0, 100),
            DateTime.UtcNow);

        if (!jobQueue.TryUpdateState(update, out var enriched))
            return;

        _ = Task.Run(async () =>
        {
            if (jobQueue.IsJobTerminal(job.JobId))
                return;

            try
            {
                await notifier.NotifyAsync(enriched, CancellationToken.None);
            }
            catch
            {
                // ignore transient SignalR/UI broadcast errors during progress ticks
            }
        });
    }

    private async Task ReportAsync(
        BackgroundJobRequest job,
        BackgroundJobStatus status,
        int percent,
        string message,
        CancellationToken ct,
        string? outputClipFileName = null)
    {
        var update = new JobProgressUpdate(
            job.JobId,
            job.JobType,
            status,
            job.MovieId,
            job.Title,
            message,
            Math.Clamp(percent, 0, 100),
            DateTime.UtcNow,
            OutputClipFileName: outputClipFileName);

        if (!jobQueue.TryUpdateState(update, out var enriched))
            return;

        if (status == BackgroundJobStatus.Failed)
            logger.LogWarning("[Job:{JobType}] {Percent}% FAILED - {Message}", job.JobType, enriched.ProgressPercent, message);
        else
            logger.LogInformation("[Job:{JobType}] {Percent}% ({Status}) - {Message}", job.JobType, enriched.ProgressPercent, status, message);

        await notifier.NotifyAsync(enriched, ct);
    }

    private sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
