using DoushaMediaWorker.Media;
using DoushaMediaWorker.Protocol;

namespace DoushaMediaWorker.Tests;

public class FfmpegArgsTests
{
    static readonly ProbeStream Video = new() { Index = 0, CodecType = "video", Width = 1920, Height = 1080, FrameRate = 23.976 };

    static JobPlan Plan(bool tonemap = false) => new()
    {
        SegmentSeconds = 6,
        Preset = "slow",
        TonemapHdr = tonemap,
        Video =
        [
            new VideoRung { Id = "1080-h265", Codec = "h265", Width = 1920, Height = 1080, Crf = 22, MaxKbps = 6000 },
            new VideoRung { Id = "720-h264", Codec = "h264", Width = 1280, Height = 720, Crf = 23 },
        ],
    };

    static int IndexOf(IReadOnlyList<string> args, string value, int from = 0)
    {
        for (var i = from; i < args.Count; i++)
            if (args[i] == value) return i;
        return -1;
    }

    [Fact]
    public void Video_WritesEveryRungAsFmp4HlsWithForcedIdr()
    {
        var args = FfmpegArgs.Video(Plan(), Video, "src.mkv", ["seg/a", "seg/b"], 0);

        Assert.DoesNotContain("-ss", args);
        Assert.Equal("src.mkv", args[IndexOf(args, "-i") + 1]);
        var graph = args[IndexOf(args, "-filter_complex") + 1];
        Assert.Equal("[0:0]split=2[p0][p1];[p0]scale=w=1920:h=1080:flags=lanczos,setsar=1,format=yuv420p10le[v0];" +
                     "[p1]scale=w=1280:h=720:flags=lanczos,setsar=1,format=yuv420p[v1]", graph);

        Assert.Equal(2, args.Count(a => a == "hls"));
        Assert.Equal(2, args.Count(a => a == "expr:gte(t,n_forced*6)"));
        Assert.Contains("libx265", args);
        Assert.Contains("libx264", args);
        Assert.Contains("open-gop=0:log-level=error:vbv-maxrate=6000:vbv-bufsize=12000", args);
        Assert.Contains(args, a => a.StartsWith("level=3.1:", StringComparison.Ordinal));
        Assert.Contains("independent_segments+temp_file", args);
        Assert.Contains("seg/a/%05d.m4s", args);
        Assert.Contains("seg/b/index.m3u8", args);

        // The H.265 encoder options belong to the first output, before the first playlist.
        Assert.True(IndexOf(args, "libx265") < IndexOf(args, "seg/a/index.m3u8"));
    }

    [Fact]
    public void Video_ResumeSeeksToTheSegment()
    {
        var args = FfmpegArgs.Video(Plan(), Video, "src.mkv", ["a", "b"], 5);

        Assert.True(IndexOf(args, "-ss") < IndexOf(args, "-i"));
        Assert.Equal("30", args[IndexOf(args, "-ss") + 1]);
        Assert.DoesNotContain("-output_ts_offset", args);
        var start = IndexOf(args, "-start_number");
        Assert.Equal("5", args[start + 1]);
    }

    [Fact]
    public void Video_TonemapComesBeforeSplit()
    {
        var graph = FfmpegArgs.FilterGraph(Plan(tonemap: true), 0);
        Assert.StartsWith("[0:0]" + FfmpegArgs.Tonemap + ",split=2", graph);
    }

    [Fact]
    public void Audio_NormalizesWithMeasureAndCapsRate()
    {
        var plan = new AudioPlan { TrackIndex = 1, Kbps = 192, Channels = 2, LoudnessTarget = -16, TruePeak = -1.5 };
        var measure = new LoudnessMeasure(-23.1, -4.2, 7.5, -33.4, 0.3);
        var args = FfmpegArgs.Audio("src.mkv", plan, 128, 2, measure, 6, "seg/audio/1");

        Assert.Equal("0:a:1", args[IndexOf(args, "-map") + 1]);
        var af = args[IndexOf(args, "-af") + 1];
        Assert.StartsWith("loudnorm=I=-16:TP=-1.5:LRA=11:measured_I=-23.1:measured_TP=-4.2:measured_LRA=7.5:measured_thresh=-33.4:offset=0.3:linear=true", af);
        Assert.Contains("atrim=start_sample=1024", af);
        Assert.Equal("128k", args[IndexOf(args, "-b:a") + 1]);
        Assert.Equal("make_zero", args[IndexOf(args, "-avoid_negative_ts") + 1]);
    }

    [Fact]
    public void Audio_WithoutMeasureHasNoLoudnorm()
    {
        var args = FfmpegArgs.Audio("src.mkv", new AudioPlan(), 192, 2, null, 6, "d");
        Assert.DoesNotContain("loudnorm", args[IndexOf(args, "-af") + 1]);
    }

    [Fact]
    public void Subtitle_PgsIsCopiedTextBecomesWebVtt()
    {
        var pgs = FfmpegArgs.Subtitle("s.mkv", 2, true, "2.sup");
        Assert.Equal("0:s:2", pgs[IndexOf(pgs, "-map") + 1]);
        Assert.Equal("copy", pgs[IndexOf(pgs, "-c:s") + 1]);
        Assert.Equal("sup", pgs[IndexOf(pgs, "-f") + 1]);

        var vtt = FfmpegArgs.Subtitle("s.mkv", 0, false, "0.vtt");
        Assert.Equal("webvtt", vtt[IndexOf(vtt, "-c:s") + 1]);
    }

    [Theory]
    [InlineData(0, 720, 1280, 720)]
    [InlineData(1280, 0, 1280, 720)]
    [InlineData(640, 360, 640, 360)]
    public void OutputSize_FillsMissingSideFromAspect(int w, int h, int ew, int eh)
    {
        Assert.Equal((ew, eh), FfmpegArgs.OutputSize(new VideoRung { Id = "x", Width = w, Height = h }, Video with { FrameRate = 24 }));
    }
}
