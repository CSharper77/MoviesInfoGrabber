using System.Text;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Utilities;
using Ude;

namespace MovieInfo.Infrastructure.Services;

public class SubtitleEncodingService : ISubtitleEncodingConverter
{
    static SubtitleEncodingService()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public (string Utf8Content, string DetectedEncoding) ConvertToUtf8(byte[] rawBytes, string? languageHint = null)
    {
        if (rawBytes.Length == 0)
            return (string.Empty, "utf-8");

        // 1. Check explicit BOMs
        if (rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF)
        {
            return (Encoding.UTF8.GetString(rawBytes, 3, rawBytes.Length - 3), "utf-8-bom");
        }

        if (rawBytes.Length >= 2 && rawBytes[0] == 0xFF && rawBytes[1] == 0xFE)
        {
            return (Encoding.Unicode.GetString(rawBytes, 2, rawBytes.Length - 2), "utf-16le");
        }

        if (rawBytes.Length >= 2 && rawBytes[0] == 0xFE && rawBytes[1] == 0xFF)
        {
            return (Encoding.BigEndianUnicode.GetString(rawBytes, 2, rawBytes.Length - 2), "utf-16be");
        }

        // 2. Test strict UTF-8 validity (no invalid byte sequences)
        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        try
        {
            var decoded = strictUtf8.GetString(rawBytes);
            return (decoded, "utf-8");
        }
        catch (DecoderFallbackException)
        {
            // Not valid UTF-8; proceed to charset detection
        }

        // 3. Statistical charset detection via Ude (Mozilla Universal Charset Detector)
        var detector = new CharsetDetector();
        detector.Feed(rawBytes, 0, rawBytes.Length);
        detector.DataEnd();

        var normalizedHint = LanguageCodes.NormalizeToIso1(languageHint);
        string? detectedName = detector.Confidence >= 0.65f ? detector.Charset : null;

        // If Arabic subtitle failed UTF-8 and detector is unsure or guessed Cyrillic/Latin, prefer Windows-1256
        if (normalizedHint == "ar" && (string.IsNullOrWhiteSpace(detectedName) || detector.Confidence < 0.85f))
        {
            detectedName = "windows-1256";
        }

        if (!string.IsNullOrWhiteSpace(detectedName))
        {
            try
            {
                var enc = Encoding.GetEncoding(detectedName);
                return (enc.GetString(rawBytes), detectedName.ToLowerInvariant());
            }
            catch
            {
                // Fall back below
            }
        }

        // 4. Language-specific legacy codepage fallback
        var fallbackCodepage = normalizedHint switch
        {
            "ar" or "fa" => "windows-1256",
            "ru" or "uk" => "windows-1251",
            "el" => "windows-1253",
            "tr" => "windows-1254",
            "he" => "windows-1255",
            "pl" or "cs" or "hu" or "ro" => "windows-1250",
            "vi" => "windows-1258",
            "th" => "windows-874",
            _ => "windows-1252"
        };

        var fallbackEncoding = Encoding.GetEncoding(fallbackCodepage);
        return (fallbackEncoding.GetString(rawBytes), fallbackCodepage);
    }

    public async Task<string> ConvertFileToUtf8InPlaceAsync(
        string filePath,
        string? languageHint = null,
        CancellationToken cancellationToken = default)
    {
        var raw = await File.ReadAllBytesAsync(filePath, cancellationToken);
        var (utf8Text, detected) = ConvertToUtf8(raw, languageHint);

        if (!string.Equals(detected, "utf-8", StringComparison.OrdinalIgnoreCase))
        {
            await File.WriteAllTextAsync(filePath, utf8Text, new UTF8Encoding(false), cancellationToken);
        }

        return detected;
    }
}
