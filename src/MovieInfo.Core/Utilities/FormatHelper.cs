namespace MovieInfo.Core.Utilities;

public static class FormatHelper
{
    public static string FormatFileSize(long bytes)
    {
        if (bytes < 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unitIndex = 0;
        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }
        return unitIndex <= 1 ? $"{value:0} {units[unitIndex]}" : $"{value:0.##} {units[unitIndex]}";
    }

    public static string GetResolutionLabel(int? width, int? height)
    {
        if (width is null && height is null)
            return "Unknown";

        var w = width ?? 0;
        var h = height ?? 0;

        if (w >= 3800 || h >= 2000) return "4K";
        if (w >= 2500 || h >= 1400) return "1440p";
        if (w >= 1800 || h >= 1000) return "1080p";
        if (w >= 1200 || h >= 680) return "720p";
        if (h > 0) return $"{h}p";
        return "SD";
    }

    public static string FormatVideoCodec(string? codec)
    {
        if (string.IsNullOrWhiteSpace(codec))
            return "Unknown";

        return codec.Trim().ToLowerInvariant() switch
        {
            "h264" or "avc" or "avc1" or "x264" => "H.264",
            "hevc" or "h265" or "hev1" or "hvc1" or "x265" => "HEVC",
            "av1" or "av01" => "AV1",
            "vp9" => "VP9",
            "vp8" => "VP8",
            "mpeg4" or "xvid" or "divx" => "MPEG-4",
            "mpeg2video" or "mpeg2" => "MPEG-2",
            "vc1" => "VC-1",
            var other => other.ToUpperInvariant()
        };
    }

    public static string FormatResolutionDimensions(int? width, int? height, string? resolutionLabel = null)
    {
        var label = !string.IsNullOrWhiteSpace(resolutionLabel)
            ? resolutionLabel
            : (width is > 0 || height is > 0 ? GetResolutionLabel(width, height) : null);

        if (width is > 0 && height is > 0)
            return !string.IsNullOrWhiteSpace(label) ? $"{label} ({width}×{height})" : $"{width}×{height}";

        return label ?? "Unknown";
    }

    public static string FormatDuration(double? seconds)
    {
        if (seconds is null || seconds <= 0)
            return "—";

        var ts = TimeSpan.FromSeconds(seconds.Value);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}h {ts.Minutes:00}m"
            : $"{ts.Minutes}m {ts.Seconds:00}s";
    }
}
