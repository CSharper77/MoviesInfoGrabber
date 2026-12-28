using MovieInfo.Core.Utilities;
using Xunit;

namespace MovieInfo.Tests;

public class MovieFilenameParserTests
{
    [Theory]
    [InlineData(@"/movies/Inception.2010.1080p.BluRay.x265-RARBG.mkv", "Inception", 2010)]
    [InlineData(@"/movies/Blade.Runner.2049.2017.2160p.UHD.REMUX.mkv", "Blade Runner 2049", 2017)]
    [InlineData(@"/movies/The.Dark.Knight.(2008).WEB-DL.mp4", "The Dark Knight", 2008)]
    [InlineData(@"/movies/The Matrix (1999)/movie.mkv", "The Matrix", 1999)]
    [InlineData(@"/movies/Interstellar (2014)/title_t00.mkv", "Interstellar", 2014)]
    [InlineData(@"/movies/Dune.Part.Two.2024/00001.mkv", "Dune Part Two", 2024)]
    public void Parse_ExtractsTitleAndYearWithFolderFallback(string path, string expectedTitle, int? expectedYear)
    {
        var parsed = MovieFilenameParser.Parse(path);

        Assert.Equal(expectedTitle, parsed.Title);
        Assert.Equal(expectedYear, parsed.Year);
    }
}
