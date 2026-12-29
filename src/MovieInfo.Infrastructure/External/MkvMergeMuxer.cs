using System.Diagnostics;
using System.Runtime.InteropServices;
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

    public static bool CanUseInPlacePropEdit(MkvMuxRequest request, MediaInspectionResult originalInspection)
    {
        if (!request.SourceMediaPath.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase))
            return false;

        // Adding external .srt files requires full muxing
        if (request.ExternalSubtitles.Count > 0)
            return false;

        // Honor explicit backup preference via full mkvmerge swap
        if (request.KeepOriginalBackup)
            return false;

        // Removing any embedded subtitle track requires full muxing
        var existingSubIds = originalInspection.SubtitleStreams
            .Select(s => s.StreamIndex)
            .ToHashSet();
        var keepSubIds = request.KeepEmbeddedSubtitleStreamIndices.ToHashSet();
        return existingSubIds.SetEquals(keepSubIds);
    }

    public static List<string> BuildMkvPropEditArguments(
        string mkvPath,
        string? normalizedJpegCoverPath,
        int? existingCoverAttachmentId,
        MediaInspectionResult originalInspection,
        MkvMuxRequest request)
    {
        var args = new List<string> { mkvPath };

        // Update/embed cover.jpg attachment in place
        if (!string.IsNullOrWhiteSpace(normalizedJpegCoverPath))
        {
            if (existingCoverAttachmentId.HasValue)
            {
                args.Add("--delete-attachment");
                args.Add(existingCoverAttachmentId.Value.ToString());
            }

            args.Add("--attachment-name");
            args.Add("cover.jpg");
            args.Add("--attachment-mime-type");
            args.Add("image/jpeg");
            args.Add("--add-attachment");
            args.Add(normalizedJpegCoverPath);
        }

        // Update embedded subtitle default/forced flags or language tags in place if changed
        if (request.EmbeddedSubtitles is { Count: > 0 } && originalInspection.SubtitleStreams.Count > 0)
        {
            var desiredByStream = request.EmbeddedSubtitles
                .Where(s => s.EmbeddedStreamIndex.HasValue)
                .ToDictionary(s => s.EmbeddedStreamIndex!.Value, s => s);

            for (var i = 0; i < originalInspection.SubtitleStreams.Count; i++)
            {
                var current = originalInspection.SubtitleStreams[i];
                if (!desiredByStream.TryGetValue(current.StreamIndex, out var desired))
                    continue;

                var langChanged = !string.IsNullOrWhiteSpace(desired.LanguageCode) &&
                                  !string.Equals(desired.LanguageCode, "und", StringComparison.OrdinalIgnoreCase) &&
                                  !string.Equals(desired.LanguageCode, current.LanguageCode, StringComparison.OrdinalIgnoreCase);
                var defaultChanged = desired.IsDefault != current.IsDefault;
                var forcedChanged = desired.IsForced != current.IsForced;

                if (!langChanged && !defaultChanged && !forcedChanged)
                    continue;

                // mkvpropedit uses 1-based subtitle track selectors (track:s1, track:s2, ...)
                args.Add("--edit");
                args.Add($"track:s{i + 1}");

                if (defaultChanged)
                {
                    args.Add("--set");
                    args.Add($"flag-default={(desired.IsDefault ? 1 : 0)}");
                }

                if (forcedChanged)
                {
                    args.Add("--set");
                    args.Add($"flag-forced={(desired.IsForced ? 1 : 0)}");
                }

                if (langChanged)
                {
                    args.Add("--set");
                    args.Add($"language={LanguageCodes.ToIso2B(desired.LanguageCode)}");
                }
            }
        }

        return args;
    }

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

            // Apply updated language / default / forced flags for kept embedded subtitle tracks
            if (request.EmbeddedSubtitles is { Count: > 0 })
            {
                foreach (var emb in request.EmbeddedSubtitles)
                {
                    if (!emb.EmbeddedStreamIndex.HasValue)
                        continue;

                    var trackId = emb.EmbeddedStreamIndex.Value;
                    if (!string.IsNullOrWhiteSpace(emb.LanguageCode) &&
                        !string.Equals(emb.LanguageCode, "und", StringComparison.OrdinalIgnoreCase))
                    {
                        args.Add("--language");
                        args.Add($"{trackId}:{LanguageCodes.ToIso2B(emb.LanguageCode)}");
                    }

                    args.Add("--default-track-flag");
                    args.Add($"{trackId}:{(emb.IsDefault ? "yes" : "no")}");
                    args.Add("--forced-display-flag");
                    args.Add($"{trackId}:{(emb.IsForced ? "yes" : "no")}");
                }
            }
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

            // Inspect original via fast mkvmerge -J (~25ms) to verify streams & check fast-path eligibility
            statusMessage?.Report("Inspecting original media tracks...");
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

            // FAST PATH (<1s): If file is already an MKV and no tracks are added/removed,
            // update cover.jpg attachment and/or track flags IN PLACE via mkvpropedit without rewriting the video!
            if (CanUseInPlacePropEdit(request, originalInspection))
            {
                var propEditArgs = BuildMkvPropEditArguments(
                    request.SourceMediaPath,
                    coverToAttach,
                    originalInspection.CoverAttachment?.MkvAttachmentId,
                    originalInspection,
                    request);

                if (propEditArgs.Count == 1)
                {
                    progressPercent?.Report(100);
                    var upToDateMsg = $"'{Path.GetFileName(request.SourceMediaPath)}' is already up to date (no changes needed).";
                    statusMessage?.Report(upToDateMsg);
                    return new MkvMuxResult(true, request.SourceMediaPath, upToDateMsg);
                }

                var propEditPath = ResolveSiblingMkvPropEdit(settings.MkvMergePath);
                logger.LogInformation("[MKV:FastPath] Updating movie #{MovieId} ('{File}') in place via mkvpropedit (attachCover={HasCover})",
                    request.MovieId, Path.GetFileName(request.SourceMediaPath), coverToAttach is not null);

                progressPercent?.Report(25);
                statusMessage?.Report("Updating MKV header & poster in place via mkvpropedit (<1s)...");

                await mediaStreamRegistry.ReleaseMovieStreamsAsync(request.MovieId);

                var propSw = Stopwatch.StartNew();
                ProcessExecutionResult? propResult = null;
                for (var attempt = 1; attempt <= 4; attempt++)
                {
                    propResult = await ProcessRunner.RunAsync(propEditPath, propEditArgs, cancellationToken: cancellationToken);
                    if (propResult.StartedSuccessfully && propResult.ExitCode == 0)
                        break;

                    // Retry briefly only if file handle is transiently locked
                    var errText = $"{propResult.StandardError} {propResult.StandardOutput}";
                    if (attempt < 4 && (errText.Contains("open", StringComparison.OrdinalIgnoreCase) ||
                                        errText.Contains("lock", StringComparison.OrdinalIgnoreCase) ||
                                        errText.Contains("access", StringComparison.OrdinalIgnoreCase)))
                    {
                        await mediaStreamRegistry.ReleaseMovieStreamsAsync(request.MovieId);
                        await Task.Delay(250, cancellationToken);
                        continue;
                    }
                    break;
                }
                propSw.Stop();

                if (propResult is { StartedSuccessfully: true, ExitCode: 0 })
                {
                    progressPercent?.Report(85);
                    statusMessage?.Report("Verifying updated MKV header (mkvmerge -J)...");

                    var quickVerify = await mediaInspector.InspectAsync(request.SourceMediaPath, cancellationToken);
                    if (quickVerify.Success &&
                        quickVerify.VideoStreams.Count >= originalInspection.VideoStreams.Count &&
                        quickVerify.AudioStreams.Count >= originalInspection.AudioStreams.Count)
                    {
                        progressPercent?.Report(100);
                        var fastSummary = $"Updated '{Path.GetFileName(request.SourceMediaPath)}' in place via mkvpropedit in {propSw.ElapsedMilliseconds} ms (zero file rewrite).";
                        logger.LogInformation("[MKV:FastPath] {Summary}", fastSummary);
                        statusMessage?.Report(fastSummary);
                        return new MkvMuxResult(true, request.SourceMediaPath, fastSummary);
                    }
                }

                logger.LogWarning(
                    "[MKV:FastPath] mkvpropedit unavailable or failed (started={Started}, exit={Exit}, err='{Err}'); falling back to full mkvmerge.",
                    propResult?.StartedSuccessfully, propResult?.ExitCode,
                    (propResult?.StandardError ?? propResult?.StartError ?? "").Trim());
            }

            // FULL MUX PATH: mkvmerge stream copy (container upgrade, adding .srt tracks, removing tracks, or fallback)
            var muxArgs = BuildArguments(request, tempMkvPath, coverToAttach);
            logger.LogInformation("[MKV] Starting mkvmerge for movie #{MovieId}: '{Source}' -> '{Temp}' (keepEmbeddedSubs={KeepSubs}, externalSubs={ExtSubs}, attachCover={HasCover})",
                request.MovieId, request.SourceMediaPath, tempMkvPath,
                request.KeepEmbeddedSubtitleStreamIndices.Count, request.ExternalSubtitles.Count, coverToAttach is not null);

            statusMessage?.Report("Running mkvmerge (stream copy — zero re-encoding)...");
            progressPercent?.Report(5);

            var lastReportedPct = -1;
            var lastReportTick = Stopwatch.GetTimestamp();

            var muxResult = await ProcessRunner.RunAsync(
                settings.MkvMergePath,
                muxArgs,
                onStdOutLine: line =>
                {
                    var match = MkvMergeProgressRegex().Match(line);
                    if (!match.Success || !int.TryParse(match.Groups["pct"].Value, out var pct))
                        return;

                    // Throttle progress updates so stdout is never stalled by SignalR/logging chatter
                    var nowTick = Stopwatch.GetTimestamp();
                    var elapsedMs = Stopwatch.GetElapsedTime(lastReportTick, nowTick).TotalMilliseconds;
                    if (pct < 100 && pct - lastReportedPct < 2 && elapsedMs < 350)
                        return;

                    lastReportedPct = pct;
                    lastReportTick = nowTick;

                    var scaled = Math.Clamp((int)Math.Round(5 + pct * 0.85), 5, 90);
                    progressPercent?.Report(scaled);
                    statusMessage?.Report($"Muxing MKV (stream copy): {pct}%");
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

            // Single fast verification via mkvmerge -J (~25ms) — validates container & stream counts in one pass
            progressPercent?.Report(92);
            statusMessage?.Report("Verifying temporary .mkv.tmp integrity (mkvmerge -J)...");

            var verified = await mediaInspector.InspectAsync(tempMkvPath, cancellationToken);
            if (!verified.Success)
            {
                return new MkvMuxResult(false, null, $"Verification failed: could not read temp MKV ({verified.Error}). Original file untouched.");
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
            progressPercent?.Report(95);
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

    public static string ResolveSiblingMkvPropEdit(string mkvMergeConfiguredPath)
    {
        var resolvedMerge = ToolPathResolver.Resolve(mkvMergeConfiguredPath);
        var dir = Path.GetDirectoryName(resolvedMerge);
        var exeName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "mkvpropedit.exe" : "mkvpropedit";
        if (!string.IsNullOrWhiteSpace(dir))
        {
            var sibling = Path.Combine(dir, exeName);
            if (File.Exists(sibling))
                return sibling;
        }
        return "mkvpropedit";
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
