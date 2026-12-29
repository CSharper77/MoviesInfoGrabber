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
