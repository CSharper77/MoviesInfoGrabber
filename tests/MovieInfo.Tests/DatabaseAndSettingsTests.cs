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
}
