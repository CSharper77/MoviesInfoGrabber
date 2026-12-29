using Microsoft.Extensions.Logging;
using MovieInfo.Core.Models;

namespace MovieInfo.Infrastructure.Services;

public sealed class InMemoryAppLogStore : IAppLogStore
{
    private readonly object _lock = new();
    private readonly LinkedList<AppLogEntry> _entries = new();
    private long _nextId;

    public int Capacity { get; }

    public event Action<AppLogEntry>? OnLogAdded;

    public InMemoryAppLogStore(int capacity = 2000)
    {
        Capacity = Math.Max(100, capacity);
    }

    public void Add(LogLevel level, string category, EventId eventId, string message, Exception? exception)
    {
        var appLevel = MapLogLevel(level);
        if (appLevel is null)
            return;

        var shortCategory = ExtractShortCategory(category);
        var errorType = ClassifyErrorType(category, message, exception);
        var entry = new AppLogEntry(
            Id: Interlocked.Increment(ref _nextId),
            TimestampUtc: DateTime.UtcNow,
            Level: appLevel.Value,
            Category: category,
            ShortCategory: shortCategory,
            ErrorType: errorType,
            EventId: eventId.Id,
            Message: message,
            ExceptionType: exception?.GetType().Name,
            ExceptionDetails: exception?.ToString());

        lock (_lock)
        {
            _entries.AddLast(entry);
            while (_entries.Count > Capacity)
            {
                _entries.RemoveFirst();
            }
        }

        try
        {
            OnLogAdded?.Invoke(entry);
        }
        catch
        {
            // Never let a UI subscriber crash the logging pipeline
        }
    }

    public IReadOnlyList<AppLogEntry> GetEntries()
    {
        lock (_lock)
        {
            return _entries.ToList();
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
        }
    }

    public ILoggerProvider CreateLoggerProvider() => new InMemoryAppLoggerProvider(this);

    private static AppLogLevel? MapLogLevel(LogLevel level) => level switch
    {
        LogLevel.Trace => AppLogLevel.Trace,
        LogLevel.Debug => AppLogLevel.Debug,
        LogLevel.Information => AppLogLevel.Information,
        LogLevel.Warning => AppLogLevel.Warning,
        LogLevel.Error => AppLogLevel.Error,
        LogLevel.Critical => AppLogLevel.Critical,
        _ => null
    };

    public static string ExtractShortCategory(string category)
    {
        if (string.IsNullOrWhiteSpace(category))
            return "App";

        var lastDot = category.LastIndexOf('.');
        return lastDot >= 0 && lastDot < category.Length - 1
            ? category[(lastDot + 1)..]
            : category;
    }

    public static string ClassifyErrorType(string category, string message, Exception? exception)
    {
        var cat = category ?? string.Empty;
        var msg = message ?? string.Empty;

        if (cat.Contains("VideoTranscoder", StringComparison.OrdinalIgnoreCase) ||
            cat.Contains("Transcode", StringComparison.OrdinalIgnoreCase) ||
            cat.Contains("Ffmpeg", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("ffprobe", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("nvenc", StringComparison.OrdinalIgnoreCase))
        {
            return "Transcode / FFmpeg";
        }

        if (cat.Contains("MkvMerge", StringComparison.OrdinalIgnoreCase) ||
            cat.Contains("Mux", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("mkvmerge", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("mkvpropedit", StringComparison.OrdinalIgnoreCase))
        {
            return "MKV Muxing";
        }

        if (cat.Contains("Subtitle", StringComparison.OrdinalIgnoreCase) ||
            cat.Contains("OpenSubtitles", StringComparison.OrdinalIgnoreCase) ||
            cat.Contains("SubDl", StringComparison.OrdinalIgnoreCase) ||
            cat.Contains("SubSource", StringComparison.OrdinalIgnoreCase) ||
            cat.Contains("Alass", StringComparison.OrdinalIgnoreCase) ||
            cat.Contains("Ffsubsync", StringComparison.OrdinalIgnoreCase))
        {
            return "Subtitles & Sync";
        }

        if (cat.Contains("Tmdb", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("TMDB", StringComparison.OrdinalIgnoreCase))
        {
            return "TMDB / Posters";
        }

        if (cat.Contains("LibraryScanner", StringComparison.OrdinalIgnoreCase) ||
            cat.Contains("PeriodicLibraryScan", StringComparison.OrdinalIgnoreCase) ||
            cat.Contains("BackgroundJob", StringComparison.OrdinalIgnoreCase))
        {
            return "Library & Jobs";
        }

        if (cat.Contains("MovieInfo.Http", StringComparison.OrdinalIgnoreCase) ||
            cat.Contains("MediaStream", StringComparison.OrdinalIgnoreCase) ||
            cat.Contains("Circuit", StringComparison.OrdinalIgnoreCase) ||
            cat.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase))
        {
            return "HTTP / UI & Streams";
        }

        if (cat.Contains("EntityFrameworkCore", StringComparison.OrdinalIgnoreCase) ||
            cat.Contains("Database", StringComparison.OrdinalIgnoreCase) ||
            cat.Contains("DbContext", StringComparison.OrdinalIgnoreCase) ||
            exception?.GetType().Name.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true)
        {
            return "Database";
        }

        if (exception is HttpRequestException or TaskCanceledException or TimeoutException)
            return "Network / Timeout";

        if (exception is IOException or UnauthorizedAccessException)
            return "File System / IO";

        return "Startup & System";
    }

    private sealed class InMemoryAppLoggerProvider(InMemoryAppLogStore store) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new InMemoryAppLogger(store, categoryName);

        public void Dispose()
        {
        }
    }

    private sealed class InMemoryAppLogger(InMemoryAppLogStore store, string categoryName) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;

            var message = formatter(state, exception);
            if (string.IsNullOrWhiteSpace(message) && exception is null)
                return;

            store.Add(logLevel, categoryName, eventId, message, exception);
        }
    }
}
