using System.Globalization;
using System.Text.Json;
using DoushaMediaWorker.Hls;
using DoushaMediaWorker.Infrastructure;
using DoushaMediaWorker.Media;
using DoushaMediaWorker.Protocol;

namespace DoushaMediaWorker.Jobs;

public delegate void ProgressSink(JobPhase phase, double percent, double? speed);

public sealed record VideoResult(VideoRung Rung, int Width, int Height, double FrameRate, string Codecs, MergedOutput Merged);

public sealed record AudioResult(AudioPlan Plan, ProbeStream Source, int Kbps, int Channels, double? Loudness, MergedOutput Merged);

public sealed record SubtitleResult(int TrackIndex, string Format, ProbeStream Source, string File);

public sealed record TranscodeResult
{
    public required ProbeResult Probe { get; init; }
    public required IReadOnlyList<VideoResult> Video { get; init; }
    public required IReadOnlyList<AudioResult> Audio { get; init; }
    public required IReadOnlyList<SubtitleResult> Subtitles { get; init; }
    public required string BitrateFile { get; init; }

    /// <summary>The directory whose tree is uploaded under the job's prefix.</summary>
    public required string OutDir { get; init; }
}

/// <summary>
/// The local part of a job: segments (kept on disk so a restart resumes), then one fMP4 + byte-range playlist per output.
/// Layout under the job directory: seg/video/&lt;id&gt;, seg/audio/&lt;track&gt;, out/ (mirrors the S3 keys).
/// </summary>
public sealed class Transcoder(FfmpegPaths ffmpeg)
{
    const string Done = ".done";

    public async Task<TranscodeResult> RunAsync(JobPlan plan, string source, string jobDir, ProgressSink progress, CancellationToken ct)
    {
        var probe = await Probe.RunAsync(ffmpeg.Ffprobe, source, ct).ConfigureAwait(false);
        var duration = Math.Max(0.001, probe.DurationSeconds);
        var segRoot = Path.Combine(jobDir, "seg");
        var outDir = Path.Combine(jobDir, "out");
        Directory.CreateDirectory(outDir);
        var seg = Math.Max(1, plan.SegmentSeconds);

        var video = probe.Video;
        if (plan.Video.Count > 0 && video is null) throw new InvalidOperationException("源文件没有视频流");
        foreach (var rung in plan.Video)
        {
            if (rung.Codec is not ("h264" or "h265")) throw new NotSupportedException($"不支持的视频编码 {rung.Codec}");
            if (rung.Id.IndexOfAny(['/', '\\', '.']) >= 0) throw new ArgumentException($"非法的阶梯 id {rung.Id}");
        }

        var videoShare = plan.Video.Count > 0 ? (plan.Audio.Count > 0 ? 85.0 : 98.0) : 0;
        var audioShare = 98.0 - videoShare;

        // ---- video: one ffmpeg run for all rungs ----
        var videoDirs = plan.Video.Select(r => Path.Combine(segRoot, "video", r.Id)).ToList();
        var videoDone = Path.Combine(segRoot, "video", Done);
        if (plan.Video.Count > 0 && !File.Exists(videoDone))
        {
            var start = PrepareResume(videoDirs);
            if (start > 0) Log.Info($"从第 {start} 段继续视频转码");
            var offset = (double)start * seg;
            var args = FfmpegArgs.Video(plan, video!, source, videoDirs, start);
            await RunWithProgressAsync(args, duration, offset, p => progress(JobPhase.Transcoding, p * videoShare, Speed), ct).ConfigureAwait(false);
            File.WriteAllText(videoDone, "");
        }

        // ---- audio: per track, two-pass loudnorm ----
        var audioStreams = probe.Audio;
        for (var i = 0; i < plan.Audio.Count; i++)
        {
            var a = plan.Audio[i];
            if (a.TrackIndex < 0 || a.TrackIndex >= audioStreams.Count) throw new InvalidOperationException($"源文件没有音轨 {a.TrackIndex}");
            var dir = Path.Combine(segRoot, "audio", a.TrackIndex.ToString(CultureInfo.InvariantCulture));
            if (File.Exists(Path.Combine(dir, Done))) continue;

            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
            var src = audioStreams[a.TrackIndex];
            var sourceBitRate = src.BitRate;
            var channels = src.Channels > 0 ? Math.Min(Math.Max(1, a.Channels), src.Channels) : Math.Max(1, a.Channels);
            var baseP = videoShare + audioShare * i / plan.Audio.Count;
            var step = audioShare / plan.Audio.Count;

            // First pass: loudness measure, and the real bit rate when the container does not state it.
            LoudnessMeasure? measure = null;
            if (a.Normalize || sourceBitRate is null)
            {
                var r = await ProcessRunner.RunAsync(ffmpeg.Ffmpeg, FfmpegArgs.AudioAnalyze(source, a, a.Normalize), ct).ConfigureAwait(false);
                if (r.ExitCode != 0) throw new ProcessFailedException($"音轨 {a.TrackIndex} 分析失败", r.StdErrTail);
                if (sourceBitRate is null && Loudness.ParseCopiedBytes(r.StdErrTail) is { } bytes)
                    sourceBitRate = (long)(bytes * 8 / duration);
                if (a.Normalize)
                {
                    measure = Loudness.Parse(r.StdErrTail);
                    if (measure is null) Log.Warn($"音轨 {a.TrackIndex} 无法测量响度（静音？），不做归一化");
                }
            }

            var kbps = Loudness.CapKbps(a.Kbps, sourceBitRate);

            progress(JobPhase.Transcoding, baseP + step / 3, null);
            await RunWithProgressAsync(FfmpegArgs.Audio(source, a, kbps, channels, measure, seg, dir), duration, 0,
                p => progress(JobPhase.Transcoding, baseP + step / 3 + p * step * 2 / 3, Speed), ct).ConfigureAwait(false);

            var meta = new AudioMeta(kbps, channels, measure is null ? null : a.LoudnessTarget);
            File.WriteAllText(Path.Combine(dir, "audio.json"), JsonSerializer.Serialize(meta, Json.Options));
            File.WriteAllText(Path.Combine(dir, Done), "");
        }

        // ---- subtitles ----
        var subtitleStreams = probe.Subtitles;
        var subtitles = new List<SubtitleResult>();
        foreach (var s in plan.Subtitles)
        {
            if (s.TrackIndex < 0 || s.TrackIndex >= subtitleStreams.Count) throw new InvalidOperationException($"源文件没有字幕 {s.TrackIndex}");
            var src = subtitleStreams[s.TrackIndex];
            var pgs = FfmpegArgs.IsPgs(src.CodecName);
            if (!pgs && FfmpegArgs.IsBitmap(src.CodecName))
            {
                Log.Warn($"字幕 {s.TrackIndex} 是 {src.CodecName} 图形字幕，无法转换，已跳过");
                continue;
            }

            var file = Path.Combine(outDir, "subs", s.TrackIndex.ToString(CultureInfo.InvariantCulture) + (pgs ? ".sup" : ".vtt"));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (!File.Exists(file))
            {
                var tmp = file + ".tmp";
                await ProcessRunner.RunCheckedAsync(ffmpeg.Ffmpeg, FfmpegArgs.Subtitle(source, s.TrackIndex, pgs, tmp), ct).ConfigureAwait(false);
                File.Move(tmp, file, true);
            }

            subtitles.Add(new SubtitleResult(s.TrackIndex, pgs ? "pgs" : "webvtt", src, file));
        }

        progress(JobPhase.Transcoding, 100, null);

        // ---- merge ----
        var total = plan.Video.Count + plan.Audio.Count;
        var merged = 0;
        var videoResults = new List<VideoResult>();
        for (var i = 0; i < plan.Video.Count; i++)
        {
            var rung = plan.Video[i];
            progress(JobPhase.Merging, 100.0 * merged++ / total, null);
            var m = SegmentMerger.Merge(videoDirs[i], Path.Combine(outDir, "video", rung.Id + ".mp4"), Path.Combine(outDir, "video", rung.Id + ".m3u8"));
            var (w, h) = FfmpegArgs.OutputSize(rung, video!);
            videoResults.Add(new VideoResult(rung, w, h, Math.Round(video!.FrameRate, 3), CodecStrings.Video(rung.Codec, m.Init, h), m));
        }

        var audioResults = new List<AudioResult>();
        foreach (var a in plan.Audio)
        {
            progress(JobPhase.Merging, 100.0 * merged++ / total, null);
            var name = a.TrackIndex.ToString(CultureInfo.InvariantCulture);
            var dir = Path.Combine(segRoot, "audio", name);
            var meta = JsonSerializer.Deserialize<AudioMeta>(File.ReadAllText(Path.Combine(dir, "audio.json")), Json.Options)!;
            var m = SegmentMerger.Merge(dir, Path.Combine(outDir, "audio", name + ".mp4"), Path.Combine(outDir, "audio", name + ".m3u8"));
            audioResults.Add(new AudioResult(a, audioStreams[a.TrackIndex], meta.Kbps, meta.Channels, meta.Loudness, m));
        }

        var bitrateFile = Path.Combine(outDir, "bitrate.json");
        File.WriteAllText(bitrateFile, JsonSerializer.Serialize(BitrateMap.Build(videoResults, audioResults), Json.Options));
        progress(JobPhase.Merging, 100, null);

        return new TranscodeResult
        {
            Probe = probe,
            Video = videoResults,
            Audio = audioResults,
            Subtitles = subtitles,
            BitrateFile = bitrateFile,
            OutDir = outDir,
        };
    }

    double? Speed { get; set; }

    sealed record AudioMeta(int Kbps, int Channels, double? Loudness);

    /// <summary>
    /// The segment to restart from: the fewest complete segments over the rungs, less the last one (it may have been cut
    /// short when the process died). Everything from there on is removed so all rungs restart at the same boundary.
    /// </summary>
    public static int PrepareResume(IReadOnlyList<string> dirs)
    {
        var counts = dirs.Select(d => SegmentMerger.Segments(d).Count).ToList();
        var start = counts.Count == 0 ? 0 : Math.Max(0, counts.Min() - 1);
        string FirstInit(string d) => Path.Combine(d, SegmentMerger.FirstInit);
        string Init(string d) => Path.Combine(d, "init.mp4");
        if (dirs.Any(d => !File.Exists(FirstInit(d)) && !File.Exists(Init(d)))) start = 0;
        foreach (var dir in dirs)
        {
            Directory.CreateDirectory(dir);

            // The restarted run writes its own init.mp4; keep the first run's for the segments already made.
            if (start > 0 && !File.Exists(FirstInit(dir))) File.Move(Init(dir), FirstInit(dir));
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(file);
                var keep = name == SegmentMerger.FirstInit && start > 0;
                if (name.EndsWith(".m4s", StringComparison.Ordinal) &&
                    int.TryParse(Path.GetFileNameWithoutExtension(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n < start)
                    keep = true;
                if (!keep) File.Delete(file);
            }
        }

        return start;
    }

    async Task RunWithProgressAsync(IReadOnlyList<string> args, double duration, double offset, Action<double> report, CancellationToken ct)
    {
        var last = DateTime.MinValue;
        Speed = null;
        await ProcessRunner.RunCheckedAsync(ffmpeg.Ffmpeg, args, ct, line =>
        {
            // -progress pipe:1 writes key=value lines.
            var eq = line.IndexOf('=');
            if (eq < 0) return;
            var key = line[..eq];
            var value = line[(eq + 1)..].Trim();
            if (key == "speed" && double.TryParse(value.TrimEnd('x'), NumberStyles.Float, CultureInfo.InvariantCulture, out var sp))
                Speed = sp;
            if (key != "out_time_us" || !long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) || us < 0) return;
            var t = us / 1e6 + offset;
            if (DateTime.UtcNow - last < TimeSpan.FromSeconds(2)) return;
            last = DateTime.UtcNow;
            report(Math.Clamp(t / duration, 0, 1));
        }, captureStdOut: false).ConfigureAwait(false);
        report(1);
    }
}

/// <summary>bitrate.json: kbps in every second of each output's timeline.</summary>
public static class BitrateMap
{
    public sealed record Document(int IntervalSeconds, IReadOnlyList<Entry> Video, IReadOnlyList<Entry> Audio);

    public sealed record Entry(string Id, IReadOnlyList<long> Kbps);

    public static Document Build(IReadOnlyList<VideoResult> video, IReadOnlyList<AudioResult> audio) => new(
        1,
        video.Select(v => new Entry(v.Rung.Id, v.Merged.KbpsPerSecond)).ToList(),
        audio.Select(a => new Entry(a.Plan.TrackIndex.ToString(CultureInfo.InvariantCulture), a.Merged.KbpsPerSecond)).ToList());
}
