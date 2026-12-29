using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;

namespace MovieInfo.Infrastructure.Services;

/// <summary>
/// Periodically checks configured media library paths for newly added or deleted video files
/// and automatically triggers a library sync job when changes are detected.
/// </summary>
public class PeriodicLibraryScanWorker(
    IServiceScopeFactory scopeFactory,
    IBackgroundJobQueue jobQueue,
    ILogger<PeriodicLibraryScanWorker> logger) : BackgroundService
{
    private DateTime _lastCheckUtc = DateTime.UtcNow;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("[AutoScan] PeriodicLibraryScanWorker started.");

        // Short poll tick so interval/toggle updates in Settings take effect immediately without restart
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await CheckIfDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[AutoScan] Error during periodic library check.");
            }
        }
    }

    private async Task CheckIfDueAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var settingsService = scope.ServiceProvider.GetRequiredService<ISettingsService>();
        var settings = await settingsService.GetAppSettingsAsync(ct);

        if (!settings.AutoScanEnabled)
            return;

        var intervalSec = Math.Max(10, settings.AutoScanIntervalSeconds);
        var elapsed = (DateTime.UtcNow - _lastCheckUtc).TotalSeconds;
        if (elapsed < intervalSec)
            return;

        _lastCheckUtc = DateTime.UtcNow;

        if (jobQueue.HasActiveJob(BackgroundJobType.LibraryScan))
        {
            logger.LogDebug("[AutoScan] Skipping periodic check because a LibraryScan job is already active.");
            return;
        }

        var scanner = scope.ServiceProvider.GetRequiredService<ILibraryScanner>();
        var (addedFiles, deletedIds) = await scanner.DetectLibraryChangesAsync(ct);

        if (addedFiles.Count == 0 && deletedIds.Count == 0)
        {
            logger.LogDebug("[AutoScan] Periodic check complete (every {Interval}s): no new or deleted files.", intervalSec);
            return;
        }

        var summaryParts = new List<string>();
        if (addedFiles.Count > 0) summaryParts.Add($"+{addedFiles.Count} new");
        if (deletedIds.Count > 0) summaryParts.Add($"-{deletedIds.Count} removed");
        var changeSummary = string.Join(", ", summaryParts);

        logger.LogInformation("[AutoScan] Detected library changes ({Changes}). Queuing incremental library sync...", changeSummary);

        await jobQueue.EnqueueAsync(new BackgroundJobRequest(
            Guid.NewGuid(),
            BackgroundJobType.LibraryScan,
            $"Auto-Scan ({changeSummary})",
            IncrementalAddedFiles: addedFiles,
            IncrementalDeletedMovieIds: deletedIds), ct);
    }
}
