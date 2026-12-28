using System.Globalization;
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
        var ffprobe = settings.FfprobePath;

        var args = new[]
        {
            "-v", "quiet",
            "-print_format", "json",
            "-show_format",
            "-show_streams",
            mediaFilePath
        };

        var result = await ProcessRunner.RunAsync(ffprobe, args, cancellationToken: cancellationToken);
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
        CancellationToken cancellationToken = default)
    {
        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        var ffmpeg = settings.FfmpegPath;

        Directory.CreateDirectory(Path.GetDirectoryName(outputImagePath)!);
        if (File.Exists(outputImagePath))
            File.Delete(outputImagePath);

        // First attempt: dump MKV attachment directly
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

        // Second attempt: extract attached_pic video stream as JPEG (with -update 1 for FFmpeg 7/8 compatibility)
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

        // Third attempt: stream-copy attached_pic raw bytes directly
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

    public async Task<string?> ExtractSubtitleAsVttAsync(
        string mediaFilePath,
        int subtitleStreamIndex,
        CancellationToken cancellationToken = default)
    {
        var settings = await settingsService.GetAppSettingsAsync(cancellationToken);
        var ffmpeg = settings.FfmpegPath;

        var args = new[]
        {
            "-v", "error",
            "-i", mediaFilePath,
            "-map", $"0:{subtitleStreamIndex}",
            "-f", "webvtt",
            "-"
        };

        var result = await ProcessRunner.RunAsync(ffmpeg, args, cancellationToken: cancellationToken);
        if (!result.StartedSuccessfully || result.ExitCode != 0)
            return null;

        return result.StandardOutput;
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
