namespace MovieInfo.Core.Models;

public enum AppLogLevel
{
    Trace = 0,
    Debug = 1,
    Information = 2,
    Warning = 3,
    Error = 4,
    Critical = 5
}

public record AppLogEntry(
    long Id,
    DateTime TimestampUtc,
    AppLogLevel Level,
    string Category,
    string ShortCategory,
    string ErrorType,
    int EventId,
    string Message,
    string? ExceptionType,
    string? ExceptionDetails);

public interface IAppLogStore
{
    event Action<AppLogEntry>? OnLogAdded;

    IReadOnlyList<AppLogEntry> GetEntries();
    void Clear();
    int Capacity { get; }
}
