using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MovieInfo.Core.Models;

namespace MovieInfo.Core.Utilities;

public static partial class AssSubtitleGenerator
{
    [GeneratedRegex(@"^(?:(?<sh>\d{1,2}):)?(?<sm>\d{2}):(?<ss>\d{2})[,\.](?<sms>\d{1,3})\s*-->\s*(?:(?<eh>\d{1,2}):)?(?<em>\d{2}):(?<es>\d{2})[,\.](?<ems>\d{1,3})")]
    private static partial Regex CueTimestampRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\{\\[^}]+\}")]
    private static partial Regex AssOverrideRegex();

    public static List<SubtitleCueItem> ParseCues(string rawSubtitleText)
    {
        var cues = new List<SubtitleCueItem>();
        if (string.IsNullOrWhiteSpace(rawSubtitleText))
            return cues;

        var normalized = rawSubtitleText
            .TrimStart('\uFEFF')
            .Replace("\r\n", "\n")
            .Replace("\r", "\n");

        var lines = normalized.Split('\n');
        var i = 0;
        var cueIndex = 1;

        while (i < lines.Length)
        {
            var trimmed = lines[i].Trim();
            var match = CueTimestampRegex().Match(trimmed);
            if (!match.Success)
            {
                i++;
                continue;
            }

            var start = ParseSeconds(
                match.Groups["sh"].Value,
                match.Groups["sm"].Value,
                match.Groups["ss"].Value,
                match.Groups["sms"].Value);

            var end = ParseSeconds(
                match.Groups["eh"].Value,
                match.Groups["em"].Value,
                match.Groups["es"].Value,
                match.Groups["ems"].Value);

            i++;
            var textLines = new List<string>();
            while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]))
            {
                textLines.Add(lines[i].TrimEnd());
                i++;
            }

            var rawText = string.Join("\n", textLines).Trim();
            var cleanText = CleanSubtitleMarkup(rawText);
            if (!string.IsNullOrWhiteSpace(cleanText) && end > start)
            {
                cues.Add(new SubtitleCueItem(cueIndex++, start, end, cleanText));
            }
        }

        return cues;
    }

    public static string GenerateAss(
        IEnumerable<SubtitleCueItem> allCues,
        double clipStartSeconds,
        double clipEndSeconds,
        int offsetMilliseconds,
        SubtitleStyleTemplate style,
        int playResX = 1920,
        int playResY = 1080)
    {
        var safeStart = Math.Max(0, clipStartSeconds);
        var clipDuration = Math.Max(0.1, clipEndSeconds - safeStart);
        var resX = playResX > 0 ? playResX : 1920;
        var resY = playResY > 0 ? playResY : 1080;

        // Scale typography proportionally from our 1080p design coordinate system
        var scaleFactor = resY / 1080.0;
        var scaledFontSize = Math.Max(14, (int)Math.Round(style.FontSize * scaleFactor));
        var scaledMarginV = Math.Max(8, (int)Math.Round(style.MarginV * scaleFactor));
        var scaledMarginH = Math.Max(12, (int)Math.Round(style.MarginH * (resX / 1920.0)));
        var scaledSpacing = Math.Round(style.LetterSpacing * scaleFactor, 2);

        var primaryColor = ToAssColor(style.TextColorHex, 100);
        var secondaryColor = primaryColor;

        int borderStyle;
        string outlineColor;
        string backColor;
        double outlineWidth;
        double shadowDepth;

        switch (style.BackgroundStyle)
        {
            case SubtitleBackgroundStyle.OpaqueBox:
                borderStyle = 3;
                outlineColor = ToAssColor(style.BackgroundColorHex, 100);
                backColor = ToAssColor(style.BackgroundColorHex, 100);
                outlineWidth = Math.Max(4.0, Math.Round(10.0 * scaleFactor, 1));
                shadowDepth = 0;
                break;

            case SubtitleBackgroundStyle.TranslucentBox:
                borderStyle = 3;
                outlineColor = ToAssColor(style.BackgroundColorHex, Math.Clamp(style.BackgroundOpacity, 5, 100));
                backColor = outlineColor;
                outlineWidth = Math.Max(4.0, Math.Round(10.0 * scaleFactor, 1));
                shadowDepth = 0;
                break;

            case SubtitleBackgroundStyle.RoundedPill:
                borderStyle = 3;
                outlineColor = ToAssColor(style.BackgroundColorHex, Math.Clamp(style.BackgroundOpacity, 10, 100));
                backColor = outlineColor;
                outlineWidth = Math.Max(6.0, Math.Round(14.0 * scaleFactor, 1));
                shadowDepth = Math.Round(Math.Clamp(style.ShadowDepth, 0, 3) * scaleFactor, 1);
                break;

            case SubtitleBackgroundStyle.SoftShadow:
                borderStyle = 1;
                outlineColor = ToAssColor(style.OutlineColorHex, 45);
                backColor = ToAssColor(style.BackgroundColorHex, Math.Clamp(style.BackgroundOpacity, 30, 95));
                outlineWidth = Math.Round(Math.Clamp(style.OutlineWidth, 0, 1.5) * scaleFactor, 2);
                shadowDepth = Math.Max(2.0, Math.Round(Math.Max(style.ShadowDepth, 3.0) * scaleFactor, 2));
                break;

            case SubtitleBackgroundStyle.CinemaBar:
                // Foreground text uses crisp borderStyle 1; synchronized vector bar sits on Layer 0
                borderStyle = 1;
                outlineColor = ToAssColor(style.OutlineColorHex, 85);
                backColor = ToAssColor("#000000", 50);
                outlineWidth = Math.Round(Math.Clamp(style.OutlineWidth, 0, 3) * scaleFactor, 2);
                shadowDepth = Math.Round(Math.Clamp(style.ShadowDepth, 0, 3) * scaleFactor, 2);
                break;

            default: // None (Classic Outline + Shadow)
                borderStyle = 1;
                outlineColor = ToAssColor(style.OutlineColorHex, 100);
                backColor = ToAssColor("#000000", 65);
                outlineWidth = Math.Round(Math.Clamp(style.OutlineWidth, 0, 10) * scaleFactor, 2);
                shadowDepth = Math.Round(Math.Clamp(style.ShadowDepth, 0, 10) * scaleFactor, 2);
                break;
        }

        var fontName = string.IsNullOrWhiteSpace(style.FontFamily) ? "Arial" : style.FontFamily.Trim();
        var boldFlag = style.Bold ? -1 : 0;
        var italicFlag = style.Italic ? -1 : 0;
        var alignment = (int)style.Alignment;

        var sb = new StringBuilder();
        sb.AppendLine("[Script Info]");
        sb.AppendLine("; Generated by MovieInfo Scene Cutter Studio");
        sb.AppendLine("ScriptType: v4.00+");
        sb.AppendLine("WrapStyle: 0");
        sb.AppendLine("ScaledBorderAndShadow: yes");
        sb.AppendLine($"PlayResX: {resX}");
        sb.AppendLine($"PlayResY: {resY}");
        sb.AppendLine();

        sb.AppendLine("[V4+ Styles]");
        sb.AppendLine("Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding");
        sb.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            "Style: Default,{0},{1},{2},{3},{4},{5},{6},{7},0,0,100,100,{8},0,{9},{10},{11},{12},{13},{14},{15},1",
            SanitizeStyleField(fontName),
            scaledFontSize,
            primaryColor,
            secondaryColor,
            outlineColor,
            backColor,
            boldFlag,
            italicFlag,
            scaledSpacing,
            borderStyle,
            outlineWidth,
            shadowDepth,
            alignment,
            scaledMarginH,
            scaledMarginH,
            scaledMarginV));

        if (style.BackgroundStyle == SubtitleBackgroundStyle.CinemaBar)
        {
            var barColor = ToAssColor(style.BackgroundColorHex, Math.Clamp(style.BackgroundOpacity, 15, 100));
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "Style: CinemaBar,Arial,10,{0},{0},&HFF000000,&HFF000000,0,0,0,0,100,100,0,0,1,0,0,7,0,0,0,1",
                barColor));
        }

        sb.AppendLine();
        sb.AppendLine("[Events]");
        sb.AppendLine("Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text");

        var offsetSec = offsetMilliseconds / 1000.0;

        foreach (var cue in allCues)
        {
            var shiftedStart = cue.StartSeconds + offsetSec - safeStart;
            var shiftedEnd = cue.EndSeconds + offsetSec - safeStart;

            if (shiftedEnd <= 0.01 || shiftedStart >= clipDuration)
                continue;

            var clampedStart = Math.Max(0, shiftedStart);
            var clampedEnd = Math.Min(clipDuration, shiftedEnd);
            if (clampedEnd - clampedStart < 0.05)
                continue;

            var text = cue.Text;
            if (style.Uppercase && !ContainsArabic(text))
                text = text.ToUpperInvariant();

            var isRtl = style.DirectionMode == SubtitleDirectionMode.Rtl ||
                        (style.DirectionMode == SubtitleDirectionMode.Auto && ContainsArabic(text));

            var textLines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var formattedLines = new List<string>(textLines.Length);
            foreach (var rawLine in textLines)
            {
                var escaped = EscapeAssText(rawLine.Trim());
                if (isRtl)
                {
                    // Wrap in Unicode RLE + PDF so mixed Arabic, numbers & punctuation order properly in HarfBuzz/libass
                    escaped = $"\u202B{escaped}\u202C";
                }
                formattedLines.Add(escaped);
            }

            if (formattedLines.Count == 0)
                continue;

            var assStart = FormatAssTime(clampedStart);
            var assEnd = FormatAssTime(clampedEnd);

            if (style.BackgroundStyle == SubtitleBackgroundStyle.CinemaBar)
            {
                var barHeight = (int)Math.Round((formattedLines.Count * scaledFontSize * 1.28) + (28 * scaleFactor));
                var barY = style.Alignment switch
                {
                    SubtitleAlignment.TopCenter => Math.Max(0, scaledMarginV - (int)Math.Round(14 * scaleFactor)),
                    SubtitleAlignment.MiddleCenter => Math.Max(0, (resY - barHeight) / 2),
                    _ => Math.Max(0, resY - scaledMarginV - barHeight + (int)Math.Round(12 * scaleFactor))
                };

                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "Dialogue: 0,{0},{1},CinemaBar,,0,0,0,,{{\\an7\\pos(0,{2})\\p1}}m 0 0 l {3} 0 {3} {4} 0 {4}{{\\p0}}",
                    assStart, assEnd, barY, resX, barHeight));
            }

            sb.AppendLine($"Dialogue: 1,{assStart},{assEnd},Default,,0,0,0,,{string.Join("\\N", formattedLines)}");
        }

        return sb.ToString();
    }

    public static string ToAssColor(string? hexColor, int opacityPercent)
    {
        var hex = (hexColor ?? "#FFFFFF").Trim().TrimStart('#');
        if (hex.Length == 3)
            hex = $"{hex[0]}{hex[0]}{hex[1]}{hex[1]}{hex[2]}{hex[2]}";

        if (hex.Length != 6 ||
            !byte.TryParse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) ||
            !byte.TryParse(hex[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) ||
            !byte.TryParse(hex[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            r = 255;
            g = 255;
            b = 255;
        }

        // ASS alpha is inverted: 00 = fully opaque (100% opacity), FF = fully transparent (0% opacity)
        var clampedOpacity = Math.Clamp(opacityPercent, 0, 100);
        var assAlpha = (byte)Math.Round((100 - clampedOpacity) * 255.0 / 100.0);

        return $"&H{assAlpha:X2}{b:X2}{g:X2}{r:X2}";
    }

    public static string EscapeFfmpegFilterPath(string filePath)
    {
        // FFmpeg filtergraph syntax requires forward slashes, escaped colons (Windows drives), quotes, and brackets
        return filePath
            .Replace("\\", "/")
            .Replace(":", "\\:")
            .Replace("'", "\\'")
            .Replace("[", "\\[")
            .Replace("]", "\\]")
            .Replace(",", "\\,");
    }

    public static bool ContainsArabic(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        foreach (var ch in text)
        {
            if ((ch >= '\u0600' && ch <= '\u06FF') ||
                (ch >= '\u0750' && ch <= '\u077F') ||
                (ch >= '\u08A0' && ch <= '\u08FF') ||
                (ch >= '\uFB50' && ch <= '\uFDFF') ||
                (ch >= '\uFE70' && ch <= '\uFEFF'))
            {
                return true;
            }
        }
        return false;
    }

    public static string FormatTimecode(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            seconds = 0;

        var ts = TimeSpan.FromSeconds(seconds);
        return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds:000}";
    }

    public static bool TryParseTimecode(string? input, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(input))
            return false;

        var s = input.Trim().Replace(',', '.');

        // Plain seconds (e.g. "125.5")
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var rawSec) && rawSec >= 0)
        {
            seconds = rawSec;
            return true;
        }

        var parts = s.Split(':');
        if (parts.Length == 2)
        {
            if (int.TryParse(parts[0], out var m) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var sec) &&
                m >= 0 && sec >= 0)
            {
                seconds = m * 60.0 + sec;
                return true;
            }
        }
        else if (parts.Length == 3)
        {
            if (int.TryParse(parts[0], out var h) &&
                int.TryParse(parts[1], out var m) &&
                double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var sec) &&
                h >= 0 && m >= 0 && sec >= 0)
            {
                seconds = h * 3600.0 + m * 60.0 + sec;
                return true;
            }
        }

        return false;
    }

    private static string CleanSubtitleMarkup(string raw)
    {
        var noAss = AssOverrideRegex().Replace(raw, string.Empty);
        var noHtml = HtmlTagRegex().Replace(noAss, string.Empty);
        return noHtml
            .Replace("&nbsp;", " ")
            .Replace("&amp;", "&")
            .Replace("&lt;", "<")
            .Replace("&gt;", ">")
            .Replace("&quot;", "\"")
            .Trim();
    }

    private static string EscapeAssText(string text) =>
        text.Replace("\\", "\\\\")
            .Replace("{", "\\{")
            .Replace("}", "\\}");

    private static string SanitizeStyleField(string val) =>
        val.Replace(",", " ").Replace("\r", "").Replace("\n", "").Trim();

    private static double ParseSeconds(string h, string m, string s, string ms)
    {
        var hours = string.IsNullOrEmpty(h) ? 0 : int.Parse(h, CultureInfo.InvariantCulture);
        var mins = int.Parse(m, CultureInfo.InvariantCulture);
        var secs = int.Parse(s, CultureInfo.InvariantCulture);
        var millis = int.Parse(ms.PadRight(3, '0')[..3], CultureInfo.InvariantCulture);
        return hours * 3600.0 + mins * 60.0 + secs + millis / 1000.0;
    }

    private static string FormatAssTime(double seconds)
    {
        if (seconds < 0) seconds = 0;
        var totalCentiseconds = (long)Math.Round(seconds * 100.0);
        var cs = totalCentiseconds % 100;
        var totalSec = totalCentiseconds / 100;
        var sec = totalSec % 60;
        var totalMin = totalSec / 60;
        var min = totalMin % 60;
        var hrs = totalMin / 60;
        return $"{hrs}:{min:00}:{sec:00}.{cs:00}";
    }
}
