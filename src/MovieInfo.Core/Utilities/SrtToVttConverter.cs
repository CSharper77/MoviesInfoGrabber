using System.Text;
using System.Text.RegularExpressions;

namespace MovieInfo.Core.Utilities;

public static partial class SrtToVttConverter
{
    [GeneratedRegex(@"^(?<sh>\d{1,2}):(?<sm>\d{2}):(?<ss>\d{2})[,\.](?<sms>\d{1,3})\s*-->\s*(?<eh>\d{1,2}):(?<em>\d{2}):(?<es>\d{2})[,\.](?<ems>\d{1,3})(?<rest>.*)$")]
    private static partial Regex SrtTimestampLineRegex();

    public static string ConvertToVtt(string srtContent, int offsetMilliseconds = 0)
    {
        if (string.IsNullOrEmpty(srtContent))
            return "WEBVTT\n\n";

        var normalized = srtContent
            .TrimStart('\uFEFF')
            .Replace("\r\n", "\n")
            .Replace("\r", "\n");

        // If already WEBVTT and no offset shift requested, return as-is
        if (normalized.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase) && offsetMilliseconds == 0)
            return normalized;

        var sb = new StringBuilder(normalized.Length + 64);
        sb.AppendLine("WEBVTT");
        sb.AppendLine();

        var lines = normalized.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];

            if (i == 0 && line.TrimStart().StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
                continue;

            var match = SrtTimestampLineRegex().Match(line.Trim());
            if (match.Success)
            {
                var start = ParseTime(
                    match.Groups["sh"].Value,
                    match.Groups["sm"].Value,
                    match.Groups["ss"].Value,
                    match.Groups["sms"].Value);

                var end = ParseTime(
                    match.Groups["eh"].Value,
                    match.Groups["em"].Value,
                    match.Groups["es"].Value,
                    match.Groups["ems"].Value);

                if (offsetMilliseconds != 0)
                {
                    start = ShiftClamped(start, offsetMilliseconds);
                    end = ShiftClamped(end, offsetMilliseconds);
                    if (end <= start)
                        end = start.Add(TimeSpan.FromMilliseconds(500));
                }

                var rest = match.Groups["rest"].Value;
                sb.Append(FormatVttTime(start));
                sb.Append(" --> ");
                sb.Append(FormatVttTime(end));
                if (!string.IsNullOrWhiteSpace(rest))
                {
                    sb.Append(rest);
                }
                sb.Append('\n');
            }
            else
            {
                // Skip bare numeric cue indices immediately preceding a timestamp line
                if (int.TryParse(line.Trim(), out _) &&
                    i + 1 < lines.Length &&
                    SrtTimestampLineRegex().IsMatch(lines[i + 1].Trim()))
                {
                    continue;
                }

                sb.Append(line);
                sb.Append('\n');
            }
        }

        return sb.ToString();
    }

    public static string ShiftSrtTimestamps(string srtContent, int offsetMilliseconds)
    {
        if (offsetMilliseconds == 0 || string.IsNullOrEmpty(srtContent))
            return srtContent;

        var normalized = srtContent.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace("\r", "\n");
        var lines = normalized.Split('\n');
        var sb = new StringBuilder(normalized.Length + 32);

        foreach (var line in lines)
        {
            var match = SrtTimestampLineRegex().Match(line.Trim());
            if (match.Success)
            {
                var start = ShiftClamped(ParseTime(
                    match.Groups["sh"].Value,
                    match.Groups["sm"].Value,
                    match.Groups["ss"].Value,
                    match.Groups["sms"].Value), offsetMilliseconds);

                var end = ShiftClamped(ParseTime(
                    match.Groups["eh"].Value,
                    match.Groups["em"].Value,
                    match.Groups["es"].Value,
                    match.Groups["ems"].Value), offsetMilliseconds);

                if (end <= start)
                    end = start.Add(TimeSpan.FromMilliseconds(500));

                sb.Append(FormatSrtTime(start));
                sb.Append(" --> ");
                sb.Append(FormatSrtTime(end));
                sb.Append(match.Groups["rest"].Value);
                sb.Append('\n');
            }
            else
            {
                sb.Append(line);
                sb.Append('\n');
            }
        }

        return sb.ToString();
    }

    private static TimeSpan ParseTime(string h, string m, string s, string ms)
    {
        var paddedMs = ms.PadRight(3, '0')[..3];
        return new TimeSpan(0, int.Parse(h), int.Parse(m), int.Parse(s), int.Parse(paddedMs));
    }

    private static TimeSpan ShiftClamped(TimeSpan time, int offsetMilliseconds)
    {
        var shifted = time.Add(TimeSpan.FromMilliseconds(offsetMilliseconds));
        return shifted < TimeSpan.Zero ? TimeSpan.Zero : shifted;
    }

    private static string FormatVttTime(TimeSpan ts) =>
        $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds:000}";

    private static string FormatSrtTime(TimeSpan ts) =>
        $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00},{ts.Milliseconds:000}";
}
