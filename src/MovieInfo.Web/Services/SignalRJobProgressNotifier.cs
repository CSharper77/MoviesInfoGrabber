using Microsoft.AspNetCore.SignalR;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;
using MovieInfo.Web.Hubs;

namespace MovieInfo.Web.Services;

public class SignalRJobProgressNotifier(IHubContext<JobProgressHub> hubContext) : IJobProgressNotifier
{
    public event Action<JobProgressUpdate>? OnProgress;

    public async Task NotifyAsync(JobProgressUpdate update, CancellationToken cancellationToken = default)
    {
        OnProgress?.Invoke(update);
        await hubContext.Clients.All.SendAsync("JobProgress", update, cancellationToken);
    }
}
