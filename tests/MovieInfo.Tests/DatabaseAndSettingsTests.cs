using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MovieInfo.Infrastructure.Data;
using MovieInfo.Infrastructure.Services;
using Xunit;

namespace MovieInfo.Tests;

public class DatabaseAndSettingsTests
{
    private sealed class TestDbContextFactory(DbContextOptions<MovieInfoDbContext> options) : IDbContextFactory<MovieInfoDbContext>
    {
        public MovieInfoDbContext CreateDbContext() => new(options);
    }

    [Fact]
    public async Task DatabaseInitializer_SeedsDefaultSettingsProvidersAndLanguages()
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
        var appSettings = await settingsService.GetAppSettingsAsync();
        var providers = await settingsService.GetSubtitleProvidersAsync();
        var langs = await settingsService.GetRequiredLanguagesAsync();

        Assert.Contains("Sample", appSettings.IgnoredFoldersCsv);
        Assert.Equal("en", appSettings.DefaultSubtitleLanguageCode);
        Assert.True(appSettings.AutoConvertEncodingToUtf8);
        Assert.Equal(3, providers.Count);
        Assert.Equal(["opensubtitles", "subdl", "subsource"], providers.Select(p => p.ProviderKey).ToArray());
        Assert.Equal(["en", "fr", "ar"], langs.Select(l => l.Code).ToArray());
    }

    [Fact]
    public async Task TestLibraryPathAsync_ValidatesReadWritePermissionsAndIgnoresSampleFolders()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"movieinfo_lib_{Guid.NewGuid():N}");
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        try
        {
            Directory.CreateDirectory(tempDir);
            Directory.CreateDirectory(Path.Combine(tempDir, "Inception (2010)"));
            Directory.CreateDirectory(Path.Combine(tempDir, "Sample"));
            Directory.CreateDirectory(Path.Combine(tempDir, "Extras"));

            await File.WriteAllBytesAsync(Path.Combine(tempDir, "Inception (2010)", "Inception.2010.mkv"), new byte[2048]);
            await File.WriteAllBytesAsync(Path.Combine(tempDir, "Sample", "sample.mkv"), new byte[2048]);
            await File.WriteAllBytesAsync(Path.Combine(tempDir, "Extras", "trailer.mp4"), new byte[2048]);

            var options = new DbContextOptionsBuilder<MovieInfoDbContext>()
                .UseSqlite(conn)
                .Options;
            var factory = new TestDbContextFactory(options);
            var initializer = new DatabaseInitializer(factory, NullLogger<DatabaseInitializer>.Instance);
            await initializer.InitializeAsync();

            var settingsService = new SettingsService(factory);
            var settings = await settingsService.GetAppSettingsAsync();
            settings.MinimumFileSizeMb = 0;
            await settingsService.SaveAppSettingsAsync(settings);

            var result = await settingsService.TestLibraryPathAsync(tempDir, recursive: true);

            Assert.True(result.Exists);
            Assert.True(result.CanRead);
            Assert.True(result.CanWrite);
            Assert.Equal(1, result.VideoFileCount);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DeleteLibraryPathAsync_DeletesMoviesUnderRemovedPathOnly()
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
        var root1 = Path.Combine(Path.GetTempPath(), "movieinfo_del_movies");
        var root2 = Path.Combine(Path.GetTempPath(), "movieinfo_del_movies2");

        var lib1 = await settingsService.AddOrUpdateLibraryPathAsync(new MovieInfo.Core.Models.MediaLibraryPath
        {
            Label = "Movies 1",
            Path = root1,
            RecursiveScan = true,
            Enabled = true
        });
        await settingsService.AddOrUpdateLibraryPathAsync(new MovieInfo.Core.Models.MediaLibraryPath
        {
            Label = "Movies 2",
            Path = root2,
            RecursiveScan = true,
            Enabled = true
        });

        await using (var db = factory.CreateDbContext())
        {
            db.Movies.AddRange(
                new MovieInfo.Core.Models.Movie
                {
                    FilePath = Path.Combine(root1, "SubFolder", "FilmA.mkv"),
                    DirectoryPath = Path.Combine(root1, "SubFolder"),
                    FileName = "FilmA.mkv",
                    Container = "mkv",
                    Title = "Film A"
                },
                new MovieInfo.Core.Models.Movie
                {
                    FilePath = Path.Combine(root2, "FilmB.mkv"),
                    DirectoryPath = root2,
                    FileName = "FilmB.mkv",
                    Container = "mkv",
                    Title = "Film B"
                });
            await db.SaveChangesAsync();
        }

        var deletedCount = await settingsService.DeleteLibraryPathAsync(lib1.Id);

        Assert.Equal(1, deletedCount);
        await using (var db = factory.CreateDbContext())
        {
            var remaining = await db.Movies.ToListAsync();
            Assert.Single(remaining);
            Assert.Equal("Film B", remaining[0].Title);
        }
    }

    [Fact]
    public async Task ResetScannedMediaAsync_ClearsMoviesAndTracksWhilePreservingSettings()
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
        await settingsService.AddOrUpdateLibraryPathAsync(new MovieInfo.Core.Models.MediaLibraryPath
        {
            Label = "Movies",
            Path = Path.Combine(Path.GetTempPath(), "movieinfo_reset_lib"),
            RecursiveScan = true,
            Enabled = true
        });

        await using (var db = factory.CreateDbContext())
        {
            db.Movies.Add(new MovieInfo.Core.Models.Movie
            {
                FilePath = Path.Combine(Path.GetTempPath(), "movieinfo_reset_lib", "Test.mkv"),
                DirectoryPath = Path.Combine(Path.GetTempPath(), "movieinfo_reset_lib"),
                FileName = "Test.mkv",
                Container = "mkv",
                Title = "Test Movie",
                AudioTracks = [new MovieInfo.Core.Models.MovieAudioTrack { StreamIndex = 1, Codec = "aac", LanguageCode = "en", LanguageName = "English" }]
            });
            await db.SaveChangesAsync();
        }

        var removed = await settingsService.ResetScannedMediaAsync();

        Assert.Equal(1, removed);
        await using (var db = factory.CreateDbContext())
        {
            Assert.Empty(await db.Movies.ToListAsync());
            Assert.Empty(await db.MovieAudioTracks.ToListAsync());
            Assert.Single(await db.MediaLibraryPaths.ToListAsync());
            Assert.Equal(3, (await db.RequiredLanguages.ToListAsync()).Count);
            Assert.Equal(3, (await db.SubtitleProviders.ToListAsync()).Count);
        }
    }

    [Fact]
    public async Task DetectLibraryChangesAsync_FindsNewlyAddedAndDeletedMovies()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"movieinfo_watch_{Guid.NewGuid():N}");
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        try
        {
            Directory.CreateDirectory(tempDir);
            var existingFile = Path.Combine(tempDir, "Existing.2020.mkv");
            var newFile = Path.Combine(tempDir, "BrandNew.2025.mkv");
            var deletedFile = Path.Combine(tempDir, "Removed.2019.mkv");

            await File.WriteAllBytesAsync(existingFile, new byte[1024]);
            await File.WriteAllBytesAsync(newFile, new byte[1024]);

            var options = new DbContextOptionsBuilder<MovieInfoDbContext>()
                .UseSqlite(conn)
                .Options;
            var factory = new TestDbContextFactory(options);
            var initializer = new DatabaseInitializer(factory, NullLogger<DatabaseInitializer>.Instance);
            await initializer.InitializeAsync();

            var settingsService = new SettingsService(factory);
            var settings = await settingsService.GetAppSettingsAsync();
            settings.MinimumFileSizeMb = 0;
            settings.AutoScanEnabled = true;
            settings.AutoScanIntervalSeconds = 45;
            settings.ScannerMaxParallelism = 6;
            settings.PreviewHardwareAcceleration = MovieInfo.Core.Models.PreviewHardwareAccel.NvidiaNvenc;
            await settingsService.SaveAppSettingsAsync(settings);

            var reloadedSettings = await settingsService.GetAppSettingsAsync();
            Assert.True(reloadedSettings.AutoScanEnabled);
            Assert.Equal(45, reloadedSettings.AutoScanIntervalSeconds);
            Assert.Equal(6, reloadedSettings.ScannerMaxParallelism);
            Assert.Equal(MovieInfo.Core.Models.PreviewHardwareAccel.NvidiaNvenc, reloadedSettings.PreviewHardwareAcceleration);

            await settingsService.AddOrUpdateLibraryPathAsync(new MovieInfo.Core.Models.MediaLibraryPath
            {
                Label = "WatchRoot",
                Path = tempDir,
                RecursiveScan = true,
                Enabled = true
            });

            await using (var db = factory.CreateDbContext())
            {
                db.Movies.AddRange(
                    new MovieInfo.Core.Models.Movie
                    {
                        FilePath = existingFile,
                        DirectoryPath = tempDir,
                        FileName = Path.GetFileName(existingFile),
                        Container = "mkv",
                        Title = "Existing"
                    },
                    new MovieInfo.Core.Models.Movie
                    {
                        FilePath = deletedFile,
                        DirectoryPath = tempDir,
                        FileName = Path.GetFileName(deletedFile),
                        Container = "mkv",
                        Title = "Removed"
                    });
                await db.SaveChangesAsync();
            }

            var scanner = new LibraryScannerService(
                factory,
                settingsService,
                mediaInspector: null!,
                tmdbClient: null!,
                dataPaths: null!,
                NullLogger<LibraryScannerService>.Instance);

            var (added, deleted) = await scanner.DetectLibraryChangesAsync();

            Assert.Single(added);
            Assert.Equal(newFile, added[0]);
            Assert.Single(deleted);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
