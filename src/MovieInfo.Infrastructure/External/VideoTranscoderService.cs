using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;
using MovieInfo.Core.Utilities;
using MovieInfo.Infrastructure.Services;

namespace MovieInfo.Infrastructure.External;

public class VideoTranscoderService(
    ISettingsService settingsService,
    IMediaInspector mediaInspector,
    IMediaStreamRegistry mediaStreamRegistry,
    AppDataPaths dataPaths,
    ILogger<VideoTranscoderService> logger) : IVideoTranscoder
{
    private static readonly SemaphoreSlim CodecProbeLock = new(1, 1);
    private static IReadOnlyList<TranscodeCodecAvailability>? _cachedCodecs;
    private static string? _cachedFfmpegPath;

    public async Task<IReadOnlyList<TranscodeCodecAvailability>> ProbeAvailableCodecsAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        var resolved = ToolPathResolver.Resolve(settings.FfmpegPath);

        if (!forceRefresh &&
            _cachedCodecs is not null &&
            string.Equals(_cachedFfmpegPath, resolved, StringComparison.OrdinalIgnoreCase))
        {
            return _cachedCodecs;
        }

        await CodecProbeLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh &&
                _cachedCodecs is not null &&
                string.Equals(_cachedFfmpegPath, resolved, StringComparison.OrdinalIgnoreCase))
            {
                return _cachedCodecs;
            }

            var list = new List<TranscodeCodecAvailability>
            {
                await ProbeSingleCodecAsync(resolved, TranscodeVideoCodec.H264Nvenc, "H.264 (NVIDIA NVENC — GPU)", true, "h264_nvenc", cancellationToken),
                await ProbeSingleCodecAsync(resolved, TranscodeVideoCodec.HevcNvenc, "H.265 / HEVC (NVIDIA NVENC — GPU)", true, "hevc_nvenc", cancellationToken),
                await ProbeSingleCodecAsync(resolved, TranscodeVideoCodec.H264Cpu, "H.264 (CPU — libx264)", false, "libx264", cancellationToken),
                await ProbeSingleCodecAsync(resolved, TranscodeVideoCodec.HevcCpu, "H.265 / HEVC (CPU — libx265)", false, "libx265", cancellationToken),
                await ProbeSingleCodecAsync(resolved, TranscodeVideoCodec.Av1Cpu, "AV1 (CPU — libsvtav1)", false, "libsvtav1", cancellationToken)
            };

            _cachedFfmpegPath = resolved;
            _cachedCodecs = list;
            return list;
        }
        finally
        {
            CodecProbeLock.Release();
        }
    }

    private static async Task<TranscodeCodecAvailability> ProbeSingleCodecAsync(
        string ffmpegPath,
        TranscodeVideoCodec codec,
        string displayName,
        bool isHardware,
        string ffmpegEncoder,
        CancellationToken ct)
    {
        var res = await ProcessRunner.RunAsync(
            ffmpegPath,
            [
                "-hide_banner", "-v", "error",
                "-f", "lavfi", "-i", "color=c=black:s=320x240:d=0.1",
                "-frames:v", "1",
                "-pix_fmt", "yuv420p",
                "-c:v", ffmpegEncoder,
                "-f", "null", "-"
            ],
            cancellationToken: ct);

        if (res.StartedSuccessfully && res.ExitCode == 0)
        {
            return new TranscodeCodecAvailability(codec, displayName, isHardware, true, isHardware ? "GPU Ready" : "Ready");
        }

        var note = !res.StartedSuccessfully
            ? "ffmpeg not found"
            : isHardware
                ? "Not supported by GPU/driver"
                : "Encoder not installed";

        return new TranscodeCodecAvailability(codec, displayName, isHardware, false, note);
    }

    public TranscodeEstimateResult ComputeInstantEstimate(VideoTranscodeRequest request, int audioTrackCount)
    {
        var durationSec = Math.Max(1, request.DurationSeconds);
        var tracks = Math.Max(1, audioTrackCount);

        double estimatedVideoKbps;
        if (request.RateControlMode == TranscodeRateControlMode.TargetBitrate)
        {
            estimatedVideoKbps = Math.Max(300, request.TargetBitrateKbps);
        }
        else
        {
            // Heuristic baseline bitrate at CRF/CQ 23 for H.264
            var baseH264Kbps = request.TargetResolution switch
            {
                TranscodeResolution.P480 => 1200.0,
                TranscodeResolution.P720 => 2600.0,
                TranscodeResolution.P1080 => 5000.0,
                _ => EstimateOriginalBaselineKbps(request.OriginalFileSizeBytes, durationSec)
            };

            var codecFactor = request.VideoCodec switch
            {
                TranscodeVideoCodec.HevcCpu or TranscodeVideoCodec.HevcNvenc => 0.65,
                TranscodeVideoCodec.Av1Cpu => 0.55,
                TranscodeVideoCodec.H264Nvenc => 1.12,
                _ => 1.0
            };

            // Every ~6 CRF/CQ roughly halves/doubles bitrate
            var qualityFactor = Math.Pow(2.0, (23.0 - request.QualityValue) / 6.0);
            estimatedVideoKbps = Math.Clamp(baseH264Kbps * codecFactor * qualityFactor, 300.0, 45000.0);
        }

        var audioKbps = EstimateAudioTotalKbps(request.AudioMode, tracks);
        var totalKbps = estimatedVideoKbps + audioKbps;
        var estimatedBytes = (long)((totalKbps * 1000.0 / 8.0) * durationSec * 1.015);
        var savingsPct = request.OriginalFileSizeBytes > 0
            ? Math.Round((1.0 - (estimatedBytes / (double)request.OriginalFileSizeBytes)) * 100.0, 1)
            : 0;

        var modeNote = request.RateControlMode == TranscodeRateControlMode.TargetBitrate
            ? "Formula estimate (accurate ±2% for target bitrate)"
            : "Rough formula estimate — click 'Quick Sample Estimate (~6s)' for real size & time on your hardware";

        return new TranscodeEstimateResult(
            Success: true,
            IsSampleBased: false,
            OriginalSizeBytes: request.OriginalFileSizeBytes,
            EstimatedFinalSizeBytes: estimatedBytes,
            EstimatedSavingsPercent: savingsPct,
            MeasuredSpeedFactor: null,
            EstimatedDuration: null,
            EstimatedVideoBitrateKbps: Math.Round(estimatedVideoKbps),
            Summary: modeNote);
    }

    public async Task<TranscodeEstimateResult> RunSampleEstimateAsync(
        VideoTranscodeRequest request,
        int audioTrackCount,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(request.SourceMediaPath))
            return new TranscodeEstimateResult(false, true, request.OriginalFileSizeBytes, 0, 0, null, null, 0, "", $"Source file not found: {request.SourceMediaPath}");

        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        var ffmpeg = ToolPathResolver.Resolve(settings.FfmpegPath);
        var duration = Math.Max(10.0, request.DurationSeconds);

        // Sample 2 slices of 5 seconds at 30% and 70% of the movie (10s total).
        // Using 5s slices + ffmpeg's own -progress speed= avoids skewing the estimate with CUDA/process startup & seek overhead.
        const double sliceSeconds = 5.0;
        var samplePoints = duration >= 40
            ? new[] { duration * 0.30, duration * 0.70 }
            : new[] { Math.Max(0, duration * 0.25) };

        long totalVideoBytes = 0;
        double totalSampledSeconds = 0;
        double totalEncodeSeconds = 0;
        var reportedSpeeds = new List<double>();
        var tempFiles = new List<string>();

        try
        {
            for (var i = 0; i < samplePoints.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var startAt = Math.Floor(samplePoints[i]);
                status?.Report($"Benchmarking sample {i + 1}/{samplePoints.Length} (5s at {FormatHelper.FormatDuration(startAt)}) using {request.VideoCodec}...");

                var sliceOut = Path.Combine(dataPaths.TempDirectory, $"est_{Guid.NewGuid():N}.mkv");
                tempFiles.Add(sliceOut);

                var args = BuildSampleSliceArguments(request, startAt, sliceSeconds, sliceOut);
                var procSw = Stopwatch.StartNew();
                Stopwatch? encodeOnlySw = null;
                double? lastSliceSpeed = null;
                long lastOutTimeUs = 0;

                var res = await ProcessRunner.RunAsync(
                    ffmpeg,
                    args,
                    onStdOutLine: line =>
                    {
                        var eq = line.IndexOf('=');
                        if (eq <= 0) return;
                        var key = line[..eq].Trim();
                        var val = line[(eq + 1)..].Trim();

                        if (key == "out_time_us" && long.TryParse(val, out var us) && us > 0)
                        {
                            encodeOnlySw ??= Stopwatch.StartNew();
                            lastOutTimeUs = us;
                        }
                        else if (key == "speed")
                        {
                            var cleaned = val.TrimEnd('x', 'X');
                            if (double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var spd) && spd > 0.01)
                            {
                                lastSliceSpeed = spd;
                            }
                        }
                    },
                    cancellationToken: cancellationToken);

                procSw.Stop();
                encodeOnlySw?.Stop();

                if (!res.StartedSuccessfully || res.ExitCode != 0 || !File.Exists(sliceOut))
                {
                    var err = !res.StartedSuccessfully ? res.StartError : res.StandardError.Trim();
                    return new TranscodeEstimateResult(false, true, request.OriginalFileSizeBytes, 0, 0, null, null, 0,
                        "", $"Sample encode failed: {err}");
                }

                var fi = new FileInfo(sliceOut);
                if (fi.Length > 0)
                {
                    var actualSliceSec = lastOutTimeUs > 500_000 ? lastOutTimeUs / 1_000_000.0 : sliceSeconds;
                    totalVideoBytes += fi.Length;
                    totalSampledSeconds += actualSliceSec;
                    totalEncodeSeconds += Math.Max(0.05, (encodeOnlySw ?? procSw).Elapsed.TotalSeconds);
                    if (lastSliceSpeed is > 0.01)
                        reportedSpeeds.Add(lastSliceSpeed.Value);
                }
            }

            if (totalSampledSeconds <= 0 || totalEncodeSeconds <= 0)
            {
                return new TranscodeEstimateResult(false, true, request.OriginalFileSizeBytes, 0, 0, null, null, 0,
                    "", "Sample slices produced no output.");
            }

            var measuredVideoKbps = (totalVideoBytes * 8.0) / (totalSampledSeconds * 1000.0);
            // Prefer ffmpeg's steady-state speed= (excludes startup & disk seek); fallback to encode-only timer
            var measuredSpeed = reportedSpeeds.Count > 0
                ? reportedSpeeds.Average()
                : (totalSampledSeconds / totalEncodeSeconds);
            var estimatedEncodeSec = duration / Math.Max(0.05, measuredSpeed);

            var audioKbps = EstimateAudioTotalKbps(request.AudioMode, Math.Max(1, audioTrackCount));
            var estimatedFinalBytes = (long)(((measuredVideoKbps + audioKbps) * 1000.0 / 8.0) * duration * 1.015);
            var savingsPct = request.OriginalFileSizeBytes > 0
                ? Math.Round((1.0 - (estimatedFinalBytes / (double)request.OriginalFileSizeBytes)) * 100.0, 1)
                : 0;

            var decodeNote = request.VideoCodec == TranscodeVideoCodec.H264Nvenc &&
                             !string.Equals(request.SourceVideoCodec, "h264", StringComparison.OrdinalIgnoreCase)
                ? $" (Note: {request.SourceVideoCodec?.ToUpperInvariant() ?? "source"} decoded on CPU + encoded on NVIDIA GPU)"
                : "";

            var summary = $"Sampled {samplePoints.Length} scenes ({totalSampledSeconds:0}s total) using {request.VideoCodec}: ~{measuredVideoKbps:0} kbps video at ~{measuredSpeed:0.00}x speed.{decodeNote}";
            logger.LogInformation("[Transcode:Estimate] Movie #{MovieId} (Source={SrcCodec}, Target={TargetCodec}): {Summary} EstSize={Size}, EstTime={Time}",
                request.MovieId, request.SourceVideoCodec ?? "?", request.VideoCodec, summary,
                FormatHelper.FormatFileSize(estimatedFinalBytes), FormatHelper.FormatDuration(estimatedEncodeSec));

            return new TranscodeEstimateResult(
                Success: true,
                IsSampleBased: true,
                OriginalSizeBytes: request.OriginalFileSizeBytes,
                EstimatedFinalSizeBytes: estimatedFinalBytes,
                EstimatedSavingsPercent: savingsPct,
                MeasuredSpeedFactor: Math.Round(measuredSpeed, 2),
                EstimatedDuration: TimeSpan.FromSeconds(estimatedEncodeSec),
                EstimatedVideoBitrateKbps: Math.Round(measuredVideoKbps),
                Summary: summary);
        }
        finally
        {
            foreach (var f in tempFiles)
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
        }
    }

    public static List<string> BuildSampleSliceArguments(
        VideoTranscodeRequest request,
        double startSeconds,
        double sliceSeconds,
        string outputPath)
    {
        var args = new List<string>
        {
            "-hide_banner",
            "-loglevel", "error",
            "-progress", "pipe:1",
            "-nostats",
            "-y",
            "-threads", "0"
        };

        if (request.VideoCodec == TranscodeVideoCodec.H264Nvenc &&
            string.Equals(request.SourceVideoCodec, "h264", StringComparison.OrdinalIgnoreCase))
        {
            args.Add("-hwaccel");
            args.Add("cuda");
        }

        args.Add("-ss");
        args.Add(startSeconds.ToString("0.###", CultureInfo.InvariantCulture));
        args.Add("-t");
        args.Add(sliceSeconds.ToString("0.###", CultureInfo.InvariantCulture));
        args.Add("-i");
        args.Add(request.SourceMediaPath);
        args.Add("-map");
        args.Add("0:v:0");
        args.Add("-an");
        args.Add("-sn");
        args.Add("-dn");

        AppendVideoCodecArguments(args, request);

        args.Add("-f");
        args.Add("matroska");
        args.Add(outputPath);
        return args;
    }

    public static List<string> BuildTranscodeArguments(
        VideoTranscodeRequest request,
        string outputPath,
        string? freshJpegCoverPath)
    {
        var args = new List<string>
        {
            "-hide_banner",
            "-loglevel", "error",
            "-progress", "pipe:1",
            "-nostats",
            "-y",
            "-threads", "0"
        };

        if (request.VideoCodec == TranscodeVideoCodec.H264Nvenc &&
            string.Equals(request.SourceVideoCodec, "h264", StringComparison.OrdinalIgnoreCase))
        {
            args.Add("-hwaccel");
            args.Add("cuda");
        }

        args.Add("-i");
        args.Add(request.SourceMediaPath);

        // Map video, all audio tracks, all embedded subtitle tracks, chapters, and all metadata/language tags
        args.Add("-map");
        args.Add("0:v:0");
        args.Add("-map");
        args.Add("0:a?");
        args.Add("-map");
        args.Add("0:s?");
        args.Add("-map_chapters");
        args.Add("0");
        args.Add("-map_metadata");
        args.Add("0");

        if (!string.IsNullOrWhiteSpace(freshJpegCoverPath))
        {
            // Embed fresh cover.jpg (replaces old attachments cleanly)
            args.Add("-attach");
            args.Add(freshJpegCoverPath);
            args.Add("-metadata:s:t:0");
            args.Add("mimetype=image/jpeg");
            args.Add("-metadata:s:t:0");
            args.Add("filename=cover.jpg");
        }
        else
        {
            // Preserve all existing embedded cover/font attachments untouched
            args.Add("-map");
            args.Add("0:t?");
            args.Add("-c:t");
            args.Add("copy");
        }

        AppendVideoCodecArguments(args, request);

        // Audio encoding / lossless copy
        switch (request.AudioMode)
        {
            case TranscodeAudioMode.AacStereo192:
                args.Add("-c:a");
                args.Add("aac");
                args.Add("-b:a");
                args.Add("192k");
                args.Add("-ac");
                args.Add("2");
                break;

            case TranscodeAudioMode.Eac3Surround384:
                args.Add("-c:a");
                args.Add("eac3");
                args.Add("-b:a");
                args.Add("384k");
                break;

            default:
                args.Add("-c:a");
                args.Add("copy");
                break;
        }

        // Lossless subtitle copy (preserves SRT, ASS, PGS, language tags, default/forced flags)
        args.Add("-c:s");
        args.Add("copy");

        args.Add("-f");
        args.Add("matroska");
        args.Add(outputPath);

        return args;
    }

    private static void AppendVideoCodecArguments(List<string> args, VideoTranscodeRequest request)
    {
        var maxWidth = request.TargetResolution switch
        {
            TranscodeResolution.P1080 => 1920,
            TranscodeResolution.P720 => 1280,
            TranscodeResolution.P480 => 854,
            _ => 0
        };

        if (maxWidth > 0)
        {
            args.Add("-sws_flags");
            args.Add("bilinear");
            args.Add("-vf");
            args.Add($"scale=min({maxWidth}\\,iw):-2,format=yuv420p");
        }

        var preset = string.IsNullOrWhiteSpace(request.Preset) ? "medium" : request.Preset.Trim();
        var quality = Math.Clamp(request.QualityValue, 14, 38);
        var bitrateKbps = Math.Max(300, request.TargetBitrateKbps);

        switch (request.VideoCodec)
        {
            case TranscodeVideoCodec.H264Nvenc:
                args.Add("-c:v");
                args.Add("h264_nvenc");
                args.Add("-preset");
                args.Add(MapNvencPreset(preset));
                args.Add("-pix_fmt");
                args.Add("yuv420p");
                if (request.RateControlMode == TranscodeRateControlMode.TargetBitrate)
                {
                    args.Add("-b:v");
                    args.Add($"{bitrateKbps}k");
                    args.Add("-maxrate");
                    args.Add($"{(int)(bitrateKbps * 1.35)}k");
                    args.Add("-bufsize");
                    args.Add($"{bitrateKbps * 2}k");
                }
                else
                {
                    args.Add("-cq");
                    args.Add(quality.ToString(CultureInfo.InvariantCulture));
                    args.Add("-b:v");
                    args.Add("0");
                }
                break;

            case TranscodeVideoCodec.HevcNvenc:
                args.Add("-c:v");
                args.Add("hevc_nvenc");
                args.Add("-preset");
                args.Add(MapNvencPreset(preset));
                args.Add("-pix_fmt");
                args.Add("yuv420p");
                if (request.RateControlMode == TranscodeRateControlMode.TargetBitrate)
                {
                    args.Add("-b:v");
                    args.Add($"{bitrateKbps}k");
                    args.Add("-maxrate");
                    args.Add($"{(int)(bitrateKbps * 1.35)}k");
                    args.Add("-bufsize");
                    args.Add($"{bitrateKbps * 2}k");
                }
                else
                {
                    args.Add("-cq");
                    args.Add(quality.ToString(CultureInfo.InvariantCulture));
                    args.Add("-b:v");
                    args.Add("0");
                }
                break;

            case TranscodeVideoCodec.HevcCpu:
                args.Add("-c:v");
                args.Add("libx265");
                args.Add("-preset");
                args.Add(MapCpuPreset(preset));
                args.Add("-pix_fmt");
                args.Add("yuv420p");
                if (request.RateControlMode == TranscodeRateControlMode.TargetBitrate)
                {
                    args.Add("-b:v");
                    args.Add($"{bitrateKbps}k");
                }
                else
                {
                    args.Add("-crf");
                    args.Add(quality.ToString(CultureInfo.InvariantCulture));
                }
                break;

            case TranscodeVideoCodec.Av1Cpu:
                args.Add("-c:v");
                args.Add("libsvtav1");
                args.Add("-preset");
                args.Add(MapAv1Preset(preset));
                args.Add("-pix_fmt");
                args.Add("yuv420p");
                if (request.RateControlMode == TranscodeRateControlMode.TargetBitrate)
                {
                    args.Add("-b:v");
                    args.Add($"{bitrateKbps}k");
                }
                else
                {
                    args.Add("-crf");
                    args.Add(quality.ToString(CultureInfo.InvariantCulture));
                }
                break;

            default:
                args.Add("-c:v");
                args.Add("libx264");
                args.Add("-preset");
                args.Add(MapCpuPreset(preset));
                args.Add("-pix_fmt");
                args.Add("yuv420p");
                if (request.RateControlMode == TranscodeRateControlMode.TargetBitrate)
                {
                    args.Add("-b:v");
                    args.Add($"{bitrateKbps}k");
                }
                else
                {
                    args.Add("-crf");
                    args.Add(quality.ToString(CultureInfo.InvariantCulture));
                }
                break;
        }
    }

    public async Task<VideoTranscodeResult> TranscodeAsync(
        VideoTranscodeRequest request,
        IProgress<int>? progressPercent = null,
        IProgress<string>? statusMessage = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(request.SourceMediaPath))
            return new VideoTranscodeResult(false, null, 0, $"Source file not found: {request.SourceMediaPath}");

        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        var ffmpeg = ToolPathResolver.Resolve(settings.FfmpegPath);
        var sourceDir = Path.GetDirectoryName(request.SourceMediaPath)
                        ?? throw new InvalidOperationException("Cannot resolve movie directory.");
        var baseName = Path.GetFileNameWithoutExtension(request.SourceMediaPath);

        var resTag = request.TargetResolution == TranscodeResolution.Original
            ? "reencoded"
            : $"{(int)request.TargetResolution}p";
        var codecTag = request.VideoCodec switch
        {
            TranscodeVideoCodec.H264Nvenc or TranscodeVideoCodec.H264Cpu => "h264",
            TranscodeVideoCodec.HevcNvenc or TranscodeVideoCodec.HevcCpu => "hevc",
            TranscodeVideoCodec.Av1Cpu => "av1",
            _ => "mkv"
        };

        var finalOutputPath = request.ReplaceOriginal
            ? Path.Combine(sourceDir, $"{baseName}.mkv")
            : GetUniquePath(Path.Combine(sourceDir, $"{baseName}.{resTag}.{codecTag}.mkv"));

        var tempOutputPath = Path.Combine(sourceDir, $"{baseName}.reencode.{Guid.NewGuid():N}.mkv.tmp");
        string? tempJpegCover = null;

        try
        {
            statusMessage?.Report("Inspecting source streams before re-encoding...");
            var originalInspection = await mediaInspector.InspectAsync(request.SourceMediaPath, cancellationToken);
            if (!originalInspection.Success)
                return new VideoTranscodeResult(false, null, 0, $"Pre-encode inspection failed: {originalInspection.Error}");

            // Prepare fresh JPEG cover if movie does not already have embedded cover and user wants poster embedded
            string? freshCoverToAttach = null;
            if (request.EmbedPosterIfAvailable &&
                !request.HasEmbeddedCover &&
                !string.IsNullOrWhiteSpace(request.CoverImagePath) &&
                File.Exists(request.CoverImagePath))
            {
                if (request.CoverImagePath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                    request.CoverImagePath.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                {
                    freshCoverToAttach = request.CoverImagePath;
                }
                else
                {
                    tempJpegCover = Path.Combine(dataPaths.TempDirectory, $"cover_{Guid.NewGuid():N}.jpg");
                    var conv = await ProcessRunner.RunAsync(
                        ffmpeg,
                        ["-y", "-v", "error", "-i", request.CoverImagePath, "-q:v", "2", tempJpegCover],
                        cancellationToken: cancellationToken);
                    if (conv.ExitCode == 0 && File.Exists(tempJpegCover))
                        freshCoverToAttach = tempJpegCover;
                }
            }

            var args = BuildTranscodeArguments(request, tempOutputPath, freshCoverToAttach);
            logger.LogInformation(
                "[Transcode] Starting re-encode for movie #{MovieId} ('{Source}') -> {Res} {Codec} (Replace={Replace}, EmbedCover={Cover})",
                request.MovieId, Path.GetFileName(request.SourceMediaPath), resTag, request.VideoCodec,
                request.ReplaceOriginal, freshCoverToAttach is not null);

            progressPercent?.Report(2);
            statusMessage?.Report($"Encoding {resTag} ({request.VideoCodec})...");

            var totalDurationUs = Math.Max(1.0, (originalInspection.DurationSeconds ?? request.DurationSeconds) * 1_000_000.0);
            long currentOutUs = 0;
            long currentSizeBytes = 0;
            string currentSpeed = "";
            string currentFps = "";
            var lastReportedUtc = DateTime.MinValue;

            var encodeResult = await ProcessRunner.RunAsync(
                ffmpeg,
                args,
                onStdOutLine: line =>
                {
                    if (string.IsNullOrWhiteSpace(line)) return;
                    var eq = line.IndexOf('=');
                    if (eq <= 0) return;

                    var key = line[..eq].Trim();
                    var val = line[(eq + 1)..].Trim();

                    switch (key)
                    {
                        case "out_time_us" when long.TryParse(val, out var us) && us > 0:
                            currentOutUs = us;
                            break;
                        case "total_size" when long.TryParse(val, out var bytes) && bytes > 0:
                            currentSizeBytes = bytes;
                            break;
                        case "speed":
                            currentSpeed = val;
                            break;
                        case "fps":
                            currentFps = val;
                            break;
                        case "progress":
                        {
                            var now = DateTime.UtcNow;
                            if ((now - lastReportedUtc).TotalMilliseconds < 700 && val != "end")
                                return;
                            lastReportedUtc = now;

                            var ratio = Math.Clamp(currentOutUs / totalDurationUs, 0.0, 1.0);
                            var pct = Math.Clamp((int)Math.Round(2 + ratio * 88.0), 2, 90);
                            progressPercent?.Report(pct);

                            var etaText = ComputeEtaText(currentOutUs, totalDurationUs, currentSpeed);
                            var sizeText = currentSizeBytes > 0 ? $" · {FormatHelper.FormatFileSize(currentSizeBytes)}" : "";
                            var speedText = !string.IsNullOrWhiteSpace(currentSpeed) ? $" · {currentSpeed}" : "";
                            var fpsText = !string.IsNullOrWhiteSpace(currentFps) ? $" ({currentFps} fps)" : "";

                            statusMessage?.Report($"Encoding {pct}%{speedText}{fpsText}{sizeText}{etaText}");
                            break;
                        }
                    }
                },
                cancellationToken: cancellationToken);

            if (!encodeResult.StartedSuccessfully)
                return new VideoTranscodeResult(false, null, 0, encodeResult.StartError ?? "ffmpeg could not be started.");

            if (encodeResult.ExitCode != 0 || !File.Exists(tempOutputPath) || new FileInfo(tempOutputPath).Length == 0)
            {
                var err = string.IsNullOrWhiteSpace(encodeResult.StandardError)
                    ? $"ffmpeg exited with code {encodeResult.ExitCode}"
                    : encodeResult.StandardError.Trim();
                return new VideoTranscodeResult(false, null, 0, $"Re-encoding failed: {err}");
            }

            // Verify temp MKV integrity before touching original
            progressPercent?.Report(92);
            statusMessage?.Report("Verifying re-encoded MKV tracks and metadata...");

            var verified = await mediaInspector.InspectAsync(tempOutputPath, cancellationToken);
            if (!verified.Success || verified.VideoStreams.Count == 0)
            {
                return new VideoTranscodeResult(false, null, 0,
                    $"Verification failed: re-encoded MKV is unreadable or missing video ({verified.Error}). Original untouched.");
            }

            if (verified.AudioStreams.Count < originalInspection.AudioStreams.Count)
            {
                return new VideoTranscodeResult(false, null, 0,
                    "Verification failed: re-encoded MKV is missing an audio stream. Original untouched.");
            }

            var finalSizeBytes = new FileInfo(tempOutputPath).Length;
            string? retainedBackup = null;

            if (request.ReplaceOriginal)
            {
                progressPercent?.Report(96);
                statusMessage?.Report("Verification passed. Releasing preview locks and replacing original...");
                await mediaStreamRegistry.ReleaseMovieStreamsAsync(request.MovieId);

                var backupPath = $"{request.SourceMediaPath}.bak";
                if (File.Exists(backupPath))
                    backupPath = $"{request.SourceMediaPath}.{DateTime.UtcNow:yyyyMMddHHmmss}.bak";

                await MoveFileWithRetryAsync(request.SourceMediaPath, backupPath, request.MovieId, overwrite: false, cancellationToken);

                try
                {
                    await MoveFileWithRetryAsync(tempOutputPath, finalOutputPath, request.MovieId, overwrite: true, cancellationToken);
                }
                catch
                {
                    if (!File.Exists(request.SourceMediaPath) && File.Exists(backupPath))
                        File.Move(backupPath, request.SourceMediaPath);
                    throw;
                }

                if (request.KeepOriginalBackup)
                {
                    retainedBackup = backupPath;
                }
                else
                {
                    try { File.Delete(backupPath); } catch { retainedBackup = backupPath; }
                }
            }
            else
            {
                progressPercent?.Report(96);
                statusMessage?.Report("Saving re-encoded MKV alongside original...");
                File.Move(tempOutputPath, finalOutputPath, overwrite: false);
            }

            var savedDelta = request.OriginalFileSizeBytes - finalSizeBytes;
            var pctSaved = request.OriginalFileSizeBytes > 0
                ? Math.Round((savedDelta / (double)request.OriginalFileSizeBytes) * 100.0, 1)
                : 0;

            var summary = $"Re-encoded '{Path.GetFileName(finalOutputPath)}' ({FormatHelper.FormatFileSize(request.OriginalFileSizeBytes)} → {FormatHelper.FormatFileSize(finalSizeBytes)}, {(pctSaved >= 0 ? $"-{pctSaved}%" : $"+{Math.Abs(pctSaved)}%")}).";
            if (retainedBackup is not null)
                summary += $" Backup kept at '{Path.GetFileName(retainedBackup)}'.";

            progressPercent?.Report(100);
            statusMessage?.Report(summary);
            logger.LogInformation("[Transcode] {Summary}", summary);

            return new VideoTranscodeResult(true, finalOutputPath, finalSizeBytes, summary, retainedBackup);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("[Transcode] Cancelled re-encode for movie #{MovieId}. Cleaning up temp file.", request.MovieId);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[Transcode] Re-encode failed for '{Source}'", request.SourceMediaPath);
            return new VideoTranscodeResult(false, null, 0, $"Re-encode failed: {ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(tempOutputPath)) File.Delete(tempOutputPath);
                if (tempJpegCover is not null && File.Exists(tempJpegCover)) File.Delete(tempJpegCover);
            }
            catch { }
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

    private static string ComputeEtaText(long currentUs, double totalUs, string speedRaw)
    {
        var cleaned = speedRaw.Trim().TrimEnd('x', 'X');
        if (!double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var speed) || speed <= 0.01)
            return string.Empty;

        var remainingMediaSec = Math.Max(0, (totalUs - currentUs) / 1_000_000.0);
        var remainingWallSec = remainingMediaSec / speed;
        return $" · ETA {FormatHelper.FormatDuration(remainingWallSec)}";
    }

    private static double EstimateOriginalBaselineKbps(long fileBytes, double durationSec)
    {
        if (fileBytes <= 0 || durationSec <= 0) return 5000.0;
        var totalKbps = (fileBytes * 8.0) / (durationSec * 1000.0);
        return Math.Clamp(totalKbps * 0.85, 1000.0, 20000.0);
    }

    private static double EstimateAudioTotalKbps(TranscodeAudioMode mode, int trackCount) => mode switch
    {
        TranscodeAudioMode.AacStereo192 => 192.0 * trackCount,
        TranscodeAudioMode.Eac3Surround384 => 384.0 * trackCount,
        _ => 384.0 * trackCount // approximate average per original audio track
    };

    private static string MapNvencPreset(string preset) => preset.ToLowerInvariant() switch
    {
        "fast" or "veryfast" or "ultrafast" => "p2",
        "slow" or "veryslow" => "p6",
        "p1" or "p2" or "p3" or "p4" or "p5" or "p6" or "p7" => preset.ToLowerInvariant(),
        _ => "p4"
    };

    private static string MapCpuPreset(string preset) => preset.ToLowerInvariant() switch
    {
        "ultrafast" or "superfast" or "veryfast" or "faster" or "fast" or "medium" or "slow" or "slower" => preset.ToLowerInvariant(),
        "p1" or "p2" => "veryfast",
        "p3" => "fast",
        "p5" or "p6" or "p7" => "slow",
        _ => "medium"
    };

    private static string MapAv1Preset(string preset) => preset.ToLowerInvariant() switch
    {
        "fast" or "veryfast" or "ultrafast" => "8",
        "slow" or "veryslow" => "4",
        _ => "6"
    };

    private static string GetUniquePath(string desiredPath)
    {
        if (!File.Exists(desiredPath))
            return desiredPath;

        var dir = Path.GetDirectoryName(desiredPath)!;
        var name = Path.GetFileNameWithoutExtension(desiredPath);
        var ext = Path.GetExtension(desiredPath);
        var counter = 2;
        string candidate;
        do
        {
            candidate = Path.Combine(dir, $"{name}.{counter++}{ext}");
        } while (File.Exists(candidate));
        return candidate;
    }
}
