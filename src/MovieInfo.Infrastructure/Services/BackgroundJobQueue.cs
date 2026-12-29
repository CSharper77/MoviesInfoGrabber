using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;

namespace MovieInfo.Infrastructure.Services;

public class BackgroundJobQueue(ILogger<BackgroundJobQueue> logger) : IBackgroundJobQueue
{
    private readonly Channel<BackgroundJobRequest> _channel = Channel.CreateUnbounded<BackgroundJobRequest>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private readonly ConcurrentDictionary<Guid, JobProgressUpdate> _recentJobs = new();

    public async ValueTask<Guid> EnqueueAsync(BackgroundJobRequest request, CancellationToken cancellationToken = default)
    {
        var initial = new JobProgressUpdate(
            request.JobId,
            request.JobType,
            BackgroundJobStatus.Queued,
            request.MovieId,
            request.Title,
            "Queued...",
            0,
            DateTime.UtcNow);

        _recentJobs[request.JobId] = initial;
        TrimOldJobs();

        logger.LogInformation("[JobQueue] Enqueued {JobType} job {JobId}: '{Title}' (MovieId={MovieId})",
            request.JobType, request.JobId, request.Title, request.MovieId);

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

    public IReadOnlyList<JobProgressUpdate> GetRecentJobs() =>
        _recentJobs.Values
            .OrderByDescending(j => j.TimestampUtc)
            .Take(20)
            .ToList();

    public bool HasActiveJob(BackgroundJobType jobType, int? movieId = null) =>
        _recentJobs.Values.Any(j =>
            j.JobType == jobType &&
            j.MovieId == movieId &&
            (j.Status == BackgroundJobStatus.Queued || j.Status == BackgroundJobStatus.Running));

    private void TrimOldJobs()
    {
        if (_recentJobs.Count <= 30)
            return;

        var oldestCompleted = _recentJobs.Values
            .Where(j => j.Status is BackgroundJobStatus.Completed or BackgroundJobStatus.Failed or BackgroundJobStatus.Cancelled)
            .OrderBy(j => j.TimestampUtc)
            .Take(_recentJobs.Count - 20)
            .ToList();

        foreach (var item in oldestCompleted)
        {
            _recentJobs.TryRemove(item.JobId, out _);
        }
    }
}
