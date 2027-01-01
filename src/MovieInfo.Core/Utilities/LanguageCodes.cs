namespace MovieInfo.Core.Utilities;

public record LanguageDefinition(string Iso1, string Iso2B, string Iso2T, string Name, string[] Aliases);

public static class LanguageCodes
{
    public static readonly IReadOnlyList<LanguageDefinition> All =
    [
        new("en", "eng", "eng", "English", ["en", "eng", "english", "en-us", "en-gb"]),
        new("fr", "fre", "fra", "French", ["fr", "fre", "fra", "french", "français", "francais", "vff", "vfq"]),
        new("ar", "ara", "ara", "Arabic", ["ar", "ara", "arabic", "عربي", "العربية"]),
        new("es", "spa", "spa", "Spanish", ["es", "spa", "spanish", "español", "espanol", "esp", "lat"]),
        new("de", "ger", "deu", "German", ["de", "ger", "deu", "german", "deutsch"]),
        new("it", "ita", "ita", "Italian", ["it", "ita", "italian", "italiano"]),
        new("pt", "por", "por", "Portuguese", ["pt", "por", "portuguese", "pt-br", "pt-pt", "pob", "pb"]),
        new("ru", "rus", "rus", "Russian", ["ru", "rus", "russian"]),
        new("ja", "jpn", "jpn", "Japanese", ["ja", "jpn", "japanese", "jp"]),
        new("ko", "kor", "kor", "Korean", ["ko", "kor", "korean", "kr"]),
        new("zh", "chi", "zho", "Chinese", ["zh", "chi", "zho", "chinese", "chs", "cht", "zh-cn", "zh-tw"]),
        new("nl", "dut", "nld", "Dutch", ["nl", "dut", "nld", "dutch", "nederlands"]),
        new("tr", "tur", "tur", "Turkish", ["tr", "tur", "turkish", "türkçe"]),
        new("pl", "pol", "pol", "Polish", ["pl", "pol", "polish", "polski"]),
        new("sv", "swe", "swe", "Swedish", ["sv", "swe", "swedish", "svenska"]),
        new("no", "nor", "nor", "Norwegian", ["no", "nor", "nob", "nno", "norwegian"]),
        new("da", "dan", "dan", "Danish", ["da", "dan", "danish", "dansk"]),
        new("fi", "fin", "fin", "Finnish", ["fi", "fin", "finnish", "suomi"]),
        new("hi", "hin", "hin", "Hindi", ["hi", "hin", "hindi"]),
        new("el", "gre", "ell", "Greek", ["el", "gre", "ell", "greek"]),
        new("he", "heb", "heb", "Hebrew", ["he", "heb", "hebrew"]),
        new("ro", "rum", "ron", "Romanian", ["ro", "rum", "ron", "romanian"]),
        new("cs", "cze", "ces", "Czech", ["cs", "cze", "ces", "czech"]),
        new("hu", "hun", "hun", "Hungarian", ["hu", "hun", "hungarian"]),
        new("fa", "per", "fas", "Persian", ["fa", "per", "fas", "persian", "farsi"]),
        new("uk", "ukr", "ukr", "Ukrainian", ["uk", "ukr", "ukrainian"]),
        new("vi", "vie", "vie", "Vietnamese", ["vi", "vie", "vietnamese"]),
        new("th", "tha", "tha", "Thai", ["th", "tha", "thai"]),
        new("id", "ind", "ind", "Indonesian", ["id", "ind", "indonesian"])
    ];

    private static readonly Dictionary<string, LanguageDefinition> Lookup;

    static LanguageCodes()
    {
        Lookup = new Dictionary<string, LanguageDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var def in All)
        {
            Lookup[def.Iso1] = def;
            Lookup[def.Iso2B] = def;
            Lookup[def.Iso2T] = def;
            Lookup[def.Name] = def;
            foreach (var alias in def.Aliases)
            {
                Lookup[alias] = def;
            }
        }
    }

    public static string NormalizeToIso1(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "und";

        var cleaned = raw.Trim().ToLowerInvariant();
        if (Lookup.TryGetValue(cleaned, out var def))
            return def.Iso1;

        // Handle tags like "en-US" or "fr_CA"
        var sepIdx = cleaned.IndexOfAny(['-', '_']);
        if (sepIdx > 0)
        {
            var prefix = cleaned[..sepIdx];
            if (Lookup.TryGetValue(prefix, out def))
                return def.Iso1;
        }

        return cleaned.Length <= 3 ? cleaned : "und";
    }

    public static string ToIso2B(string? code)
    {
        var iso1 = NormalizeToIso1(code);
        return Lookup.TryGetValue(iso1, out var def) ? def.Iso2B : "und";
    }

    public static string GetDisplayName(string? code)
    {
        var iso1 = NormalizeToIso1(code);
        return Lookup.TryGetValue(iso1, out var def) ? def.Name : (iso1 == "und" ? "Unknown" : iso1.ToUpperInvariant());
    }

    public static string FormatAiTrackLabel(string? code)
    {
        var iso1 = NormalizeToIso1(code);
        return $"{iso1.ToUpperInvariant()}-AI";
    }

    public static string DetectLanguageFromSubtitleFileName(string subtitleFilePath, string? movieFileNameWithoutExt = null)
    {
        var nameWithoutExt = Path.GetFileNameWithoutExtension(subtitleFilePath);

        // Strip matching movie base name prefix if present
        var remainder = nameWithoutExt;
        if (!string.IsNullOrWhiteSpace(movieFileNameWithoutExt) &&
            nameWithoutExt.StartsWith(movieFileNameWithoutExt, StringComparison.OrdinalIgnoreCase))
        {
            remainder = nameWithoutExt[movieFileNameWithoutExt.Length..];
        }

        // Tokenize from right to left (language is usually near the end, e.g. Movie.2023.en.sdh.srt or 2_English.srt)
        var tokens = remainder
            .Split(['.', '_', '-', ' ', '(', ')', '[', ']'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var ignoreTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "sdh", "cc", "hi", "forced", "default", "synced", "fixed", "sub", "subs", "subtitle", "subtitles",
            "ai", "tinyasr", "gemini",
            "1080p", "2160p", "720p", "480p", "web", "webrip", "bluray", "bdrip", "x264", "x265", "hevc", "aac"
        };

        for (var i = tokens.Length - 1; i >= 0; i--)
        {
            var token = tokens[i];
            if (ignoreTokens.Contains(token) || int.TryParse(token, out _))
                continue;

            if (Lookup.TryGetValue(token, out var def))
                return def.Iso1;
        }

        // Also check all tokens of the full filename if remainder didn't match (e.g. Subs/English.srt)
        var allTokens = nameWithoutExt
            .Split(['.', '_', '-', ' ', '(', ')', '[', ']'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        for (var i = allTokens.Length - 1; i >= 0; i--)
        {
            var token = allTokens[i];
            if (ignoreTokens.Contains(token) || int.TryParse(token, out _))
                continue;

            if (Lookup.TryGetValue(token, out var def))
                return def.Iso1;
        }

        return "und";
    }
}
