using System.Text;
using Microsoft.EntityFrameworkCore;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;
using MovieInfo.Core.Utilities;
using MovieInfo.Infrastructure.Data;
using MovieInfo.Infrastructure.Services;

namespace MovieInfo.Web.Services;

public class MovieQueryService(
    IDbContextFactory<MovieInfoDbContext> dbFactory,
    ISettingsService settingsService,
    ITmdbClient tmdbClient,
    AppDataPaths dataPaths)
{
    public async Task<(List<Movie> Movies, DashboardSummary Summary, List<RequiredLanguage> RequiredLanguages)> GetDashboardDataAsync(
        string? search,
        MovieFilterType filter,
        MovieSortOption sort,
        CancellationToken ct = default)
    {
        var reqLanguages = (await settingsService.GetRequiredLanguagesAsync(ct))
            .Where(l => l.Enabled)
            .OrderBy(l => l.SortOrder)
            .ToList();
        var reqCodes = reqLanguages.Select(l => l.Code).ToList();

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var all = await db.Movies
            .AsNoTracking()
            .AsSplitQuery()
            .Include(m => m.AudioTracks)
            .Include(m => m.SubtitleTracks)
            .ToListAsync(ct);

        var summary = new DashboardSummary(
            TotalMovies: all.Count,
            CompleteCount: all.Count(m => m.IsComplete(reqCodes)),
            MissingSubtitlesCount: all.Count(m => m.GetMissingLanguages(reqCodes).Count > 0),
            MissingPostersCount: all.Count(m => !m.HasAnyPoster),
            NeedsMuxingCount: all.Count(m => m.NeedsMuxing(reqCodes)));

        IEnumerable<Movie> filtered = all;

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            filtered = filtered.Where(m =>
                m.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                m.FileName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                (m.Year?.ToString().Contains(term, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (!string.IsNullOrWhiteSpace(m.VideoCodec) &&
                 (m.VideoCodec.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                  FormatHelper.FormatVideoCodec(m.VideoCodec).Contains(term, StringComparison.OrdinalIgnoreCase))) ||
                (!string.IsNullOrWhiteSpace(m.ResolutionLabel) &&
                 m.ResolutionLabel.Contains(term, StringComparison.OrdinalIgnoreCase)));
        }

        filtered = filter switch
        {
            MovieFilterType.MissingSubtitles => filtered.Where(m => m.GetMissingLanguages(reqCodes).Count > 0),
            MovieFilterType.MissingPoster => filtered.Where(m => !m.HasAnyPoster),
            MovieFilterType.NeedsMuxing => filtered.Where(m => m.NeedsMuxing(reqCodes)),
            MovieFilterType.Complete => filtered.Where(m => m.IsComplete(reqCodes)),
            _ => filtered
        };

        filtered = sort switch
        {
            MovieSortOption.RecentlyAdded => filtered.OrderByDescending(m => m.AddedAtUtc).ThenByDescending(m => m.Id),
            MovieSortOption.TitleDesc => filtered.OrderByDescending(m => m.Title, StringComparer.OrdinalIgnoreCase),
            MovieSortOption.YearDesc => filtered.OrderByDescending(m => m.Year ?? 0).ThenBy(m => m.Title, StringComparer.OrdinalIgnoreCase),
            MovieSortOption.YearAsc => filtered.OrderBy(m => m.Year ?? 9999).ThenBy(m => m.Title, StringComparer.OrdinalIgnoreCase),
            MovieSortOption.FileSizeDesc => filtered.OrderByDescending(m => m.FileSizeBytes),
            _ => filtered.OrderBy(m => m.Title, StringComparer.OrdinalIgnoreCase)
        };

        return (filtered.ToList(), summary, reqLanguages);
    }

    public async Task<Movie?> GetMovieDetailAsync(int movieId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Movies
            .AsNoTracking()
            .AsSplitQuery()
            .Include(m => m.VideoTracks.OrderBy(v => v.StreamIndex))
            .Include(m => m.AudioTracks.OrderBy(a => a.StreamIndex))
            .Include(m => m.SubtitleTracks.OrderBy(s => s.SourceType).ThenBy(s => s.LanguageCode).ThenBy(s => s.Id))
            .FirstOrDefaultAsync(m => m.Id == movieId, ct);
    }

    public async Task UpdateSubtitleTrackSelectionAsync(int subtitleTrackId, bool includeInMux, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var track = await db.MovieSubtitleTracks.FirstOrDefaultAsync(t => t.Id == subtitleTrackId, ct);
        if (track is null) return;

        track.IncludeInMux = includeInMux;
        await db.SaveChangesAsync(ct);
    }

    public async Task SetDefaultSubtitleTrackAsync(int movieId, int subtitleTrackId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var tracks = await db.MovieSubtitleTracks.Where(t => t.MovieId == movieId).ToListAsync(ct);
        foreach (var t in tracks)
        {
            t.IsDefault = t.Id == subtitleTrackId;
            if (t.IsDefault)
                t.IncludeInMux = true;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task UpdateSubtitleLanguageAsync(int subtitleTrackId, string languageCode, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var track = await db.MovieSubtitleTracks.FirstOrDefaultAsync(t => t.Id == subtitleTrackId, ct);
        if (track is null) return;

        var iso1 = LanguageCodes.NormalizeToIso1(languageCode);
        track.LanguageCode = iso1;
        track.LanguageName = LanguageCodes.GetDisplayName(iso1);
        await db.SaveChangesAsync(ct);
    }

    public async Task ApplyManualSubtitleOffsetAsync(int subtitleTrackId, int offsetMilliseconds, CancellationToken ct = default)
    {
        if (offsetMilliseconds == 0) return;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var track = await db.MovieSubtitleTracks.FirstOrDefaultAsync(t => t.Id == subtitleTrackId, ct);
        if (track is null || track.SourceType == SubtitleSourceType.Embedded || string.IsNullOrWhiteSpace(track.ExternalFilePath))
            return;

        if (!File.Exists(track.ExternalFilePath))
            return;

        var content = await File.ReadAllTextAsync(track.ExternalFilePath, Encoding.UTF8, ct);
        var shifted = SrtToVttConverter.ShiftSrtTimestamps(content, offsetMilliseconds);
        await File.WriteAllTextAsync(track.ExternalFilePath, shifted, new UTF8Encoding(false), ct);

        track.SyncState = SubtitleSyncState.Synced;
        track.LastSyncEngine = "manual";
        track.LastSyncMessage = $"Shifted manually by {(offsetMilliseconds > 0 ? "+" : "")}{offsetMilliseconds} ms";
        track.LastSyncedAtUtc = DateTime.UtcNow;
        track.Revision++;
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteExternalSubtitleAsync(int subtitleTrackId, bool deleteFileFromDisk, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var track = await db.MovieSubtitleTracks.FirstOrDefaultAsync(t => t.Id == subtitleTrackId, ct);
        if (track is null || track.SourceType == SubtitleSourceType.Embedded)
            return;

        if (deleteFileFromDisk && !string.IsNullOrWhiteSpace(track.ExternalFilePath) && File.Exists(track.ExternalFilePath))
        {
            File.Delete(track.ExternalFilePath);
        }

        db.MovieSubtitleTracks.Remove(track);
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> OverrideMoviePosterFromTmdbAsync(
        int movieId,
        TmdbMovieMatch movieMatch,
        string posterRemotePath,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var movie = await db.Movies.FirstOrDefaultAsync(m => m.Id == movieId, ct);
        if (movie is null) return false;

        var destPath = dataPaths.GetTmdbPosterPath(movieId, ".jpg");
        var saved = await tmdbClient.DownloadPosterAsync(posterRemotePath, destPath, ct);
        if (saved is null) return false;

        movie.TmdbId = movieMatch.TmdbId;
        if (!string.IsNullOrWhiteSpace(movieMatch.ImdbId))
            movie.ImdbId = movieMatch.ImdbId;
        if (!string.IsNullOrWhiteSpace(movieMatch.Overview))
            movie.Overview = movieMatch.Overview;
        if (movieMatch.Rating > 0)
            movie.Rating = Math.Round(movieMatch.Rating, 1);

        movie.TmdbPosterRemotePath = posterRemotePath;
        movie.TmdbPosterCachePath = saved;
        movie.PosterUpdatedAtUtc = DateTime.UtcNow;

        // If user explicitly overrides poster, make TMDB cached poster active (and ready to embed on next mux)
        movie.EmbeddedPosterCachePath = null;
        movie.PosterStatus = PosterStatus.TmdbCached;

        await db.SaveChangesAsync(ct);
        return true;
    }
}
