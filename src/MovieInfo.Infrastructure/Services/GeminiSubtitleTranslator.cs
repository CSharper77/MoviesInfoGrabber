using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;
using MovieInfo.Core.Utilities;
using MovieInfo.Infrastructure.Data;

namespace MovieInfo.Infrastructure.Services;

public partial class GeminiSubtitleTranslator(
    IDbContextFactory<MovieInfoDbContext> dbFactory,
    ISettingsService settingsService,
    IMediaInspector mediaInspector,
    ISubtitleEncodingConverter encodingConverter,
    IHttpClientFactory httpClientFactory,
    ILogger<GeminiSubtitleTranslator> logger)
{
    private const string GeminiApiBase = "https://generativelanguage.googleapis.com/v1beta/models";
    private const int BatchSize = 120;
    private const int MaxParallelBatches = 4;
    private const int ContextWindowSize = 3;
    private const int MaxTransientRetriesPerModel = 2;

    private static readonly string[] ExcludedModelKeywords =
    [
        "embedding", "imagen", "veo", "tts", "audio", "image", "live",
        "robotics", "computer-use", "deep-research", "aqa", "bisection", "learnlm", "nano"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [GeneratedRegex(@"\bmodel:\s*(?<m>[a-zA-Z0-9][a-zA-Z0-9._-]*)", RegexOptions.IgnoreCase)]
    private static partial Regex RoutedModelInErrorRegex();

    [GeneratedRegex(@"retry in\s+(?:(?<h>\d+)h)?(?:(?<m>\d+)m)?(?:(?<s>\d+(?:\.\d+)?)s)?", RegexOptions.IgnoreCase)]
    private static partial Regex RetryInDurationRegex();

    public async Task<ProviderTestResult> TestConnectionAsync(
        string apiKey,
        string model,
        CancellationToken cancellationToken = default)
    {
        var trimmedKey = (apiKey ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedKey))
            return new ProviderTestResult(false, "Please enter a Google Gemini API Key first.");

        var normalizedModel = NormalizeModelId(model);
        using var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(20);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{GeminiApiBase}/{Uri.EscapeDataString(normalizedModel)}");
            req.Headers.Add("x-goog-api-key", trimmedKey);

            using var resp = await client.SendAsync(req, cancellationToken);
            var body = await resp.Content.ReadAsStringAsync(cancellationToken);

            var discovered = await TryDiscoverTranslationModelsAsync(client, trimmedKey, cancellationToken);

            if (resp.IsSuccessStatusCode)
            {
                var displayName = normalizedModel;
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("displayName", out var dn) && dn.ValueKind == JsonValueKind.String)
                        displayName = dn.GetString() ?? normalizedModel;
                }
                catch { }

                var backups = discovered?
                    .Where(m => !m.Equals(normalizedModel, StringComparison.OrdinalIgnoreCase))
                    .Take(5)
                    .ToList();
                var backupHint = backups is { Count: > 0 }
                    ? $" Auto-failover backups detected: {string.Join(", ", backups)}."
                    : string.Empty;

                return new ProviderTestResult(
                    true,
                    $"Connected to Google Gemini API! Model '{displayName}' ({normalizedModel}) is ready.{backupHint}");
            }

            if (resp.StatusCode == HttpStatusCode.NotFound && discovered is { Count: > 0 })
            {
                return new ProviderTestResult(
                    false,
                    $"API key is valid, but model '{normalizedModel}' was not found. Available translation models on your key: {string.Join(", ", discovered.Take(6))}.");
            }

            var errMsg = ExtractGeminiErrorMessage(body) ?? $"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})";
            return new ProviderTestResult(false, $"Gemini API connection failed: {errMsg}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "[Gemini] TestConnectionAsync failed for model '{Model}'", normalizedModel);
            return new ProviderTestResult(false, $"Connection error: {ex.Message}");
        }
    }

    public async Task<AiTranslateResult> TranslateSubtitleTrackAsync(
        AiTranslateRequest request,
        IProgress<(int Percent, string Message)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        var apiKey = (settings.GeminiApiKey ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new AiTranslateResult(
                false, null, 0,
                "Gemini API key is not configured. Add your Gemini API key in Settings -> AI Subtitles first.");
        }

        var primaryModel = NormalizeModelId(settings.GeminiModel);
        var configuredFallbacks = ParseFallbackModelsCsv(settings.GeminiFallbackModelsCsv);

        var targetIso = LanguageCodes.NormalizeToIso1(request.TargetLanguageCode);
        if (targetIso == "und")
        {
            return new AiTranslateResult(false, null, 0, $"Unsupported target language '{request.TargetLanguageCode}'.");
        }

        var targetName = LanguageCodes.GetDisplayName(targetIso);
        var targetAiLabel = LanguageCodes.FormatAiTrackLabel(targetIso);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var movie = await db.Movies
            .Include(m => m.SubtitleTracks)
            .FirstOrDefaultAsync(m => m.Id == request.MovieId, cancellationToken);

        if (movie is null)
            return new AiTranslateResult(false, null, 0, $"Movie #{request.MovieId} not found.");

        var sourceTrack = movie.SubtitleTracks.FirstOrDefault(t => t.Id == request.SourceSubtitleTrackId);
        if (sourceTrack is null)
            return new AiTranslateResult(false, null, 0, $"Source subtitle track #{request.SourceSubtitleTrackId} not found.");

        progress?.Report((3, $"Loading source subtitle ({sourceTrack.LanguageCode.ToUpperInvariant()})..."));
        var rawSourceText = await LoadSourceSubtitleTextAsync(movie, sourceTrack, cancellationToken);
        if (string.IsNullOrWhiteSpace(rawSourceText))
        {
            return new AiTranslateResult(
                false, null, 0,
                "Could not read text from the selected source subtitle track (image-based PGS/VobSub tracks cannot be translated as text).");
        }

        var sourceCues = SmartCinemaSegmenter.ParseSrtOrVttCues(rawSourceText);
        if (sourceCues.Count == 0)
        {
            return new AiTranslateResult(false, null, 0, "No valid subtitle cues were found in the source track.");
        }

        var sourceLangName = LanguageCodes.GetDisplayName(sourceTrack.LanguageCode);
        var totalCues = sourceCues.Count;
        var totalBatches = (int)Math.Ceiling(totalCues / (double)BatchSize);
        var parallelWorkers = Math.Min(MaxParallelBatches, totalBatches);
        var sw = Stopwatch.StartNew();

        var failover = new GeminiModelFailoverState(primaryModel, configuredFallbacks);

        logger.LogInformation(
            "[Gemini] Starting subtitle translation for movie #{MovieId} ('{Title}'): {SrcLang} -> {TargetLabel} ({TargetLang}), {CueCount} cues across {Batches} batch(es) ({Workers} parallel), primary='{Model}', fallbacks=[{Fallbacks}]",
            movie.Id, movie.Title, sourceLangName, targetAiLabel, targetName, totalCues, totalBatches, parallelWorkers,
            primaryModel, string.Join(", ", configuredFallbacks));

        progress?.Report((6, $"Translating {totalCues:N0} cues to {targetName} ({targetAiLabel}) via {primaryModel} ({totalBatches} batches, {parallelWorkers} parallel)..."));

        var systemInstruction = BuildSystemInstruction(movie, sourceLangName, targetName, targetIso);
        var translatedById = new ConcurrentDictionary<int, string>();
        var completedBatches = 0;
        var completedCues = 0;

        using var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(3);

        var batchIndices = Enumerable.Range(0, totalBatches).ToArray();
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = parallelWorkers,
            CancellationToken = cancellationToken
        };

        void ReportSwitch(string fromModel, string toModel, string reason)
        {
            var doneB = Volatile.Read(ref completedBatches);
            var pct = Math.Clamp(6 + (int)Math.Round((doneB / (double)totalBatches) * 86.0), 6, 92);
            progress?.Report((
                pct,
                $"Rate limit on {fromModel} ({reason}) → switched to {toModel} — {doneB}/{totalBatches} batches · Elapsed {FormatElapsed(sw.Elapsed)}"));
        }

        await Parallel.ForEachAsync(batchIndices, parallelOptions, async (batchIndex, ct) =>
        {
            var start = batchIndex * BatchSize;
            var count = Math.Min(BatchSize, totalCues - start);
            var batchCues = sourceCues.GetRange(start, count);

            var contextBefore = start > 0
                ? sourceCues.GetRange(Math.Max(0, start - ContextWindowSize), Math.Min(ContextWindowSize, start))
                : [];
            var afterStart = start + count;
            var contextAfter = afterStart < totalCues
                ? sourceCues.GetRange(afterStart, Math.Min(ContextWindowSize, totalCues - afterStart))
                : [];

            var (batchTranslations, usedModel) = await TranslateBatchWithFailoverAsync(
                client,
                apiKey,
                failover,
                systemInstruction,
                batchCues,
                contextBefore,
                contextAfter,
                ReportSwitch,
                ct);

            foreach (var kv in batchTranslations)
            {
                translatedById[kv.Key] = kv.Value;
            }

            // If any cue IDs in this batch were omitted by the LLM, retry just the missing subset once
            var missingCues = batchCues
                .Where(c => !translatedById.TryGetValue(c.Index, out var val) || string.IsNullOrWhiteSpace(val))
                .ToList();
            if (missingCues.Count > 0 && missingCues.Count < batchCues.Count)
            {
                logger.LogWarning("[Gemini] Batch {Batch}/{Total} missed {Missing} cue(s); retrying missing subset...",
                    batchIndex + 1, totalBatches, missingCues.Count);
                try
                {
                    var (recovered, _) = await TranslateBatchWithFailoverAsync(
                        client,
                        apiKey,
                        failover,
                        systemInstruction,
                        missingCues,
                        contextBefore,
                        contextAfter,
                        ReportSwitch,
                        ct);

                    foreach (var kv in recovered)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Value))
                            translatedById[kv.Key] = kv.Value;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "[Gemini] Missing-subset retry failed in batch {Batch}", batchIndex + 1);
                }
            }

            var doneBatches = Interlocked.Increment(ref completedBatches);
            var doneCues = Interlocked.Add(ref completedCues, count);
            var pct = 6 + (int)Math.Round((doneBatches / (double)totalBatches) * 86.0);
            progress?.Report((
                Math.Clamp(pct, 6, 92),
                $"Translating to {targetAiLabel} ({usedModel}) — {doneBatches}/{totalBatches} batches ({doneCues:N0}/{totalCues:N0} cues) · Elapsed {FormatElapsed(sw.Elapsed)}"));
        });

        progress?.Report((94, $"Applying Smart Cinema formatting (42 chars/line, max 2 lines) to {targetAiLabel} · Elapsed {FormatElapsed(sw.Elapsed)}..."));

        var rawTranslatedCues = new List<SubtitleCue>(totalCues);
        foreach (var src in sourceCues)
        {
            var translatedText = translatedById.TryGetValue(src.Index, out var t) && !string.IsNullOrWhiteSpace(t)
                ? t.Trim()
                : src.Text;

            rawTranslatedCues.Add(src with { Text = translatedText });
        }

        // Enforce Smart Cinema line length (42 chars/line, max 2 lines) & clean non-overlapping timestamps
        var polishedCues = SmartCinemaSegmenter.ReflowTranslatedCues(rawTranslatedCues, SubtitleSegmentOptions.Default);
        var srtContent = SmartCinemaSegmenter.FormatAsSrt(polishedCues);

        progress?.Report((97, $"Saving {targetAiLabel} subtitle file..."));

        var sourceTag = !string.IsNullOrWhiteSpace(sourceTrack.Title)
            ? sourceTrack.Title
            : sourceTrack.LanguageCode.ToUpperInvariant();

        var modelsUsedLabel = failover.FormatModelsUsedLabel(primaryModel);

        var createdTrack = await TinyAsrTranscriptionService.SaveAiSubtitleTrackAsync(
            db,
            movie,
            settings,
            targetIso,
            srtContent,
            SubtitleSourceType.AiTranslated,
            providerName: $"Gemini ({modelsUsedLabel})",
            releaseName: $"Translated from {sourceTag} · Smart Cinema ({polishedCues.Count:N0} cues)",
            cancellationToken);

        // Preserve sync state from source subtitle (if source needed sync, translated needs sync too)
        if (sourceTrack.SyncState != SubtitleSyncState.Synced && sourceTrack.SyncState != SubtitleSyncState.Unknown)
        {
            createdTrack.SyncState = sourceTrack.SyncState;
            await db.SaveChangesAsync(cancellationToken);
        }

        sw.Stop();
        var summary = $"Translated {sourceTag} to {targetAiLabel} ({polishedCues.Count:N0} cinema cues via {modelsUsedLabel}) in {FormatElapsed(sw.Elapsed)}.";
        progress?.Report((100, summary));
        logger.LogInformation("[Gemini] {Summary} -> '{Path}'", summary, createdTrack.ExternalFilePath);

        return new AiTranslateResult(true, createdTrack, polishedCues.Count, summary);
    }

    internal static string BuildSystemInstruction(Movie movie, string sourceLangName, string targetLangName, string targetIso)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"You are an award-winning professional cinema subtitle translator translating movie dialogue from {sourceLangName} into {targetLangName}.");
        sb.AppendLine();
        sb.AppendLine("Movie Context:");
        sb.AppendLine($"- Title: {movie.Title}{(movie.Year is not null ? $" ({movie.Year})" : "")}");
        if (!string.IsNullOrWhiteSpace(movie.Overview))
        {
            sb.AppendLine($"- Synopsis: {movie.Overview.Trim()}");
        }
        sb.AppendLine();
        sb.AppendLine("Strict Cinema Translation Rules:");
        sb.AppendLine("1. Translate naturally into idiomatic spoken " + targetLangName + " — capture tone, emotion, humor, sarcasm, slang, and dramatic pacing rather than stiff literal translations.");
        sb.AppendLine("2. Smart Cinema Line Limits: Keep each subtitle concise for comfortable reading speed — maximum 42 characters per line and maximum 2 lines (use '\\n' between two balanced lines when a cue exceeds ~38 characters).");
        sb.AppendLine("3. Exact 1-to-1 Cue Alignment: Return a JSON array containing EXACTLY one object {\"id\": <int>, \"text\": \"<translation>\"} for every cue in \"cues_to_translate\". NEVER merge, skip, reorder, or add cues. Do NOT translate \"context_before\" or \"context_after\" — use them only for pronouns, gender, speaker continuity, and split sentences.");
        sb.AppendLine("4. Preserve formatting conventions: keep two-speaker dialogue dashes ('- ') on separate lines if present, preserve proper names and character names appropriately, and never add translator notes, commentary, or markdown.");

        if (string.Equals(targetIso, "ar", StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine("5. Arabic Cinema Standard: Use natural, fluent, modern cinema Arabic (Fusha suited for theatrical subtitles, never stiff/robotic), proper Arabic punctuation (؟ and ،), and clean UTF-8 without directional control characters.");
        }

        return sb.ToString();
    }

    public static Dictionary<int, string> ParseTranslationJsonResponse(string jsonText)
    {
        var map = new Dictionary<int, string>();
        if (string.IsNullOrWhiteSpace(jsonText))
            return map;

        var trimmed = jsonText.Trim();
        // Strip accidental markdown code fences if a model ignores MIME type
        if (trimmed.StartsWith("```"))
        {
            var firstNewline = trimmed.IndexOf('\n');
            var lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNewline > 0 && lastFence > firstNewline)
            {
                trimmed = trimmed[(firstNewline + 1)..lastFence].Trim();
            }
        }

        // If a model added prose around the JSON array, isolate the JSON array slice
        if (!trimmed.StartsWith('[') && !trimmed.StartsWith('{'))
        {
            var arrStart = trimmed.IndexOf('[');
            var arrEnd = trimmed.LastIndexOf(']');
            if (arrStart >= 0 && arrEnd > arrStart)
            {
                trimmed = trimmed[arrStart..(arrEnd + 1)];
            }
        }

        using var doc = JsonDocument.Parse(trimmed);
        var root = doc.RootElement;

        JsonElement arrayEl;
        if (root.ValueKind == JsonValueKind.Array)
        {
            arrayEl = root;
        }
        else if (root.ValueKind == JsonValueKind.Object &&
                 (root.TryGetProperty("translations", out arrayEl) ||
                  root.TryGetProperty("cues", out arrayEl) ||
                  root.TryGetProperty("items", out arrayEl)) &&
                 arrayEl.ValueKind == JsonValueKind.Array)
        {
            // accepted wrapper object
        }
        else
        {
            return map;
        }

        foreach (var item in arrayEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            int id;
            if (item.TryGetProperty("id", out var idEl))
            {
                if (idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out var numId))
                    id = numId;
                else if (idEl.ValueKind == JsonValueKind.String && int.TryParse(idEl.GetString(), out var strId))
                    id = strId;
                else
                    continue;
            }
            else
            {
                continue;
            }

            if (item.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String)
            {
                map[id] = (textEl.GetString() ?? string.Empty).Replace("\\n", "\n").Trim();
            }
        }

        return map;
    }

    public static object? BuildThinkingConfigForModel(string model)
    {
        var lower = NormalizeModelId(model).ToLowerInvariant();

        // Gemini 3 / 3.5 / 4 Flash models default to medium/high thinking; "minimal" makes subtitle translation 3-8x faster
        if (lower.StartsWith("gemini-3") || lower.StartsWith("gemini-4"))
        {
            return new { thinkingLevel = "minimal" };
        }

        // Gemini 2.5 Flash uses token-based thinkingBudget (0 disables hidden thinking tokens)
        if (lower.StartsWith("gemini-2.5-flash"))
        {
            return new { thinkingBudget = 0 };
        }

        return null;
    }

    public static List<string> ParseFallbackModelsCsv(string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv))
            return [];

        return csv
            .Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeModelId)
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string? ExtractRoutedModelFromError(string? errorText)
    {
        if (string.IsNullOrWhiteSpace(errorText))
            return null;

        var match = RoutedModelInErrorRegex().Match(errorText);
        return match.Success ? NormalizeModelId(match.Groups["m"].Value) : null;
    }

    public static bool IsLongQuotaExhaustion(string? errorText)
    {
        if (string.IsNullOrWhiteSpace(errorText))
            return false;

        if (errorText.Contains("per day", StringComparison.OrdinalIgnoreCase) ||
            errorText.Contains("PerDay", StringComparison.OrdinalIgnoreCase) ||
            errorText.Contains("free_tier_requests", StringComparison.OrdinalIgnoreCase) ||
            errorText.Contains("limit: 0", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var match = RetryInDurationRegex().Match(errorText);
        if (match.Success)
        {
            var hours = int.TryParse(match.Groups["h"].Value, out var h) ? h : 0;
            var mins = int.TryParse(match.Groups["m"].Value, out var m) ? m : 0;
            var secs = double.TryParse(match.Groups["s"].Value, System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 0;
            if (hours * 3600 + mins * 60 + secs > 60)
                return true;
        }

        return false;
    }

    public static List<string> FilterAndRankDiscoveredModels(IEnumerable<string> rawModelNames)
    {
        var valid = rawModelNames
            .Select(NormalizeModelId)
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Where(m => m.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase) ||
                        m.StartsWith("gemma-3", StringComparison.OrdinalIgnoreCase))
            .Where(m => !ExcludedModelKeywords.Any(k => m.Contains(k, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return valid
            .OrderBy(RankModelPriority)
            .ThenByDescending(m => m, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int RankModelPriority(string model)
    {
        var lower = model.ToLowerInvariant();
        var isLite = lower.Contains("lite");
        var isFlash = lower.Contains("flash");
        var isPro = lower.Contains("pro");
        var isPreviewOrExp = lower.Contains("preview") || lower.Contains("exp");

        if (lower.StartsWith("gemini-4") && isFlash && !isLite) return isPreviewOrExp ? 12 : 10;
        if (lower.StartsWith("gemini-3") && isFlash && !isLite) return isPreviewOrExp ? 22 : 20;
        if (lower.StartsWith("gemini-4") && isLite) return isPreviewOrExp ? 26 : 24;
        if (lower.StartsWith("gemini-3") && isLite) return isPreviewOrExp ? 32 : 30;
        if (lower.StartsWith("gemini-2.5-flash") && !isLite) return isPreviewOrExp ? 42 : 40;
        if (lower.StartsWith("gemini-2.5-flash") && isLite) return isPreviewOrExp ? 46 : 44;
        if (lower.StartsWith("gemini-2.0-flash") && !isLite) return 50;
        if (lower.StartsWith("gemini-2.0-flash") && isLite) return 54;
        if (lower.StartsWith("gemini-") && isPro) return 70;
        if (lower.StartsWith("gemini-")) return 80;
        if (lower.StartsWith("gemma-3")) return 90;
        return 100;
    }

    private async Task<(Dictionary<int, string> Translations, string UsedModel)> TranslateBatchWithFailoverAsync(
        HttpClient client,
        string apiKey,
        GeminiModelFailoverState failover,
        string systemInstruction,
        List<SubtitleCue> batchCues,
        List<SubtitleCue> contextBefore,
        List<SubtitleCue> contextAfter,
        Action<string, string, string> onModelSwitch,
        CancellationToken cancellationToken)
    {
        var payloadObj = new
        {
            context_before = contextBefore.Select(c => c.Text).ToArray(),
            cues_to_translate = batchCues.Select(c => new { id = c.Index, text = c.Text }).ToArray(),
            context_after = contextAfter.Select(c => c.Text).ToArray()
        };
        var userPrompt = JsonSerializer.Serialize(payloadObj, JsonOptions);

        Exception? lastException = null;
        var transientRetriesOnCurrentModel = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var model = await failover.GetActiveModelAsync(client, apiKey, cancellationToken);
            if (model is null)
            {
                var triedSummary = string.Join(", ", failover.GetExhaustedModels());
                var detail = lastException?.Message ?? "All models hit rate limits or were unavailable.";
                throw new InvalidOperationException(
                    $"All Gemini translation models were rate-limited or unavailable (tried: {triedSummary}). Last error: {detail}");
            }

            var useThinking = !failover.IsThinkingConfigDisabled(model) && BuildThinkingConfigForModel(model) is not null;
            var plainPromptMode = failover.IsPlainPromptOnly(model) || model.StartsWith("gemma-", StringComparison.OrdinalIgnoreCase);
            var requestJson = BuildGenerateContentJson(systemInstruction, userPrompt, model, useThinking, plainPromptMode);
            var endpoint = $"{GeminiApiBase}/{Uri.EscapeDataString(model)}:generateContent";

            try
            {
                using var httpReq = new HttpRequestMessage(HttpMethod.Post, endpoint);
                httpReq.Headers.Add("x-goog-api-key", apiKey);
                httpReq.Content = new StringContent(requestJson, Encoding.UTF8, "application/json");

                using var resp = await client.SendAsync(httpReq, cancellationToken);
                var body = await resp.Content.ReadAsStringAsync(cancellationToken);

                if (resp.IsSuccessStatusCode)
                {
                    var candidateText = ExtractCandidateText(body);
                    if (string.IsNullOrWhiteSpace(candidateText))
                        throw new InvalidOperationException($"Gemini model '{model}' returned an empty candidate response.");

                    var parsed = ParseTranslationJsonResponse(candidateText);
                    if (parsed.Count > 0)
                    {
                        failover.RecordSuccess(model);
                        return (parsed, model);
                    }

                    throw new InvalidOperationException($"Gemini model '{model}' returned valid JSON but 0 translated cue items.");
                }

                var errMsg = ExtractGeminiErrorMessage(body) ?? $"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})";

                // Auth errors affect all models immediately
                if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw new InvalidOperationException($"Gemini API authentication error ({(int)resp.StatusCode}): {errMsg}");
                }

                // Model capability mismatch on HTTP 400 -> adapt payload and retry same model immediately
                if (resp.StatusCode == HttpStatusCode.BadRequest)
                {
                    if (useThinking && errMsg.Contains("thinking", StringComparison.OrdinalIgnoreCase))
                    {
                        logger.LogInformation("[Gemini] Model '{Model}' does not support thinkingConfig; retrying without it.", model);
                        failover.DisableThinkingConfig(model);
                        continue;
                    }

                    if (!plainPromptMode &&
                        (errMsg.Contains("systemInstruction", StringComparison.OrdinalIgnoreCase) ||
                         errMsg.Contains("system instruction", StringComparison.OrdinalIgnoreCase) ||
                         errMsg.Contains("responseSchema", StringComparison.OrdinalIgnoreCase) ||
                         errMsg.Contains("JSON mode", StringComparison.OrdinalIgnoreCase) ||
                         errMsg.Contains("Developer instruction", StringComparison.OrdinalIgnoreCase)))
                    {
                        logger.LogInformation("[Gemini] Model '{Model}' does not support structured/systemInstruction mode; switching to plain prompt mode.", model);
                        failover.SetPlainPromptOnly(model);
                        continue;
                    }

                    // Other 400 on a fallback model -> try switching; if none left, throw
                    lastException = new InvalidOperationException($"Gemini API error ({(int)resp.StatusCode}, model '{model}'): {errMsg}");
                    var nextAfter400 = await failover.MarkExhaustedAndGetNextAsync(model, null, client, apiKey, cancellationToken);
                    if (nextAfter400 is not null)
                    {
                        onModelSwitch(model, nextAfter400, "HTTP 400");
                        transientRetriesOnCurrentModel = 0;
                        continue;
                    }
                    throw lastException;
                }

                // HTTP 429 (Quota / Rate Limit) or HTTP 404 (Deprecated / Not Found): switch immediately to next healthy model!
                if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.NotFound)
                {
                    var routedModel = ExtractRoutedModelFromError(errMsg);
                    var reason = resp.StatusCode == HttpStatusCode.TooManyRequests ? "429 quota/rate limit" : "404 unavailable";
                    lastException = new InvalidOperationException($"Gemini API ({(int)resp.StatusCode}, model '{model}'): {errMsg}");

                    var nextModel = await failover.MarkExhaustedAndGetNextAsync(model, routedModel, client, apiKey, cancellationToken);
                    if (nextModel is not null)
                    {
                        logger.LogWarning(
                            "[Gemini] Model '{Old}'{Routed} hit {Reason}; switching immediately to '{New}'.",
                            model,
                            routedModel is not null && !routedModel.Equals(model, StringComparison.OrdinalIgnoreCase) ? $" (routed->{routedModel})" : "",
                            reason,
                            nextModel);
                        onModelSwitch(model, nextModel, reason);
                        transientRetriesOnCurrentModel = 0;
                        continue;
                    }

                    // All models exhausted: if it's a short RPM burst (not daily quota), wait briefly and retry once
                    if (resp.StatusCode == HttpStatusCode.TooManyRequests &&
                        !IsLongQuotaExhaustion(errMsg) &&
                        transientRetriesOnCurrentModel < 1)
                    {
                        transientRetriesOnCurrentModel++;
                        var wait = resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10);
                        if (wait > TimeSpan.FromSeconds(25)) wait = TimeSpan.FromSeconds(25);
                        logger.LogWarning("[Gemini] All models hit short-term 429; waiting {Sec:0.0}s and retrying '{Model}'...", wait.TotalSeconds, model);
                        await Task.Delay(wait, cancellationToken);
                        failover.ReenableModel(model);
                        continue;
                    }

                    continue; // loop will exit cleanly at top with complete tried-models summary
                }

                // HTTP 5xx (Overloaded / Server Error): retry briefly on current model, then switch to another model
                lastException = new InvalidOperationException($"Gemini API transient error ({(int)resp.StatusCode}, model '{model}'): {errMsg}");
                if (transientRetriesOnCurrentModel < MaxTransientRetriesPerModel)
                {
                    transientRetriesOnCurrentModel++;
                    var delay = TimeSpan.FromSeconds(Math.Pow(2, transientRetriesOnCurrentModel));
                    logger.LogWarning("[Gemini] HTTP {Status} on '{Model}' (retry {Try}/{Max}); waiting {Delay:0.0}s...",
                        (int)resp.StatusCode, model, transientRetriesOnCurrentModel, MaxTransientRetriesPerModel, delay.TotalSeconds);
                    await Task.Delay(delay, cancellationToken);
                    continue;
                }

                var nextAfter5xx = await failover.MarkExhaustedAndGetNextAsync(model, null, client, apiKey, cancellationToken);
                if (nextAfter5xx is not null)
                {
                    logger.LogWarning("[Gemini] Model '{Old}' failed with HTTP {Status}; switching to '{New}'.", model, (int)resp.StatusCode, nextAfter5xx);
                    onModelSwitch(model, nextAfter5xx, $"HTTP {(int)resp.StatusCode}");
                    transientRetriesOnCurrentModel = 0;
                    continue;
                }

                throw lastException;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                lastException = ex;
                if (transientRetriesOnCurrentModel < MaxTransientRetriesPerModel)
                {
                    transientRetriesOnCurrentModel++;
                    var delay = TimeSpan.FromSeconds(Math.Pow(2, transientRetriesOnCurrentModel));
                    logger.LogWarning(ex, "[Gemini] Transient error on '{Model}' (retry {Try}/{Max}); waiting {Delay:0.0}s...",
                        model, transientRetriesOnCurrentModel, MaxTransientRetriesPerModel, delay.TotalSeconds);
                    await Task.Delay(delay, cancellationToken);
                    continue;
                }

                var nextAfterEx = await failover.MarkExhaustedAndGetNextAsync(model, null, client, apiKey, cancellationToken);
                if (nextAfterEx is not null)
                {
                    onModelSwitch(model, nextAfterEx, "network/parse retry");
                    transientRetriesOnCurrentModel = 0;
                    continue;
                }

                throw;
            }
        }
    }

    private static string BuildGenerateContentJson(
        string systemInstruction,
        string userPrompt,
        string model,
        bool includeThinking,
        bool plainPromptMode)
    {
        if (plainPromptMode)
        {
            var combined = systemInstruction +
                           "\n\nReturn ONLY a raw JSON array of objects [{\"id\": <int>, \"text\": \"<translation>\"}] with no markdown fences or extra commentary.\n\nInput JSON:\n" +
                           userPrompt;
            var plainBody = new
            {
                contents = new[]
                {
                    new
                    {
                        role = "user",
                        parts = new[] { new { text = combined } }
                    }
                },
                generationConfig = new
                {
                    temperature = 0.25
                }
            };
            return JsonSerializer.Serialize(plainBody, JsonOptions);
        }

        var thinkingConfig = includeThinking ? BuildThinkingConfigForModel(model) : null;
        var requestBody = new
        {
            systemInstruction = new
            {
                parts = new[] { new { text = systemInstruction } }
            },
            contents = new[]
            {
                new
                {
                    role = "user",
                    parts = new[] { new { text = userPrompt } }
                }
            },
            generationConfig = new
            {
                temperature = 0.25,
                responseMimeType = "application/json",
                responseSchema = new
                {
                    type = "ARRAY",
                    items = new
                    {
                        type = "OBJECT",
                        properties = new
                        {
                            id = new { type = "INTEGER" },
                            text = new { type = "STRING" }
                        },
                        required = new[] { "id", "text" }
                    }
                },
                thinkingConfig
            }
        };
        return JsonSerializer.Serialize(requestBody, JsonOptions);
    }

    private async Task<string?> LoadSourceSubtitleTextAsync(
        Movie movie,
        MovieSubtitleTrack track,
        CancellationToken cancellationToken)
    {
        if (track.SourceType == SubtitleSourceType.Embedded)
        {
            if (track.StreamIndex is null || !File.Exists(movie.FilePath))
                return null;

            return await mediaInspector.ExtractSubtitleAsVttAsync(
                movie.FilePath,
                track.StreamIndex.Value,
                cancellationToken,
                subtitleTrackOrder: track.TrackOrder);
        }

        if (string.IsNullOrWhiteSpace(track.ExternalFilePath) || !File.Exists(track.ExternalFilePath))
            return null;

        var bytes = await File.ReadAllBytesAsync(track.ExternalFilePath, cancellationToken);
        var (utf8, _) = encodingConverter.ConvertToUtf8(bytes, track.LanguageCode);
        return utf8;
    }

    internal static async Task<List<string>?> TryDiscoverTranslationModelsAsync(
        HttpClient client,
        string apiKey,
        CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{GeminiApiBase}?pageSize=100");
            req.Headers.Add("x-goog-api-key", apiKey);
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return null;

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("models", out var modelsEl) || modelsEl.ValueKind != JsonValueKind.Array)
                return [];

            var names = new List<string>();
            foreach (var m in modelsEl.EnumerateArray())
            {
                // Require generateContent capability
                if (m.TryGetProperty("supportedGenerationMethods", out var methodsEl) &&
                    methodsEl.ValueKind == JsonValueKind.Array)
                {
                    var supportsGenerate = false;
                    foreach (var method in methodsEl.EnumerateArray())
                    {
                        if (string.Equals(method.GetString(), "generateContent", StringComparison.OrdinalIgnoreCase))
                        {
                            supportsGenerate = true;
                            break;
                        }
                    }
                    if (!supportsGenerate)
                        continue;
                }

                if (m.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                {
                    var name = nameEl.GetString();
                    if (!string.IsNullOrWhiteSpace(name))
                        names.Add(name);
                }
            }

            return FilterAndRankDiscoveredModels(names);
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtractCandidateText(string responseJson)
    {
        using var doc = JsonDocument.Parse(responseJson);
        if (!doc.RootElement.TryGetProperty("candidates", out var candidates) ||
            candidates.ValueKind != JsonValueKind.Array ||
            candidates.GetArrayLength() == 0)
        {
            return null;
        }

        var first = candidates[0];
        if (!first.TryGetProperty("content", out var content) ||
            !content.TryGetProperty("parts", out var parts) ||
            parts.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var sb = new StringBuilder();
        foreach (var part in parts.EnumerateArray())
        {
            if (part.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String)
            {
                sb.Append(textEl.GetString());
            }
        }
        return sb.ToString();
    }

    private static string? ExtractGeminiErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var errEl) &&
                errEl.TryGetProperty("message", out var msgEl) &&
                msgEl.ValueKind == JsonValueKind.String)
            {
                return msgEl.GetString();
            }
        }
        catch
        {
            // non-JSON response
        }

        return body.Length > 260 ? body[..260] + "..." : body;
    }

    private static string FormatElapsed(TimeSpan elapsed) =>
        elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
            : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}";

    public static string NormalizeModelId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "gemini-3.5-flash";

        var cleaned = raw.Trim();
        if (cleaned.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned["models/".Length..];

        return string.IsNullOrWhiteSpace(cleaned) ? "gemini-3.5-flash" : cleaned;
    }

    /// <summary>
    /// Thread-safe failover coordinator shared across parallel translation workers.
    /// Switches immediately to the next configured or auto-discovered Gemini model when a model hits 429/404.
    /// </summary>
    public sealed class GeminiModelFailoverState
    {
        private readonly object _sync = new();
        private readonly SemaphoreSlim _discoveryGate = new(1, 1);
        private readonly List<string> _candidates = [];
        private readonly HashSet<string> _exhausted = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _exhaustedOrder = [];
        private readonly List<string> _modelsUsedOrder = [];
        private readonly HashSet<string> _noThinkingConfig = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _plainPromptOnly = new(StringComparer.OrdinalIgnoreCase);
        private bool _liveDiscoveryAttempted;

        public GeminiModelFailoverState(string primaryModel, IEnumerable<string> fallbackModels)
        {
            AddCandidateLocked(primaryModel);
            foreach (var fb in fallbackModels)
                AddCandidateLocked(fb);
        }

        public async Task<string?> GetActiveModelAsync(HttpClient client, string apiKey, CancellationToken ct)
        {
            var pick = TryPickNextCandidate();
            if (pick is not null)
                return pick;

            await EnsureLiveDiscoveryAsync(client, apiKey, ct);
            return TryPickNextCandidate();
        }

        public async Task<string?> MarkExhaustedAndGetNextAsync(
            string failedModel,
            string? routedModel,
            HttpClient client,
            string apiKey,
            CancellationToken ct)
        {
            lock (_sync)
            {
                MarkExhaustedLocked(failedModel);
                if (!string.IsNullOrWhiteSpace(routedModel))
                    MarkExhaustedLocked(routedModel);
            }

            return await GetActiveModelAsync(client, apiKey, ct);
        }

        public void ReenableModel(string model)
        {
            lock (_sync)
            {
                _exhausted.Remove(model);
            }
        }

        public void RecordSuccess(string model)
        {
            lock (_sync)
            {
                if (!_modelsUsedOrder.Contains(model, StringComparer.OrdinalIgnoreCase))
                    _modelsUsedOrder.Add(model);
            }
        }

        public bool IsThinkingConfigDisabled(string model)
        {
            lock (_sync) return _noThinkingConfig.Contains(model);
        }

        public void DisableThinkingConfig(string model)
        {
            lock (_sync) _noThinkingConfig.Add(model);
        }

        public bool IsPlainPromptOnly(string model)
        {
            lock (_sync) return _plainPromptOnly.Contains(model);
        }

        public void SetPlainPromptOnly(string model)
        {
            lock (_sync) _plainPromptOnly.Add(model);
        }

        public List<string> GetExhaustedModels()
        {
            lock (_sync) return [.. _exhaustedOrder];
        }

        public string FormatModelsUsedLabel(string fallbackPrimary)
        {
            lock (_sync)
            {
                if (_modelsUsedOrder.Count == 0)
                    return fallbackPrimary;
                return string.Join(" → ", _modelsUsedOrder);
            }
        }

        private string? TryPickNextCandidate()
        {
            lock (_sync)
            {
                foreach (var c in _candidates)
                {
                    if (!_exhausted.Contains(c))
                        return c;
                }
                return null;
            }
        }

        private async Task EnsureLiveDiscoveryAsync(HttpClient client, string apiKey, CancellationToken ct)
        {
            lock (_sync)
            {
                if (_liveDiscoveryAttempted)
                    return;
            }

            await _discoveryGate.WaitAsync(ct);
            try
            {
                lock (_sync)
                {
                    if (_liveDiscoveryAttempted)
                        return;
                }

                var discovered = await TryDiscoverTranslationModelsAsync(client, apiKey, ct);
                lock (_sync)
                {
                    _liveDiscoveryAttempted = true;
                    if (discovered is not null)
                    {
                        foreach (var m in discovered)
                            AddCandidateLocked(m);
                    }
                }
            }
            finally
            {
                _discoveryGate.Release();
            }
        }

        private void AddCandidateLocked(string? model)
        {
            if (string.IsNullOrWhiteSpace(model))
                return;
            var normalized = NormalizeModelId(model);
            if (!_candidates.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                _candidates.Add(normalized);
        }

        private void MarkExhaustedLocked(string model)
        {
            var normalized = NormalizeModelId(model);
            if (_exhausted.Add(normalized))
                _exhaustedOrder.Add(normalized);
        }
    }
}
