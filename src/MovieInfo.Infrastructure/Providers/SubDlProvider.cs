using System.Text.Json;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;
using MovieInfo.Core.Utilities;

namespace MovieInfo.Infrastructure.Providers;

public class SubDlProvider(
    IHttpClientFactory httpClientFactory,
    ILogger<SubDlProvider> logger) : ISubtitleProvider
{
    private const string DefaultApiUrl = "https://api.subdl.com/api/v1/subtitles";
    private const string DownloadHost = "https://dl.subdl.com";

    public string ProviderKey => "subdl";
    public string DisplayName => "SubDL";

    public async Task<ProviderTestResult> TestConnectionAsync(
        SubtitleProviderConfig config,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(config.ApiKey))
            return new ProviderTestResult(false, "API Key is required for SubDL.");

        try
        {
            var client = httpClientFactory.CreateClient("subdl");
            var baseUrl = string.IsNullOrWhiteSpace(config.BaseUrlOverride) ? DefaultApiUrl : config.BaseUrlOverride.Trim();
            var url = $"{baseUrl}?api_key={Uri.EscapeDataString(config.ApiKey.Trim())}&imdb_id=tt0133093&languages=EN&type=movie";

            using var resp = await client.GetAsync(url, cancellationToken);
            var body = await resp.Content.ReadAsStringAsync(cancellationToken);

            if (!resp.IsSuccessStatusCode)
                return new ProviderTestResult(false, $"SubDL returned {(int)resp.StatusCode}: {Truncate(body, 120)}");

            using var doc = JsonDocument.Parse(body);
            var status = doc.RootElement.TryGetProperty("status", out var sEl) && sEl.ValueKind == JsonValueKind.True;
            if (!status)
            {
                var err = doc.RootElement.TryGetProperty("error", out var eEl) ? eEl.GetString() : "Invalid API key or response.";
                return new ProviderTestResult(false, $"SubDL rejected request: {err}");
            }

            return new ProviderTestResult(true, "Connected to SubDL API successfully.");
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
        var subDlLang = lang.ToUpperInvariant();
        var baseUrl = string.IsNullOrWhiteSpace(config.BaseUrlOverride) ? DefaultApiUrl : config.BaseUrlOverride.Trim();

        var qs = new List<string>
        {
            $"api_key={Uri.EscapeDataString(config.ApiKey.Trim())}",
            $"languages={Uri.EscapeDataString(subDlLang)}",
            "type=movie",
            "subs_per_page=15"
        };

        if (!string.IsNullOrWhiteSpace(query.ImdbId))
            qs.Add($"imdb_id={Uri.EscapeDataString(query.ImdbId)}");
        else if (query.TmdbId is > 0)
            qs.Add($"tmdb_id={query.TmdbId}");
        else
        {
            qs.Add($"film_name={Uri.EscapeDataString(query.Title)}");
            if (query.Year is > 1880)
                qs.Add($"year={query.Year}");
        }

        try
        {
            var client = httpClientFactory.CreateClient("subdl");
            using var resp = await client.GetAsync($"{baseUrl}?{string.Join('&', qs)}", cancellationToken);
            if (!resp.IsSuccessStatusCode)
                return [];

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            var results = new List<SubtitleSearchResult>();
            if (!doc.RootElement.TryGetProperty("subtitles", out var subs) || subs.ValueKind != JsonValueKind.Array)
                return results;

            foreach (var sub in subs.EnumerateArray())
            {
                var relUrl = sub.TryGetProperty("url", out var urlEl) ? urlEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(relUrl))
                    continue;

                var release = sub.TryGetProperty("release_name", out var rEl) ? rEl.GetString() ?? "SubDL Subtitle" : "SubDL Subtitle";
                var name = sub.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? $"{release}.srt" : $"{release}.srt";
                var hi = sub.TryGetProperty("hi", out var hiEl) && hiEl.ValueKind == JsonValueKind.True;
                var fullDlUrl = relUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? relUrl
                    : $"{DownloadHost}{(relUrl.StartsWith('/') ? "" : "/")}{relUrl}";

                results.Add(new SubtitleSearchResult(
                    ProviderKey,
                    DisplayName,
                    relUrl,
                    lang,
                    release,
                    name,
                    MatchedByHash: false,
                    DownloadCount: 0,
                    Rating: null,
                    HearingImpaired: hi,
                    DownloadUrl: fullDlUrl));
            }

            return results;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "SubDL search failed for '{Title}'", query.Title);
            return [];
        }
    }

    public async Task<byte[]> DownloadAsync(
        SubtitleProviderConfig config,
        SubtitleSearchResult result,
        CancellationToken cancellationToken = default)
    {
        var url = result.DownloadUrl;
        if (string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException("SubDL result did not include a download URL.");

        var client = httpClientFactory.CreateClient("subtitle-download");
        var bytes = await client.GetByteArrayAsync(url, cancellationToken);
        return ZipSubtitleExtractor.ExtractSrtIfZipped(bytes);
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "...";
}
