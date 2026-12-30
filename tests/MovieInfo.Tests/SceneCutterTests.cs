using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MovieInfo.Core.Models;
using MovieInfo.Core.Utilities;
using MovieInfo.Infrastructure.Data;
using MovieInfo.Infrastructure.External;
using MovieInfo.Infrastructure.Services;
using Xunit;

namespace MovieInfo.Tests;

public class SceneCutterTests
{
    private sealed class TestDbContextFactory(DbContextOptions<MovieInfoDbContext> options) : IDbContextFactory<MovieInfoDbContext>
    {
        public MovieInfoDbContext CreateDbContext() => new(options);
    }

    [Fact]
    public void AssSubtitleGenerator_ParsesSrtAndSlicesRebasedCuesWithArabicRtl()
    {
        var srt = """
        1
        00:00:05,000 --> 00:00:08,000
        Before the cut window

        2
        00:01:00,500 --> 00:01:04,250
        <i>Hello cinema world!</i>

        3
        00:01:05,000 --> 00:01:09,000
        أهلاً بك في استوديو قص المشاهد!

        4
        00:02:00,000 --> 00:02:05,000
        After the cut window
        """;

        var cues = AssSubtitleGenerator.ParseCues(srt);
        Assert.Equal(4, cues.Count);
        Assert.Equal("Hello cinema world!", cues[1].Text);
        Assert.True(AssSubtitleGenerator.ContainsArabic(cues[2].Text));

        var style = new SubtitleStyleTemplate
        {
            FontFamily = "Cairo",
            FontSize = 52,
            TextColorHex = "#FACC15",
            Bold = true,
            BackgroundStyle = SubtitleBackgroundStyle.TranslucentBox,
            BackgroundColorHex = "#090D16",
            BackgroundOpacity = 70,
            Alignment = SubtitleAlignment.BottomCenter,
            MarginV = 60,
            DirectionMode = SubtitleDirectionMode.Auto
        };

        var ass = AssSubtitleGenerator.GenerateAss(
            cues,
            clipStartSeconds: 60.0,
            clipEndSeconds: 75.0,
            offsetMilliseconds: 0,
            style: style,
            playResX: 1920,
            playResY: 1080);

        Assert.Contains("PlayResX: 1920", ass);
        Assert.Contains("PlayResY: 1080", ass);
        Assert.Contains("Style: Default,Cairo,52,&H0015CCFA", ass);
        Assert.Contains(",3,", ass); // BorderStyle=3 for TranslucentBox
        Assert.DoesNotContain("Before the cut window", ass);
        Assert.DoesNotContain("After the cut window", ass);
        Assert.Contains("Dialogue: 1,0:00:00.50,0:00:04.25,Default,,0,0,0,,Hello cinema world!", ass);
        // Arabic line wrapped in Unicode RLE (\u202B) + PDF (\u202C)
        Assert.Contains("\u202Bأهلاً بك في استوديو قص المشاهد!\u202C", ass);
    }

    [Fact]
    public void AssSubtitleGenerator_CinemaBarEmitsSynchronizedLayer0VectorDrawing()
    {
        var cues = new List<SubtitleCueItem>
        {
            new(1, 10.0, 14.0, "Line one\nLine two")
        };

        var style = new SubtitleStyleTemplate
        {
            FontFamily = "Segoe UI",
            FontSize = 44,
            BackgroundStyle = SubtitleBackgroundStyle.CinemaBar,
            BackgroundColorHex = "#05070D",
            BackgroundOpacity = 80
        };

        var ass = AssSubtitleGenerator.GenerateAss(cues, 8.0, 20.0, 0, style, 1920, 1080);

        Assert.Contains("Style: CinemaBar,", ass);
        Assert.Contains("Dialogue: 0,0:00:02.00,0:00:06.00,CinemaBar,", ass);
        Assert.Contains("\\p1", ass);
        Assert.Contains("Dialogue: 1,0:00:02.00,0:00:06.00,Default,,0,0,0,,Line one\\NLine two", ass);
    }

    [Fact]
    public void AssSubtitleGenerator_TimecodeParseFormatAndPathEscaping()
    {
        Assert.Equal("01:02:03.450", AssSubtitleGenerator.FormatTimecode(3723.45));
        Assert.True(AssSubtitleGenerator.TryParseTimecode("01:02:03.450", out var sec1));
        Assert.Equal(3723.45, sec1, precision: 3);

        Assert.True(AssSubtitleGenerator.TryParseTimecode("02:15.5", out var sec2));
        Assert.Equal(135.5, sec2, precision: 3);

        Assert.True(AssSubtitleGenerator.TryParseTimecode("42.25", out var sec3));
        Assert.Equal(42.25, sec3, precision: 3);

        var escapedWin = AssSubtitleGenerator.EscapeFfmpegFilterPath(@"E:\Projects\MovieInfo\data\tmp\burn_1.ass");
        Assert.Equal("E\\:/Projects/MovieInfo/data/tmp/burn_1.ass", escapedWin);

        // ASS color alpha inversion: 100% opaque -> 00, 0% opaque -> FF, RGB -> BGR
        Assert.Equal("&H0015CCFA", AssSubtitleGenerator.ToAssColor("#FACC15", 100));
        Assert.Equal("&HFF0000FF", AssSubtitleGenerator.ToAssColor("#FF0000", 0));
    }

    [Fact]
    public void SceneCutterService_BuildsCutArgumentsWithAudioSubtitleBurnInAndAspectRatio()
    {
        var req = new SceneCutRequest(
            MovieId: 5,
            MovieTitle: "Dune",
            SourceMediaPath: "/movies/Dune.mkv",
            SourceVideoCodec: "hevc",
            SourceWidth: 1920,
            SourceHeight: 1080,
            StartSeconds: 120.5,
            EndSeconds: 155.0,
            AudioTrackOrder: 2,
            SubtitleTrackId: 11,
            SubtitleOffsetMs: 0,
            SubtitleStyle: new SubtitleStyleTemplate(),
            OutputFileName: "Dune_Scene",
            OutputFormat: SceneOutputFormat.Mp4,
            AspectRatio: SceneAspectRatio.Original,
            TargetResolution: TranscodeResolution.P1080,
            VideoCodec: TranscodeVideoCodec.H264Cpu,
            QualityValue: 20,
            Preset: "medium",
            FadeDurationSeconds: 0.5,
            NormalizeAudio: true,
            SaveLocation: SceneSaveLocation.MovieFolder);

        var args = SceneCutterService.BuildCutArguments(
            req,
            assSubtitlePath: "/data/tmp/burn_1.ass",
            fontsDirectory: "/data/fonts",
            outputPath: "/data/clips/Dune_Scene.mp4",
            outWidth: 1920,
            outHeight: 1080);

        Assert.Contains("-ss", args);
        Assert.Contains("120.5", args);
        Assert.Contains("-t", args);
        Assert.Contains("34.5", args);
        Assert.Contains("0:a:2?", args);
        Assert.Contains("libx264", args);
        Assert.Contains("+faststart", args);

        // Verify inherited chapters & source metadata are stripped and clean clip title + seekability flags are applied
        Assert.Equal("-1", args[args.IndexOf("-map_metadata") + 1]);
        Assert.Equal("-1", args[args.IndexOf("-map_metadata:s") + 1]);
        Assert.Equal("-1", args[args.IndexOf("-map_chapters") + 1]);
        Assert.Equal("title=Dune Scene", args[args.IndexOf("-metadata") + 1]);
        Assert.Equal("48", args[args.IndexOf("-g") + 1]);
        Assert.Equal("make_zero", args[args.IndexOf("-avoid_negative_ts") + 1]);
        Assert.Equal("34.5", args[args.LastIndexOf("-t") + 1]);

        var vfIndex = args.IndexOf("-vf");
        Assert.True(vfIndex >= 0);
        var vf = args[vfIndex + 1];
        Assert.StartsWith("setpts=PTS-STARTPTS,", vf);
        Assert.Contains("ass=filename='/data/tmp/burn_1.ass':fontsdir='/data/fonts'", vf);
        Assert.Contains("fade=t=in:st=0:d=0.5", vf);
        Assert.Contains("fade=t=out:st=34:d=0.5", vf);

        var afIndex = args.IndexOf("-af");
        Assert.True(afIndex >= 0);
        var af = args[afIndex + 1];
        Assert.StartsWith("asetpts=PTS-STARTPTS,", af);
        Assert.Contains("loudnorm=", af);
        Assert.Contains("afade=t=in:st=0:d=0.5", af);

        // Verify 9:16 Blur Fill uses filter_complex with boxblur & overlay + ASS burn-in + zero-based PTS
        var verticalReq = req with { AspectRatio = SceneAspectRatio.Vertical9x16Blur };
        var (vw, vh) = SceneCutterService.ComputeOutputDimensions(1920, 1080, TranscodeResolution.Original, SceneAspectRatio.Vertical9x16Blur);
        Assert.Equal((1080, 1920), (vw, vh));

        var vArgs = SceneCutterService.BuildCutArguments(
            verticalReq,
            assSubtitlePath: "/data/tmp/burn_2.ass",
            fontsDirectory: null,
            outputPath: "/data/clips/Dune_Reel.mp4",
            outWidth: vw,
            outHeight: vh);

        var fcIndex = vArgs.IndexOf("-filter_complex");
        Assert.True(fcIndex >= 0);
        var fc = vArgs[fcIndex + 1];
        Assert.Contains("[0:v:0]setpts=PTS-STARTPTS,split=2[bg][fg]", fc);
        Assert.Contains("boxblur=24:6", fc);
        Assert.Contains("ass=filename='/data/tmp/burn_2.ass'", fc);
        Assert.Contains("[vout]", vArgs);
        Assert.Equal("-1", vArgs[vArgs.IndexOf("-map_chapters") + 1]);
        Assert.Equal("-1", vArgs[vArgs.IndexOf("-map_metadata") + 1]);
    }

    [Fact]
    public async Task SubtitleTemplateService_SeedsBuiltInsAndSupportsCustomCrud()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        var options = new DbContextOptionsBuilder<MovieInfoDbContext>()
            .UseSqlite(conn)
            .Options;
        var factory = new TestDbContextFactory(options);
        var initializer = new DatabaseInitializer(factory, NullLogger<DatabaseInitializer>.Instance);
        await initializer.InitializeAsync();

        var svc = new SubtitleTemplateService(factory);
        var seeded = await svc.GetTemplatesAsync();

        Assert.Equal(8, seeded.Count);
        Assert.Contains(seeded, t => t.Name == "Cinema Classic" && t.IsBuiltIn);
        Assert.Contains(seeded, t => t.Name == "Arabic Cinema" && t.FontFamily == "Cairo" && t.DirectionMode == SubtitleDirectionMode.Rtl);

        // Built-in templates cannot be deleted
        var builtInId = seeded[0].Id;
        Assert.False(await svc.DeleteTemplateAsync(builtInId));

        // Save new custom template
        var custom = await svc.SaveTemplateAsync(new SubtitleStyleTemplate
        {
            Name = "My Arabic Shorts",
            Description = "Custom bold yellow Arabic pill",
            FontFamily = "Almarai",
            FontSize = 56,
            TextColorHex = "#FFE600",
            BackgroundStyle = SubtitleBackgroundStyle.RoundedPill,
            BackgroundColorHex = "#111827",
            BackgroundOpacity = 85,
            DirectionMode = SubtitleDirectionMode.Rtl
        });

        Assert.True(custom.Id > 0);
        Assert.False(custom.IsBuiltIn);

        var all = await svc.GetTemplatesAsync();
        Assert.Equal(9, all.Count);
        Assert.Equal("My Arabic Shorts", all[0].Name); // Custom templates appear first

        // Update custom template
        custom.FontSize = 62;
        var updated = await svc.SaveTemplateAsync(custom);
        Assert.Equal(custom.Id, updated.Id);
        Assert.Equal(62, updated.FontSize);

        // Delete custom template
        Assert.True(await svc.DeleteTemplateAsync(custom.Id));
        Assert.Equal(8, (await svc.GetTemplatesAsync()).Count);
    }

    [Fact]
    public async Task SettingsService_PersistsSceneCutterDefaultsAndResolvesOutputPathFallback()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        var options = new DbContextOptionsBuilder<MovieInfoDbContext>()
            .UseSqlite(conn)
            .Options;
        var factory = new TestDbContextFactory(options);
        var initializer = new DatabaseInitializer(factory, NullLogger<DatabaseInitializer>.Instance);
        await initializer.InitializeAsync();

        var settingsService = new SettingsService(factory);
        var settings = await settingsService.GetAppSettingsAsync();
        settings.SceneCutterDefaultAudioLanguageCode = "eng";
        settings.SceneCutterDefaultSubtitleLanguageCode = "ara";
        settings.SceneCutterDefaultSubtitleTemplateId = 5;
        settings.SceneCutterOutputDirectory = "/clips/custom";
        await settingsService.SaveAppSettingsAsync(settings);

        var reloaded = await settingsService.GetAppSettingsAsync();
        Assert.Equal("en", reloaded.SceneCutterDefaultAudioLanguageCode);
        Assert.Equal("ar", reloaded.SceneCutterDefaultSubtitleLanguageCode);
        Assert.Equal(5, reloaded.SceneCutterDefaultSubtitleTemplateId);
        Assert.Equal("/clips/custom", reloaded.SceneCutterOutputDirectory);

        // Verify "none" is preserved for Clean Cut default and null resets template to Auto
        reloaded.SceneCutterDefaultSubtitleLanguageCode = "none";
        reloaded.SceneCutterDefaultSubtitleTemplateId = null;
        reloaded.SceneCutterOutputDirectory = "";
        await settingsService.SaveAppSettingsAsync(reloaded);

        var reloaded2 = await settingsService.GetAppSettingsAsync();
        Assert.Equal("none", reloaded2.SceneCutterDefaultSubtitleLanguageCode);
        Assert.Null(reloaded2.SceneCutterDefaultSubtitleTemplateId);
        Assert.Equal(string.Empty, reloaded2.SceneCutterOutputDirectory);

        // Verify output path resolution: uses configured directory when set, otherwise alongside source movie
        var tempRoot = Path.Combine(Path.GetTempPath(), $"movieinfo_cutter_{Guid.NewGuid():N}");
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["MovieInfo:DataDirectory"] = tempRoot })
            .Build();
        var dataPaths = new AppDataPaths(config);
        try
        {
            var cutter = new SceneCutterService(factory, settingsService, null!, null!, dataPaths, NullLogger<SceneCutterService>.Instance);

            var customPath = cutter.GetTargetOutputPath(
                SceneSaveLocation.ConfiguredOutputDirectory,
                Path.Combine(tempRoot, "Movies", "Dune", "Dune.mkv"),
                "MyClip",
                "Dune",
                10,
                40,
                SceneOutputFormat.Mp4,
                configuredOutputDirectory: Path.Combine(tempRoot, "CustomOut"));

            Assert.Equal(Path.Combine(tempRoot, "CustomOut", "MyClip.mp4"), customPath);

            var fallbackPath = cutter.GetTargetOutputPath(
                SceneSaveLocation.ConfiguredOutputDirectory,
                Path.Combine(tempRoot, "Movies", "Dune", "Dune.mkv"),
                "MyClip",
                "Dune",
                10,
                40,
                SceneOutputFormat.Mp4,
                configuredOutputDirectory: "");

            Assert.Equal(Path.Combine(tempRoot, "Movies", "Dune", "MyClip.mp4"), fallbackPath);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void TrueTypeFontHelper_ParsesGoogleFontsCss2AndBinaryOpenTypeNameTable()
    {
        var sampleCss = """
        @font-face {
          font-family: 'Cairo';
          font-style: normal;
          font-weight: 400;
          src: url(https://fonts.gstatic.com/s/cairo/v28/SLXgc1nY6HkvangtZmpQdkhzfH5lkSs2SgRjCAGMQ1z0hOA-W1Q.ttf) format('truetype');
        }
        @font-face {
          font-family: 'Cairo';
          font-style: normal;
          font-weight: 700;
          src: url(https://fonts.gstatic.com/s/cairo/v28/SLXgc1nY6HkvangtZmpQdkhzfH5lkSs2SgRjCAGMQ1z0hAc5W1Q.ttf) format('truetype');
        }
        """;

        var faces = TrueTypeFontHelper.ParseGoogleCssFontUrls(sampleCss);
        Assert.Equal(2, faces.Count);
        Assert.Equal(400, faces[0].Weight);
        Assert.False(faces[0].Italic);
        Assert.EndsWith(".ttf", faces[0].Url);
        Assert.Equal(700, faces[1].Weight);

        // Build minimal valid OpenType binary with 'name' table containing Name ID 1 ("Cairo Bold") and Name ID 16 ("Cairo")
        var str1 = System.Text.Encoding.BigEndianUnicode.GetBytes("Cairo Bold");
        var str16 = System.Text.Encoding.BigEndianUnicode.GetBytes("Cairo");
        var nameHeaderLen = 6 + 2 * 12;
        var nameTable = new byte[nameHeaderLen + str1.Length + str16.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(2, 2), 2); // count = 2
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(4, 2), (ushort)nameHeaderLen);

        // Record 0: Platform 3, Lang 0x0409, NameID 1
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(6, 2), 3);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(10, 2), 0x0409);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(12, 2), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(14, 2), (ushort)str1.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(16, 2), 0);

        // Record 1: Platform 3, Lang 0x0409, NameID 16
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(18, 2), 3);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(22, 2), 0x0409);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(24, 2), 16);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(26, 2), (ushort)str16.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(28, 2), (ushort)str1.Length);

        Buffer.BlockCopy(str1, 0, nameTable, nameHeaderLen, str1.Length);
        Buffer.BlockCopy(str16, 0, nameTable, nameHeaderLen + str1.Length, str16.Length);

        var sfnt = new byte[12 + 16 + nameTable.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(4, 2), 1); // numTables = 1
        sfnt[12] = (byte)'n'; sfnt[13] = (byte)'a'; sfnt[14] = (byte)'m'; sfnt[15] = (byte)'e';
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(20, 4), 28); // offset
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(24, 4), (uint)nameTable.Length);
        Buffer.BlockCopy(nameTable, 0, sfnt, 28, nameTable.Length);

        var family = TrueTypeFontHelper.TryReadFontFamilyName(sfnt);
        Assert.Equal("Cairo", family);
    }

    [Fact]
    public async Task SceneCutterService_OnlyScansWhenConfiguredDirectoryIsSetAndSupportsRename()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"movieinfo_gallery_{Guid.NewGuid():N}");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["MovieInfo:DataDirectory"] = tempRoot })
            .Build();
        var dataPaths = new AppDataPaths(config);
        var outDir = Path.Combine(tempRoot, "CutOut");

        try
        {
            Directory.CreateDirectory(outDir);
            await File.WriteAllBytesAsync(Path.Combine(outDir, "Dune_Scene_01.mp4"), new byte[2048]);
            await File.WriteAllBytesAsync(Path.Combine(outDir, "Notes.txt"), new byte[64]);

            var cutter = new SceneCutterService(null!, null!, new StubMediaInspector(), null!, dataPaths, NullLogger<SceneCutterService>.Instance);

            // Must return empty when output directory is NOT configured
            Assert.Empty(await cutter.ScanExportedClipsDetailedAsync(""));
            Assert.Empty(await cutter.ScanExportedClipsDetailedAsync(null));

            // Scans & enriches when configured output directory is set
            var scanned = await cutter.ScanExportedClipsDetailedAsync(outDir);
            Assert.Single(scanned);
            Assert.Equal("Dune_Scene_01.mp4", scanned[0].FileName);
            Assert.Equal(32.5, scanned[0].DurationSeconds);
            Assert.Equal(1080, scanned[0].Width);
            Assert.Equal(1920, scanned[0].Height);
            Assert.True(scanned[0].IsVertical);
            Assert.Equal("9:16", scanned[0].AspectLabel);

            // Rename clip safely
            var rename = cutter.RenameExportedClip("Dune_Scene_01.mp4", "Epic Sandworm Scene", outDir);
            Assert.True(rename.Success);
            Assert.Equal("Epic Sandworm Scene.mp4", rename.NewFileName);
            Assert.True(File.Exists(Path.Combine(outDir, "Epic Sandworm Scene.mp4")));
            Assert.False(File.Exists(Path.Combine(outDir, "Dune_Scene_01.mp4")));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void SceneCutterService_BuildsPosterOutroFilterComplexForFadeInAndOutAndCrossfade()
    {
        var baseReq = new SceneCutRequest(
            MovieId: 7,
            MovieTitle: "Interstellar",
            SourceMediaPath: "/movies/Interstellar.mkv",
            SourceVideoCodec: "h264",
            SourceWidth: 1920,
            SourceHeight: 1080,
            StartSeconds: 300,
            EndSeconds: 330,
            AudioTrackOrder: 0,
            SubtitleTrackId: 4,
            SubtitleOffsetMs: 0,
            SubtitleStyle: new SubtitleStyleTemplate(),
            OutputFileName: "Interstellar_Clip",
            OutputFormat: SceneOutputFormat.Mp4,
            AspectRatio: SceneAspectRatio.Original,
            TargetResolution: TranscodeResolution.P1080,
            VideoCodec: TranscodeVideoCodec.H264Cpu,
            QualityValue: 20,
            Preset: "medium",
            FadeDurationSeconds: 0.5,
            NormalizeAudio: false,
            SaveLocation: SceneSaveLocation.MovieFolder,
            AppendEmbeddedPosterOutro: true,
            EmbeddedPosterPath: "/data/posters/movie_7_embedded.jpg",
            PosterOutroDurationSeconds: 4.0,
            PosterOutroFade: PosterOutroFadeEffect.FadeInAndOut,
            PosterOutroFadeSeconds: 0.8);

        var fadeArgs = SceneCutterService.BuildCutArguments(
            baseReq,
            assSubtitlePath: "/data/tmp/burn.ass",
            fontsDirectory: null,
            outputPath: "/movies/Interstellar_Clip.mp4",
            outWidth: 1920,
            outHeight: 1080);

        Assert.Contains("-loop", fadeArgs);
        Assert.Contains("/data/posters/movie_7_embedded.jpg", fadeArgs);
        Assert.Contains("anullsrc=channel_layout=stereo:sample_rate=48000", fadeArgs);
        var fcIdx = fadeArgs.IndexOf("-filter_complex");
        Assert.True(fcIdx >= 0);
        var fc = fadeArgs[fcIdx + 1];
        Assert.Contains("boxblur=28:8", fc);
        Assert.Contains("fade=t=in:st=0:d=0.8", fc);
        Assert.Contains("fade=t=out:st=3.2:d=0.8", fc);
        Assert.Contains("[vscene][vposter]concat=n=2:v=1:a=0", fc);
        Assert.Contains("[ascene][aposter]concat=n=2:v=0:a=1[aout]", fc);
        Assert.Equal("-1", fadeArgs[fadeArgs.IndexOf("-map_chapters") + 1]);
        Assert.Equal("title=Interstellar Clip", fadeArgs[fadeArgs.IndexOf("-metadata") + 1]);
        Assert.Equal("34", fadeArgs[fadeArgs.LastIndexOf("-t") + 1]);

        // Verify CrossfadeFromScene uses xfade transition
        var xfadeReq = baseReq with { PosterOutroFade = PosterOutroFadeEffect.CrossfadeFromScene, PosterOutroFadeSeconds = 1.0 };
        var xfadeArgs = SceneCutterService.BuildCutArguments(
            xfadeReq,
            assSubtitlePath: "/data/tmp/burn.ass",
            fontsDirectory: null,
            outputPath: "/movies/Interstellar_Clip.mp4",
            outWidth: 1920,
            outHeight: 1080);

        var xfc = xfadeArgs[xfadeArgs.IndexOf("-filter_complex") + 1];
        Assert.Contains("[vscene][vposter]xfade=transition=fade:duration=1:offset=29", xfc);
        Assert.Contains("afade=t=out:st=29.5:d=0.5", xfc);
        Assert.Equal("33", xfadeArgs[xfadeArgs.LastIndexOf("-t") + 1]);
    }

    private sealed class StubMediaInspector : MovieInfo.Core.Interfaces.IMediaInspector
    {
        public Task<MediaInspectionResult> InspectAsync(string mediaFilePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MediaInspectionResult(
                Success: true,
                Error: null,
                DurationSeconds: 32.5,
                VideoStreams: [new InspectedVideoStream(0, "h264", "High", 1080, 1920, "24 fps", "yuv420p", null, true)],
                AudioStreams: [new InspectedAudioStream(1, "aac", "en", 2, "stereo", null, true)],
                SubtitleStreams: [],
                CoverAttachment: null));

        public Task<bool> ExtractCoverAttachmentAsync(string mediaFilePath, int streamIndex, string outputImagePath, int? mkvAttachmentId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<string?> ExtractSubtitleAsVttAsync(string mediaFilePath, int subtitleStreamIndex, CancellationToken cancellationToken = default, int? subtitleTrackOrder = null) =>
            Task.FromResult<string?>(null);
    }
}
