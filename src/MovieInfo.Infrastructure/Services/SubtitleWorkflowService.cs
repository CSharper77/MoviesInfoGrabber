using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;
using MovieInfo.Core.Utilities;
using MovieInfo.Infrastructure.Data;

namespace MovieInfo.Infrastructure.Services;

public class SubtitleWorkflowService(
    IDbContextFactory<MovieInfoDbContext> dbFactory,
    ISettingsService settingsService,
    IEnumerable<ISubtitleProvider> providers,
    ISubtitleEncodingConverter encodingConverter,
    ILogger<SubtitleWorkflowService> logger) : ISubtitleWorkflowService
{
    private readonly Dictionary<string, ISubtitleProvider> _providerMap =
        providers.ToDictionary(p => p.ProviderKey, StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<SubtitleSearchResult>> SearchProvidersAsync(
        int movieId,
        string languageCode,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var movie = await db.Movies.AsNoTracking().FirstOrDefaultAsync(m => m.Id == movieId, cancellationToken)
                    ?? throw new InvalidOperationException($"Movie #{movieId} not found.");

        var enabledConfigs = (await settingsService.GetSubtitleProvidersAsync(cancellationToken))
            .Where(p => p.Enabled)
            .OrderBy(p => p.Priority)
            .ToList();

        if (enabledConfigs.Count == 0)
            return [];

        var lang = LanguageCodes.NormalizeToIso1(languageCode);
        var query = new SubtitleSearchQuery(
            movie.Id,
            movie.Title,
            movie.Year,
            movie.ImdbId,
            movie.TmdbId,
            movie.OpenSubtitlesHash,
            movie.FileSizeBytes,
            lang);

        logger.LogInformation("[Subtitles] Searching {Count} enabled provider(s) for movie #{MovieId} ('{Title}', lang={Lang}, hash={Hash}, imdb={Imdb})",
            enabledConfigs.Count, movieId, movie.Title, lang, movie.OpenSubtitlesHash ?? "none", movie.ImdbId ?? "none");

        var combined = new List<SubtitleSearchResult>();
        foreach (var cfg in enabledConfigs)
        {
            if (!_providerMap.TryGetValue(cfg.ProviderKey, out var provider))
                continue;

            try
            {
                var found = await provider.SearchAsync(cfg, query, cancellationToken);
                logger.LogInformation("[Subtitles] Provider '{Provider}' returned {Count} candidate(s) for '{Title}' ({Lang})",
                    cfg.DisplayName, found.Count, movie.Title, lang);
                combined.AddRange(found);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Provider '{Provider}' search failed for movie #{MovieId}", cfg.DisplayName, movieId);
            }
        }

        // Preserve hash matches first, then provider priority order, then download count
        var priorityLookup = enabledConfigs.ToDictionary(c => c.ProviderKey, c => c.Priority, StringComparer.OrdinalIgnoreCase);
        return combined
            .OrderByDescending(r => r.MatchedByHash)
            .ThenBy(r => priorityLookup.GetValueOrDefault(r.ProviderKey, 99))
            .ThenByDescending(r => r.DownloadCount)
            .ToList();
    }

    public async Task<MovieSubtitleTrack> DownloadAndAttachSubtitleAsync(
        int movieId,
        SubtitleSearchResult candidate,
        int? replaceSubtitleTrackId = null,
        CancellationToken cancellationToken = default)
    {
        if (!_providerMap.TryGetValue(candidate.ProviderKey, out var provider))
            throw new InvalidOperationException($"Unknown subtitle provider '{candidate.ProviderKey}'.");

        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        var providerConfig = (await settingsService.GetSubtitleProvidersAsync(cancellationToken))
            .FirstOrDefault(p => string.Equals(p.ProviderKey, candidate.ProviderKey, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Provider config '{candidate.ProviderKey}' not found.");

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var movie = await db.Movies
            .Include(m => m.SubtitleTracks)
            .FirstOrDefaultAsync(m => m.Id == movieId, cancellationToken)
            ?? throw new InvalidOperationException($"Movie #{movieId} not found.");

        var rawBytes = await provider.DownloadAsync(providerConfig, candidate, cancellationToken);
        if (rawBytes.Length == 0)
            throw new InvalidOperationException("Downloaded subtitle file was empty.");

        var lang = LanguageCodes.NormalizeToIso1(candidate.LanguageCode);
        string detectedEncoding = "utf-8";
        byte[] finalBytes = rawBytes;

        if (settings.AutoConvertEncodingToUtf8)
        {
            var (utf8Text, detected) = encodingConverter.ConvertToUtf8(rawBytes, lang);
            detectedEncoding = detected;
            finalBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(utf8Text);
        }

        // Determine destination path alongside the movie file
        var movieDir = Path.GetDirectoryName(movie.FilePath)
                       ?? throw new InvalidOperationException("Movie directory could not be resolved.");
        var movieBaseName = Path.GetFileNameWithoutExtension(movie.FilePath);

        MovieSubtitleTrack? trackToUpdate = null;
        if (replaceSubtitleTrackId is > 0)
        {
            trackToUpdate = movie.SubtitleTracks.FirstOrDefault(t =>
                t.Id == replaceSubtitleTrackId.Value && t.SourceType != SubtitleSourceType.Embedded);
        }

        string destPath;
        if (trackToUpdate is not null && !string.IsNullOrWhiteSpace(trackToUpdate.ExternalFilePath))
        {
            destPath = trackToUpdate.ExternalFilePath;
        }
        else
        {
            destPath = Path.Combine(movieDir, $"{movieBaseName}.{lang}.srt");
            var counter = 2;
            while (File.Exists(destPath) &&
                   movie.SubtitleTracks.Any(t => string.Equals(t.ExternalFilePath, destPath, StringComparison.OrdinalIgnoreCase)))
            {
                destPath = Path.Combine(movieDir, $"{movieBaseName}.{lang}.{counter++}.srt");
            }
        }

        await File.WriteAllBytesAsync(destPath, finalBytes, cancellationToken);
        logger.LogInformation("[Subtitles] Saved {Lang} subtitle from '{Provider}' to '{Path}' (detectedEncoding={Enc}, bytes={Bytes})",
            lang, candidate.ProviderDisplayName, destPath, detectedEncoding, finalBytes.Length);

        var isDefault = string.Equals(lang, settings.DefaultSubtitleLanguageCode, StringComparison.OrdinalIgnoreCase) &&
                        !movie.SubtitleTracks.Any(t => t.IsDefault && t.Id != trackToUpdate?.Id);

        if (trackToUpdate is not null)
        {
            trackToUpdate.SourceType = SubtitleSourceType.Downloaded;
            trackToUpdate.LanguageCode = lang;
            trackToUpdate.LanguageName = LanguageCodes.GetDisplayName(lang);
            trackToUpdate.ProviderName = candidate.ProviderDisplayName;
            trackToUpdate.ReleaseName = candidate.ReleaseName;
            trackToUpdate.DetectedEncoding = detectedEncoding;
            trackToUpdate.SyncState = candidate.MatchedByHash ? SubtitleSyncState.Synced : SubtitleSyncState.NeedsSync;
            trackToUpdate.Revision++;
        }
        else
        {
            trackToUpdate = new MovieSubtitleTrack
            {
                MovieId = movie.Id,
                SourceType = SubtitleSourceType.Downloaded,
                ExternalFilePath = destPath,
                Codec = "subrip",
                LanguageCode = lang,
                LanguageName = LanguageCodes.GetDisplayName(lang),
                Title = $"{LanguageCodes.GetDisplayName(lang)} ({candidate.ProviderDisplayName})",
                ProviderName = candidate.ProviderDisplayName,
                ReleaseName = candidate.ReleaseName,
                DetectedEncoding = detectedEncoding,
                IsDefault = isDefault,
                IncludeInMux = true,
                SyncState = candidate.MatchedByHash ? SubtitleSyncState.Synced : SubtitleSyncState.NeedsSync,
                Revision = 1
            };
            movie.SubtitleTracks.Add(trackToUpdate);
        }

        await db.SaveChangesAsync(cancellationToken);
        return trackToUpdate;
    }

    public async Task<int> FetchMissingSubtitlesAsync(
        int movieId,
        IProgress<(int Percent, string Message)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var movie = await db.Movies
            .Include(m => m.SubtitleTracks)
            .AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == movieId, cancellationToken)
            ?? throw new InvalidOperationException($"Movie #{movieId} not found.");

        var requiredLangs = (await settingsService.GetRequiredLanguagesAsync(cancellationToken))
            .Where(l => l.Enabled)
            .Select(l => l.Code)
            .ToList();

        var missing = movie.GetMissingLanguages(requiredLangs);
        if (missing.Count == 0)
        {
            progress?.Report((100, "All required subtitle languages are already present."));
            return 0;
        }

        var enabledProviders = (await settingsService.GetSubtitleProvidersAsync(cancellationToken))
            .Where(p => p.Enabled)
            .OrderBy(p => p.Priority)
            .ToList();

        if (enabledProviders.Count == 0)
        {
            throw new InvalidOperationException("No subtitle providers are enabled. Enable and configure at least one provider in Settings.");
        }

        var downloadedCount = 0;
        for (var i = 0; i < missing.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lang = missing[i];
            var langName = LanguageCodes.GetDisplayName(lang);
            var pct = (int)Math.Round((i / (double)missing.Count) * 90.0);
            progress?.Report((pct, $"Searching {langName} ({lang.ToUpperInvariant()}) subtitles across {enabledProviders.Count} provider(s)..."));

            var candidates = await SearchProvidersAsync(movieId, lang, cancellationToken);
            var best = candidates.FirstOrDefault();
            if (best is null)
            {
                logger.LogInformation("No {Lang} subtitle found for movie '{Title}'", lang, movie.Title);
                continue;
            }

            try
            {
                progress?.Report((pct + 5, $"Downloading {langName} from {best.ProviderDisplayName}..."));
                await DownloadAndAttachSubtitleAsync(movieId, best, null, cancellationToken);
                downloadedCount++;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to download {Lang} subtitle from {Provider} for '{Title}'", lang, best.ProviderDisplayName, movie.Title);
            }
        }

        progress?.Report((100, $"Downloaded {downloadedCount} of {missing.Count} missing subtitle track(s)."));
        return downloadedCount;
    }
}
