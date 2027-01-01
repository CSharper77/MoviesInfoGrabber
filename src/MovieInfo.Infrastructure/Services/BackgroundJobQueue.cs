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
    private readonly ConcurrentDictionary<Guid, byte> _cancelledJobs = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _runningJobCts = new();
    private readonly object _stateLock = new();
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
            DateTime.UtcNow,
            TranscodeRequest: request.TranscodeRequest);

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

    public bool UpdateState(JobProgressUpdate update) =>
        TryUpdateState(update, out _);

    public bool TryUpdateState(JobProgressUpdate update, out JobProgressUpdate enriched)
    {
        lock (_stateLock)
        {
            _recentJobs.TryGetValue(update.JobId, out var existing);

            // Never allow a late/out-of-order progress tick to overwrite a terminal job state
            if (existing is not null && IsTerminal(existing.Status))
            {
                enriched = existing;
                return false;
            }

            var startedAt = existing?.StartedAtUtc
                            ?? update.StartedAtUtc
                            ?? (update.Status == BackgroundJobStatus.Running ? update.TimestampUtc : (DateTime?)null);

            DateTime? completedAt = existing?.CompletedAtUtc ?? update.CompletedAtUtc;
            if (completedAt is null && IsTerminal(update.Status))
            {
                completedAt = update.TimestampUtc;
            }

            enriched = update with
            {
                StartedAtUtc = startedAt,
                CompletedAtUtc = completedAt,
                TranscodeRequest = existing?.TranscodeRequest ?? update.TranscodeRequest,
                OutputClipFileName = update.OutputClipFileName ?? existing?.OutputClipFileName
            };

            _recentJobs[update.JobId] = enriched;
        }

        TrimOldJobs();
        return true;
    }

    public bool IsJobTerminal(Guid jobId) =>
        _recentJobs.TryGetValue(jobId, out var existing) && IsTerminal(existing.Status);

    private static bool IsTerminal(BackgroundJobStatus status) =>
        status is BackgroundJobStatus.Completed or BackgroundJobStatus.Failed or BackgroundJobStatus.Cancelled;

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
            _cancelledJobs.TryRemove(id, out _);
        }
    }

    public bool TryCancelJob(Guid jobId)
    {
        JobProgressUpdate? cancelledToNotify = null;
        CancellationTokenSource? ctsToCancel = null;

        lock (_stateLock)
        {
            if (!_recentJobs.TryGetValue(jobId, out var existing))
                return false;

            if (IsTerminal(existing.Status))
                return false;

            _cancelledJobs[jobId] = 1;
            logger.LogWarning("[JobQueue] Cancellation requested for job {JobId} ('{Title}', status={Status})",
                jobId, existing.Title, existing.Status);

            if (_runningJobCts.TryGetValue(jobId, out var cts))
            {
                ctsToCancel = cts;
            }
            else
            {
                var now = DateTime.UtcNow;
                cancelledToNotify = existing with
                {
                    Status = BackgroundJobStatus.Cancelled,
                    Message = existing.Status == BackgroundJobStatus.Queued
                        ? "Cancelled while queued."
                        : "Cancelled (no active worker).",
                    TimestampUtc = now,
                    CompletedAtUtc = existing.CompletedAtUtc ?? now
                };
                _recentJobs[jobId] = cancelledToNotify;
            }
        }

        if (ctsToCancel is not null)
        {
            try { ctsToCancel.Cancel(); } catch { }
        }
        else if (cancelledToNotify is not null)
        {
            _ = notifier.NotifyAsync(cancelledToNotify);
        }

        return true;
    }

    public bool IsJobCancelled(Guid jobId) => _cancelledJobs.ContainsKey(jobId);

    public void RegisterRunningJobCts(Guid jobId, CancellationTokenSource cts) =>
        _runningJobCts[jobId] = cts;

    public void UnregisterRunningJobCts(Guid jobId) =>
        _runningJobCts.TryRemove(jobId, out _);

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
