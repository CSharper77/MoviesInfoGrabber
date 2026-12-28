using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;
using MovieInfo.Core.Utilities;

namespace MovieInfo.Infrastructure.Providers;

public class OpenSubtitlesProvider(
    IHttpClientFactory httpClientFactory,
    ILogger<OpenSubtitlesProvider> logger) : ISubtitleProvider
{
    private const string DefaultBaseUrl = "https://api.opensubtitles.com/api/v1/";
    private const string UserAgentValue = "MovieInfo v1.0";

    public string ProviderKey => "opensubtitles";
    public string DisplayName => "OpenSubtitles.com";

    private HttpClient CreateClient(SubtitleProviderConfig config, string? jwtToken = null)
    {
        var client = httpClientFactory.CreateClient("opensubtitles");
        var baseUrl = string.IsNullOrWhiteSpace(config.BaseUrlOverride)
            ? DefaultBaseUrl
            : config.BaseUrlOverride.TrimEnd('/') + "/";
        client.BaseAddress = new Uri(baseUrl);
        client.DefaultRequestHeaders.Clear();
        client.DefaultRequestHeaders.Add("Api-Key", config.ApiKey.Trim());
        client.DefaultRequestHeaders.Add("User-Agent", UserAgentValue);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(jwtToken))
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwtToken);
        }

        return client;
    }

    private async Task<(string? Token, string? QuotaSummary, string? Error)> TryLoginAsync(
        SubtitleProviderConfig config,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(config.Username) || string.IsNullOrWhiteSpace(config.Password))
            return (null, null, null);

        try
        {
            using var client = CreateClient(config);
            using var response = await client.PostAsJsonAsync("login", new
            {
                username = config.Username,
                password = config.Password
            }, cancellationToken);

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return (null, null, $"Login failed ({(int)response.StatusCode}): {Truncate(body, 120)}");
            }

            using var doc = JsonDocument.Parse(body);
            var token = doc.RootElement.TryGetProperty("token", out var tokEl) ? tokEl.GetString() : null;
            string? quota = null;
            if (doc.RootElement.TryGetProperty("user", out var userEl))
            {
                var allowed = userEl.TryGetProperty("allowed_downloads", out var aEl) ? aEl.GetInt32() : (int?)null;
                var level = userEl.TryGetProperty("level", out var lEl) ? lEl.GetString() : null;
                if (allowed is not null)
                    quota = $"Tier: {level ?? "Standard"} · Allowed downloads/day: {allowed}";
            }

            return (token, quota, null);
        }
        catch (Exception ex)
        {
            return (null, null, $"Login error: {ex.Message}");
        }
    }

    public async Task<ProviderTestResult> TestConnectionAsync(
        SubtitleProviderConfig config,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(config.ApiKey))
            return new ProviderTestResult(false, "API Key is required for OpenSubtitles.com.");

        try
        {
            string? token = null;
            string? quota = null;
            if (!string.IsNullOrWhiteSpace(config.Username) && !string.IsNullOrWhiteSpace(config.Password))
            {
                var login = await TryLoginAsync(config, cancellationToken);
                if (login.Error is not null)
                    return new ProviderTestResult(false, login.Error);

                token = login.Token;
                quota = login.QuotaSummary;
            }

            using var client = CreateClient(config, token);
            if (!string.IsNullOrWhiteSpace(token))
            {
                using var userResp = await client.GetAsync("infos/user", cancellationToken);
                if (userResp.IsSuccessStatusCode)
                {
                    var json = await userResp.Content.ReadAsStringAsync(cancellationToken);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("data", out var data))
                    {
                        var remaining = data.TryGetProperty("remaining_downloads", out var rEl) ? rEl.GetInt32() : (int?)null;
                        var allowed = data.TryGetProperty("allowed_downloads", out var aEl) ? aEl.GetInt32() : (int?)null;
                        if (remaining is not null && allowed is not null)
                            quota = $"Remaining today: {remaining}/{allowed}";
                    }
                    return new ProviderTestResult(true, "Connected & authenticated with OpenSubtitles.com.", quota);
                }
            }

            using var searchResp = await client.GetAsync("subtitles?imdb_id=0133093&languages=en", cancellationToken);
            if (searchResp.IsSuccessStatusCode)
            {
                return new ProviderTestResult(true, "API key verified with OpenSubtitles.com (anonymous mode).", quota ?? "Add account credentials for full daily download quota");
            }

            var errBody = await searchResp.Content.ReadAsStringAsync(cancellationToken);
            return new ProviderTestResult(false, $"OpenSubtitles returned {(int)searchResp.StatusCode}: {Truncate(errBody, 140)}");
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
        var results = new List<SubtitleSearchResult>();
        using var client = CreateClient(config);

        // 1. Try file hash match first
        if (!string.IsNullOrWhiteSpace(query.MovieHash))
        {
            var hashUrl = $"subtitles?moviehash={Uri.EscapeDataString(query.MovieHash)}&languages={Uri.EscapeDataString(lang)}&order_by=download_count&order_direction=desc";
            var hashItems = await QueryEndpointAsync(client, hashUrl, lang, isHashSearch: true, cancellationToken);
            results.AddRange(hashItems);
        }

        // 2. Try IMDb ID + language
        if (!string.IsNullOrWhiteSpace(query.ImdbId))
        {
            var numericImdb = query.ImdbId.TrimStart('t', 'T');
            var imdbUrl = $"subtitles?imdb_id={Uri.EscapeDataString(numericImdb)}&languages={Uri.EscapeDataString(lang)}&order_by=download_count&order_direction=desc";
            var imdbItems = await QueryEndpointAsync(client, imdbUrl, lang, isHashSearch: false, cancellationToken);
            MergeUnique(results, imdbItems);
        }
        else if (query.TmdbId is > 0)
        {
            var tmdbUrl = $"subtitles?tmdb_id={query.TmdbId}&languages={Uri.EscapeDataString(lang)}&order_by=download_count&order_direction=desc";
            var tmdbItems = await QueryEndpointAsync(client, tmdbUrl, lang, isHashSearch: false, cancellationToken);
            MergeUnique(results, tmdbItems);
        }

        // 3. Fallback to Title + Year query if no matches yet
        if (results.Count == 0 && !string.IsNullOrWhiteSpace(query.Title))
        {
            var qUrl = $"subtitles?query={Uri.EscapeDataString(query.Title)}&languages={Uri.EscapeDataString(lang)}&type=movie&order_by=download_count&order_direction=desc";
            if (query.Year is > 1880)
                qUrl += $"&year={query.Year}";
            var titleItems = await QueryEndpointAsync(client, qUrl, lang, isHashSearch: false, cancellationToken);
            MergeUnique(results, titleItems);
        }

        return results
            .OrderByDescending(r => r.MatchedByHash)
            .ThenByDescending(r => r.DownloadCount)
            .Take(15)
            .ToList();
    }

    private async Task<List<SubtitleSearchResult>> QueryEndpointAsync(
        HttpClient client,
        string relativeUrl,
        string lang,
        bool isHashSearch,
        CancellationToken cancellationToken)
    {
        var list = new List<SubtitleSearchResult>();
        try
        {
            using var resp = await client.GetAsync(relativeUrl, cancellationToken);
            if (!resp.IsSuccessStatusCode)
                return list;

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var item in data.EnumerateArray())
            {
                if (!item.TryGetProperty("attributes", out var attr))
                    continue;

                if (!attr.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array || files.GetArrayLength() == 0)
                    continue;

                var firstFile = files[0];
                if (!firstFile.TryGetProperty("file_id", out var fileIdEl))
                    continue;

                var fileId = fileIdEl.ToString();
                var fileName = firstFile.TryGetProperty("file_name", out var fnEl) ? fnEl.GetString() ?? $"{fileId}.srt" : $"{fileId}.srt";
                var release = attr.TryGetProperty("release", out var relEl) ? relEl.GetString() ?? fileName : fileName;
                var downloads = attr.TryGetProperty("download_count", out var dlEl) && dlEl.ValueKind == JsonValueKind.Number ? dlEl.GetInt32() : 0;
                var rating = attr.TryGetProperty("ratings", out var rtEl) && rtEl.ValueKind == JsonValueKind.Number ? rtEl.GetDouble() : (double?)null;
                var hi = attr.TryGetProperty("hearing_impaired", out var hiEl) && hiEl.ValueKind == JsonValueKind.True;
                var hashMatched = isHashSearch || (attr.TryGetProperty("moviehash_match", out var hmEl) && hmEl.ValueKind == JsonValueKind.True);

                list.Add(new SubtitleSearchResult(
                    ProviderKey,
                    DisplayName,
                    fileId,
                    lang,
                    release,
                    fileName,
                    hashMatched,
                    downloads,
                    rating,
                    hi));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "OpenSubtitles search error for {Url}", relativeUrl);
        }

        return list;
    }

    public async Task<byte[]> DownloadAsync(
        SubtitleProviderConfig config,
        SubtitleSearchResult result,
        CancellationToken cancellationToken = default)
    {
        if (!int.TryParse(result.ExternalId, out var fileId))
            throw new InvalidOperationException($"Invalid OpenSubtitles file_id '{result.ExternalId}'.");

        var login = await TryLoginAsync(config, cancellationToken);
        using var client = CreateClient(config, login.Token);

        using var postResp = await client.PostAsJsonAsync("download", new { file_id = fileId }, cancellationToken);
        var body = await postResp.Content.ReadAsStringAsync(cancellationToken);
        if (!postResp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"OpenSubtitles download request failed ({(int)postResp.StatusCode}): {Truncate(body, 180)}");
        }

        using var doc = JsonDocument.Parse(body);
        var link = doc.RootElement.TryGetProperty("link", out var linkEl) ? linkEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(link))
            throw new InvalidOperationException("OpenSubtitles did not return a download link.");

        var dlClient = httpClientFactory.CreateClient("subtitle-download");
        var bytes = await dlClient.GetByteArrayAsync(link, cancellationToken);
        return ZipSubtitleExtractor.ExtractSrtIfZipped(bytes);
    }

    private static void MergeUnique(List<SubtitleSearchResult> target, List<SubtitleSearchResult> additions)
    {
        var seen = target.Select(t => t.ExternalId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in additions)
        {
            if (seen.Add(item.ExternalId))
                target.Add(item);
        }
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "...";
}
