using System.Text.RegularExpressions;

namespace MovieInfo.Core.Utilities;

public record ParsedMovieTitle(string Title, int? Year);

public static partial class MovieFilenameParser
{
    private static readonly HashSet<string> GenericFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "movie", "video", "film", "main", "feature", "bdmv", "index", "disc", "disc1", "disc2",
        "title", "title00", "title01", "title_t00", "title_t01", "vts_01_1", "output", "encode", "final"
    };

    private static readonly HashSet<string> GenericFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "movies", "films", "media", "videos", "downloads", "incoming", "library", "hd", "4k", "1080p", "bdmv", "stream"
    };

    [GeneratedRegex(@"(?<=^|[\s._\-\(\[])(?<year>(?:19|20)\d{2})(?=$|[\s._\-\)\]])")]
    private static partial Regex YearRegex();

    [GeneratedRegex(@"(?i)\b(2160p|1080p|720p|480p|4k|uhd|hdr|hdr10|hdr10\+|dv|dolby[\s._-]?vision|bluray|blu[\s._-]?ray|bdrip|brrip|web[\s._-]?dl|webrip|web|hdtv|dvdrip|remux|x264|x265|h[\s._-]?264|h[\s._-]?265|hevc|av1|xvid|divx|10bit|8bit|aac|ac3|eac3|ddp5[\s._-]?1|dd5[\s._-]?1|dts|dts[\s._-]?hd|truehd|atmos|flac|mp3|multi|dual|proper|repack|extended|unrated|directors[\s._-]?cut|theatrical|imax|yts|yify|rarbg|sparks|geckos|fgt|evo|ntb|framestor)\b.*$")]
    private static partial Regex ReleaseJunkRegex();

    [GeneratedRegex(@"[\[\(\{][^\]\)\}]*[\]\)\}]")]
    private static partial Regex BracketedGroupRegex();

    [GeneratedRegex(@"[\s._\-]+")]
    private static partial Regex SeparatorRegex();

    public static ParsedMovieTitle Parse(string filePath)
    {
        var fileNameNoExt = Path.GetFileNameWithoutExtension(filePath);
        var parentDir = Path.GetFileName(Path.GetDirectoryName(filePath) ?? string.Empty);

        var fromFile = ParseSingleName(fileNameNoExt);
        var fileLooksMessy = IsMessyOrGeneric(fileNameNoExt, fromFile);

        if (!string.IsNullOrWhiteSpace(parentDir) && !GenericFolderNames.Contains(parentDir))
        {
            var fromFolder = ParseSingleName(parentDir);

            // Prefer folder name if filename is messy/generic, or if folder has year and filename doesn't
            if (fileLooksMessy && !string.IsNullOrWhiteSpace(fromFolder.Title))
            {
                return new ParsedMovieTitle(fromFolder.Title, fromFolder.Year ?? fromFile.Year);
            }

            if (fromFile.Year is null && fromFolder.Year is not null && !string.IsNullOrWhiteSpace(fromFolder.Title))
            {
                return fromFolder;
            }
        }

        if (!string.IsNullOrWhiteSpace(fromFile.Title))
            return fromFile;

        return new ParsedMovieTitle(CleanSeparators(fileNameNoExt), fromFile.Year);
    }

    private static bool IsMessyOrGeneric(string rawName, ParsedMovieTitle parsed)
    {
        var lower = rawName.Trim().ToLowerInvariant();
        if (GenericFileNames.Contains(lower))
            return true;

        if (parsed.Title.Length < 2)
            return true;

        // Pure digits or random hex/hash-like names (e.g., "00001", "a8f92c1b0e", "t00")
        if (Regex.IsMatch(parsed.Title, @"^(?:[0-9]+|t\d{2,3}|vts[\s_]\d+.*|[a-f0-9]{8,})$", RegexOptions.IgnoreCase))
            return true;

        return false;
    }

    private static ParsedMovieTitle ParseSingleName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new ParsedMovieTitle(string.Empty, null);

        int? year = null;
        var working = raw.Trim();

        // Find the last valid release year (avoids confusing "2001 A Space Odyssey" or "Blade Runner 2049")
        var matches = YearRegex().Matches(working);
        Match? chosenYearMatch = null;
        var maxYear = DateTime.UtcNow.Year + 2;

        for (var i = matches.Count - 1; i >= 0; i--)
        {
            var m = matches[i];
            if (int.TryParse(m.Groups["year"].Value, out var candidateYear) &&
                candidateYear >= 1900 && candidateYear <= maxYear)
            {
                // If it's at index 0 and there are more characters, skip unless it's the only match and followed by junk
                if (m.Index == 0 && matches.Count > 1)
                    continue;

                chosenYearMatch = m;
                year = candidateYear;
                break;
            }
        }

        if (chosenYearMatch is not null && chosenYearMatch.Index > 0)
        {
            working = working[..chosenYearMatch.Index];
        }
        else
        {
            working = ReleaseJunkRegex().Replace(working, string.Empty);
        }

        working = BracketedGroupRegex().Replace(working, " ");
        working = ReleaseJunkRegex().Replace(working, string.Empty);
        working = CleanSeparators(working);

        return new ParsedMovieTitle(working, year);
    }

    private static string CleanSeparators(string input)
    {
        var cleaned = SeparatorRegex().Replace(input, " ").Trim();
        return cleaned.Trim('-', '_', '.', ' ', '(', '[', '{', ')', ']', '}');
    }
}
