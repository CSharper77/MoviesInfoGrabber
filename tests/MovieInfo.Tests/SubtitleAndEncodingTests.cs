using System.Text;
using MovieInfo.Core.Utilities;
using MovieInfo.Infrastructure.Services;
using Xunit;

namespace MovieInfo.Tests;

public class SubtitleAndEncodingTests
{
    static SubtitleAndEncodingTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [Fact]
    public void SrtToVtt_ConvertsTimestampsAndAppliesOffset()
    {
        var srt = """
                  1
                  00:00:01,500 --> 00:00:04,250
                  Hello world!

                  2
                  00:01:10,000 --> 00:01:12,500
                  Second line.
                  """;

        var vtt = SrtToVttConverter.ConvertToVtt(srt, offsetMilliseconds: 500);

        Assert.StartsWith("WEBVTT", vtt);
        Assert.Contains("00:00:02.000 --> 00:00:04.750", vtt);
        Assert.Contains("00:01:10.500 --> 00:01:13.000", vtt);
        Assert.Contains("Hello world!", vtt);
    }

    [Fact]
    public void SrtToVtt_HandlesFfmpegShortVttTimestampsAndDropsPastCuesOnSeek()
    {
        var ffmpegVtt = """
                        WEBVTT

                        01:10.000 --> 01:14.000
                        Early line before seek

                        29:59.000 --> 30:02.500
                        Straddling line

                        30:05.000 --> 30:08.250
                        Line after seek
                        """;

        // Seek to 30:00 (1800 seconds -> -1800000 ms shift)
        var shifted = SrtToVttConverter.ConvertToVtt(ffmpegVtt, offsetMilliseconds: -1_800_000);

        Assert.DoesNotContain("Early line before seek", shifted);
        Assert.Contains("00:00:00.000 --> 00:00:02.500", shifted);
        Assert.Contains("Straddling line", shifted);
        Assert.Contains("00:00:05.000 --> 00:00:08.250", shifted);
        Assert.Contains("Line after seek", shifted);
    }

    [Fact]
    public void SubtitleEncodingService_ConvertsWindows1256ArabicToUtf8()
    {
        var arabicText = "1\r\n00:00:01,000 --> 00:00:03,000\r\nمرحبا بكم في هذا الفيلم\r\n";
        var win1256Bytes = Encoding.GetEncoding(1256).GetBytes(arabicText);

        var service = new SubtitleEncodingService();
        var (utf8, detected) = service.ConvertToUtf8(win1256Bytes, "ar");

        Assert.Contains("مرحبا بكم في هذا الفيلم", utf8);
        Assert.Contains("1256", detected, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("en", "eng", "English")]
    [InlineData("fre", "fre", "French")]
    [InlineData("fra", "fre", "French")]
    [InlineData("ara", "ara", "Arabic")]
    [InlineData("ar", "ara", "Arabic")]
    public void LanguageCodes_NormalizesBetweenIso1AndIso2(string input, string expectedIso2B, string expectedName)
    {
        Assert.Equal(expectedIso2B, LanguageCodes.ToIso2B(input));
        Assert.Equal(expectedName, LanguageCodes.GetDisplayName(input));
    }

    [Theory]
    [InlineData("/movies/Dune/Dune.2021.en.sdh.srt", "Dune.2021", "en")]
    [InlineData("/movies/Dune/Subs/2_Arabic.srt", "Dune.2021", "ar")]
    [InlineData("/movies/Dune/Dune.2021.fre.forced.srt", "Dune.2021", "fr")]
    public void LanguageCodes_DetectsLanguageFromSubtitleFileName(string srtPath, string movieBase, string expectedIso1)
    {
        Assert.Equal(expectedIso1, LanguageCodes.DetectLanguageFromSubtitleFileName(srtPath, movieBase));
    }
}
