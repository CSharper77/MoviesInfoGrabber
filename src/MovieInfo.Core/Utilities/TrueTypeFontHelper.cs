using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace MovieInfo.Core.Utilities;

public record GoogleFontFaceUrl(string Url, int Weight, bool Italic);

public static partial class TrueTypeFontHelper
{
    [GeneratedRegex(@"@font-face\s*\{(?<body>[^}]+)\}", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex FontFaceBlockRegex();

    [GeneratedRegex(@"font-weight\s*:\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex FontWeightRegex();

    [GeneratedRegex(@"font-style\s*:\s*(italic|normal)", RegexOptions.IgnoreCase)]
    private static partial Regex FontStyleRegex();

    [GeneratedRegex(@"url\(\s*['""]?(https?://[^'""\)\s]+\.(?:ttf|otf)(?:\?[^'""\)\s]*)?)['""]?\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex FontUrlRegex();

    /// <summary>
    /// Parses Google Fonts CSS2 response (requested with a TTF-serving User-Agent) into direct TTF/OTF URLs.
    /// </summary>
    public static List<GoogleFontFaceUrl> ParseGoogleCssFontUrls(string css)
    {
        var results = new List<GoogleFontFaceUrl>();
        if (string.IsNullOrWhiteSpace(css))
            return results;

        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match block in FontFaceBlockRegex().Matches(css))
        {
            var body = block.Groups["body"].Value;
            var urlMatch = FontUrlRegex().Match(body);
            if (!urlMatch.Success)
                continue;

            var url = urlMatch.Groups[1].Value.Trim();
            if (!seenUrls.Add(url))
                continue;

            var weight = 400;
            var weightMatch = FontWeightRegex().Match(body);
            if (weightMatch.Success && int.TryParse(weightMatch.Groups[1].Value, out var parsedWeight))
                weight = parsedWeight;

            var italic = false;
            var styleMatch = FontStyleRegex().Match(body);
            if (styleMatch.Success && string.Equals(styleMatch.Groups[1].Value, "italic", StringComparison.OrdinalIgnoreCase))
                italic = true;

            results.Add(new GoogleFontFaceUrl(url, weight, italic));
        }

        return results;
    }

    /// <summary>
    /// Reads the internal OpenType/TrueType font family name from the binary 'name' table
    /// (prefers Name ID 16 Typographic Family, falls back to Name ID 1 Font Family).
    /// This matches the exact Fontname expected by libass / fontconfig / DirectWrite.
    /// </summary>
    public static string? TryReadFontFamilyName(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12)
            return null;

        var numTables = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(4, 2));
        if (numTables == 0 || data.Length < 12 + numTables * 16)
            return null;

        uint nameTableOffset = 0;
        uint nameTableLength = 0;

        for (var i = 0; i < numTables; i++)
        {
            var entryOffset = 12 + i * 16;
            // Tag "name" = 0x6E 0x61 0x6D 0x65
            if (data[entryOffset] == (byte)'n' &&
                data[entryOffset + 1] == (byte)'a' &&
                data[entryOffset + 2] == (byte)'m' &&
                data[entryOffset + 3] == (byte)'e')
            {
                nameTableOffset = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(entryOffset + 8, 4));
                nameTableLength = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(entryOffset + 12, 4));
                break;
            }
        }

        if (nameTableOffset == 0 || nameTableLength < 6 || nameTableOffset + nameTableLength > (uint)data.Length)
            return null;

        var nt = data.Slice((int)nameTableOffset, (int)nameTableLength);
        var count = BinaryPrimitives.ReadUInt16BigEndian(nt.Slice(2, 2));
        var stringOffset = BinaryPrimitives.ReadUInt16BigEndian(nt.Slice(4, 2));
        if (6 + count * 12 > nt.Length)
            return null;

        string? preferredWin = null; // Name ID 16, Platform 3
        string? familyWin = null;    // Name ID 1, Platform 3
        string? preferredMac = null; // Name ID 16, Platform 1
        string? familyMac = null;    // Name ID 1, Platform 1

        for (var i = 0; i < count; i++)
        {
            var recOffset = 6 + i * 12;
            var platformId = BinaryPrimitives.ReadUInt16BigEndian(nt.Slice(recOffset, 2));
            var languageId = BinaryPrimitives.ReadUInt16BigEndian(nt.Slice(recOffset + 4, 2));
            var nameId = BinaryPrimitives.ReadUInt16BigEndian(nt.Slice(recOffset + 6, 2));
            var length = BinaryPrimitives.ReadUInt16BigEndian(nt.Slice(recOffset + 8, 2));
            var offset = BinaryPrimitives.ReadUInt16BigEndian(nt.Slice(recOffset + 10, 2));

            if (nameId is not (1 or 16))
                continue;

            var strStart = stringOffset + offset;
            if (length == 0 || strStart + length > nt.Length)
                continue;

            var strBytes = nt.Slice(strStart, length);

            if (platformId == 3) // Windows Unicode UTF-16BE
            {
                var decoded = Encoding.BigEndianUnicode.GetString(strBytes).Trim('\0', ' ');
                if (string.IsNullOrWhiteSpace(decoded)) continue;

                // Prefer English-US (0x0409) when multiple languages exist
                if (nameId == 16 && (preferredWin is null || languageId == 0x0409))
                    preferredWin = decoded;
                else if (nameId == 1 && (familyWin is null || languageId == 0x0409))
                    familyWin = decoded;
            }
            else if (platformId == 1) // Macintosh Roman
            {
                var decoded = Encoding.Latin1.GetString(strBytes).Trim('\0', ' ');
                if (string.IsNullOrWhiteSpace(decoded)) continue;

                if (nameId == 16 && (preferredMac is null || languageId == 0))
                    preferredMac = decoded;
                else if (nameId == 1 && (familyMac is null || languageId == 0))
                    familyMac = decoded;
            }
        }

        return preferredWin ?? familyWin ?? preferredMac ?? familyMac;
    }

    public static string? TryReadFontFamilyNameFromFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return null;
            var bytes = File.ReadAllBytes(filePath);
            return TryReadFontFamilyName(bytes);
        }
        catch
        {
            return null;
        }
    }
}
