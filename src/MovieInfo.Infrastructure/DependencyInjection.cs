using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MovieInfo.Core.Interfaces;
using MovieInfo.Infrastructure.Clients;
using MovieInfo.Infrastructure.Data;
using MovieInfo.Infrastructure.External;
using MovieInfo.Infrastructure.Providers;
using MovieInfo.Infrastructure.Services;

namespace MovieInfo.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddMovieInfoInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var dataPaths = new AppDataPaths(configuration);
        services.AddSingleton(dataPaths);

        var connectionString = configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            var dbPath = Path.Combine(dataPaths.DataDirectory, "movieinfo.db");
            connectionString = $"Data Source={dbPath}";
        }

        services.AddDbContextFactory<MovieInfoDbContext>(options =>
            options.UseSqlite(connectionString));

        services.AddHttpClient();
        services.AddSingleton<DatabaseInitializer>();
        services.AddSingleton<ISubtitleEncodingConverter, SubtitleEncodingService>();
        services.AddSingleton<IMediaStreamRegistry, MediaStreamRegistry>();

        services.AddScoped<ISettingsService, SettingsService>();
        services.AddScoped<IMediaInspector, FfmpegMediaInspector>();
        services.AddScoped<ITmdbClient, TmdbClient>();
        services.AddScoped<ILibraryScanner, LibraryScannerService>();

        // Subtitle providers & AI transcription / translation
        services.AddScoped<ISubtitleProvider, OpenSubtitlesProvider>();
        services.AddScoped<ISubtitleProvider, SubDlProvider>();
        services.AddScoped<ISubtitleProvider, SubSourceProvider>();
        services.AddScoped<ISubtitleWorkflowService, SubtitleWorkflowService>();
        services.AddScoped<TinyAsrTranscriptionService>();
        services.AddScoped<GeminiSubtitleTranslator>();
        services.AddScoped<ISubtitleAiService, SubtitleAiService>();

        // Sync engines
        services.AddScoped<ISubtitleSyncEngine, AlassSyncEngine>();
        services.AddScoped<ISubtitleSyncEngine, FfsubsyncEngine>();
        services.AddScoped<ISubtitleSyncCoordinator, SubtitleSyncCoordinator>();

        // MKV Muxer, Video Transcoder & Scene Cutter
        services.AddScoped<IMkvMuxer, MkvMergeMuxer>();
        services.AddScoped<IVideoTranscoder, VideoTranscoderService>();
        services.AddScoped<ISubtitleTemplateService, SubtitleTemplateService>();
        services.AddScoped<ISceneCutterService, SceneCutterService>();

        // Background channel queue + hosted workers
        services.AddSingleton<BackgroundJobQueue>();
        services.AddSingleton<IBackgroundJobQueue>(sp => sp.GetRequiredService<BackgroundJobQueue>());
        services.AddHostedService<BackgroundJobWorker>();
        services.AddHostedService<PeriodicLibraryScanWorker>();

        return services;
    }
}
