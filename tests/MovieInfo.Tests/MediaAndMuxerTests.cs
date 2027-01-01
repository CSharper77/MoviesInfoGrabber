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
    public void MkvMergeMuxer_DetectsInPlacePropEditEligibilityAndBuildsArguments()
    {
        var inspection = new MediaInspectionResult(
            Success: true,
            Error: null,
            DurationSeconds: 7200,
            VideoStreams: [new InspectedVideoStream(0, "h264", null, 1920, 1080, "24 fps", "yuv420p", null, true)],
            AudioStreams: [new InspectedAudioStream(1, "aac", "en", 2, "stereo", null, true)],
            SubtitleStreams:
            [
                new InspectedSubtitleStream(2, 0, "subrip", "en", "English", true, false),
                new InspectedSubtitleStream(3, 1, "subrip", "ar", "Arabic", false, false)
            ],
            CoverAttachment: new InspectedAttachmentStream(4, "old_poster.png", "image/png", MkvAttachmentId: 1));

        // Poster-only + flag change on existing MKV -> eligible for instant mkvpropedit
        var fastReq = new MkvMuxRequest(
            MovieId: 1,
            SourceMediaPath: "/movies/Dune.mkv",
            CoverImagePath: "/data/posters/movie_1.jpg",
            KeepEmbeddedSubtitleStreamIndices: [2, 3],
            ExternalSubtitles: [],
            DefaultSubtitleLanguageCode: "ar",
            KeepOriginalBackup: false,
            DeleteLooseSrtAfterMux: true,
            EmbeddedSubtitles:
            [
                new MkvMuxSubtitleInput(true, 2, null, "en", "English", IsDefault: false, IsForced: false),
                new MkvMuxSubtitleInput(true, 3, null, "ar", "Arabic", IsDefault: true, IsForced: false)
            ]);

        Assert.True(MkvMergeMuxer.CanUseInPlacePropEdit(fastReq, inspection));

        var propArgs = MkvMergeMuxer.BuildMkvPropEditArguments(
            "/movies/Dune.mkv",
            "/data/posters/movie_1.jpg",
            existingCoverAttachmentId: 1,
            inspection,
            fastReq);

        Assert.Equal("/movies/Dune.mkv", propArgs[0]);
        Assert.Contains("--delete-attachment", propArgs);
        Assert.Contains("1", propArgs);
        Assert.Contains("--add-attachment", propArgs);
        Assert.Contains("cover.jpg", propArgs);
        Assert.Contains("track:s1", propArgs);
        Assert.Contains("flag-default=0", propArgs);
        Assert.Contains("track:s2", propArgs);
        Assert.Contains("flag-default=1", propArgs);

        // Adding an external .srt -> NOT eligible (must use full mkvmerge)
        var withExternal = fastReq with
        {
            ExternalSubtitles = [new MkvMuxSubtitleInput(false, null, "/movies/Dune.fr.srt", "fr", "French", false, false)]
        };
        Assert.False(MkvMergeMuxer.CanUseInPlacePropEdit(withExternal, inspection));

        // Removing an embedded subtitle -> NOT eligible
        var removedSub = fastReq with { KeepEmbeddedSubtitleStreamIndices = [2] };
        Assert.False(MkvMergeMuxer.CanUseInPlacePropEdit(removedSub, inspection));

        // Non-MKV container -> NOT eligible
        var mp4Req = fastReq with { SourceMediaPath = "/movies/Dune.mp4" };
        Assert.False(MkvMergeMuxer.CanUseInPlacePropEdit(mp4Req, inspection));
    }

    [Fact]
    public void MkvMergeMuxer_RemoveEmbeddedSubtitle_KeepsRemainingOrStripsAllWithoutExternalSubs()
    {
        // Case 1: Delete embedded #6 while keeping embedded #3 and #5
        var keepSomeReq = new MkvMuxRequest(
            MovieId: 1,
            SourceMediaPath: "/movies/Movie.mkv",
            CoverImagePath: null,
            KeepEmbeddedSubtitleStreamIndices: [3, 5],
            ExternalSubtitles: [],
            DefaultSubtitleLanguageCode: "en",
            KeepOriginalBackup: false,
            DeleteLooseSrtAfterMux: false,
            EmbeddedSubtitles:
            [
                new MkvMuxSubtitleInput(true, 3, null, "fr", "VFQ", IsDefault: true, IsForced: false),
                new MkvMuxSubtitleInput(true, 5, null, "en", "English", IsDefault: false, IsForced: false)
            ]);

        var argsSome = MkvMergeMuxer.BuildArguments(keepSomeReq, "/movies/Movie.mkv.tmp", null);
        Assert.Contains("--subtitle-tracks", argsSome);
        Assert.Contains("3,5", argsSome);
        Assert.DoesNotContain("--no-subtitles", argsSome);
        Assert.DoesNotContain("--no-attachments", argsSome);

        // Case 2: Delete the last remaining embedded subtitle track -> passes --no-subtitles
        var removeLastReq = keepSomeReq with
        {
            KeepEmbeddedSubtitleStreamIndices = [],
            EmbeddedSubtitles = []
        };

        var argsNone = MkvMergeMuxer.BuildArguments(removeLastReq, "/movies/Movie.mkv.tmp", null);
        Assert.Contains("--no-subtitles", argsNone);
        Assert.DoesNotContain("--subtitle-tracks", argsNone);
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

    [Fact]
    public void VideoTranscoderService_BuildsNvencArgumentsWithFreshCoverAndMetadata()
    {
        var h264Req = new VideoTranscodeRequest(
            MovieId: 7,
            SourceMediaPath: "/movies/Dune.mkv",
            SourceVideoCodec: "h264",
            DurationSeconds: 7200,
            OriginalFileSizeBytes: 12_000_000_000,
            TargetResolution: TranscodeResolution.P1080,
            VideoCodec: TranscodeVideoCodec.H264Nvenc,
            RateControlMode: TranscodeRateControlMode.ConstantQuality,
            QualityValue: 22,
            TargetBitrateKbps: 4500,
            Preset: "medium",
            AudioMode: TranscodeAudioMode.CopyOriginal,
            ReplaceOriginal: true,
            KeepOriginalBackup: false,
            EmbedPosterIfAvailable: true,
            HasEmbeddedCover: false,
            CoverImagePath: "/data/posters/movie_7.jpg");

        var args = VideoTranscoderService.BuildTranscodeArguments(h264Req, "/movies/Dune.tmp.mkv", "/data/posters/movie_7.jpg");

        Assert.Contains("-hwaccel", args);
        Assert.Contains("cuda", args);
        Assert.Contains("h264_nvenc", args);
        Assert.Contains("scale=min(1920\\,iw):-2,format=yuv420p", args);
        Assert.Contains("0:v:0", args);
        Assert.Contains("0:a?", args);
        Assert.Contains("0:s?", args);
        Assert.Contains("-map_chapters", args);
        Assert.Contains("-map_metadata", args);
        Assert.Contains("-attach", args);
        Assert.Contains("filename=cover.jpg", args);
        Assert.Contains("-c:a", args);
        Assert.Contains("-c:s", args);

        // HEVC source on Maxwell GPUs should NOT force -hwaccel cuda
        var hevcSourceReq = h264Req with { SourceVideoCodec = "hevc" };
        var hevcSourceArgs = VideoTranscoderService.BuildTranscodeArguments(hevcSourceReq, "/movies/Dune.tmp.mkv", null);
        Assert.DoesNotContain("-hwaccel", hevcSourceArgs);
        Assert.Contains("0:t?", hevcSourceArgs);
        Assert.Contains("-c:t", hevcSourceArgs);
    }

    [Fact]
    public void VideoTranscoderService_BuildsHevcCpuTargetBitrateAndAacAudio()
    {
        var req = new VideoTranscodeRequest(
            MovieId: 9,
            SourceMediaPath: "/movies/Arrival.mkv",
            SourceVideoCodec: "hevc",
            DurationSeconds: 6000,
            OriginalFileSizeBytes: 10_000_000_000,
            TargetResolution: TranscodeResolution.P720,
            VideoCodec: TranscodeVideoCodec.HevcCpu,
            RateControlMode: TranscodeRateControlMode.TargetBitrate,
            QualityValue: 23,
            TargetBitrateKbps: 3500,
            Preset: "fast",
            AudioMode: TranscodeAudioMode.AacStereo192,
            ReplaceOriginal: false,
            KeepOriginalBackup: false,
            EmbedPosterIfAvailable: false,
            HasEmbeddedCover: true,
            CoverImagePath: null);

        var args = VideoTranscoderService.BuildTranscodeArguments(req, "/movies/Arrival.720p.hevc.mkv", null);

        Assert.Contains("libx265", args);
        Assert.Contains("3500k", args);
        Assert.Contains("scale=min(1280\\,iw):-2,format=yuv420p", args);
        Assert.Contains("aac", args);
        Assert.Contains("192k", args);
        Assert.Contains("0:t?", args);
    }

    [Fact]
    public void VideoTranscoderService_ComputeInstantEstimate_TargetBitrateMatchesFormula()
    {
        var svc = new VideoTranscoderService(null!, null!, null!, null!, null!);
        var req = new VideoTranscodeRequest(
            MovieId: 12,
            SourceMediaPath: "/movies/4K.mkv",
            SourceVideoCodec: "hevc",
            DurationSeconds: 7200,
            OriginalFileSizeBytes: 20_000_000_000,
            TargetResolution: TranscodeResolution.P1080,
            VideoCodec: TranscodeVideoCodec.H264Nvenc,
            RateControlMode: TranscodeRateControlMode.TargetBitrate,
            QualityValue: 23,
            TargetBitrateKbps: 4000,
            Preset: "medium",
            AudioMode: TranscodeAudioMode.AacStereo192,
            ReplaceOriginal: true,
            KeepOriginalBackup: false,
            EmbedPosterIfAvailable: false,
            HasEmbeddedCover: true,
            CoverImagePath: null);

        var est = svc.ComputeInstantEstimate(req, audioTrackCount: 2);

        Assert.True(est.Success);
        Assert.False(est.IsSampleBased);
        Assert.Equal(4000, est.EstimatedVideoBitrateKbps);
        // (4000 + 2*192) kbps * 7200s / 8 * 1.015 ≈ 4.005 GB
        var expectedBytes = (long)(((4000 + 384) * 1000.0 / 8.0) * 7200 * 1.015);
        Assert.Equal(expectedBytes, est.EstimatedFinalSizeBytes);
        Assert.True(est.EstimatedSavingsPercent > 75);
    }

    [Fact]
    public async Task BackgroundJobQueue_TryCancelJob_MarksQueuedJobCancelledAndCancelsRunningCts()
    {
        var queue = new BackgroundJobQueue(new NoOpJobProgressNotifier(), Microsoft.Extensions.Logging.Abstractions.NullLogger<BackgroundJobQueue>.Instance);
        var jobId = await queue.EnqueueAsync(new MovieInfo.Core.Interfaces.BackgroundJobRequest(
            Guid.NewGuid(),
            BackgroundJobType.VideoTranscode,
            "Re-encode test",
            MovieId: 5));

        var cancelled = queue.TryCancelJob(jobId);

        Assert.True(cancelled);
        Assert.True(queue.IsJobCancelled(jobId));
        var updated = queue.GetRecentJobs().Single(j => j.JobId == jobId);
        Assert.Equal(BackgroundJobStatus.Cancelled, updated.Status);

        // Also verify running job cancellation triggers its registered CancellationTokenSource
        var runningId = await queue.EnqueueAsync(new MovieInfo.Core.Interfaces.BackgroundJobRequest(
            Guid.NewGuid(),
            BackgroundJobType.VideoTranscode,
            "Running re-encode",
            MovieId: 6));
        using var cts = new CancellationTokenSource();
        queue.RegisterRunningJobCts(runningId, cts);

        Assert.True(queue.TryCancelJob(runningId));
        Assert.True(cts.IsCancellationRequested);
        queue.UnregisterRunningJobCts(runningId);
    }

    [Fact]
    public async Task BackgroundJobQueue_UpdateState_IgnoresLateRunningUpdateAfterCompletion()
    {
        var queue = new BackgroundJobQueue(new NoOpJobProgressNotifier(), Microsoft.Extensions.Logging.Abstractions.NullLogger<BackgroundJobQueue>.Instance);
        var jobId = await queue.EnqueueAsync(new MovieInfo.Core.Interfaces.BackgroundJobRequest(
            Guid.NewGuid(),
            BackgroundJobType.SubtitleFetch,
            "Fetching Subtitles — The Woman",
            MovieId: 7));

        var startedUtc = DateTime.UtcNow.AddSeconds(-10);
        var completedUtc = DateTime.UtcNow.AddSeconds(-1);

        Assert.True(queue.UpdateState(new JobProgressUpdate(
            jobId, BackgroundJobType.SubtitleFetch, BackgroundJobStatus.Running, 7,
            "Fetching Subtitles — The Woman", "Starting...", 2, startedUtc)));

        Assert.True(queue.UpdateState(new JobProgressUpdate(
            jobId, BackgroundJobType.SubtitleFetch, BackgroundJobStatus.Completed, 7,
            "Fetching Subtitles — The Woman", "Fetched 2 missing subtitle track(s).", 100, completedUtc)));

        // Simulate a late ThreadPool progress callback arriving after completion
        Assert.False(queue.UpdateState(new JobProgressUpdate(
            jobId, BackgroundJobType.SubtitleFetch, BackgroundJobStatus.Running, 7,
            "Fetching Subtitles — The Woman", "Downloaded 2 of 2 missing subtitle track(s).", 100, DateTime.UtcNow)));

        var finalJob = queue.GetRecentJobs().Single(j => j.JobId == jobId);
        Assert.Equal(BackgroundJobStatus.Completed, finalJob.Status);
        Assert.Equal("Fetched 2 missing subtitle track(s).", finalJob.Message);
        Assert.Equal(completedUtc, finalJob.CompletedAtUtc);
        Assert.True(queue.IsJobTerminal(jobId));
    }

    [Fact]
    public async Task BackgroundJobQueue_TryCancelJob_CancelsOrphanedRunningJobWithoutActiveCts()
    {
        var queue = new BackgroundJobQueue(new NoOpJobProgressNotifier(), Microsoft.Extensions.Logging.Abstractions.NullLogger<BackgroundJobQueue>.Instance);
        var jobId = await queue.EnqueueAsync(new MovieInfo.Core.Interfaces.BackgroundJobRequest(
            Guid.NewGuid(),
            BackgroundJobType.SubtitleFetch,
            "Orphaned Running Job",
            MovieId: 8));

        Assert.True(queue.UpdateState(new JobProgressUpdate(
            jobId, BackgroundJobType.SubtitleFetch, BackgroundJobStatus.Running, 8,
            "Orphaned Running Job", "Still running...", 100, DateTime.UtcNow)));

        Assert.True(queue.TryCancelJob(jobId));

        var cancelled = queue.GetRecentJobs().Single(j => j.JobId == jobId);
        Assert.Equal(BackgroundJobStatus.Cancelled, cancelled.Status);
        Assert.NotNull(cancelled.CompletedAtUtc);
    }

    [Fact]
    public async Task BackgroundJobQueue_PreservesTranscodeRequestAcrossProgressUpdates()
    {
        var queue = new BackgroundJobQueue(new NoOpJobProgressNotifier(), Microsoft.Extensions.Logging.Abstractions.NullLogger<BackgroundJobQueue>.Instance);
        var transcodeReq = new VideoTranscodeRequest(
            MovieId: 12,
            SourceMediaPath: "C:\\Movies\\Example.mkv",
            DurationSeconds: 5400,
            OriginalFileSizeBytes: 8_000_000_000,
            SourceVideoCodec: "hevc",
            CoverImagePath: null,
            HasEmbeddedCover: true,
            TargetResolution: TranscodeResolution.P1080,
            VideoCodec: TranscodeVideoCodec.H264Nvenc,
            RateControlMode: TranscodeRateControlMode.ConstantQuality,
            QualityValue: 23,
            TargetBitrateKbps: 4000,
            Preset: "medium",
            AudioMode: TranscodeAudioMode.CopyOriginal,
            EmbedPosterIfAvailable: true,
            ReplaceOriginal: true,
            KeepOriginalBackup: false);

        var jobId = await queue.EnqueueAsync(new MovieInfo.Core.Interfaces.BackgroundJobRequest(
            Guid.NewGuid(),
            BackgroundJobType.VideoTranscode,
            "Re-Encode Example (1080p · H264Nvenc)",
            MovieId: 12,
            TranscodeRequest: transcodeReq));

        Assert.Same(transcodeReq, queue.GetRecentJobs().Single(j => j.JobId == jobId).TranscodeRequest);

        Assert.True(queue.UpdateState(new JobProgressUpdate(
            jobId, BackgroundJobType.VideoTranscode, BackgroundJobStatus.Running, 12,
            "Re-Encode Example (1080p · H264Nvenc)", "Encoding 50%...", 50, DateTime.UtcNow)));

        Assert.Same(transcodeReq, queue.GetRecentJobs().Single(j => j.JobId == jobId).TranscodeRequest);

        Assert.True(queue.UpdateState(new JobProgressUpdate(
            jobId, BackgroundJobType.VideoTranscode, BackgroundJobStatus.Completed, 12,
            "Re-Encode Example (1080p · H264Nvenc)", "Done", 100, DateTime.UtcNow)));

        Assert.Same(transcodeReq, queue.GetRecentJobs().Single(j => j.JobId == jobId).TranscodeRequest);
    }

    private sealed class NoOpJobProgressNotifier : MovieInfo.Core.Interfaces.IJobProgressNotifier
    {
        public event Action<JobProgressUpdate>? OnProgress
        {
            add { }
            remove { }
        }

        public Task NotifyAsync(JobProgressUpdate update, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
