using System.Globalization;
using MovieInfo.Core.Models;

namespace MovieInfo.Infrastructure.External;

public record GpuProbeResult(
    bool NvencAvailable,
    bool VaapiAvailable,
    string? NvencPreset,
    string? NvencDiagnostic,
    string? VaapiDiagnostic);

public static class FfmpegPreviewBuilder
{
    private static readonly SemaphoreSlim ProbeLock = new(1, 1);
    private static string? _probedFfmpegPath;
    private static GpuProbeResult? _cachedProbe;

    public static async Task<GpuProbeResult> ProbeGpuEncodersAsync(
        string ffmpegPath,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var resolved = ToolPathResolver.Resolve(ffmpegPath);
        if (!forceRefresh &&
            string.Equals(_probedFfmpegPath, resolved, StringComparison.OrdinalIgnoreCase) &&
            _cachedProbe is not null)
        {
            return _cachedProbe;
        }

        await ProbeLock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh &&
                string.Equals(_probedFfmpegPath, resolved, StringComparison.OrdinalIgnoreCase) &&
                _cachedProbe is not null)
            {
                return _cachedProbe;
            }

            // Probe NVIDIA NVENC: try modern preset (p1) first, then legacy Maxwell/Kepler preset (fast / default)
            // Use 320x240 yuv420p (older Maxwell cards like GTX 750 Ti reject very small or non-yuv420p inputs)
            var hasNvenc = false;
            string? workingNvencPreset = null;
            string? nvencError = null;

            foreach (var preset in new[] { "p1", "fast", "default" })
            {
                var nvencRes = await ProcessRunner.RunAsync(
                    resolved,
                    [
                        "-hide_banner", "-v", "error",
                        "-f", "lavfi", "-i", "color=c=black:s=320x240:d=0.1",
                        "-frames:v", "1",
                        "-pix_fmt", "yuv420p",
                        "-c:v", "h264_nvenc",
                        "-preset", preset,
                        "-f", "null", "-"
                    ],
                    cancellationToken: cancellationToken);

                if (nvencRes.StartedSuccessfully && nvencRes.ExitCode == 0)
                {
                    hasNvenc = true;
                    workingNvencPreset = preset;
                    nvencError = null;
                    break;
                }

                nvencError = !nvencRes.StartedSuccessfully
                    ? nvencRes.StartError
                    : string.IsNullOrWhiteSpace(nvencRes.StandardError)
                        ? $"exit code {nvencRes.ExitCode}"
                        : nvencRes.StandardError.Trim().Replace("\r\n", " | ").Replace("\n", " | ");
            }

            var hasVaapi = false;
            string? vaapiError = null;
            if (File.Exists("/dev/dri/renderD128"))
            {
                var vaapiRes = await ProcessRunner.RunAsync(
                    resolved,
                    [
                        "-hide_banner", "-v", "error",
                        "-vaapi_device", "/dev/dri/renderD128",
                        "-f", "lavfi", "-i", "color=c=black:s=320x240:d=0.1",
                        "-frames:v", "1",
                        "-vf", "format=nv12,hwupload",
                        "-c:v", "h264_vaapi",
                        "-f", "null", "-"
                    ],
                    cancellationToken: cancellationToken);

                hasVaapi = vaapiRes.StartedSuccessfully && vaapiRes.ExitCode == 0;
                if (!hasVaapi)
                {
                    vaapiError = string.IsNullOrWhiteSpace(vaapiRes.StandardError)
                        ? $"exit code {vaapiRes.ExitCode}"
                        : vaapiRes.StandardError.Trim();
                }
            }
            else
            {
                vaapiError = "/dev/dri/renderD128 not present";
            }

            _probedFfmpegPath = resolved;
            _cachedProbe = new GpuProbeResult(hasNvenc, hasVaapi, workingNvencPreset, nvencError, vaapiError);
            return _cachedProbe;
        }
        finally
        {
            ProbeLock.Release();
        }
    }

    public static async Task<(PreviewHardwareAccel EffectiveAccel, string? NvencPreset)> ResolveEffectiveAccelAsync(
        PreviewHardwareAccel preference,
        string ffmpegPath,
        CancellationToken cancellationToken = default)
    {
        if (preference == PreviewHardwareAccel.Cpu)
            return (PreviewHardwareAccel.Cpu, null);

        var probe = await ProbeGpuEncodersAsync(ffmpegPath, forceRefresh: false, cancellationToken);

        return preference switch
        {
            PreviewHardwareAccel.NvidiaNvenc => probe.NvencAvailable
                ? (PreviewHardwareAccel.NvidiaNvenc, (string?)(probe.NvencPreset ?? "fast"))
                : (PreviewHardwareAccel.Cpu, (string?)null),
            PreviewHardwareAccel.Vaapi => probe.VaapiAvailable
                ? (PreviewHardwareAccel.Vaapi, (string?)null)
                : (PreviewHardwareAccel.Cpu, (string?)null),
            _ => probe.NvencAvailable
                ? (PreviewHardwareAccel.NvidiaNvenc, (string?)(probe.NvencPreset ?? "fast"))
                : probe.VaapiAvailable
                    ? (PreviewHardwareAccel.Vaapi, (string?)null)
                    : (PreviewHardwareAccel.Cpu, (string?)null)
        };
    }

    public static List<string> BuildArguments(
        string mediaFilePath,
        double startSeconds,
        PreviewHardwareAccel effectiveAccel,
        string? nvencPreset = null,
        string? sourceVideoCodec = null,
        int audioTrackIndex = 0)
    {
        var args = new List<string>
        {
            "-hide_banner",
            "-loglevel", "error",
            "-probesize", "500k",
            "-analyzeduration", "500000",
            "-threads", "0"
        };

        if (effectiveAccel == PreviewHardwareAccel.Vaapi)
        {
            args.Add("-vaapi_device");
            args.Add("/dev/dri/renderD128");
        }
        else if (effectiveAccel == PreviewHardwareAccel.NvidiaNvenc &&
                 string.Equals(sourceVideoCodec, "h264", StringComparison.OrdinalIgnoreCase))
        {
            // H.264 is supported by NVDEC on all NVIDIA cards including Maxwell (GTX 750 Ti)
            args.Add("-hwaccel");
            args.Add("cuda");
        }
        else
        {
            // Speed up software decoding (especially 4K 10-bit HEVC/x265 on older GPUs without HEVC NVDEC)
            args.Add("-skip_loop_filter");
            args.Add("noref");
            args.Add("-flags2");
            args.Add("fast");
        }

        if (startSeconds > 0)
        {
            args.Add("-ss");
            args.Add(startSeconds.ToString("0.###", CultureInfo.InvariantCulture));
        }

        var safeAudioIdx = Math.Max(0, audioTrackIndex);
        args.Add("-i");
        args.Add(mediaFilePath);
        args.Add("-sn");
        args.Add("-dn");
        args.Add("-map");
        args.Add("0:v:0");
        args.Add("-map");
        args.Add($"0:a:{safeAudioIdx}?");

        switch (effectiveAccel)
        {
            case PreviewHardwareAccel.NvidiaNvenc:
                // Fast 480p scale + universal Maxwell/GTX 750 Ti+ NVENC encoding
                args.Add("-sws_flags");
                args.Add("fast_bilinear");
                args.Add("-vf");
                args.Add("scale=min(854\\,iw):-2,format=yuv420p");
                args.Add("-c:v");
                args.Add("h264_nvenc");
                args.Add("-preset");
                args.Add(string.IsNullOrWhiteSpace(nvencPreset) ? "fast" : nvencPreset);
                args.Add("-b:v");
                args.Add("2000k");
                args.Add("-maxrate");
                args.Add("3000k");
                args.Add("-bufsize");
                args.Add("4000k");
                args.Add("-g");
                args.Add("48");
                args.Add("-pix_fmt");
                args.Add("yuv420p");
                break;

            case PreviewHardwareAccel.Vaapi:
                args.Add("-vf");
                args.Add("scale=min(854\\,iw):-2,format=nv12,hwupload");
                args.Add("-c:v");
                args.Add("h264_vaapi");
                args.Add("-qp");
                args.Add("28");
                args.Add("-g");
                args.Add("48");
                break;

            default:
                // Lightweight 480p CPU preview for fast start & low CPU load
                args.Add("-sws_flags");
                args.Add("fast_bilinear");
                args.Add("-vf");
                args.Add("scale=min(854\\,iw):-2,format=yuv420p");
                args.Add("-c:v");
                args.Add("libx264");
                args.Add("-preset");
                args.Add("ultrafast");
                args.Add("-tune");
                args.Add("zerolatency");
                args.Add("-crf");
                args.Add("28");
                args.Add("-g");
                args.Add("48");
                args.Add("-pix_fmt");
                args.Add("yuv420p");
                break;
        }

        args.Add("-c:a");
        args.Add("aac");
        args.Add("-b:a");
        args.Add("128k");
        args.Add("-ac");
        args.Add("2");
        args.Add("-flush_packets");
        args.Add("1");
        args.Add("-movflags");
        args.Add("frag_keyframe+empty_moov+default_base_moof");
        args.Add("-f");
        args.Add("mp4");
        args.Add("pipe:1");

        return args;
    }
}
