using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MovieInfo.Core.Models;
using MovieInfo.Core.Utilities;
using MovieInfo.Infrastructure.Data;
using MovieInfo.Infrastructure.Services;
using Xunit;

namespace MovieInfo.Tests;

public class AiSubtitlesTests
{
    private sealed class TestDbContextFactory(DbContextOptions<MovieInfoDbContext> options) : IDbContextFactory<MovieInfoDbContext>
    {
        public MovieInfoDbContext CreateDbContext() => new(options);
    }

    [Fact]
    public void SmartCinemaSegmenter_EnforcesLineLengthMaxTwoLinesAndDurationBounds()
    {
        // Continuous 18-second monologue without pauses — must split into cues <= 6.0s, <= 2 lines, <= 42 chars/line
        var wordsText = new[]
        {
            "Following", "the", "death", "of", "their", "father,", "a", "brother", "and", "sister",
            "are", "sent", "to", "live", "with", "a", "foster", "mother", "in", "a", "quiet",
            "suburban", "house,", "only", "to", "discover", "that", "she", "is", "hiding",
            "a", "terrifying", "secret", "behind", "closed", "doors.",
            "Every", "night", "they", "hear", "strange", "whispers", "coming", "from", "the", "basement",
            "and", "nobody", "in", "the", "neighborhood", "will", "believe", "a", "single", "word", "they", "say."
        };

        var timed = new List<TimedWord>();
        var t = 1.0;
        foreach (var w in wordsText)
        {
            timed.Add(new TimedWord(w, t, t + 0.28));
            t += 0.31;
        }

        var cues = SmartCinemaSegmenter.Segment(timed, SubtitleSegmentOptions.Default);

        Assert.True(cues.Count >= 4, $"Expected at least 4 cinema cues, got {cues.Count}");

        for (var i = 0; i < cues.Count; i++)
        {
            var cue = cues[i];
            var duration = cue.EndSeconds - cue.StartSeconds;
            Assert.InRange(duration, 0.99, 6.01);

            var lines = cue.Text.Split('\n');
            Assert.True(lines.Length is >= 1 and <= 2, $"Cue #{cue.Index} had {lines.Length} lines: '{cue.Text}'");
            foreach (var line in lines)
            {
                Assert.True(line.Length <= 42, $"Cue #{cue.Index} line exceeded 42 chars ({line.Length}): '{line}'");
            }

            if (i > 0)
            {
                Assert.True(cues[i - 1].EndSeconds <= cue.StartSeconds - 0.005,
                    $"Overlap detected between cue #{i} ({cues[i - 1].EndSeconds:F3}) and #{i + 1} ({cue.StartSeconds:F3})");
            }
        }
    }

    [Fact]
    public void SmartCinemaSegmenter_SplitsOnSentencePunctuationAndNaturalPauses()
    {
        var words = new List<TimedWord>
        {
            new("Wait", 1.0, 1.3),
            new("a", 1.32, 1.45),
            new("second.", 1.48, 2.1),
            // Natural pause (0.65s) + sentence boundary
            new("Did", 2.75, 2.95),
            new("you", 2.98, 3.15),
            new("hear", 3.18, 3.45),
            new("that", 3.48, 3.70),
            new("sound?", 3.72, 4.10),
            // Hard pause (1.2s)
            new("Yes!", 5.30, 5.65)
        };

        var cues = SmartCinemaSegmenter.Segment(words, SubtitleSegmentOptions.Default);

        Assert.Equal(3, cues.Count);
        Assert.Equal("Wait a second.", cues[0].Text);
        Assert.Equal("Did you hear that sound?", cues[1].Text);
        Assert.Equal("Yes!", cues[2].Text);

        // Short utterance "Yes!" (0.35s spoken) should be extended to at least 1.0s minimum duration
        Assert.True(cues[2].EndSeconds - cues[2].StartSeconds >= 0.99);
    }

    [Fact]
    public void SmartCinemaSegmenter_ReflowTranslatedCues_WrapsAndSplitsVerboseTranslations()
    {
        var longCue = new SubtitleCue(
            1,
            10.0,
            14.5,
            "We need to get out of this house right now before she realizes that we unlocked the basement door and saw everything inside.");

        var reflowed = SmartCinemaSegmenter.ReflowTranslatedCues([longCue], SubtitleSegmentOptions.Default);

        Assert.Equal(2, reflowed.Count);
        Assert.True(reflowed[0].EndSeconds < reflowed[1].StartSeconds);
        foreach (var c in reflowed)
        {
            var lines = c.Text.Split('\n');
            Assert.True(lines.Length <= 2);
            Assert.All(lines, l => Assert.True(l.Length <= 42, $"Line too long ({l.Length}): '{l}'"));
        }
    }

    [Fact]
    public void SmartCinemaSegmenter_PreservesTwoSpeakerDialogueLines()
    {
        var wrapped = SmartCinemaSegmenter.WrapCinemaLines("- Are you coming?\n- Right behind you.", 42, 2);
        Assert.Equal("- Are you coming?\n- Right behind you.", wrapped);
    }

    [Fact]
    public void SmartCinemaSegmenter_FormatsAndParsesSrtRoundTrip()
    {
        var cues = new List<SubtitleCue>
        {
            new(1, 1.25, 3.80, "Hello there.\nHow are you?"),
            new(2, 5.0, 7.5, "مرحبا بكم في الفيلم.")
        };

        var srt = SmartCinemaSegmenter.FormatAsSrt(cues);
        Assert.Contains("00:00:01,250 --> 00:00:03,800", srt);
        Assert.Contains("00:00:05,000 --> 00:00:07,500", srt);

        var parsed = SmartCinemaSegmenter.ParseSrtOrVttCues(srt);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("Hello there.\nHow are you?", parsed[0].Text);
        Assert.Equal("مرحبا بكم في الفيلم.", parsed[1].Text);
    }

    [Theory]
    [InlineData("en", "en-es-it-pt", "en")]
    [InlineData("fr", "fr-de", "fr")]
    [InlineData("ar", "ar", "ar")]
    [InlineData("zh", "zh", "zh-Hans")]
    [InlineData("no", "nl-sv-no-da-is-af", "no-Bokmål")]
    public void TinyAsrModelCatalog_ResolvesExpectedPacks(string iso, string expectedPack, string expectedModelLang)
    {
        var resolved = TinyAsrModelCatalog.ResolveForLanguage(iso);
        Assert.NotNull(resolved);
        Assert.Equal(expectedPack, resolved!.PackName);
        Assert.Equal(expectedModelLang, resolved.ModelLanguageCode);
    }

    [Fact]
    public void GeminiSubtitleTranslator_ParsesJsonArrayAndFencedJson()
    {
        var fenced = """
                     ```json
                     [
                       {"id": 1, "text": "مرحباً بكم في المنزل."},
                       {"id": 2, "text": "هل تسمعني؟\nأجبني الآن!"}
                     ]
                     ```
                     """;

        var parsed = GeminiSubtitleTranslator.ParseTranslationJsonResponse(fenced);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("مرحباً بكم في المنزل.", parsed[1]);
        Assert.Equal("هل تسمعني؟\nأجبني الآن!", parsed[2]);
        Assert.Equal("gemini-3.5-flash", GeminiSubtitleTranslator.NormalizeModelId("models/gemini-3.5-flash"));
        Assert.Equal("gemini-3.5-flash", GeminiSubtitleTranslator.NormalizeModelId(""));

        var g35 = System.Text.Json.JsonSerializer.Serialize(GeminiSubtitleTranslator.BuildThinkingConfigForModel("gemini-3.5-flash"));
        Assert.Contains("\"thinkingLevel\":\"minimal\"", g35);

        var g25 = System.Text.Json.JsonSerializer.Serialize(GeminiSubtitleTranslator.BuildThinkingConfigForModel("gemini-2.5-flash"));
        Assert.Contains("\"thinkingBudget\":0", g25);

        Assert.Null(GeminiSubtitleTranslator.BuildThinkingConfigForModel("gemini-2.0-flash"));
    }

    [Fact]
    public void GeminiFailover_ExtractsRoutedModelDetectsLongQuotaAndRanksDiscoveredModels()
    {
        var err = "You exceeded your current quota... Quota exceeded for metric: generativelanguage.googleapis.com/generate_content_free_tier_requests, limit: 20, model: gemini-3.6-flash, description: Generate content requests per day limit exceeded on Free Tier. Please retry in 1h22m33.26s.";
        Assert.Equal("gemini-3.6-flash", GeminiSubtitleTranslator.ExtractRoutedModelFromError(err));
        Assert.True(GeminiSubtitleTranslator.IsLongQuotaExhaustion(err));
        Assert.False(GeminiSubtitleTranslator.IsLongQuotaExhaustion("Rate limit exceeded. Please retry in 12s."));

        var ranked = GeminiSubtitleTranslator.FilterAndRankDiscoveredModels([
            "models/text-embedding-004",
            "models/imagen-3.0-generate-002",
            "models/gemini-2.5-flash-tts",
            "models/gemini-2.5-flash-lite",
            "models/gemini-3.6-flash",
            "models/gemini-3.5-flash-lite",
            "models/gemma-3-27b-it"
        ]);

        Assert.DoesNotContain("text-embedding-004", ranked);
        Assert.DoesNotContain("imagen-3.0-generate-002", ranked);
        Assert.DoesNotContain("gemini-2.5-flash-tts", ranked);
        Assert.Equal("gemini-3.6-flash", ranked[0]);
        Assert.Equal("gemini-3.5-flash-lite", ranked[1]);
        Assert.Equal("gemini-2.5-flash-lite", ranked[2]);
        Assert.Equal("gemma-3-27b-it", ranked[3]);
    }

    [Fact]
    public async Task GeminiFailoverState_SkipsExhaustedAndRoutedAliasModels()
    {
        var state = new GeminiSubtitleTranslator.GeminiModelFailoverState(
            "gemini-3.5-flash",
            ["gemini-3.6-flash", "gemini-3.5-flash-lite", "gemini-2.5-flash"]);

        using var http = new HttpClient();
        // When gemini-3.5-flash fails and the 429 error reveals it routed to gemini-3.6-flash,
        // BOTH gemini-3.5-flash AND gemini-3.6-flash are skipped immediately -> jumps straight to gemini-3.5-flash-lite!
        var next = await state.MarkExhaustedAndGetNextAsync(
            failedModel: "gemini-3.5-flash",
            routedModel: "gemini-3.6-flash",
            http,
            apiKey: "",
            CancellationToken.None);

        Assert.Equal("gemini-3.5-flash-lite", next);

        state.RecordSuccess("gemini-3.5-flash-lite");
        Assert.Equal("gemini-3.5-flash-lite", state.FormatModelsUsedLabel("gemini-3.5-flash"));
    }

    [Fact]
    public async Task SaveAiSubtitleTrackAsync_UsesLangAiPatternAndAllowsDuplicateLanguage()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"movieinfo_ai_sub_{Guid.NewGuid():N}");
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        try
        {
            Directory.CreateDirectory(tempDir);
            var moviePath = Path.Combine(tempDir, "Bring Her Back - 2025.mkv");
            await File.WriteAllBytesAsync(moviePath, [0x01, 0x02]);

            var options = new DbContextOptionsBuilder<MovieInfoDbContext>().UseSqlite(conn).Options;
            var factory = new TestDbContextFactory(options);
            var init = new DatabaseInitializer(factory, NullLogger<DatabaseInitializer>.Instance);
            await init.InitializeAsync();

            var settingsService = new SettingsService(factory);
            var settings = await settingsService.GetAppSettingsAsync();
            settings.GeminiApiKey = "AIzaSyTestKey123";
            settings.GeminiModel = "gemini-3.5-flash";
            settings.TinyAsrThreads = 6;
            await settingsService.SaveAppSettingsAsync(settings);

            var reloaded = await settingsService.GetAppSettingsAsync();
            Assert.Equal("AIzaSyTestKey123", reloaded.GeminiApiKey);
            Assert.Equal("gemini-3.5-flash", reloaded.GeminiModel);
            Assert.Equal(6, reloaded.TinyAsrThreads);

            await using var db = factory.CreateDbContext();
            var movie = new Movie
            {
                FilePath = moviePath,
                DirectoryPath = tempDir,
                FileName = Path.GetFileName(moviePath),
                Container = "mkv",
                Title = "Bring Her Back",
                Year = 2025,
                SubtitleTracks =
                [
                    // Arabic already exists as an embedded track!
                    new MovieSubtitleTrack
                    {
                        SourceType = SubtitleSourceType.Embedded,
                        StreamIndex = 6,
                        LanguageCode = "ar",
                        LanguageName = "Arabic",
                        Title = "Arabic"
                    }
                ]
            };
            db.Movies.Add(movie);
            await db.SaveChangesAsync();

            var track1 = await TinyAsrTranscriptionService.SaveAiSubtitleTrackAsync(
                db, movie, reloaded, "ar",
                "1\r\n00:00:01,000 --> 00:00:03,000\r\nمرحباً\r\n\r\n",
                SubtitleSourceType.AiTranslated,
                "Gemini (gemini-3.5-flash)",
                "Translated from EN-AI",
                CancellationToken.None);

            var track2 = await TinyAsrTranscriptionService.SaveAiSubtitleTrackAsync(
                db, movie, reloaded, "ar",
                "1\r\n00:00:01,000 --> 00:00:03,000\r\nأهلاً\r\n\r\n",
                SubtitleSourceType.AiTranslated,
                "Gemini (gemini-3.5-flash)",
                "Translated from FR",
                CancellationToken.None);

            Assert.Equal("AR-AI", track1.Title);
            Assert.Equal("Bring Her Back - 2025.AR-AI.srt", Path.GetFileName(track1.ExternalFilePath));
            Assert.Equal("ar", LanguageCodes.DetectLanguageFromSubtitleFileName(track1.ExternalFilePath!, "Bring Her Back - 2025"));

            Assert.Equal("AR-AI", track2.Title);
            Assert.Equal("Bring Her Back - 2025.AR-AI.2.srt", Path.GetFileName(track2.ExternalFilePath));
            Assert.Equal(3, movie.SubtitleTracks.Count);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
