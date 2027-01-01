using MovieInfo.Core.Models;
using MovieInfo.Core.Utilities;

namespace MovieInfo.Infrastructure.Services;

public record TinyAsrPackMapping(
    string Iso1Code,
    string ModelLanguageCode,
    string DisplayName,
    string PackName,
    long ApproxSizeBytes);

public static class TinyAsrModelCatalog
{
    public const string HuggingFaceBaseUrl = "https://huggingface.co/TelegramMessenger/TinyASR/resolve/main/models";
    public const string SileroVadFileName = "silero_vad.onnx.gz";
    public const long SileroVadApproxBytes = 1_936_861;

    public static readonly IReadOnlyList<TinyAsrPackMapping> SupportedLanguages =
    [
        new("en", "en", "English", "en-es-it-pt", 32_201_841),
        new("fr", "fr", "French", "fr-de", 32_274_593),
        new("ar", "ar", "Arabic", "ar", 31_288_180),
        new("es", "es", "Spanish", "en-es-it-pt", 32_201_841),
        new("de", "de", "German", "fr-de", 32_274_593),
        new("it", "it", "Italian", "en-es-it-pt", 32_201_841),
        new("pt", "pt", "Portuguese", "en-es-it-pt", 32_201_841),
        new("ru", "ru", "Russian", "en-ru-uk", 33_400_935),
        new("uk", "uk", "Ukrainian", "en-ru-uk", 33_400_935),
        new("ja", "ja", "Japanese", "ja", 38_764_152),
        new("ko", "ko", "Korean", "ko", 37_771_646),
        new("zh", "zh-Hans", "Chinese (Mandarin)", "zh", 37_248_428),
        new("nl", "nl", "Dutch", "nl-sv-no-da-is-af", 38_278_216),
        new("tr", "tr", "Turkish", "tr-az", 31_313_496),
        new("pl", "pl", "Polish", "pl-cs-sk", 31_813_763),
        new("sv", "sv", "Swedish", "nl-sv-no-da-is-af", 38_278_216),
        new("no", "no-Bokmål", "Norwegian", "nl-sv-no-da-is-af", 38_278_216),
        new("da", "da", "Danish", "nl-sv-no-da-is-af", 38_278_216),
        new("fi", "fi", "Finnish", "hu-fi-et", 37_774_766),
        new("hi", "hi", "Hindi", "hi-mr-ur", 31_845_582),
        new("el", "el", "Greek", "el", 35_845_004),
        new("he", "he", "Hebrew", "he", 37_799_563),
        new("ro", "ro", "Romanian", "ro-sq", 36_809_390),
        new("cs", "cs", "Czech", "pl-cs-sk", 31_813_763),
        new("hu", "hu", "Hungarian", "hu-fi-et", 37_774_766),
        new("fa", "fa", "Persian (Farsi)", "fa", 35_815_690),
        new("vi", "vi", "Vietnamese", "vi", 36_794_068),
        new("th", "th", "Thai", "th-lo", 36_804_870),
        new("id", "id", "Indonesian", "id-ms", 31_307_736),
        new("ur", "ur", "Urdu", "hi-mr-ur", 31_845_582),
        new("bg", "bg", "Bulgarian", "bg-sr-hr-bs-sl-mk", 36_792_910),
        new("sr", "sr", "Serbian", "bg-sr-hr-bs-sl-mk", 36_792_910),
        new("hr", "hr", "Croatian", "bg-sr-hr-bs-sl-mk", 36_792_910),
        new("sk", "sk", "Slovak", "pl-cs-sk", 31_813_763),
        new("bn", "bn", "Bengali", "bn", 35_834_382),
        new("ms", "ms", "Malay", "id-ms", 31_307_736),
        new("sq", "sq", "Albanian", "ro-sq", 36_809_390)
    ];

    private static readonly Dictionary<string, TinyAsrPackMapping> ByIso1 =
        SupportedLanguages.ToDictionary(x => x.Iso1Code, StringComparer.OrdinalIgnoreCase);

    public static TinyAsrPackMapping? ResolveForLanguage(string? languageCode, string? modelsDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
            return null;

        var iso1 = LanguageCodes.NormalizeToIso1(languageCode);
        if (!ByIso1.TryGetValue(iso1, out var mapping))
            return null;

        // Reuse an already-cached English-capable pack if present on disk (e.g. en-ru-uk.tzf.gz)
        if (iso1 == "en" && !string.IsNullOrWhiteSpace(modelsDirectory))
        {
            var preferredPath = Path.Combine(modelsDirectory, GetPackFileName(mapping.PackName));
            if (!File.Exists(preferredPath))
            {
                foreach (var altPack in new[] { "en-ru-uk", "en-fa", "en-km" })
                {
                    if (File.Exists(Path.Combine(modelsDirectory, GetPackFileName(altPack))))
                    {
                        return mapping with { PackName = altPack };
                    }
                }
            }
        }

        return mapping;
    }

    public static string GetPackFileName(string packName) =>
        packName.EndsWith(".tzf.gz", StringComparison.OrdinalIgnoreCase) ? packName : $"{packName}.tzf.gz";

    public static string GetDownloadUrl(string fileName) => $"{HuggingFaceBaseUrl}/{fileName}";

    public static IReadOnlyList<TinyAsrLanguageOption> GetLanguageOptions(string modelsDirectory)
    {
        return SupportedLanguages
            .Select(m =>
            {
                var resolved = ResolveForLanguage(m.Iso1Code, modelsDirectory) ?? m;
                var packPath = Path.Combine(modelsDirectory, GetPackFileName(resolved.PackName));
                return new TinyAsrLanguageOption(
                    resolved.Iso1Code,
                    resolved.ModelLanguageCode,
                    resolved.DisplayName,
                    resolved.PackName,
                    resolved.ApproxSizeBytes,
                    File.Exists(packPath));
            })
            .ToList();
    }
}
