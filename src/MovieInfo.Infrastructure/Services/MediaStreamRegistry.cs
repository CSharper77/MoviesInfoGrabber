using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;

namespace MovieInfo.Infrastructure.Services;

public class MediaStreamRegistry(ILogger<MediaStreamRegistry> logger) : IMediaStreamRegistry
{
    private sealed record ActiveStream(Guid Id, CancellationTokenSource Cts, Process? Process);

    private readonly ConcurrentDictionary<int, ConcurrentDictionary<Guid, ActiveStream>> _active = new();

    public IDisposable Register(int movieId, CancellationTokenSource cts, Process? process = null)
    {
        var id = Guid.NewGuid();
        var bag = _active.GetOrAdd(movieId, _ => new ConcurrentDictionary<Guid, ActiveStream>());
        bag[id] = new ActiveStream(id, cts, process);

        return new UnregisterHandle(() =>
        {
            if (_active.TryGetValue(movieId, out var movieBag))
            {
                movieBag.TryRemove(id, out _);
            }
        });
    }

    public async Task ReleaseMovieStreamsAsync(int movieId)
    {
        if (!_active.TryRemove(movieId, out var bag) || bag.IsEmpty)
            return;

        logger.LogInformation("[Streams] Releasing {Count} active preview stream(s) for movie #{MovieId}", bag.Count, movieId);

        var processesToWait = new List<Process>();

        foreach (var entry in bag.Values)
        {
            try
            {
                if (!entry.Cts.IsCancellationRequested)
                    entry.Cts.Cancel();
            }
            catch
            {
                // ignore already disposed CTS
            }

            if (entry.Process is not null)
            {
                try
                {
                    if (!entry.Process.HasExited)
                    {
                        entry.Process.Kill(entireProcessTree: true);
                        processesToWait.Add(entry.Process);
                    }
                }
                catch
                {
                    // ignore already exited / disposed process
                }
            }
        }

        foreach (var proc in processesToWait)
        {
            try
            {
                using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await proc.WaitForExitAsync(waitCts.Token);
            }
            catch
            {
                // ignore timeout or disposed process
            }
        }

        // Brief grace period for Windows OS file handle teardown
        await Task.Delay(150);
    }

    private sealed class UnregisterHandle(Action onDispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                onDispose();
            }
        }
    }
}
