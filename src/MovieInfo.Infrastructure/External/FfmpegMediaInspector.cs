using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;
using MovieInfo.Core.Utilities;

namespace MovieInfo.Infrastructure.External;

public class FfmpegMediaInspector(
    ISettingsService settingsService,
    ILogger<FfmpegMediaInspector> logger) : IMediaInspector
{
    public async Task<MediaInspectionResult> InspectAsync(
        string mediaFilePath,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(mediaFilePath))
        {
            return new MediaInspectionResult(false, $"File not found: {mediaFilePath}", null, [], [], [], null);
        }

        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);

        // Fast path for MKV files (including .mkv.tmp staging files): mkvmerge -J reads only the EBML header (~20-40ms vs ~500-2000ms for ffprobe)
        if (mediaFilePath.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) ||
            mediaFilePath.EndsWith(".mkv.tmp", StringComparison.OrdinalIgnoreCase))
        {
            var mkvRes = await ProcessRunner.RunAsync(
                settings.MkvMergePath,
                ["-J", mediaFilePath],
                cancellationToken: cancellationToken);

            if (mkvRes.StartedSuccessfully && mkvRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(mkvRes.StandardOutput))
            {
                var parsed = ParseMkvMergeJson(mkvRes.StandardOutput);
                if (parsed.Success)
                {
                    logger.LogDebug("[Inspector] Fast mkvmerge -J inspected '{File}' (V={V}, A={A}, S={S}, Cover={Cover})",
                        Path.GetFileName(mediaFilePath), parsed.VideoStreams.Count, parsed.AudioStreams.Count,
                        parsed.SubtitleStreams.Count, parsed.CoverAttachment is not null);
                    return parsed;
                }
            }
        }

        // Standard path (MP4, AVI, or fallback if mkvmerge is unavailable): tuned fast ffprobe
        var args = new[]
        {
            "-v", "quiet",
            "-probesize", "1M",
            "-analyzeduration", "1000000",
            "-print_format", "json",
            "-show_format",
            "-show_streams",
            mediaFilePath
        };

        var result = await ProcessRunner.RunAsync(settings.FfprobePath, args, cancellationToken: cancellationToken);
        if (!result.StartedSuccessfully)
        {
            logger.LogWarning("ffprobe unavailable: {Error}", result.StartError);
            return new MediaInspectionResult(false, result.StartError, null, [], [], [], null);
        }

        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            var err = string.IsNullOrWhiteSpace(result.StandardError)
                ? $"ffprobe exited with code {result.ExitCode}"
                : result.StandardError.Trim();
            return new MediaInspectionResult(false, err, null, [], [], [], null);
        }

        return ParseFfprobeJson(result.StandardOutput);
    }

    public static MediaInspectionResult ParseMkvMergeJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            double? durationSeconds = null;
            if (root.TryGetProperty("container", out var containerEl) &&
                containerEl.TryGetProperty("properties", out var cProps) &&
                cProps.TryGetProperty("duration", out var durEl) &&
                durEl.ValueKind == JsonValueKind.Number)
            {
                // mkvmerge reports duration in nanoseconds
                var ns = durEl.GetInt64();
                if (ns > 0)
                    durationSeconds = ns / 1_000_000_000.0;
            }

            var videos = new List<InspectedVideoStream>();
            var audios = new List<InspectedAudioStream>();
            var subtitles = new List<InspectedSubtitleStream>();
            var subtitleOrder = 0;

            if (root.TryGetProperty("tracks", out var tracksEl) && tracksEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var track in tracksEl.EnumerateArray())
                {
                    var id = track.TryGetProperty("id", out var idEl) ? idEl.GetInt32() : 0;
                    var type = track.TryGetProperty("type", out var typeEl) ? typeEl.GetString() ?? "" : "";
                    var rawCodec = track.TryGetProperty("codec", out var codecEl) ? codecEl.GetString() ?? "" : "";
                    var codec = NormalizeMkvCodecName(rawCodec);

                    track.TryGetProperty("properties", out var props);
                    var hasProps = props.ValueKind == JsonValueKind.Object;

                    var isDefault = hasProps && props.TryGetProperty("default_track", out var defEl) && defEl.ValueKind == JsonValueKind.True;
                    var isForced = hasProps && props.TryGetProperty("forced_track", out var frcEl) && frcEl.ValueKind == JsonValueKind.True;
                    var trackName = hasProps && props.TryGetProperty("track_name", out var tnEl) && tnEl.ValueKind == JsonValueKind.String
                        ? tnEl.GetString()
                        : null;

                    string? langTag = null;
                    if (hasProps)
                    {
                        if (props.TryGetProperty("language_ietf", out var ietfEl) && ietfEl.ValueKind == JsonValueKind.String)
                            langTag = ietfEl.GetString();
                        if (string.IsNullOrWhiteSpace(langTag) && props.TryGetProperty("language", out var lEl) && lEl.ValueKind == JsonValueKind.String)
                            langTag = lEl.GetString();
                    }

                    switch (type)
                    {
                        case "video":
                        {
                            var width = 0;
                            var height = 0;
                            if (hasProps && props.TryGetProperty("pixel_dimensions", out var dimEl) && dimEl.ValueKind == JsonValueKind.String)
                            {
                                var parts = (dimEl.GetString() ?? "").Split('x', 'X');
                                if (parts.Length == 2)
                                {
                                    int.TryParse(parts[0], out width);
                                    int.TryParse(parts[1], out height);
                                }
                            }

                            string? fps = null;
                            if (hasProps && props.TryGetProperty("default_duration", out var ddEl) && ddEl.ValueKind == JsonValueKind.Number)
                            {
                                var frameNs = ddEl.GetInt64();
                                if (frameNs > 0)
                                    fps = $"{1_000_000_000.0 / frameNs:0.###} fps";
                            }

                            videos.Add(new InspectedVideoStream(id, codec, null, width, height, fps, null, trackName, isDefault));
                            break;
                        }

                        case "audio":
                        {
                            var channels = hasProps && props.TryGetProperty("audio_channels", out var chEl) && chEl.ValueKind == JsonValueKind.Number
                                ? chEl.GetInt32()
                                : 0;
                            var layout = channels switch
                            {
                                1 => "mono",
                                2 => "stereo",
                                6 => "5.1",
                                8 => "7.1",
                                > 0 => $"{channels}ch",
                                _ => null
                            };
                            var lang = LanguageCodes.NormalizeToIso1(langTag);
                            audios.Add(new InspectedAudioStream(id, codec, lang, channels, layout, trackName, isDefault));
                            break;
                        }

                        case "subtitles":
                        {
                            var lang = LanguageCodes.NormalizeToIso1(langTag);
                            subtitles.Add(new InspectedSubtitleStream(id, subtitleOrder++, codec, lang, trackName, isDefault, isForced));
                            break;
                        }
                    }
                }
            }

            InspectedAttachmentStream? cover = null;
            if (root.TryGetProperty("attachments", out var attEl) && attEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var att in attEl.EnumerateArray())
                {
                    var attId = att.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt32() : 0;
                    var fileName = att.TryGetProperty("file_name", out var fnEl) ? fnEl.GetString() ?? "cover.jpg" : "cover.jpg";
                    var contentType = att.TryGetProperty("content_type", out var ctEl) ? ctEl.GetString() ?? "" : "";

                    var isImage = contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                                  || fileName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                                  || fileName.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                                  || fileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                                  || fileName.EndsWith(".webp", StringComparison.OrdinalIgnoreCase);

                    if (!isImage)
                        continue;

                    var isNamedCover = fileName.Contains("cover", StringComparison.OrdinalIgnoreCase) ||
                                       fileName.Contains("poster", StringComparison.OrdinalIgnoreCase);

                    if (cover is null || isNamedCover)
                    {
                        cover = new InspectedAttachmentStream(
                            StreamIndex: attId,
                            FileName: fileName,
                            MimeType: string.IsNullOrWhiteSpace(contentType) ? "image/jpeg" : contentType,
                            MkvAttachmentId: attId);
                    }
                }
            }

            return new MediaInspectionResult(true, null, durationSeconds, videos, audios, subtitles, cover);
        }
        catch (Exception ex)
        {
            return new MediaInspectionResult(false, $"Failed to parse mkvmerge JSON: {ex.Message}", null, [], [], [], null);
        }
    }

    private static string NormalizeMkvCodecName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "unknown";
        var lower = raw.ToLowerInvariant();
        if (lower.Contains("h.264") || lower.Contains("avc")) return "h264";
        if (lower.Contains("h.265") || lower.Contains("hevc") || lower.Contains("mpegh")) return "hevc";
        if (lower.Contains("av1")) return "av1";
        if (lower.Contains("vp9")) return "vp9";
        if (lower.Contains("aac")) return "aac";
        if (lower.Contains("e-ac-3") || lower.Contains("eac3")) return "eac3";
        if (lower.Contains("ac-3") || lower.Contains("ac3")) return "ac3";
        if (lower.Contains("truehd")) return "truehd";
        if (lower.Contains("dts")) return "dts";
        if (lower.Contains("opus")) return "opus";
        if (lower.Contains("flac")) return "flac";
        if (lower.Contains("subrip") || lower.Contains("srt")) return "subrip";
        if (lower.Contains("substation") || lower.Contains("ass")) return "ass";
        if (lower.Contains("pgs")) return "hdmv_pgs_subtitle";
        if (lower.Contains("vobsub")) return "dvd_subtitle";
        return raw;
    }

    public static MediaInspectionResult ParseFfprobeJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            double? duration = null;
            if (root.TryGetProperty("format", out var formatEl) &&
                formatEl.TryGetProperty("duration", out var durEl) &&
                double.TryParse(durEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDur))
            {
                duration = parsedDur;
            }

            var videos = new List<InspectedVideoStream>();
            var audios = new List<InspectedAudioStream>();
            var subtitles = new List<InspectedSubtitleStream>();
            InspectedAttachmentStream? cover = null;
            var subtitleOrder = 0;

            if (root.TryGetProperty("streams", out var streamsEl) && streamsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var stream in streamsEl.EnumerateArray())
                {
                    var index = stream.TryGetProperty("index", out var idxEl) ? idxEl.GetInt32() : 0;
                    var codecType = stream.TryGetProperty("codec_type", out var ctEl) ? ctEl.GetString() ?? "" : "";
                    var codecName = stream.TryGetProperty("codec_name", out var cnEl) ? cnEl.GetString() ?? "" : "";

                    var isDefault = GetDispositionBool(stream, "default");
                    var isForced = GetDispositionBool(stream, "forced");
                    var isAttachedPic = GetDispositionBool(stream, "attached_pic");
                    var languageTag = GetTag(stream, "language");
                    var titleTag = GetTag(stream, "title");
                    var filenameTag = GetTag(stream, "filename");
                    var mimeTag = GetTag(stream, "mimetype");

                    if (codecType == "video" && isAttachedPic)
                    {
                        cover ??= new InspectedAttachmentStream(
                            index,
                            filenameTag ?? "cover.jpg",
                            mimeTag ?? "image/jpeg");
                        continue;
                    }

                    if (codecType == "attachment")
                    {
                        var isImage = (!string.IsNullOrWhiteSpace(mimeTag) && mimeTag.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                                      || (!string.IsNullOrWhiteSpace(filenameTag) &&
                                          (filenameTag.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                           filenameTag.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                                           filenameTag.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                                           filenameTag.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)));

                        if (isImage)
                        {
                            var isNamedCover = !string.IsNullOrWhiteSpace(filenameTag) &&
                                               (filenameTag.Contains("cover", StringComparison.OrdinalIgnoreCase) ||
                                                filenameTag.Contains("poster", StringComparison.OrdinalIgnoreCase));

                            if (cover is null || isNamedCover)
                            {
                                cover = new InspectedAttachmentStream(
                                    index,
                                    filenameTag ?? "cover.jpg",
                                    mimeTag ?? "image/jpeg");
                            }
                        }
                        continue;
                    }

                    switch (codecType)
                    {
                        case "video":
                            var width = stream.TryGetProperty("width", out var wEl) ? wEl.GetInt32() : 0;
                            var height = stream.TryGetProperty("height", out var hEl) ? hEl.GetInt32() : 0;
                            var profile = stream.TryGetProperty("profile", out var profEl) ? profEl.GetString() : null;
                            var pixFmt = stream.TryGetProperty("pix_fmt", out var pixEl) ? pixEl.GetString() : null;
                            var fps = ParseFrameRate(stream.TryGetProperty("avg_frame_rate", out var fpsEl) ? fpsEl.GetString() : null);

                            videos.Add(new InspectedVideoStream(
                                index, codecName, profile, width, height, fps, pixFmt, titleTag, isDefault));
                            break;

                        case "audio":
                            var channels = stream.TryGetProperty("channels", out var chEl) ? chEl.GetInt32() : 0;
                            var layout = stream.TryGetProperty("channel_layout", out var clEl) ? clEl.GetString() : null;
                            var audioLang = LanguageCodes.NormalizeToIso1(languageTag);

                            audios.Add(new InspectedAudioStream(
                                index, codecName, audioLang, channels, layout, titleTag, isDefault));
                            break;

                        case "subtitle":
                            var subLang = LanguageCodes.NormalizeToIso1(languageTag);
                            subtitles.Add(new InspectedSubtitleStream(
                                index, subtitleOrder++, codecName, subLang, titleTag, isDefault, isForced));
                            break;
                    }
                }
            }

            return new MediaInspectionResult(true, null, duration, videos, audios, subtitles, cover);
        }
        catch (Exception ex)
        {
            return new MediaInspectionResult(false, $"Failed to parse ffprobe output: {ex.Message}", null, [], [], [], null);
        }
    }

    public async Task<bool> ExtractCoverAttachmentAsync(
        string mediaFilePath,
        int streamIndex,
        string outputImagePath,
        int? mkvAttachmentId = null,
        CancellationToken cancellationToken = default)
    {
        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);

        Directory.CreateDirectory(Path.GetDirectoryName(outputImagePath)!);
        if (File.Exists(outputImagePath))
            File.Delete(outputImagePath);

        // Ultra-fast MKV path: mkvextract attachments <id>:<outPath> (~15ms, zero decoding!)
        if (mkvAttachmentId is > 0 && mediaFilePath.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase))
        {
            var mkvExtractPath = ResolveSiblingMkvExtract(settings.MkvMergePath);
            var extRes = await ProcessRunner.RunAsync(
                mkvExtractPath,
                [mediaFilePath, "attachments", $"{mkvAttachmentId.Value}:{outputImagePath}"],
                cancellationToken: cancellationToken);

            if (extRes.StartedSuccessfully && extRes.ExitCode == 0 && File.Exists(outputImagePath) && new FileInfo(outputImagePath).Length > 0)
                return true;
        }

        var ffmpeg = settings.FfmpegPath;

        // Fallback 1: dump MKV attachment directly via ffmpeg
        var dumpArgs = new[]
        {
            "-y",
            "-v", "error",
            $"-dump_attachment:{streamIndex}", outputImagePath,
            "-i", mediaFilePath
        };
        await ProcessRunner.RunAsync(ffmpeg, dumpArgs, cancellationToken: cancellationToken);
        if (File.Exists(outputImagePath) && new FileInfo(outputImagePath).Length > 0)
            return true;

        // Fallback 2: extract attached_pic video stream as JPEG
        var mapArgs = new[]
        {
            "-y",
            "-v", "error",
            "-i", mediaFilePath,
            "-map", $"0:{streamIndex}",
            "-frames:v", "1",
            "-update", "1",
            "-q:v", "2",
            outputImagePath
        };
        var result = await ProcessRunner.RunAsync(ffmpeg, mapArgs, cancellationToken: cancellationToken);
        if (result.ExitCode == 0 && File.Exists(outputImagePath) && new FileInfo(outputImagePath).Length > 0)
            return true;

        // Fallback 3: stream-copy attached_pic raw bytes directly
        var copyArgs = new[]
        {
            "-y",
            "-v", "error",
            "-i", mediaFilePath,
            "-map", $"0:{streamIndex}",
            "-c", "copy",
            "-frames:v", "1",
            "-update", "1",
            outputImagePath
        };
        var copyResult = await ProcessRunner.RunAsync(ffmpeg, copyArgs, cancellationToken: cancellationToken);
        return copyResult.ExitCode == 0 && File.Exists(outputImagePath) && new FileInfo(outputImagePath).Length > 0;
    }

    private static string ResolveSiblingMkvExtract(string mkvMergeConfiguredPath)
    {
        var resolvedMerge = ToolPathResolver.Resolve(mkvMergeConfiguredPath);
        var dir = Path.GetDirectoryName(resolvedMerge);
        var exeName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "mkvextract.exe" : "mkvextract";
        if (!string.IsNullOrWhiteSpace(dir))
        {
            var sibling = Path.Combine(dir, exeName);
            if (File.Exists(sibling))
                return sibling;
        }
        return "mkvextract";
    }

    public async Task<string?> ExtractSubtitleAsVttAsync(
        string mediaFilePath,
        int subtitleStreamIndex,
        CancellationToken cancellationToken = default,
        int? subtitleTrackOrder = null)
    {
        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        var ffmpeg = ToolPathResolver.Resolve(settings.FfmpegPath);

        var args = new[]
        {
            "-v", "error",
            "-i", mediaFilePath,
            "-vn", "-an", "-dn",
            "-map", $"0:{subtitleStreamIndex}",
            "-f", "webvtt",
            "-"
        };

        var result = await ProcessRunner.RunAsync(ffmpeg, args, cancellationToken: cancellationToken);
        if (result.StartedSuccessfully && result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StandardOutput))
            return result.StandardOutput;

        // Fallback: map by 0-based subtitle stream order (handles MKV track ID vs FFmpeg stream index mismatches)
        if (subtitleTrackOrder is >= 0 && !cancellationToken.IsCancellationRequested)
        {
            var fallbackArgs = new[]
            {
                "-v", "error",
                "-i", mediaFilePath,
                "-vn", "-an", "-dn",
                "-map", $"0:s:{subtitleTrackOrder.Value}",
                "-f", "webvtt",
                "-"
            };
            var fallback = await ProcessRunner.RunAsync(ffmpeg, fallbackArgs, cancellationToken: cancellationToken);
            if (fallback.StartedSuccessfully && fallback.ExitCode == 0 && !string.IsNullOrWhiteSpace(fallback.StandardOutput))
                return fallback.StandardOutput;
        }

        return null;
    }

    private static bool GetDispositionBool(JsonElement stream, string property)
    {
        if (stream.TryGetProperty("disposition", out var disp) &&
            disp.TryGetProperty(property, out var val))
        {
            return val.ValueKind == JsonValueKind.Number && val.GetInt32() == 1;
        }
        return false;
    }

    private static string? GetTag(JsonElement stream, string key)
    {
        if (!stream.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object)
            return null;

        foreach (var prop in tags.EnumerateObject())
        {
            if (string.Equals(prop.Name, key, StringComparison.OrdinalIgnoreCase))
                return prop.Value.GetString();
        }
        return null;
    }

    private static string? ParseFrameRate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "0/0")
            return null;

        var parts = raw.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var num) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var den) &&
            den > 0)
        {
            var fps = num / den;
            return $"{fps:0.###} fps";
        }
        return raw;
    }
}
