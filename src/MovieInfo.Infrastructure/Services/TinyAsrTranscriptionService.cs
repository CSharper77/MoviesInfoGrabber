using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;
using MovieInfo.Core.Utilities;
using MovieInfo.Infrastructure.Data;
using MovieInfo.Infrastructure.External;
using TinyAsr;

namespace MovieInfo.Infrastructure.Services;

public class TinyAsrTranscriptionService(
    IDbContextFactory<MovieInfoDbContext> dbFactory,
    ISettingsService settingsService,
    IHttpClientFactory httpClientFactory,
    AppDataPaths dataPaths,
    ILogger<TinyAsrTranscriptionService> logger)
{
    private const int SampleRate = Recognizer.SampleRate; // 16000 Hz
    private const int ChunkSamples = SampleRate;          // 1.0 second chunks (64 KB PCM float32)

    private static readonly SemaphoreSlim DownloadLock = new(1, 1);
    private static readonly ConcurrentDictionary<string, Recognizer> RecognizerCache = new(StringComparer.OrdinalIgnoreCase);

    public async Task<AiTranscribeResult> TranscribeMovieAudioAsync(
        AiTranscribeRequest request,
        IProgress<(int Percent, string Message)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var movie = await db.Movies
            .AsSplitQuery()
            .Include(m => m.AudioTracks.OrderBy(a => a.StreamIndex))
            .Include(m => m.SubtitleTracks)
            .FirstOrDefaultAsync(m => m.Id == request.MovieId, cancellationToken);

        if (movie is null)
            return new AiTranscribeResult(false, null, 0, $"Movie #{request.MovieId} not found.");

        if (!File.Exists(movie.FilePath))
            return new AiTranscribeResult(false, null, 0, $"Movie file not found on disk: {movie.FilePath}");

        var orderedAudio = movie.AudioTracks.OrderBy(a => a.StreamIndex).ToList();
        if (orderedAudio.Count == 0)
            return new AiTranscribeResult(false, null, 0, "This movie has no detected audio tracks to transcribe.");

        var audioIdx = Math.Clamp(request.AudioTrackIndex, 0, orderedAudio.Count - 1);
        var audioTrack = orderedAudio[audioIdx];

        var mapping = TinyAsrModelCatalog.ResolveForLanguage(request.AudioLanguageCode, dataPaths.ModelsDirectory);
        if (mapping is null)
        {
            return new AiTranscribeResult(
                false, null, 0,
                $"Language '{request.AudioLanguageCode}' is not supported by the TinyASR model catalog.");
        }

        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        var threads = Math.Clamp(settings.TinyAsrThreads, 1, 16);
        var beam = request.UseBeamSearch ? Recognizer.DefaultBeam : 1;
        var totalSw = Stopwatch.StartNew();

        logger.LogInformation(
            "[TinyASR] Starting transcription for movie #{MovieId} ('{Title}'), Audio #{Stream} (idx={Idx}), Lang={Lang} ({ModelLang}), Pack={Pack}, Threads={Threads}, Beam={Beam}",
            movie.Id, movie.Title, audioTrack.StreamIndex, audioIdx, mapping.Iso1Code, mapping.ModelLanguageCode, mapping.PackName, threads, beam);

        // Stage 1: Ensure Silero VAD + language pack are downloaded & cached
        progress?.Report((2, "Checking TinyASR speech models..."));
        var vadPath = await EnsureModelFileAsync(
            TinyAsrModelCatalog.SileroVadFileName,
            TinyAsrModelCatalog.SileroVadApproxBytes,
            2, 5,
            progress,
            cancellationToken);

        var packFileName = TinyAsrModelCatalog.GetPackFileName(mapping.PackName);
        var packPath = await EnsureModelFileAsync(
            packFileName,
            mapping.ApproxSizeBytes,
            5, 14,
            progress,
            cancellationToken);

        // Stage 2: Load (or reuse cached) TinyASR Recognizer
        progress?.Report((15, $"Loading TinyASR model '{mapping.PackName}' ({threads} CPU threads)..."));
        var recognizer = await Task.Run(() =>
        {
            var r = RecognizerCache.GetOrAdd(packFileName, _ => Recognizer.Load(packPath, vadPath));
            r.Threads = threads;
            return r;
        }, cancellationToken);

        var resolvedModelLang = ResolveRecognizerLanguage(recognizer, mapping.ModelLanguageCode, mapping.Iso1Code);
        if (resolvedModelLang is null)
        {
            return new AiTranscribeResult(
                false, null, 0,
                $"Loaded TinyASR pack '{mapping.PackName}' does not expose language '{mapping.ModelLanguageCode}'. Available: {string.Join(", ", recognizer.Languages)}");
        }

        // Stage 3: Stream 16 kHz mono float32 audio directly from FFmpeg into TinyASR
        var words = await StreamAndTranscribeAudioAsync(
            movie,
            audioTrack,
            audioIdx,
            recognizer,
            resolvedModelLang,
            mapping.Iso1Code,
            beam,
            settings.FfmpegPath,
            progress,
            cancellationToken);

        if (words.Count == 0)
        {
            return new AiTranscribeResult(
                false, null, 0,
                $"TinyASR detected no spoken dialogue in Audio #{audioTrack.StreamIndex} ({mapping.DisplayName}). Check that the selected audio track and language match the movie audio.");
        }

        // Stage 4: Smart Cinema Segmentation (42 chars/line, max 2 lines, 1.0-6.0s, punctuation & pauses)
        progress?.Report((94, $"Applying Smart Cinema Segmentation to {words.Count:N0} recognized words..."));
        var cues = SmartCinemaSegmenter.Segment(words, SubtitleSegmentOptions.Default);
        if (cues.Count == 0)
        {
            return new AiTranscribeResult(false, null, 0, "Smart Cinema Segmentation produced zero subtitle cues.");
        }

        var srtContent = SmartCinemaSegmenter.FormatAsSrt(cues);

        // Stage 5: Save .srt with "<LANG>-AI" pattern and attach to movie (even if language already exists!)
        progress?.Report((97, $"Saving {LanguageCodes.FormatAiTrackLabel(mapping.Iso1Code)} subtitle file..."));
        var track = await SaveAiSubtitleTrackAsync(
            db,
            movie,
            settings,
            mapping.Iso1Code,
            srtContent,
            SubtitleSourceType.AiTranscribed,
            providerName: "TinyASR (Local AI)",
            releaseName: $"Audio #{audioTrack.StreamIndex} ({audioTrack.Codec.ToUpperInvariant()}) · Smart Cinema ({cues.Count:N0} cues)",
            cancellationToken);

        totalSw.Stop();
        var aiLabel = LanguageCodes.FormatAiTrackLabel(mapping.Iso1Code);
        var summary = $"Transcribed Audio #{audioTrack.StreamIndex} to {aiLabel} ({cues.Count:N0} cinema cues from {words.Count:N0} words) in {FormatClock(totalSw.Elapsed.TotalSeconds)}.";
        progress?.Report((100, summary));
        logger.LogInformation("[TinyASR] {Summary} -> '{Path}'", summary, track.ExternalFilePath);

        return new AiTranscribeResult(true, track, cues.Count, summary);
    }

    public IReadOnlyList<TinyAsrCachedModelInfo> GetCachedModels()
    {
        if (!Directory.Exists(dataPaths.ModelsDirectory))
            return [];

        return Directory.EnumerateFiles(dataPaths.ModelsDirectory, "*.gz")
            .Select(f => new FileInfo(f))
            .OrderBy(fi => fi.Name, StringComparer.OrdinalIgnoreCase)
            .Select(fi => new TinyAsrCachedModelInfo(fi.Name, fi.Length, fi.LastWriteTimeUtc))
            .ToList();
    }

    public bool DeleteCachedModel(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        var clean = Path.GetFileName(fileName);
        var fullPath = Path.Combine(dataPaths.ModelsDirectory, clean);
        if (!File.Exists(fullPath))
            return false;

        RecognizerCache.TryRemove(clean, out _);
        File.Delete(fullPath);
        logger.LogInformation("[TinyASR] Deleted cached model '{File}'", clean);
        return true;
    }

    private async Task<List<TimedWord>> StreamAndTranscribeAudioAsync(
        Movie movie,
        MovieAudioTrack audioTrack,
        int audioIdx,
        Recognizer recognizer,
        string modelLanguageCode,
        string iso1,
        int beam,
        string configuredFfmpegPath,
        IProgress<(int Percent, string Message)>? progress,
        CancellationToken cancellationToken)
    {
        var ffmpegPath = ToolPathResolver.Resolve(configuredFfmpegPath);
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        // Extract selected audio track as raw 16 kHz mono IEEE float32 PCM straight to stdout
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(movie.FilePath);
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add($"0:a:{audioIdx}");
        psi.ArgumentList.Add("-vn");
        psi.ArgumentList.Add("-sn");
        psi.ArgumentList.Add("-dn");
        psi.ArgumentList.Add("-ac");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add(SampleRate.ToString());
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("f32le");
        psi.ArgumentList.Add("-acodec");
        psi.ArgumentList.Add("pcm_f32le");
        psi.ArgumentList.Add("pipe:1");

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
            throw new InvalidOperationException($"Could not start ffmpeg ('{ffmpegPath}') to decode audio.");

        using var killReg = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { }
        });

        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        var words = new List<TimedWord>(4096);
        var durationSeconds = movie.DurationSeconds is > 0 ? movie.DurationSeconds.Value : 0;
        var langLabel = iso1.ToUpperInvariant();

        var transcription = new Transcription(recognizer, modelLanguageCode, beam);

        // Bias beam search slightly with movie title & overview proper nouns when available
        try
        {
            if (!string.IsNullOrWhiteSpace(movie.Title))
            {
                var phrases = recognizer.FindPhrases(modelLanguageCode, movie.Overview ?? string.Empty, movie.Title);
                if (phrases is not null && phrases.Any())
                {
                    transcription.SetPhrases(phrases);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "[TinyASR] Skipping optional phrase bias for '{Title}'", movie.Title);
        }

        var sw = Stopwatch.StartNew();
        var lastReportMs = 0L;
        long totalSamples = 0;

        var byteBuffer = new byte[ChunkSamples * sizeof(float)];
        var floatBuffer = new float[ChunkSamples];
        var leftoverBytes = 0;

        var stdout = process.StandardOutput.BaseStream;
        progress?.Report((16, $"Transcribing Audio #{audioTrack.StreamIndex} ({langLabel}) via TinyASR..."));

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var bytesToFill = byteBuffer.Length - leftoverBytes;
            var totalReadThisChunk = leftoverBytes;
            var eof = false;

            while (totalReadThisChunk < byteBuffer.Length)
            {
                var n = await stdout.ReadAsync(
                    byteBuffer.AsMemory(totalReadThisChunk, byteBuffer.Length - totalReadThisChunk),
                    cancellationToken);
                if (n == 0)
                {
                    eof = true;
                    break;
                }
                totalReadThisChunk += n;
            }

            var sampleCount = totalReadThisChunk / sizeof(float);
            var consumedBytes = sampleCount * sizeof(float);
            leftoverBytes = totalReadThisChunk - consumedBytes;

            if (sampleCount > 0)
            {
                var floatSpan = MemoryMarshal.Cast<byte, float>(byteBuffer.AsSpan(0, consumedBytes));
                for (var i = 0; i < sampleCount; i++)
                {
                    var sample = floatSpan[i];
                    floatBuffer[i] = float.IsFinite(sample) ? Math.Clamp(sample, -1f, 1f) : 0f;
                }

                // Shift any trailing partial-float bytes (1..3 bytes) to the start for the next iteration
                if (leftoverBytes > 0)
                {
                    Buffer.BlockCopy(byteBuffer, consumedBytes, byteBuffer, 0, leftoverBytes);
                }

                var currentCount = sampleCount;
                var emitted = await Task.Run(() =>
                {
                    transcription.Push(floatBuffer, 0, currentCount);
                    return transcription.ReadAll();
                }, cancellationToken);

                AppendWords(emitted, words);
                totalSamples += sampleCount;

                var nowMs = sw.ElapsedMilliseconds;
                if (nowMs - lastReportMs >= 750)
                {
                    lastReportMs = nowMs;
                    var processedAudioSec = totalSamples / (double)SampleRate;
                    var realtimeFactor = nowMs > 250 ? processedAudioSec / (nowMs / 1000.0) : 0;

                    int pct;
                    string durPart;
                    if (durationSeconds > 1.0)
                    {
                        var ratio = Math.Clamp(processedAudioSec / durationSeconds, 0.0, 1.0);
                        pct = 16 + (int)Math.Round(ratio * 76.0);
                        durPart = $"{FormatClock(processedAudioSec)} / {FormatClock(durationSeconds)}";
                    }
                    else
                    {
                        pct = Math.Min(90, 16 + (int)(processedAudioSec / 60.0));
                        durPart = $"{FormatClock(processedAudioSec)} processed";
                    }

                    var speedStr = realtimeFactor >= 0.5 ? $" · {realtimeFactor:0.0}x realtime" : "";
                    progress?.Report((
                        Math.Clamp(pct, 16, 92),
                        $"Transcribing Audio #{audioTrack.StreamIndex} ({langLabel}) — {durPart} · {words.Count:N0} words{speedStr}"));
                }
            }

            if (eof)
                break;
        }

        // Flush remaining buffered audio in TinyASR
        progress?.Report((92, "Finalizing TinyASR speech decoding..."));
        var finalWords = await Task.Run(() =>
        {
            transcription.Finish();
            return transcription.ReadAll();
        }, cancellationToken);
        AppendWords(finalWords, words);

        await process.WaitForExitAsync(cancellationToken);
        var stderr = await stderrTask;
        if (process.ExitCode != 0 && totalSamples == 0)
        {
            throw new InvalidOperationException(
                $"FFmpeg failed to extract Audio #{audioTrack.StreamIndex} (exit {process.ExitCode}): {stderr.Trim()}");
        }

        sw.Stop();
        var totalAudioSec = totalSamples / (double)SampleRate;
        var avgSpeed = sw.Elapsed.TotalSeconds > 0.1 ? totalAudioSec / sw.Elapsed.TotalSeconds : 0;
        logger.LogInformation(
            "[TinyASR] Decoded {AudioSec:0.1}s of audio in {WallSec:0.1}s ({Speed:0.1}x realtime), {WordCount} words.",
            totalAudioSec, sw.Elapsed.TotalSeconds, avgSpeed, words.Count);

        return words;
    }

    private async Task<string> EnsureModelFileAsync(
        string fileName,
        long approxSizeBytes,
        int startPct,
        int endPct,
        IProgress<(int Percent, string Message)>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(dataPaths.ModelsDirectory);
        var targetPath = Path.Combine(dataPaths.ModelsDirectory, fileName);

        if (IsValidCachedGzipFile(targetPath))
            return targetPath;

        await DownloadLock.WaitAsync(cancellationToken);
        try
        {
            if (IsValidCachedGzipFile(targetPath))
                return targetPath;

            var url = TinyAsrModelCatalog.GetDownloadUrl(fileName);
            var tempPath = Path.Combine(dataPaths.ModelsDirectory, $"{fileName}.{Guid.NewGuid():N}.tmp");

            logger.LogInformation("[TinyASR] Downloading model '{File}' from {Url}...", fileName, url);
            progress?.Report((startPct, $"Downloading TinyASR model '{fileName}'..."));

            using var client = httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromMinutes(10);
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? approxSizeBytes;
            await using var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[65536];
                long downloaded = 0;
                var sw = Stopwatch.StartNew();
                var lastReportMs = -500L;

                int read;
                while ((read = await remoteStream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    downloaded += read;

                    if (sw.ElapsedMilliseconds - lastReportMs >= 400)
                    {
                        lastReportMs = sw.ElapsedMilliseconds;
                        var ratio = totalBytes > 0 ? Math.Clamp(downloaded / (double)totalBytes, 0.0, 1.0) : 0.5;
                        var pct = startPct + (int)Math.Round(ratio * (endPct - startPct));
                        progress?.Report((
                            Math.Clamp(pct, startPct, endPct),
                            $"Downloading '{fileName}' ({downloaded / 1_048_576.0:0.1} / {Math.Max(downloaded, totalBytes) / 1_048_576.0:0.1} MB)..."));
                    }
                }
            }

            if (!IsValidCachedGzipFile(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
                throw new InvalidOperationException($"Downloaded TinyASR model '{fileName}' appears corrupted or incomplete.");
            }

            File.Move(tempPath, targetPath, overwrite: true);
            logger.LogInformation("[TinyASR] Cached model '{File}' ({Bytes:N0} bytes) at '{Path}'",
                fileName, new FileInfo(targetPath).Length, targetPath);

            progress?.Report((endPct, $"Cached TinyASR model '{fileName}'."));
            return targetPath;
        }
        finally
        {
            DownloadLock.Release();
        }
    }

    public static async Task<MovieSubtitleTrack> SaveAiSubtitleTrackAsync(
        MovieInfoDbContext db,
        Movie movie,
        AppSettings settings,
        string languageCode,
        string srtContent,
        SubtitleSourceType sourceType,
        string providerName,
        string releaseName,
        CancellationToken cancellationToken)
    {
        var iso1 = LanguageCodes.NormalizeToIso1(languageCode);
        var aiLabel = LanguageCodes.FormatAiTrackLabel(iso1); // e.g. "EN-AI", "AR-AI", "FR-AI"

        var movieDir = Path.GetDirectoryName(movie.FilePath)
                       ?? throw new InvalidOperationException("Movie directory could not be resolved.");
        var movieBaseName = Path.GetFileNameWithoutExtension(movie.FilePath);

        // Pattern: "<MovieBase>.<LANG>-AI.srt" (increment if another AI subtitle already exists for same language)
        var destPath = Path.Combine(movieDir, $"{movieBaseName}.{aiLabel}.srt");
        var counter = 2;
        while (File.Exists(destPath) ||
               movie.SubtitleTracks.Any(t => string.Equals(t.ExternalFilePath, destPath, StringComparison.OrdinalIgnoreCase)))
        {
            destPath = Path.Combine(movieDir, $"{movieBaseName}.{aiLabel}.{counter++}.srt");
        }

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        await File.WriteAllTextAsync(destPath, srtContent, utf8NoBom, cancellationToken);

        var isDefault = string.Equals(iso1, settings.DefaultSubtitleLanguageCode, StringComparison.OrdinalIgnoreCase) &&
                        !movie.SubtitleTracks.Any(t => t.IsDefault);

        var track = new MovieSubtitleTrack
        {
            MovieId = movie.Id,
            SourceType = sourceType,
            ExternalFilePath = destPath,
            Codec = "subrip",
            LanguageCode = iso1,
            LanguageName = LanguageCodes.GetDisplayName(iso1),
            Title = aiLabel,
            ProviderName = providerName,
            ReleaseName = releaseName,
            DetectedEncoding = "utf-8",
            IsDefault = isDefault,
            IncludeInMux = true,
            SyncState = SubtitleSyncState.Synced,
            Revision = 1
        };

        movie.SubtitleTracks.Add(track);
        await db.SaveChangesAsync(cancellationToken);
        return track;
    }

    private static void AppendWords(IEnumerable<Word>? emitted, List<TimedWord> target)
    {
        if (emitted is null)
            return;

        foreach (var w in emitted)
        {
            if (string.IsNullOrWhiteSpace(w.Text))
                continue;

            target.Add(new TimedWord(w.Text, w.Start, w.End, w.Joined));
        }
    }

    private static string? ResolveRecognizerLanguage(Recognizer recognizer, string preferredCode, string iso1)
    {
        var available = recognizer.Languages;
        if (available is null || !available.Any())
            return null;

        var exact = available.FirstOrDefault(l => string.Equals(l, preferredCode, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return exact;

        var isoMatch = available.FirstOrDefault(l => string.Equals(l, iso1, StringComparison.OrdinalIgnoreCase));
        if (isoMatch is not null)
            return isoMatch;

        var prefixMatch = available.FirstOrDefault(l =>
            l.StartsWith(iso1 + "-", StringComparison.OrdinalIgnoreCase) ||
            l.StartsWith(iso1 + "_", StringComparison.OrdinalIgnoreCase));
        return prefixMatch;
    }

    private static bool IsValidCachedGzipFile(string path)
    {
        if (!File.Exists(path))
            return false;

        try
        {
            var fi = new FileInfo(path);
            if (fi.Length < 1024)
                return false;

            using var fs = File.OpenRead(path);
            return fs.ReadByte() == 0x1F && fs.ReadByte() == 0x8B;
        }
        catch
        {
            return false;
        }
    }

    private static string FormatClock(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }
}
