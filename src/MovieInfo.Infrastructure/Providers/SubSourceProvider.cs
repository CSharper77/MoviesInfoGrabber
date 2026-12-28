using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;
using MovieInfo.Core.Utilities;

namespace MovieInfo.Infrastructure.Providers;

public class SubSourceProvider(
    IHttpClientFactory httpClientFactory,
    ILogger<SubSourceProvider> logger) : ISubtitleProvider
{
    private const string DefaultBaseUrl = "https://api.subsource.net/api/v1/";

    public string ProviderKey => "subsource";
    public string DisplayName => "SubSource.net";

    private HttpClient CreateClient(SubtitleProviderConfig config)
    {
        var client = httpClientFactory.CreateClient("subsource");
        var baseUrl = string.IsNullOrWhiteSpace(config.BaseUrlOverride)
            ? DefaultBaseUrl
            : config.BaseUrlOverride.TrimEnd('/') + "/";
        client.BaseAddress = new Uri(baseUrl);
        client.DefaultRequestHeaders.Clear();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.Add("User-Agent", "MovieInfo/1.0");
        if (!string.IsNullOrWhiteSpace(config.ApiKey))
        {
            client.DefaultRequestHeaders.Add("X-API-Key", config.ApiKey.Trim());
        }
        return client;
    }

    public async Task<ProviderTestResult> TestConnectionAsync(
        SubtitleProviderConfig config,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(config.ApiKey))
            return new ProviderTestResult(false, "API Key is required for SubSource.net.");

        try
        {
            using var client = CreateClient(config);
            using var resp = await client.GetAsync("movies/search?searchType=imdb&imdb=tt0133093", cancellationToken);
            var body = await resp.Content.ReadAsStringAsync(cancellationToken);

            if (resp.IsSuccessStatusCode)
            {
                return new ProviderTestResult(true, "Connected to SubSource.net API successfully.");
            }

            return new ProviderTestResult(false, $"SubSource returned {(int)resp.StatusCode}: {Truncate(body, 140)}");
        }
        catch (Exception ex)
        {
            return new ProviderTestResult(false, $"Connection error: {ex.Message}");
        }
    }

    public async Task<IReadOnlyList<SubtitleSearchResult>> SearchAsync(
        SubtitleProviderConfig config,
        SubtitleSearchQuery query,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(config.ApiKey))
            return [];

        var lang = LanguageCodes.NormalizeToIso1(query.LanguageCode);
        var langName = LanguageCodes.GetDisplayName(lang).ToLowerInvariant();

        try
        {
            using var client = CreateClient(config);

            // Step 1: Locate movieId on SubSource (prefer IMDb ID, fallback to text search)
            var searchUrl = !string.IsNullOrWhiteSpace(query.ImdbId)
                ? $"movies/search?searchType=imdb&imdb={Uri.EscapeDataString(query.ImdbId)}"
                : $"movies/search?searchType=text&q={Uri.EscapeDataString(query.Title)}" + (query.Year is > 1880 ? $"&year={query.Year}" : "");

            using var movieResp = await client.GetAsync(searchUrl, cancellationToken);
            if (!movieResp.IsSuccessStatusCode)
                return [];

            await using var movieStream = await movieResp.Content.ReadAsStreamAsync(cancellationToken);
            using var movieDoc = await JsonDocument.ParseAsync(movieStream, cancellationToken: cancellationToken);

            string? subSourceMovieId = null;
            if (movieDoc.RootElement.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in dataEl.EnumerateArray())
                {
                    if (item.TryGetProperty("movieId", out var idEl))
                    {
                        subSourceMovieId = idEl.ToString();
                        break;
                    }
                    if (item.TryGetProperty("id", out var altIdEl))
                    {
                        subSourceMovieId = altIdEl.ToString();
                        break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(subSourceMovieId))
                return [];

            // Step 2: Fetch subtitles for that movieId & language
            var subUrl = $"subtitles?movieId={Uri.EscapeDataString(subSourceMovieId)}&language={Uri.EscapeDataString(langName)}&limit=15";
            using var subResp = await client.GetAsync(subUrl, cancellationToken);
            if (!subResp.IsSuccessStatusCode)
                return [];

            await using var subStream = await subResp.Content.ReadAsStreamAsync(cancellationToken);
            using var subDoc = await JsonDocument.ParseAsync(subStream, cancellationToken: cancellationToken);

            var results = new List<SubtitleSearchResult>();
            if (!subDoc.RootElement.TryGetProperty("data", out var subsArr) || subsArr.ValueKind != JsonValueKind.Array)
                return results;

            foreach (var s in subsArr.EnumerateArray())
            {
                var subId = s.TryGetProperty("subtitleId", out var sidEl) ? sidEl.ToString()
                    : s.TryGetProperty("id", out var altEl) ? altEl.ToString()
                    : null;

                if (string.IsNullOrWhiteSpace(subId))
                    continue;

                var release = s.TryGetProperty("releaseInfo", out var relEl) && relEl.ValueKind == JsonValueKind.Array && relEl.GetArrayLength() > 0
                    ? relEl[0].GetString() ?? $"SubSource-{subId}"
                    : s.TryGetProperty("releaseName", out var rnEl) ? rnEl.GetString() ?? $"SubSource-{subId}" : $"SubSource-{subId}";

                var downloads = s.TryGetProperty("downloads", out var dlEl) && dlEl.ValueKind == JsonValueKind.Number
                    ? dlEl.GetInt32()
                    : 0;

                var hi = s.TryGetProperty("hearingImpaired", out var hiEl) && hiEl.ValueKind == JsonValueKind.True;

                results.Add(new SubtitleSearchResult(
                    ProviderKey,
                    DisplayName,
                    subId,
                    lang,
                    release,
                    $"{release}.srt",
                    MatchedByHash: false,
                    DownloadCount: downloads,
                    Rating: null,
                    HearingImpaired: hi));
            }

            return results.OrderByDescending(r => r.DownloadCount).ToList();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "SubSource search failed for '{Title}'", query.Title);
            return [];
        }
    }

    public async Task<byte[]> DownloadAsync(
        SubtitleProviderConfig config,
        SubtitleSearchResult result,
        CancellationToken cancellationToken = default)
    {
        using var client = CreateClient(config);
        using var resp = await client.GetAsync($"subtitles/{Uri.EscapeDataString(result.ExternalId)}/download", cancellationToken);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"SubSource download failed ({(int)resp.StatusCode}): {Truncate(err, 140)}");
        }

        var bytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken);
        return ZipSubtitleExtractor.ExtractSrtIfZipped(bytes);
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "...";
}
