using MovieInfo.Core.Models;
using MovieInfo.Core.Utilities;
using MovieInfo.Infrastructure.External;
using MovieInfo.Infrastructure.Services;
using Xunit;

namespace MovieInfo.Tests;

public class MediaAndMuxerTests
{
    [Fact]
    public void FfmpegMediaInspector_ParsesStreamsAndCoverAttachment()
    {
        var json = """
        {
          "format": { "duration": "7200.5" },
          "streams": [
            {
              "index": 0, "codec_type": "video", "codec_name": "hevc", "profile": "Main 10",
              "width": 1920, "height": 1080, "avg_frame_rate": "24000/1001", "pix_fmt": "yuv420p10le",
              "disposition": { "default": 1, "attached_pic": 0 }
            },
            {
              "index": 1, "codec_type": "audio", "codec_name": "eac3", "channels": 6, "channel_layout": "5.1(side)",
              "disposition": { "default": 1 }, "tags": { "language": "eng", "title": "English 5.1" }
            },
            {
              "index": 2, "codec_type": "subtitle", "codec_name": "subrip",
              "disposition": { "default": 1, "forced": 0 }, "tags": { "language": "fre", "title": "French" }
            },
            {
              "index": 3, "codec_type": "attachment", "codec_name": "mjpeg",
              "tags": { "filename": "cover.jpg", "mimetype": "image/jpeg" }
            }
          ]
        }
        """;

        var result = FfmpegMediaInspector.ParseFfprobeJson(json);

        Assert.True(result.Success);
        Assert.Equal(7200.5, result.DurationSeconds);
        Assert.Single(result.VideoStreams);
        Assert.Equal("hevc", result.VideoStreams[0].Codec);
        Assert.Single(result.AudioStreams);
        Assert.Equal("en", result.AudioStreams[0].LanguageCode);
        Assert.Single(result.SubtitleStreams);
        Assert.Equal("fr", result.SubtitleStreams[0].LanguageCode);
        Assert.NotNull(result.CoverAttachment);
        Assert.Equal(3, result.CoverAttachment!.StreamIndex);
    }

    [Fact]
    public void FfmpegMediaInspector_ParsesFastMkvMergeJsonWithAttachmentId()
    {
        var json = """
        {
          "container": { "properties": { "duration": 8100000000000 } },
          "tracks": [
            {
              "id": 0, "type": "video", "codec": "MPEG-4p10/AVC/H.264",
              "properties": { "pixel_dimensions": "1920x1080", "default_duration": 41708333, "default_track": true }
            },
            {
              "id": 1, "type": "audio", "codec": "E-AC-3",
              "properties": { "language": "fre", "audio_channels": 6, "default_track": true }
            },
            {
              "id": 2, "type": "subtitles", "codec": "SubRip/SRT",
              "properties": { "language": "ara", "default_track": false, "forced_track": false, "track_name": "Arabic" }
            }
          ],
          "attachments": [
            { "id": 1, "file_name": "cover.jpg", "content_type": "image/jpeg" }
          ]
        }
        """;

        var result = FfmpegMediaInspector.ParseMkvMergeJson(json);

        Assert.True(result.Success);
        Assert.Equal(8100.0, result.DurationSeconds);
        Assert.Single(result.VideoStreams);
        Assert.Equal("h264", result.VideoStreams[0].Codec);
        Assert.Equal(1920, result.VideoStreams[0].Width);
        Assert.Single(result.AudioStreams);
        Assert.Equal("fr", result.AudioStreams[0].LanguageCode);
        Assert.Equal("eac3", result.AudioStreams[0].Codec);
        Assert.Single(result.SubtitleStreams);
        Assert.Equal("ar", result.SubtitleStreams[0].LanguageCode);
        Assert.NotNull(result.CoverAttachment);
        Assert.Equal(1, result.CoverAttachment!.MkvAttachmentId);
    }

    [Fact]
    public void FfmpegPreviewBuilder_BuildsNvidiaNvencAndCpuArguments()
    {
        var nvencH264 = FfmpegPreviewBuilder.BuildArguments("/movies/Dune.mkv", 1230, PreviewHardwareAccel.NvidiaNvenc, "p1", "h264");
        Assert.Contains("-hwaccel", nvencH264);
        Assert.Contains("cuda", nvencH264);
        Assert.Contains("-ss", nvencH264);
        Assert.Contains("1230", nvencH264);
        Assert.Contains("h264_nvenc", nvencH264);
        Assert.Contains("-sn", nvencH264);
        Assert.Contains("-flush_packets", nvencH264);

        var nvencHevc = FfmpegPreviewBuilder.BuildArguments("/movies/WorldWarZ.mkv", 3372, PreviewHardwareAccel.NvidiaNvenc, "p1", "hevc", audioTrackIndex: 1);
        Assert.DoesNotContain("-hwaccel", nvencHevc);
        Assert.Contains("-skip_loop_filter", nvencHevc);
        Assert.Contains("h264_nvenc", nvencHevc);
        Assert.Contains("0:a:1?", nvencHevc);

        var cpuArgs = FfmpegPreviewBuilder.BuildArguments("/movies/Dune.mkv", 0, PreviewHardwareAccel.Cpu);
        Assert.Contains("libx264", cpuArgs);
        Assert.Contains("0:a:0?", cpuArgs);
        Assert.DoesNotContain("-ss", cpuArgs);
    }

    [Fact]
    public void MkvMergeMuxer_BuildsStreamCopyArgumentsWithCoverAndLanguageTags()
    {
        var request = new MkvMuxRequest(
            MovieId: 1,
            SourceMediaPath: "/movies/Dune/Dune.mkv",
            CoverImagePath: "/data/posters/movie_1_tmdb.jpg",
            KeepEmbeddedSubtitleStreamIndices: [2],
            ExternalSubtitles:
            [
                new MkvMuxSubtitleInput(false, null, "/movies/Dune/Dune.ar.srt", "ar", "Arabic", IsDefault: true, IsForced: false)
            ],
            DefaultSubtitleLanguageCode: "ar",
            KeepOriginalBackup: false,
            DeleteLooseSrtAfterMux: true);

        var args = MkvMergeMuxer.BuildArguments(request, "/movies/Dune/Dune.mkv.tmp", "/data/posters/movie_1_tmdb.jpg");

        Assert.Contains("-o", args);
        Assert.Contains("/movies/Dune/Dune.mkv.tmp", args);
        Assert.Contains("--no-attachments", args);
        Assert.Contains("--subtitle-tracks", args);
        Assert.Contains("2", args);
        Assert.Contains("0:ara", args);
        Assert.Contains("0:yes", args);
        Assert.Contains("cover.jpg", args);
        Assert.Contains("image/jpeg", args);
    }

    [Fact]
    public async Task OpenSubtitlesHasher_ComputesDeterministic16CharHexHash()
    {
        var buffer = new byte[200_000];
        for (var i = 0; i < buffer.Length; i++) buffer[i] = (byte)(i % 251);

        using var ms = new MemoryStream(buffer);
        var hash1 = await OpenSubtitlesHasher.ComputeHashAsync(ms);
        var hash2 = await OpenSubtitlesHasher.ComputeHashAsync(ms);

        Assert.NotNull(hash1);
        Assert.Equal(16, hash1!.Length);
        Assert.Equal(hash1, hash2);
    }

    [Fact]
    public void DiscoverCompanionSrtFiles_FindsSameFolderAndSubsSubfolder()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"movieinfo_test_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            var subsDir = Path.Combine(tempDir, "Subs");
            Directory.CreateDirectory(subsDir);

            var moviePath = Path.Combine(tempDir, "Arrival.2016.mkv");
            var srtRoot = Path.Combine(tempDir, "Arrival.2016.en.srt");
            var srtSub = Path.Combine(subsDir, "3_Arabic.srt");

            File.WriteAllText(moviePath, "video");
            File.WriteAllText(srtRoot, "sub1");
            File.WriteAllText(srtSub, "sub2");

            var found = LibraryScannerService.DiscoverCompanionSrtFiles(moviePath);

            Assert.Equal(2, found.Count);
            Assert.Contains(srtRoot, found);
            Assert.Contains(srtSub, found);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
