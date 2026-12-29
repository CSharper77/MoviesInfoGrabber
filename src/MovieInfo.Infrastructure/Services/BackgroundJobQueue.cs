using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;

namespace MovieInfo.Infrastructure.Services;

public class BackgroundJobQueue(
    IJobProgressNotifier notifier,
    ILogger<BackgroundJobQueue> logger) : IBackgroundJobQueue
{
    private readonly Channel<BackgroundJobRequest> _channel = Channel.CreateUnbounded<BackgroundJobRequest>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private readonly ConcurrentDictionary<Guid, JobProgressUpdate> _recentJobs = new();
    private readonly ConcurrentDictionary<Guid, long> _enqueueSequence = new();
    private long _sequenceCounter;

    public async ValueTask<Guid> EnqueueAsync(BackgroundJobRequest request, CancellationToken cancellationToken = default)
    {
        var initial = new JobProgressUpdate(
            request.JobId,
            request.JobType,
            BackgroundJobStatus.Queued,
            request.MovieId,
            request.Title,
            "Waiting in queue...",
            0,
            DateTime.UtcNow);

        _enqueueSequence[request.JobId] = Interlocked.Increment(ref _sequenceCounter);
        _recentJobs[request.JobId] = initial;
        TrimOldJobs();

        logger.LogInformation("[JobQueue] Enqueued {JobType} job {JobId}: '{Title}' (MovieId={MovieId})",
            request.JobType, request.JobId, request.Title, request.MovieId);

        await notifier.NotifyAsync(initial, cancellationToken);
        await _channel.Writer.WriteAsync(request, cancellationToken);
        return request.JobId;
    }

    public IAsyncEnumerable<BackgroundJobRequest> DequeueAllAsync(CancellationToken cancellationToken) =>
        _channel.Reader.ReadAllAsync(cancellationToken);

    public void UpdateState(JobProgressUpdate update)
    {
        _recentJobs[update.JobId] = update;
        TrimOldJobs();
    }

    public IReadOnlyList<JobProgressUpdate> GetRecentJobs()
    {
        return _recentJobs.Values
            .OrderBy(j => j.Status switch
            {
                BackgroundJobStatus.Running => 0,
                BackgroundJobStatus.Queued => 1,
                _ => 2
            })
            .ThenBy(j => j.Status == BackgroundJobStatus.Queued
                ? _enqueueSequence.GetValueOrDefault(j.JobId, long.MaxValue)
                : 0)
            .ThenByDescending(j => j.TimestampUtc)
            .Take(50)
            .ToList();
    }

    public bool HasActiveJob(BackgroundJobType jobType, int? movieId = null) =>
        _recentJobs.Values.Any(j =>
            j.JobType == jobType &&
            j.MovieId == movieId &&
            (j.Status == BackgroundJobStatus.Queued || j.Status == BackgroundJobStatus.Running));

    public void ClearCompletedJobs()
    {
        var finished = _recentJobs.Values
            .Where(j => j.Status is BackgroundJobStatus.Completed or BackgroundJobStatus.Failed or BackgroundJobStatus.Cancelled)
            .Select(j => j.JobId)
            .ToList();

        foreach (var id in finished)
        {
            _recentJobs.TryRemove(id, out _);
            _enqueueSequence.TryRemove(id, out _);
        }
    }

    private void TrimOldJobs()
    {
        if (_recentJobs.Count <= 60)
            return;

        var oldestCompleted = _recentJobs.Values
            .Where(j => j.Status is BackgroundJobStatus.Completed or BackgroundJobStatus.Failed or BackgroundJobStatus.Cancelled)
            .OrderBy(j => j.TimestampUtc)
            .Take(_recentJobs.Count - 50)
            .ToList();

        foreach (var item in oldestCompleted)
        {
            _recentJobs.TryRemove(item.JobId, out _);
            _enqueueSequence.TryRemove(item.JobId, out _);
        }
    }
}
