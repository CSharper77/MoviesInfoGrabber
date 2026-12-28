using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;

namespace MovieInfo.Infrastructure.Clients;

public class TmdbClient(
    IHttpClientFactory httpClientFactory,
    ILogger<TmdbClient> logger) : ITmdbClient
{
    private const string ApiBase = "https://api.themoviedb.org/3/";
    private const string ImageBasePreview = "https://image.tmdb.org/t/p/w342";
    private const string ImageBaseFull = "https://image.tmdb.org/t/p/w780";

    private HttpClient CreateAuthorizedClient(string token)
    {
        var client = httpClientFactory.CreateClient("tmdb");
        client.BaseAddress = new Uri(ApiBase);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        client.DefaultRequestHeaders.Accept.Clear();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    public async Task<ProviderTestResult> TestConnectionAsync(string readAccessToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(readAccessToken))
            return new ProviderTestResult(false, "Please enter a TMDB v3 Read Access Token.");

        try
        {
            using var client = CreateAuthorizedClient(readAccessToken);
            using var response = await client.GetAsync("authentication", cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return new ProviderTestResult(true, "Connected to TMDB API successfully.");
            }

            return new ProviderTestResult(false, $"TMDB returned {(int)response.StatusCode} {response.ReasonPhrase}: {Truncate(body, 140)}");
        }
        catch (Exception ex)
        {
            return new ProviderTestResult(false, $"Connection error: {ex.Message}");
        }
    }

    public async Task<IReadOnlyList<TmdbMovieMatch>> SearchMoviesAsync(
        string readAccessToken,
        string query,
        int? year = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(readAccessToken) || string.IsNullOrWhiteSpace(query))
            return [];

        try
        {
            using var client = CreateAuthorizedClient(readAccessToken);
            var url = $"search/movie?query={Uri.EscapeDataString(query.Trim())}&include_adult=false";
            if (year is > 1880)
                url += $"&year={year}";

            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return [];

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            var list = new List<TmdbMovieMatch>();
            if (doc.RootElement.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in results.EnumerateArray().Take(12))
                {
                    var id = item.GetProperty("id").GetInt32();
                    var title = item.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                    var overview = item.TryGetProperty("overview", out var oEl) ? oEl.GetString() : null;
                    var posterPath = item.TryGetProperty("poster_path", out var pEl) && pEl.ValueKind == JsonValueKind.String
                        ? pEl.GetString()
                        : null;
                    var rating = item.TryGetProperty("vote_average", out var rEl) && rEl.ValueKind == JsonValueKind.Number
                        ? rEl.GetDouble()
                        : 0.0;

                    int? releaseYear = null;
                    if (item.TryGetProperty("release_date", out var dEl) && dEl.ValueKind == JsonValueKind.String)
                    {
                        var dateStr = dEl.GetString();
                        if (!string.IsNullOrWhiteSpace(dateStr) && dateStr.Length >= 4 && int.TryParse(dateStr[..4], out var y))
                            releaseYear = y;
                    }

                    list.Add(new TmdbMovieMatch(id, title, releaseYear, overview, posterPath, rating));
                }
            }

            return list;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "TMDB search failed for query '{Query}'", query);
            return [];
        }
    }

    public async Task<TmdbMovieMatch?> GetMovieDetailsAsync(
        string readAccessToken,
        int tmdbId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(readAccessToken) || tmdbId <= 0)
            return null;

        try
        {
            using var client = CreateAuthorizedClient(readAccessToken);
            using var response = await client.GetAsync($"movie/{tmdbId}?append_to_response=external_ids", cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = doc.RootElement;

            var title = root.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
            var overview = root.TryGetProperty("overview", out var oEl) ? oEl.GetString() : null;
            var posterPath = root.TryGetProperty("poster_path", out var pEl) && pEl.ValueKind == JsonValueKind.String
                ? pEl.GetString()
                : null;
            var rating = root.TryGetProperty("vote_average", out var rEl) && rEl.ValueKind == JsonValueKind.Number
                ? rEl.GetDouble()
                : 0.0;

            int? releaseYear = null;
            if (root.TryGetProperty("release_date", out var dEl) && dEl.ValueKind == JsonValueKind.String)
            {
                var dateStr = dEl.GetString();
                if (!string.IsNullOrWhiteSpace(dateStr) && dateStr.Length >= 4 && int.TryParse(dateStr[..4], out var y))
                    releaseYear = y;
            }

            string? imdbId = null;
            if (root.TryGetProperty("imdb_id", out var imEl) && imEl.ValueKind == JsonValueKind.String)
                imdbId = imEl.GetString();

            if (string.IsNullOrWhiteSpace(imdbId) &&
                root.TryGetProperty("external_ids", out var extEl) &&
                extEl.TryGetProperty("imdb_id", out var extImdbEl) &&
                extImdbEl.ValueKind == JsonValueKind.String)
            {
                imdbId = extImdbEl.GetString();
            }

            return new TmdbMovieMatch(tmdbId, title, releaseYear, overview, posterPath, rating, imdbId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "TMDB details lookup failed for movie {TmdbId}", tmdbId);
            return null;
        }
    }

    public async Task<IReadOnlyList<TmdbPosterOption>> GetMoviePostersAsync(
        string readAccessToken,
        int tmdbId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(readAccessToken) || tmdbId <= 0)
            return [];

        try
        {
            using var client = CreateAuthorizedClient(readAccessToken);
            using var response = await client.GetAsync($"movie/{tmdbId}/images", cancellationToken);
            if (!response.IsSuccessStatusCode)
                return [];

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            var posters = new List<TmdbPosterOption>();
            if (doc.RootElement.TryGetProperty("posters", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in arr.EnumerateArray())
                {
                    var fp = p.TryGetProperty("file_path", out var fpEl) ? fpEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(fp))
                        continue;

                    var width = p.TryGetProperty("width", out var wEl) ? wEl.GetInt32() : 0;
                    var height = p.TryGetProperty("height", out var hEl) ? hEl.GetInt32() : 0;
                    var lang = p.TryGetProperty("iso_639_1", out var lEl) && lEl.ValueKind == JsonValueKind.String
                        ? lEl.GetString()
                        : null;
                    var vote = p.TryGetProperty("vote_average", out var vEl) && vEl.ValueKind == JsonValueKind.Number
                        ? vEl.GetDouble()
                        : 0;

                    posters.Add(new TmdbPosterOption(
                        fp,
                        $"{ImageBasePreview}{fp}",
                        $"{ImageBaseFull}{fp}",
                        width,
                        height,
                        lang,
                        vote));
                }
            }

            return posters
                .OrderByDescending(p => string.Equals(p.Language, "en", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(p => p.Language is null)
                .ThenByDescending(p => p.VoteAverage)
                .Take(24)
                .ToList();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "TMDB poster images lookup failed for {TmdbId}", tmdbId);
            return [];
        }
    }

    public async Task<string?> DownloadPosterAsync(
        string posterRemotePath,
        string destinationFilePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(posterRemotePath))
            return null;

        try
        {
            var url = posterRemotePath.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? posterRemotePath
                : $"{ImageBaseFull}{posterRemotePath}";

            var client = httpClientFactory.CreateClient("tmdb-images");
            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;

            Directory.CreateDirectory(Path.GetDirectoryName(destinationFilePath)!);
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            if (bytes.Length == 0)
                return null;

            await File.WriteAllBytesAsync(destinationFilePath, bytes, cancellationToken);
            return destinationFilePath;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to download TMDB poster '{RemotePath}'", posterRemotePath);
            return null;
        }
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "...";
}
