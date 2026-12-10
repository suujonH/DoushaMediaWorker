using System.Globalization;
using System.Text;
using DoushaMediaWorker.Protocol;

namespace DoushaMediaWorker.Media;

/// <summary>Builds the ffmpeg command lines of a job. Pure: plan + probe + paths in, arguments out.</summary>
public static class FfmpegArgs
{
    public const int AudioSampleRate = 48000;

    /// <summary>Samples of priming ffmpeg's AAC encoder puts before the sound.</summary>
    const int AacPrimingSamples = 1024;

    public const string Tonemap =
        "zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv";

    public const string Deinterlace = "bwdif=mode=send_frame:deint=interlaced";  // only frames flagged interlaced (broadcast mixes both)

    static string N(int v) => v.ToString(CultureInfo.InvariantCulture);

    static string S(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    static readonly string[] Head = ["-hide_banner", "-nostdin", "-y", "-loglevel", "error", "-nostats", "-progress", "pipe:1"];

    /// <summary>
    /// HLS muxer options: fMP4 segments kept as separate files (temp_file: a segment appears under its name only when complete).
    /// The playlist ffmpeg writes is ignored; the merger writes the byte-range one.
    /// </summary>
    public static IReadOnlyList<string> Hls(int segmentSeconds, int startNumber, string dir, string avoidNegativeTs)
    {
        // ffmpeg puts the init file next to the playlist only when it sees '/' separators.
        dir = dir.Replace('\\', '/').TrimEnd('/');
        return HlsArgs(segmentSeconds, startNumber, dir, avoidNegativeTs);
    }

    static IReadOnlyList<string> HlsArgs(int segmentSeconds, int startNumber, string dir, string avoidNegativeTs) =>
    [
        "-f", "hls", "-hls_time", N(segmentSeconds), "-hls_list_size", "0", "-hls_playlist_type", "vod",
        "-hls_segment_type", "fmp4", "-hls_flags", "independent_segments+temp_file", "-start_number", N(startNumber),
        "-avoid_negative_ts", avoidNegativeTs,
        "-hls_fmp4_init_filename", "init.mp4",
        "-hls_segment_filename", dir + "/%05d.m4s",
        dir + "/index.m3u8",
    ];

    /// <summary>The per-rung picture chain: optional deinterlace/tonemap (shared), Lanczos to the size, square pixels, pixel format.</summary>
    public static string FilterGraph(JobPlan plan, int videoStreamIndex)
    {
        var graph = new StringBuilder();
        graph.Append(CultureInfo.InvariantCulture, $"[0:{videoStreamIndex}]");
        var prepare = new List<string>();
        if (plan.Deinterlace) prepare.Add(Deinterlace);
        if (plan.TonemapHdr) prepare.Add(Tonemap);
        if (prepare.Count > 0) graph.Append(string.Join(',', prepare)).Append(',');
        graph.Append(CultureInfo.InvariantCulture, $"split={plan.Video.Count}");
        for (var i = 0; i < plan.Video.Count; i++) graph.Append(CultureInfo.InvariantCulture, $"[p{i}]");

        for (var i = 0; i < plan.Video.Count; i++)
        {
            var rung = plan.Video[i];
            var w = rung.Width > 0 ? N(rung.Width) : "-2";
            var h = rung.Height > 0 ? N(rung.Height) : "-2";
            var format = rung.Codec == "h264" ? VideoEncoders.EightBit : VideoEncoders.TenBit;
            graph.Append(CultureInfo.InvariantCulture, $";[p{i}]scale=w={w}:h={h}:flags=lanczos,setsar=1,format={format}[v{i}]");
        }

        return graph.ToString();
    }

    /// <summary>
    /// One run that writes every video rung as fMP4 HLS segments into videoDirs[i]. With startSegment &gt; 0 it resumes from
    /// that segment's start (accurate input seek); the merger lays the decode times end to end, so the restarted run's
    /// own time stamps (from zero) do not matter.
    /// </summary>
    public static IReadOnlyList<string> Video(JobPlan plan, ProbeStream video, string source, IReadOnlyList<string> videoDirs, int startSegment)
    {
        var seg = Math.Max(1, plan.SegmentSeconds);
        var offset = (double)startSegment * seg;
        var args = new List<string>(Head);
        if (startSegment > 0) args.AddRange(["-ss", S(offset)]);
        args.AddRange(["-i", source, "-filter_complex", FilterGraph(plan, video.Index)]);

        for (var i = 0; i < plan.Video.Count; i++)
        {
            var rung = plan.Video[i];
            args.AddRange(["-map", $"[v{i}]", "-an", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1"]);
            var (w, h) = OutputSize(rung, video);
            args.AddRange(rung.Codec == "h264"
                ? VideoEncoders.X264(plan.Preset, rung.Crf, rung.MaxKbps, w, h, video.FrameRate > 0 ? video.FrameRate : 30, seg)
                : VideoEncoders.X265(plan.Preset, rung.Crf, rung.MaxKbps, seg));
            args.AddRange(Hls(seg, startSegment, videoDirs[i], "disabled"));
        }

        return args;
    }

    /// <summary>The size a rung comes out at (for the H.264 level), filling a missing side from the source's aspect.</summary>
    public static (int Width, int Height) OutputSize(VideoRung rung, ProbeStream video)
    {
        static int Even(double v) => Math.Max(2, (int)Math.Round(v / 2) * 2);
        var aspect = video.Width > 0 && video.Height > 0 ? (double)video.Width / video.Height : 16.0 / 9;
        return (rung.Width, rung.Height) switch
        {
            ( > 0, > 0) => (rung.Width, rung.Height),
            ( > 0, _) => (rung.Width, Even(rung.Width / aspect)),
            (_, > 0) => (Even(rung.Height * aspect), rung.Height),
            _ => (Math.Max(2, video.Width), Math.Max(2, video.Height)),
        };
    }

    /// <summary>
    /// First pass: output 0 copies the track (its final stats give the source's real bit rate); with measure, output 1 runs
    /// loudnorm in measuring mode.
    /// </summary>
    public static IReadOnlyList<string> AudioAnalyze(string source, AudioPlan audio, bool measure)
    {
        var map = $"0:a:{N(audio.TrackIndex)}";
        var args = new List<string> { "-hide_banner", "-nostdin", "-nostats", "-i", source };
        if (measure) args.AddRange(["-filter_complex", $"[{map}]{Loudness.MeasureFilter(audio.LoudnessTarget, audio.TruePeak)}[ln]"]);
        args.AddRange(["-map", map, "-c:a", "copy", "-f", "null", "-"]);
        if (measure) args.AddRange(["-map", "[ln]", "-f", "null", "-"]);
        return args;
    }

    /// <summary>Second pass (or plain encode without a measure): the track as fMP4 HLS segments in dir.</summary>
    public static IReadOnlyList<string> Audio(string source, AudioPlan audio, int kbps, int channels, LoudnessMeasure? measure,
        int segmentSeconds, string dir)
    {
        var filters = new List<string>();
        if (measure is not null) filters.Add(Loudness.ApplyFilter(audio.LoudnessTarget, audio.TruePeak, measure));
        filters.Add($"aresample={N(AudioSampleRate)}:async=1:first_pts=0");
        var aac = audio.Codec is not ("opus" or "flac");
        if (aac)
        {
            // AAC puts one frame of priming before the sound; the rendition is moved to start at zero (make_zero) and the same
            // number of samples is cut from the front, which keeps the sound in step with the picture.
            filters.Add($"atrim=start_sample={N(AacPrimingSamples)},asetpts=N/SR/TB");
        }

        var args = new List<string>(Head)
        {
            "-i", source, "-map", $"0:a:{N(audio.TrackIndex)}", "-vn", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
            "-af", string.Join(',', filters),
        };
        args.AddRange(audio.Codec switch
        {
            "opus" => ["-c:a", "libopus", "-b:a", $"{N(kbps)}k"],
            "flac" => ["-c:a", "flac"],
            _ => ["-c:a", "aac", "-b:a", $"{N(kbps)}k"],
        });
        args.AddRange(["-ac", N(channels), "-ar", N(AudioSampleRate)]);
        args.AddRange(Hls(segmentSeconds, 0, dir, "make_zero"));
        return args;
    }

    /// <summary>A subtitle track: text to WebVTT, PGS copied as .sup.</summary>
    public static IReadOnlyList<string> Subtitle(string source, int trackIndex, bool pgs, string output) =>
    [
        "-hide_banner", "-nostdin", "-y", "-loglevel", "error", "-i", source,
        "-map", $"0:s:{N(trackIndex)}", "-map_metadata", "-1", "-map_chapters", "-1",
        .. pgs ? (string[])["-c:s", "copy", "-f", "sup"] : ["-c:s", "webvtt", "-f", "webvtt"],
        output,
    ];

    public static bool IsPgs(string? codec) => codec == "hdmv_pgs_subtitle";

    public static bool IsBitmap(string? codec) => codec is "hdmv_pgs_subtitle" or "dvd_subtitle" or "dvb_subtitle" or "xsub";
}
