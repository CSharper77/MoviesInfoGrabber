using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;

namespace MovieInfo.Infrastructure.External;

public class FfsubsyncEngine(
    ISettingsService settingsService,
    ILogger<FfsubsyncEngine> logger) : ISubtitleSyncEngine
{
    public string EngineName => "ffsubsync";

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        return await ProcessRunner.IsExecutableAvailableAsync(settings.FfsubsyncPath, "--version", cancellationToken);
    }

    public async Task<SubtitleSyncResult> SyncAsync(
        string mediaFilePath,
        string subtitleFilePath,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(mediaFilePath))
            return new SubtitleSyncResult(false, EngineName, $"Video file not found: {mediaFilePath}");

        if (!File.Exists(subtitleFilePath))
            return new SubtitleSyncResult(false, EngineName, $"Subtitle file not found: {subtitleFilePath}");

        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        var tempOutput = $"{subtitleFilePath}.ffs.{Guid.NewGuid():N}.srt";

        try
        {
            progress?.Report("Running ffsubsync speech alignment...");
            var args = new[]
            {
                mediaFilePath,
                "-i", subtitleFilePath,
                "-o", tempOutput
            };

            var result = await ProcessRunner.RunAsync(
                settings.FfsubsyncPath,
                args,
                onStdOutLine: line => { if (!string.IsNullOrWhiteSpace(line)) progress?.Report(line.Trim()); },
                onStdErrLine: line => { if (!string.IsNullOrWhiteSpace(line)) progress?.Report(line.Trim()); },
                cancellationToken: cancellationToken);

            if (!result.StartedSuccessfully)
            {
                return new SubtitleSyncResult(false, EngineName, result.StartError ?? "ffsubsync binary not found.");
            }

            if (result.ExitCode != 0 || !File.Exists(tempOutput) || new FileInfo(tempOutput).Length == 0)
            {
                var err = string.IsNullOrWhiteSpace(result.StandardError)
                    ? result.StandardOutput.Trim()
                    : result.StandardError.Trim();
                return new SubtitleSyncResult(false, EngineName, $"ffsubsync failed (exit {result.ExitCode}): {err}", err);
            }

            File.Move(tempOutput, subtitleFilePath, overwrite: true);
            logger.LogInformation("ffsubsync synced '{Subtitle}' against '{Media}'.", subtitleFilePath, mediaFilePath);
            return new SubtitleSyncResult(true, EngineName, "Synchronized successfully with ffsubsync.", result.StandardOutput);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "ffsubsync threw exception");
            return new SubtitleSyncResult(false, EngineName, $"ffsubsync error: {ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(tempOutput)) File.Delete(tempOutput);
            }
            catch
            {
                // ignore cleanup
            }
        }
    }
}
