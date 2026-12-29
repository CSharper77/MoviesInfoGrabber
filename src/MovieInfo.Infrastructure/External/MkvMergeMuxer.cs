using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;
using MovieInfo.Core.Utilities;

namespace MovieInfo.Infrastructure.External;

public partial class MkvMergeMuxer(
    ISettingsService settingsService,
    IMediaInspector mediaInspector,
    IMediaStreamRegistry mediaStreamRegistry,
    ILogger<MkvMergeMuxer> logger) : IMkvMuxer
{
    [GeneratedRegex(@"Progress:\s*(?<pct>\d+)%", RegexOptions.IgnoreCase)]
    private static partial Regex MkvMergeProgressRegex();

    public static List<string> BuildArguments(
        MkvMuxRequest request,
        string tempOutputPath,
        string? normalizedJpegCoverPath)
    {
        var args = new List<string>
        {
            "-o", tempOutputPath
        };

        // Always strip existing attachments if we are embedding a fresh cover.jpg
        if (!string.IsNullOrWhiteSpace(normalizedJpegCoverPath))
        {
            args.Add("--no-attachments");
        }

        // Source video + audio (zero re-encoding stream copy) + selected embedded subtitles
        if (request.KeepEmbeddedSubtitleStreamIndices.Count > 0)
        {
            var idCsv = string.Join(',', request.KeepEmbeddedSubtitleStreamIndices.Distinct().OrderBy(i => i));
            args.Add("--subtitle-tracks");
            args.Add(idCsv);
        }
        else
        {
            args.Add("--no-subtitles");
        }

        // Source media input file
        args.Add(request.SourceMediaPath);

        // External .srt subtitle inputs with ISO-639-2 language tags, names, and default/forced flags
        foreach (var sub in request.ExternalSubtitles)
        {
            if (string.IsNullOrWhiteSpace(sub.ExternalFilePath))
                continue;

            var iso2 = LanguageCodes.ToIso2B(sub.LanguageCode);
            var trackName = string.IsNullOrWhiteSpace(sub.TrackName)
                ? LanguageCodes.GetDisplayName(sub.LanguageCode)
                : sub.TrackName;

            args.Add("--language");
            args.Add($"0:{iso2}");
            args.Add("--track-name");
            args.Add($"0:{trackName}");
            args.Add("--default-track-flag");
            args.Add($"0:{(sub.IsDefault ? "yes" : "no")}");
            args.Add("--forced-display-flag");
            args.Add($"0:{(sub.IsForced ? "yes" : "no")}");
            args.Add(sub.ExternalFilePath);
        }

        // Embed cover poster as cover.jpg (image/jpeg)
        if (!string.IsNullOrWhiteSpace(normalizedJpegCoverPath))
        {
            args.Add("--attachment-name");
            args.Add("cover.jpg");
            args.Add("--attachment-mime-type");
            args.Add("image/jpeg");
            args.Add("--attach-file");
            args.Add(normalizedJpegCoverPath);
        }

        return args;
    }

    public async Task<MkvMuxResult> BuildAndReplaceAsync(
        MkvMuxRequest request,
        IProgress<int>? progressPercent = null,
        IProgress<string>? statusMessage = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(request.SourceMediaPath))
            return new MkvMuxResult(false, null, $"Source file not found: {request.SourceMediaPath}");

        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        var sourceDir = Path.GetDirectoryName(request.SourceMediaPath)
                        ?? throw new InvalidOperationException("Cannot resolve movie directory.");
        var baseName = Path.GetFileNameWithoutExtension(request.SourceMediaPath);
        var finalMkvPath = Path.Combine(sourceDir, $"{baseName}.mkv");
        var tempMkvPath = Path.Combine(sourceDir, $"{baseName}.mkv.tmp");
        string? tempJpegCover = null;

        try
        {
            if (File.Exists(tempMkvPath))
                File.Delete(tempMkvPath);

            // Inspect original to know expected minimum video & audio counts for post-mux verification
            statusMessage?.Report("Inspecting original media tracks before muxing...");
            var originalInspection = await mediaInspector.InspectAsync(request.SourceMediaPath, cancellationToken);
            if (!originalInspection.Success)
            {
                return new MkvMuxResult(false, null, $"Pre-mux inspection failed: {originalInspection.Error}");
            }

            // Prepare genuine JPEG cover if cover image is provided
            string? coverToAttach = null;
            if (!string.IsNullOrWhiteSpace(request.CoverImagePath) && File.Exists(request.CoverImagePath))
            {
                if (request.CoverImagePath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                    request.CoverImagePath.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                {
                    coverToAttach = request.CoverImagePath;
                }
                else
                {
                    statusMessage?.Report("Converting poster image to cover.jpg (image/jpeg)...");
                    tempJpegCover = Path.Combine(sourceDir, $".cover_{Guid.NewGuid():N}.jpg");
                    var conv = await ProcessRunner.RunAsync(
                        settings.FfmpegPath,
                        ["-y", "-v", "error", "-i", request.CoverImagePath, "-q:v", "2", tempJpegCover],
                        cancellationToken: cancellationToken);
                    coverToAttach = conv.ExitCode == 0 && File.Exists(tempJpegCover)
                        ? tempJpegCover
                        : request.CoverImagePath;
                }
            }

            // Map embedded stream indices to mkvmerge track IDs
            var muxArgs = BuildArguments(request, tempMkvPath, coverToAttach);
            logger.LogInformation("[MKV] Starting mkvmerge for movie #{MovieId}: '{Source}' -> '{Temp}' (keepEmbeddedSubs={KeepSubs}, externalSubs={ExtSubs}, attachCover={HasCover})",
                request.MovieId, request.SourceMediaPath, tempMkvPath,
                request.KeepEmbeddedSubtitleStreamIndices.Count, request.ExternalSubtitles.Count, coverToAttach is not null);

            statusMessage?.Report("Running mkvmerge (stream copy — zero re-encoding)...");
            progressPercent?.Report(5);

            var muxResult = await ProcessRunner.RunAsync(
                settings.MkvMergePath,
                muxArgs,
                onStdOutLine: line =>
                {
                    var match = MkvMergeProgressRegex().Match(line);
                    if (match.Success && int.TryParse(match.Groups["pct"].Value, out var pct))
                    {
                        var scaled = Math.Clamp((int)Math.Round(5 + pct * 0.80), 5, 85);
                        progressPercent?.Report(scaled);
                        statusMessage?.Report($"Muxing MKV (stream copy): {pct}%");
                    }
                },
                cancellationToken: cancellationToken);

            if (!muxResult.StartedSuccessfully)
            {
                return new MkvMuxResult(false, null, muxResult.StartError ?? "mkvmerge executable not found.");
            }

            // mkvmerge exit codes: 0 = OK, 1 = warnings (succeeded), 2 = error
            if (muxResult.ExitCode >= 2 || !File.Exists(tempMkvPath) || new FileInfo(tempMkvPath).Length == 0)
            {
                var err = string.IsNullOrWhiteSpace(muxResult.StandardError)
                    ? muxResult.StandardOutput.Trim()
                    : muxResult.StandardError.Trim();
                return new MkvMuxResult(false, null, $"mkvmerge failed (exit {muxResult.ExitCode}): {err}");
            }

            // Verify temp .mkv.tmp with mkvmerge --identify and ffprobe BEFORE touching original
            progressPercent?.Report(88);
            statusMessage?.Report("Verifying temporary .mkv.tmp integrity with mkvmerge & ffprobe...");

            var identify = await ProcessRunner.RunAsync(
                settings.MkvMergePath,
                ["--identify", tempMkvPath],
                cancellationToken: cancellationToken);

            if (identify.ExitCode != 0)
            {
                return new MkvMuxResult(false, null, $"Verification failed: mkvmerge --identify rejected temp output ({identify.StandardError}). Original file untouched.");
            }

            var verified = await mediaInspector.InspectAsync(tempMkvPath, cancellationToken);
            if (!verified.Success)
            {
                return new MkvMuxResult(false, null, $"Verification failed: ffprobe could not read temp MKV ({verified.Error}). Original file untouched.");
            }

            if (verified.VideoStreams.Count < originalInspection.VideoStreams.Count)
            {
                return new MkvMuxResult(false, null, "Verification failed: compiled MKV is missing a video stream. Original file untouched.");
            }

            if (verified.AudioStreams.Count < originalInspection.AudioStreams.Count)
            {
                return new MkvMuxResult(false, null, "Verification failed: compiled MKV is missing an audio stream. Original file untouched.");
            }

            // Safe swap: release any active in-app preview streams, then move original to backup/staging with retry
            progressPercent?.Report(94);
            statusMessage?.Report("Verification passed. Releasing preview streams and replacing original file...");

            await mediaStreamRegistry.ReleaseMovieStreamsAsync(request.MovieId);

            var originalBackupPath = $"{request.SourceMediaPath}.bak";
            if (File.Exists(originalBackupPath))
                originalBackupPath = $"{request.SourceMediaPath}.{DateTime.UtcNow:yyyyMMddHHmmss}.bak";

            await MoveFileWithRetryAsync(request.SourceMediaPath, originalBackupPath, request.MovieId, overwrite: false, cancellationToken);

            try
            {
                await MoveFileWithRetryAsync(tempMkvPath, finalMkvPath, request.MovieId, overwrite: true, cancellationToken);
            }
            catch (Exception swapEx)
            {
                // Roll back original file if final rename fails
                logger.LogError(swapEx, "Swap failed; rolling back original file '{Original}'", request.SourceMediaPath);
                if (!File.Exists(request.SourceMediaPath) && File.Exists(originalBackupPath))
                {
                    File.Move(originalBackupPath, request.SourceMediaPath);
                }
                throw;
            }

            string? retainedBackup = null;
            if (request.KeepOriginalBackup)
            {
                retainedBackup = originalBackupPath;
            }
            else
            {
                try
                {
                    File.Delete(originalBackupPath);
                }
                catch (Exception delEx)
                {
                    logger.LogWarning(delEx, "Could not delete temporary original backup '{Backup}'", originalBackupPath);
                    retainedBackup = originalBackupPath;
                }
            }

            // Optionally delete loose .srt files that were muxed into the MKV
            var deletedSrtCount = 0;
            if (request.DeleteLooseSrtAfterMux)
            {
                foreach (var sub in request.ExternalSubtitles)
                {
                    if (!string.IsNullOrWhiteSpace(sub.ExternalFilePath) && File.Exists(sub.ExternalFilePath))
                    {
                        try
                        {
                            File.Delete(sub.ExternalFilePath);
                            deletedSrtCount++;
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(ex, "Could not remove loose subtitle file '{Path}'", sub.ExternalFilePath);
                        }
                    }
                }
            }

            progressPercent?.Report(100);
            var summary = $"Compiled & verified '{Path.GetFileName(finalMkvPath)}' (zero re-encoding)."
                          + (deletedSrtCount > 0 ? $" Cleaned up {deletedSrtCount} loose .srt file(s)." : "")
                          + (retainedBackup is not null ? $" Backup kept at '{Path.GetFileName(retainedBackup)}'." : "");

            logger.LogInformation("[MKV] {Summary}", summary);
            statusMessage?.Report(summary);
            return new MkvMuxResult(true, finalMkvPath, summary, retainedBackup, deletedSrtCount);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "MKV muxing failed for '{Source}'", request.SourceMediaPath);
            return new MkvMuxResult(false, null, $"MKV muxing failed: {ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(tempMkvPath)) File.Delete(tempMkvPath);
                if (tempJpegCover is not null && File.Exists(tempJpegCover)) File.Delete(tempJpegCover);
            }
            catch
            {
                // ignore temp cleanup failure
            }
        }
    }

    private async Task MoveFileWithRetryAsync(
        string sourcePath,
        string destPath,
        int movieId,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 10;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Move(sourcePath, destPath, overwrite);
                return;
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                await mediaStreamRegistry.ReleaseMovieStreamsAsync(movieId);
                await Task.Delay(300, cancellationToken);
            }
        }
    }
}
