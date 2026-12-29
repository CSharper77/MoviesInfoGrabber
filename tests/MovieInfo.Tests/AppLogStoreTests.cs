using Microsoft.Extensions.Logging;
using MovieInfo.Core.Models;
using MovieInfo.Infrastructure.Services;
using Xunit;

namespace MovieInfo.Tests;

public class AppLogStoreTests
{
    [Fact]
    public void LoggerProvider_CapturesLevelsExceptionsAndClassifiesErrorTypes()
    {
        var store = new InMemoryAppLogStore(capacity: 200);
        using var provider = store.CreateLoggerProvider();

        var ffmpegLogger = provider.CreateLogger("MovieInfo.Infrastructure.External.VideoTranscoderService");
        var subLogger = provider.CreateLogger("MovieInfo.Infrastructure.Providers.OpenSubtitlesProvider");
        var muxLogger = provider.CreateLogger("MovieInfo.Infrastructure.External.MkvMergeMuxer");

        ffmpegLogger.LogWarning("NVENC preset fallback engaged");
        subLogger.LogError(new HttpRequestException("429 Too Many Requests"), "Subtitle download failed");
        muxLogger.LogCritical(new IOException("Disk full"), "MKV replace failed");

        var entries = store.GetEntries();
        Assert.Equal(3, entries.Count);

        Assert.Equal(AppLogLevel.Warning, entries[0].Level);
        Assert.Equal("Transcode / FFmpeg", entries[0].ErrorType);
        Assert.Equal("VideoTranscoderService", entries[0].ShortCategory);
        Assert.Null(entries[0].ExceptionType);

        Assert.Equal(AppLogLevel.Error, entries[1].Level);
        Assert.Equal("Subtitles & Sync", entries[1].ErrorType);
        Assert.Equal("HttpRequestException", entries[1].ExceptionType);
        Assert.Contains("429 Too Many Requests", entries[1].ExceptionDetails);

        Assert.Equal(AppLogLevel.Critical, entries[2].Level);
        Assert.Equal("MKV Muxing", entries[2].ErrorType);
        Assert.Equal("IOException", entries[2].ExceptionType);
    }

    [Fact]
    public void RingBuffer_EnforcesCapacityAndSupportsClear()
    {
        var store = new InMemoryAppLogStore(capacity: 100);
        using var provider = store.CreateLoggerProvider();
        var logger = provider.CreateLogger("MovieInfo.Startup");

        for (var i = 1; i <= 125; i++)
        {
            logger.LogInformation("Log entry #{Number}", i);
        }

        var entries = store.GetEntries();
        Assert.Equal(100, entries.Count);
        Assert.Equal("Log entry #26", entries[0].Message);
        Assert.Equal("Log entry #125", entries[^1].Message);

        store.Clear();
        Assert.Empty(store.GetEntries());
    }
}
