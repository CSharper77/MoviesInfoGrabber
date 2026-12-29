using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;
using MovieInfo.Infrastructure.Data;

namespace MovieInfo.Infrastructure.Services;

public class SubtitleSyncCoordinator(
    IDbContextFactory<MovieInfoDbContext> dbFactory,
    ISettingsService settingsService,
    IEnumerable<ISubtitleSyncEngine> engines,
    ISubtitleEncodingConverter encodingConverter,
    ILogger<SubtitleSyncCoordinator> logger) : ISubtitleSyncCoordinator
{
    private readonly Dictionary<string, ISubtitleSyncEngine> _engineMap =
        engines.ToDictionary(e => e.EngineName, StringComparer.OrdinalIgnoreCase);

    public async Task<SubtitleSyncResult> SyncSubtitleTrackAsync(
        int movieId,
        int subtitleTrackId,
        SyncEnginePreference? overrideEngine = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var movie = await db.Movies
            .Include(m => m.SubtitleTracks)
            .FirstOrDefaultAsync(m => m.Id == movieId, cancellationToken)
            ?? throw new InvalidOperationException($"Movie #{movieId} not found.");

        var track = movie.SubtitleTracks.FirstOrDefault(s => s.Id == subtitleTrackId)
                    ?? throw new InvalidOperationException($"Subtitle track #{subtitleTrackId} not found.");

        if (track.SourceType == SubtitleSourceType.Embedded || string.IsNullOrWhiteSpace(track.ExternalFilePath))
        {
            return new SubtitleSyncResult(false, "none", "Only external .srt subtitle tracks can be auto-synced in place.");
        }

        if (!File.Exists(track.ExternalFilePath))
        {
            return new SubtitleSyncResult(false, "none", $"External subtitle file missing: {track.ExternalFilePath}");
        }

        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        var preference = overrideEngine ?? settings.DefaultSyncEngine;
        logger.LogInformation("[Sync] Starting subtitle sync for movie #{MovieId} track #{TrackId} ('{Srt}') using preference={Pref}",
            movieId, subtitleTrackId, track.ExternalFilePath, preference);

        // Ensure UTF-8 before running sync engine
        if (settings.AutoConvertEncodingToUtf8)
        {
            var detected = await encodingConverter.ConvertFileToUtf8InPlaceAsync(track.ExternalFilePath, track.LanguageCode, cancellationToken);
            track.DetectedEncoding = detected;
        }

        var candidateOrder = preference switch
        {
            SyncEnginePreference.Alass => new[] { "alass" },
            SyncEnginePreference.Ffsubsync => new[] { "ffsubsync" },
            _ => new[] { "alass", "ffsubsync" }
        };

        SubtitleSyncResult? lastResult = null;
        foreach (var name in candidateOrder)
        {
            if (!_engineMap.TryGetValue(name, out var engine))
                continue;

            var available = await engine.IsAvailableAsync(cancellationToken);
            if (!available)
            {
                lastResult = new SubtitleSyncResult(false, name, $"Sync engine '{name}' is not installed or not found in PATH.");
                if (preference == SyncEnginePreference.Auto)
                {
                    progress?.Report($"'{name}' not available, trying fallback engine...");
                    continue;
                }
                break;
            }

            lastResult = await engine.SyncAsync(movie.FilePath, track.ExternalFilePath, progress, cancellationToken);
            if (lastResult.Success)
                break;

            if (preference == SyncEnginePreference.Auto)
            {
                progress?.Report($"'{name}' failed ({lastResult.Message}), trying fallback engine...");
            }
        }

        lastResult ??= new SubtitleSyncResult(false, "none", "No configured sync engine could be executed.");

        if (lastResult.Success)
        {
            track.SyncState = SubtitleSyncState.Synced;
            track.LastSyncEngine = lastResult.EngineUsed;
            track.LastSyncMessage = lastResult.Message;
            track.LastSyncedAtUtc = DateTime.UtcNow;
            track.Revision++;
        }
        else
        {
            track.SyncState = SubtitleSyncState.SyncFailed;
            track.LastSyncEngine = lastResult.EngineUsed;
            track.LastSyncMessage = lastResult.Message;
        }

        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("[Sync] Completed track #{TrackId}: Success={Success}, Engine={Engine}, Message='{Msg}'",
            subtitleTrackId, lastResult.Success, lastResult.EngineUsed, lastResult.Message);
        return lastResult;
    }
}
