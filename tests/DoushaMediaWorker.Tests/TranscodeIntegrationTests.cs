using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using DoushaMediaWorker.Hls;
using DoushaMediaWorker.Infrastructure;
using DoushaMediaWorker.Jobs;
using DoushaMediaWorker.Media;
using DoushaMediaWorker.Protocol;

namespace DoushaMediaWorker.Tests;

/// <summary>Runs only when ffmpeg (with libx264/libx265) is on PATH.</summary>
public sealed class FfmpegFactAttribute : FactAttribute
{
    static readonly Lazy<bool> Available = new(() =>
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("ffmpeg", "-hide_banner -encoders")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            })!;
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 && text.Contains("libx265") && text.Contains("libx264");
        }
        catch (Win32Exception)
        {
            return false;
        }
    });

    public FfmpegFactAttribute()
    {
        if (!Available.Value) Skip = "ffmpeg with libx264/libx265 is not on PATH";
    }
}

public class TranscodeIntegrationTests
{
    static readonly FfmpegPaths Tools = new("ffmpeg", "ffprobe");

    static async Task<string> MakeSourceAsync(string dir)
    {
        var srt = Path.Combine(dir, "sub.srt");
        File.WriteAllText(srt, "1\n00:00:00,500 --> 00:00:02,000\nHello\n\n2\n00:00:02,500 --> 00:00:03,500\nWorld\n");
        var source = Path.Combine(dir, "source.mkv");
        await ProcessRunner.RunCheckedAsync("ffmpeg",
        [
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "testsrc=size=320x240:rate=25:duration=4",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=4:sample_rate=48000",
            "-i", srt,
            "-map", "0:v", "-map", "1:a", "-map", "2:s",
            "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-b:a", "96k", "-c:s", "srt",
            "-metadata:s:a:0", "language=jpn", "-metadata:s:s:0", "language=chi",
            source,
        ], CancellationToken.None);
        return source;
    }

    static JobPlan Plan => new()
    {
        SegmentSeconds = 1,
        Preset = "ultrafast",
        Video =
        [
            new VideoRung { Id = "240-h265", Codec = "h265", Width = 320, Height = 240, Crf = 30, MaxKbps = 800 },
            new VideoRung { Id = "180-h264", Codec = "h264", Width = 240, Height = 180, Crf = 28 },
        ],
        Audio = [new AudioPlan { TrackIndex = 0, Codec = "aac", Kbps = 192, Channels = 2, Normalize = true }],
        Subtitles = [new SubtitlePlan { TrackIndex = 0, Format = "webvtt" }],
    };

    [FfmpegFact]
    public async Task TranscodesMergesAndResumes()
    {
        var dir = Directory.CreateTempSubdirectory("dousha-it-").FullName;
        try
        {
            var source = await MakeSourceAsync(dir);
            var jobDir = Path.Combine(dir, "job");
            var phases = new List<JobPhase>();
            var result = await new Transcoder(Tools).RunAsync(Plan, source, jobDir, (p, _, _) => phases.Add(p), CancellationToken.None);

            Assert.Contains(JobPhase.Transcoding, phases);
            Assert.Contains(JobPhase.Merging, phases);
            Assert.Equal(2, result.Video.Count);
            AssertOutput(result.Video[0].Merged, 4);
            AssertOutput(result.Video[1].Merged, 4);
            Assert.StartsWith("hvc1.", result.Video[0].Codecs);
            Assert.StartsWith("avc1.", result.Video[1].Codecs);
            Assert.True(result.Video[0].Merged.Segments.Count >= 4);
            Assert.All(result.Video[0].Merged.Segments.SkipLast(1), s => Assert.InRange(s.Duration, 0.95, 1.05));

            var audio = Assert.Single(result.Audio);
            AssertOutput(audio.Merged, 4);
            Assert.InRange(audio.Kbps, 88, 100); // capped at the source's ~96 kbps, not the planned 192
            Assert.Equal(-16, audio.Loudness);
            Assert.Equal("jpn", audio.Source.Language);

            var sub = Assert.Single(result.Subtitles);
            Assert.Equal("webvtt", sub.Format);
            Assert.Contains("Hello", File.ReadAllText(sub.File));

            using (var bitrate = JsonDocument.Parse(File.ReadAllText(result.BitrateFile)))
                Assert.Equal(2, bitrate.RootElement.GetProperty("video").GetArrayLength());

            var job = new Job
            {
                Id = "j", SourceSha256 = "s", Source = new SourceRef { Url = "u" }, Plan = Plan,
                Output = new OutputTarget { Endpoint = "e", Bucket = "b", AccessKeyId = "a", SecretAccessKey = "k", Prefix = "media/s/" },
            };
            var manifest = ManifestBuilder.Build(job, result, []);
            Assert.InRange(manifest.DurationMs, 3900, 4100);
            Assert.Equal("media/s/video/240-h265.mp4", manifest.Video[0].Key);
            Assert.True(manifest.Video[0].PeakBitRate >= manifest.Video[0].BitRate);

            // Crash after the first segment: resume rewrites only what is missing and gives the same timeline.
            var first = result.Video[0].Merged;
            var segDirs = Plan.Video.Select(r => Path.Combine(jobDir, "seg", "video", r.Id)).ToList();
            File.Delete(Path.Combine(jobDir, "seg", "video", ".done"));
            foreach (var d in segDirs)
                foreach (var f in SegmentMerger.Segments(d).Skip(2))
                    File.Delete(f);
            var keptFirst = File.GetLastWriteTimeUtc(SegmentMerger.Segments(segDirs[0])[0]);

            var resumed = await new Transcoder(Tools).RunAsync(Plan, source, jobDir, (_, _, _) => { }, CancellationToken.None);
            var again = resumed.Video[0].Merged;
            Assert.Equal(keptFirst, File.GetLastWriteTimeUtc(SegmentMerger.Segments(segDirs[0])[0]));
            Assert.Equal(first.Segments.Count, again.Segments.Count);
            Assert.InRange(again.DurationSeconds, first.DurationSeconds - 0.05, first.DurationSeconds + 0.05);
            // Decode times continue across the restart (a reset would fold the per-second map onto the first seconds).
            Assert.Equal(first.KbpsPerSecond.Count, again.KbpsPerSecond.Count);
            Assert.All(again.KbpsPerSecond, k => Assert.True(k > 0));

            // The merged file must still play from start to end.
            var count = await ProcessRunner.RunCheckedAsync("ffprobe",
                ["-v", "error", "-count_packets", "-show_entries", "stream=nb_read_packets", "-of", "csv=p=0", again.File], CancellationToken.None);
            Assert.Equal("100", count.StdOut.Trim());
        }
        finally
        {
            if (Environment.GetEnvironmentVariable("DOUSHA_KEEP_TEST") is null) Directory.Delete(dir, true);
        }
    }

    static void AssertOutput(MergedOutput merged, double seconds)
    {
        Assert.True(File.Exists(merged.File));
        Assert.Equal(new FileInfo(merged.File).Length, merged.Size);
        Assert.InRange(merged.DurationSeconds, seconds - 0.15, seconds + 0.15);
        Assert.True(merged.BitRate > 0);
        var playlist = File.ReadAllText(merged.Playlist);
        Assert.Contains("#EXT-X-BYTERANGE:", playlist);
        Assert.Contains($"#EXT-X-MAP:URI=\"{Path.GetFileName(merged.File)}\",BYTERANGE=\"{merged.InitLength}@0\"", playlist);
        Assert.EndsWith("#EXT-X-ENDLIST\n", playlist);
        var last = merged.Segments[^1];
        Assert.Equal(merged.Size, last.Offset + last.Length);
    }
}
