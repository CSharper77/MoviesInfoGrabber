using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Models;

namespace MovieInfo.Infrastructure.Data;

public class DatabaseInitializer(
    IDbContextFactory<MovieInfoDbContext> dbFactory,
    ILogger<DatabaseInitializer> logger)
{
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);

        await db.Database.EnsureCreatedAsync(cancellationToken);

        // Apply idempotent additive column migrations for existing SQLite databases
        await EnsureColumnExistsAsync(db, "AppSettings", "AutoScanEnabled", "INTEGER NOT NULL DEFAULT 1", cancellationToken);
        await EnsureColumnExistsAsync(db, "AppSettings", "AutoScanIntervalSeconds", "INTEGER NOT NULL DEFAULT 300", cancellationToken);
        await EnsureColumnExistsAsync(db, "AppSettings", "ScannerMaxParallelism", "INTEGER NOT NULL DEFAULT 4", cancellationToken);
        await EnsureColumnExistsAsync(db, "AppSettings", "PreviewHardwareAcceleration", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureColumnExistsAsync(db, "AppSettings", "SceneCutterDefaultAudioLanguageCode", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await EnsureColumnExistsAsync(db, "AppSettings", "SceneCutterDefaultSubtitleLanguageCode", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await EnsureColumnExistsAsync(db, "AppSettings", "SceneCutterDefaultSubtitleTemplateId", "INTEGER NULL", cancellationToken);
        await EnsureColumnExistsAsync(db, "AppSettings", "SceneCutterOutputDirectory", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await EnsureColumnExistsAsync(db, "AppSettings", "GeminiApiKey", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await EnsureColumnExistsAsync(db, "AppSettings", "GeminiModel", "TEXT NOT NULL DEFAULT 'gemini-3.5-flash'", cancellationToken);
        await EnsureColumnExistsAsync(db, "AppSettings", "GeminiFallbackModelsCsv", "TEXT NOT NULL DEFAULT 'gemini-3.5-flash-lite, gemini-3-flash-preview, gemini-2.5-flash, gemini-2.5-flash-lite'", cancellationToken);
        await EnsureColumnExistsAsync(db, "AppSettings", "TinyAsrThreads", "INTEGER NOT NULL DEFAULT 4", cancellationToken);

        // Ensure SubtitleStyleTemplates table exists for existing SQLite databases created before Scene Cutter
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "SubtitleStyleTemplates" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_SubtitleStyleTemplates" PRIMARY KEY AUTOINCREMENT,
                "Name" TEXT NOT NULL,
                "Description" TEXT NOT NULL DEFAULT '',
                "IsBuiltIn" INTEGER NOT NULL DEFAULT 0,
                "FontFamily" TEXT NOT NULL DEFAULT 'Arial',
                "FontSize" INTEGER NOT NULL DEFAULT 46,
                "TextColorHex" TEXT NOT NULL DEFAULT '#FFFFFF',
                "Bold" INTEGER NOT NULL DEFAULT 1,
                "Italic" INTEGER NOT NULL DEFAULT 0,
                "Uppercase" INTEGER NOT NULL DEFAULT 0,
                "BackgroundStyle" INTEGER NOT NULL DEFAULT 0,
                "BackgroundColorHex" TEXT NOT NULL DEFAULT '#000000',
                "BackgroundOpacity" INTEGER NOT NULL DEFAULT 72,
                "OutlineColorHex" TEXT NOT NULL DEFAULT '#000000',
                "OutlineWidth" REAL NOT NULL DEFAULT 2.5,
                "ShadowDepth" REAL NOT NULL DEFAULT 2.0,
                "Alignment" INTEGER NOT NULL DEFAULT 2,
                "MarginV" INTEGER NOT NULL DEFAULT 54,
                "MarginH" INTEGER NOT NULL DEFAULT 48,
                "LetterSpacing" REAL NOT NULL DEFAULT 0,
                "DirectionMode" INTEGER NOT NULL DEFAULT 0,
                "CreatedAtUtc" TEXT NOT NULL,
                "UpdatedAtUtc" TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_SubtitleStyleTemplates_Name" ON "SubtitleStyleTemplates" ("Name");
            """, cancellationToken);

        // Enable WAL mode for better concurrent read/write performance with background jobs
        try
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not set SQLite WAL mode (may be in-memory database)");
        }

        if (!await db.AppSettings.AnyAsync(cancellationToken))
        {
            db.AppSettings.Add(new AppSettings
            {
                Id = 1,
                IgnoredFoldersCsv = "Sample,Extras,Featurettes,@eaDir,#recycle",
                MinimumFileSizeMb = 50,
                AutoScanEnabled = true,
                AutoScanIntervalSeconds = 300,
                ScannerMaxParallelism = 4,
                TmdbEnabled = false,
                TmdbReadAccessToken = string.Empty,
                GeminiApiKey = string.Empty,
                GeminiModel = "gemini-3.5-flash",
                GeminiFallbackModelsCsv = "gemini-3.5-flash-lite, gemini-3-flash-preview, gemini-2.5-flash, gemini-2.5-flash-lite",
                TinyAsrThreads = 4,
                DefaultSubtitleLanguageCode = "en",
                AutoConvertEncodingToUtf8 = true,
                PreviewHardwareAcceleration = PreviewHardwareAccel.Auto,
                DefaultSyncEngine = SyncEnginePreference.Alass,
                KeepOriginalBackup = false,
                DeleteLooseSrtAfterMux = true,
                FfmpegPath = "ffmpeg",
                FfprobePath = "ffprobe",
                MkvMergePath = "mkvmerge",
                AlassPath = "alass",
                FfsubsyncPath = "ffsubsync",
                UpdatedAtUtc = DateTime.UtcNow
            });
        }

        if (!await db.SubtitleProviders.AnyAsync(cancellationToken))
        {
            db.SubtitleProviders.AddRange(
                new SubtitleProviderConfig
                {
                    ProviderKey = "opensubtitles",
                    DisplayName = "OpenSubtitles.com",
                    Enabled = false,
                    Priority = 1
                },
                new SubtitleProviderConfig
                {
                    ProviderKey = "subdl",
                    DisplayName = "SubDL",
                    Enabled = false,
                    Priority = 2
                },
                new SubtitleProviderConfig
                {
                    ProviderKey = "subsource",
                    DisplayName = "SubSource.net",
                    Enabled = false,
                    Priority = 3
                });
        }

        if (!await db.RequiredLanguages.AnyAsync(cancellationToken))
        {
            db.RequiredLanguages.AddRange(
                new RequiredLanguage { Code = "en", Name = "English", Enabled = true, SortOrder = 1 },
                new RequiredLanguage { Code = "fr", Name = "French", Enabled = true, SortOrder = 2 },
                new RequiredLanguage { Code = "ar", Name = "Arabic", Enabled = true, SortOrder = 3 });
        }

        if (!await db.SubtitleStyleTemplates.AnyAsync(cancellationToken))
        {
            var now = DateTime.UtcNow;
            db.SubtitleStyleTemplates.AddRange(
                new SubtitleStyleTemplate
                {
                    Name = "Cinema Classic",
                    Description = "Crisp white dialogue with clean dark outline & subtle drop shadow",
                    IsBuiltIn = true,
                    FontFamily = "Arial",
                    FontSize = 48,
                    TextColorHex = "#FFFFFF",
                    Bold = true,
                    Italic = false,
                    Uppercase = false,
                    BackgroundStyle = SubtitleBackgroundStyle.None,
                    BackgroundColorHex = "#000000",
                    BackgroundOpacity = 70,
                    OutlineColorHex = "#000000",
                    OutlineWidth = 2.6,
                    ShadowDepth = 2.0,
                    Alignment = SubtitleAlignment.BottomCenter,
                    MarginV = 58,
                    MarginH = 56,
                    LetterSpacing = 0.2,
                    DirectionMode = SubtitleDirectionMode.Auto,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                },
                new SubtitleStyleTemplate
                {
                    Name = "Cinema Yellow",
                    Description = "Warm theatrical gold subtitles with bold contrast outline",
                    IsBuiltIn = true,
                    FontFamily = "Trebuchet MS",
                    FontSize = 50,
                    TextColorHex = "#FACC15",
                    Bold = true,
                    Italic = false,
                    Uppercase = false,
                    BackgroundStyle = SubtitleBackgroundStyle.None,
                    BackgroundColorHex = "#000000",
                    BackgroundOpacity = 75,
                    OutlineColorHex = "#0A0A0A",
                    OutlineWidth = 3.0,
                    ShadowDepth = 2.5,
                    Alignment = SubtitleAlignment.BottomCenter,
                    MarginV = 60,
                    MarginH = 56,
                    LetterSpacing = 0.3,
                    DirectionMode = SubtitleDirectionMode.Auto,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                },
                new SubtitleStyleTemplate
                {
                    Name = "Dark Glass Box",
                    Description = "Modern translucent dark backdrop ideal for bright or busy scenes",
                    IsBuiltIn = true,
                    FontFamily = "Roboto",
                    FontSize = 46,
                    TextColorHex = "#F8FAFC",
                    Bold = false,
                    Italic = false,
                    Uppercase = false,
                    BackgroundStyle = SubtitleBackgroundStyle.TranslucentBox,
                    BackgroundColorHex = "#090D16",
                    BackgroundOpacity = 74,
                    OutlineColorHex = "#000000",
                    OutlineWidth = 0,
                    ShadowDepth = 0,
                    Alignment = SubtitleAlignment.BottomCenter,
                    MarginV = 54,
                    MarginH = 52,
                    LetterSpacing = 0,
                    DirectionMode = SubtitleDirectionMode.Auto,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                },
                new SubtitleStyleTemplate
                {
                    Name = "Rounded Pill",
                    Description = "Sleek padded dark pill container with soft depth for streaming clips",
                    IsBuiltIn = true,
                    FontFamily = "Poppins",
                    FontSize = 45,
                    TextColorHex = "#FFFFFF",
                    Bold = true,
                    Italic = false,
                    Uppercase = false,
                    BackgroundStyle = SubtitleBackgroundStyle.RoundedPill,
                    BackgroundColorHex = "#111827",
                    BackgroundOpacity = 82,
                    OutlineColorHex = "#000000",
                    OutlineWidth = 0,
                    ShadowDepth = 2.0,
                    Alignment = SubtitleAlignment.BottomCenter,
                    MarginV = 58,
                    MarginH = 60,
                    LetterSpacing = 0,
                    DirectionMode = SubtitleDirectionMode.Auto,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                },
                new SubtitleStyleTemplate
                {
                    Name = "Arabic Cinema",
                    Description = "RTL-optimized Cairo Arabic typography with warm cream text & frosted box",
                    IsBuiltIn = true,
                    FontFamily = "Cairo",
                    FontSize = 54,
                    TextColorHex = "#FFFBEB",
                    Bold = true,
                    Italic = false,
                    Uppercase = false,
                    BackgroundStyle = SubtitleBackgroundStyle.TranslucentBox,
                    BackgroundColorHex = "#0B0F19",
                    BackgroundOpacity = 70,
                    OutlineColorHex = "#000000",
                    OutlineWidth = 1.5,
                    ShadowDepth = 1.5,
                    Alignment = SubtitleAlignment.BottomCenter,
                    MarginV = 62,
                    MarginH = 56,
                    LetterSpacing = 0,
                    DirectionMode = SubtitleDirectionMode.Rtl,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                },
                new SubtitleStyleTemplate
                {
                    Name = "Arabic Classic Naskh",
                    Description = "Traditional Amiri calligraphy serif with crisp dark outline for drama & history",
                    IsBuiltIn = true,
                    FontFamily = "Amiri",
                    FontSize = 58,
                    TextColorHex = "#FFFFFF",
                    Bold = true,
                    Italic = false,
                    Uppercase = false,
                    BackgroundStyle = SubtitleBackgroundStyle.None,
                    BackgroundColorHex = "#000000",
                    BackgroundOpacity = 75,
                    OutlineColorHex = "#000000",
                    OutlineWidth = 3.0,
                    ShadowDepth = 2.5,
                    Alignment = SubtitleAlignment.BottomCenter,
                    MarginV = 64,
                    MarginH = 56,
                    LetterSpacing = 0,
                    DirectionMode = SubtitleDirectionMode.Rtl,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                },
                new SubtitleStyleTemplate
                {
                    Name = "Social Reels Bold",
                    Description = "High-impact bold uppercase captions raised above mobile UI overlays",
                    IsBuiltIn = true,
                    FontFamily = "Montserrat",
                    FontSize = 58,
                    TextColorHex = "#FFE600",
                    Bold = true,
                    Italic = false,
                    Uppercase = true,
                    BackgroundStyle = SubtitleBackgroundStyle.None,
                    BackgroundColorHex = "#000000",
                    BackgroundOpacity = 80,
                    OutlineColorHex = "#000000",
                    OutlineWidth = 4.2,
                    ShadowDepth = 3.5,
                    Alignment = SubtitleAlignment.BottomCenter,
                    MarginV = 145,
                    MarginH = 64,
                    LetterSpacing = 0.8,
                    DirectionMode = SubtitleDirectionMode.Auto,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                },
                new SubtitleStyleTemplate
                {
                    Name = "Broadcast Lower-Third",
                    Description = "Full-width translucent cinema bar for documentaries, interviews & trailers",
                    IsBuiltIn = true,
                    FontFamily = "Segoe UI",
                    FontSize = 44,
                    TextColorHex = "#F8FAFC",
                    Bold = false,
                    Italic = false,
                    Uppercase = false,
                    BackgroundStyle = SubtitleBackgroundStyle.CinemaBar,
                    BackgroundColorHex = "#05070D",
                    BackgroundOpacity = 78,
                    OutlineColorHex = "#000000",
                    OutlineWidth = 0.8,
                    ShadowDepth = 1.0,
                    Alignment = SubtitleAlignment.BottomCenter,
                    MarginV = 44,
                    MarginH = 80,
                    LetterSpacing = 0.2,
                    DirectionMode = SubtitleDirectionMode.Auto,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });
        }

        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("MovieInfo SQLite database initialized and seeded.");
    }

    private async Task EnsureColumnExistsAsync(
        MovieInfoDbContext db,
        string tableName,
        string columnName,
        string columnDefinition,
        CancellationToken cancellationToken)
    {
        var conn = db.Database.GetDbConnection();
        var shouldClose = conn.State != System.Data.ConnectionState.Open;
        if (shouldClose)
            await conn.OpenAsync(cancellationToken);

        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"PRAGMA table_info({tableName});";
            var exists = false;
            await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                    {
                        exists = true;
                        break;
                    }
                }
            }

            if (!exists)
            {
                await using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnDefinition};";
                await alter.ExecuteNonQueryAsync(cancellationToken);
                logger.LogInformation("[DB Migration] Added missing column {Table}.{Column}", tableName, columnName);
            }
        }
        finally
        {
            if (shouldClose && conn.State == System.Data.ConnectionState.Open)
                await conn.CloseAsync();
        }
    }
}
