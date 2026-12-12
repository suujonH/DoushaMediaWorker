using System.Text.Json;
using DoushaMediaWorker.Hls;
using DoushaMediaWorker.Jobs;
using DoushaMediaWorker.Media;
using DoushaMediaWorker.Protocol;

namespace DoushaMediaWorker.Tests;

public class ProtocolTests
{
    // The Job example of ARCHITECTURE §4.
    const string JobJson = """
        {
          "id": "6f1c", "sourceSha256": "abcdef", "sourceSize": 123,
          "source": { "url": "https://s3/presigned", "fileName": "a.mkv" },
          "output": { "endpoint": "https://s3", "region": "auto", "bucket": "media", "accessKeyId": "AK", "secretAccessKey": "SK",
                      "sessionToken": null, "prefix": "media/abcdef/" },
          "plan": {
            "segmentSeconds": 6, "preset": "slow",
            "video": [ { "id": "1080-h265", "codec": "h265", "width": 1920, "height": 1080, "crf": 22, "maxKbps": 6000 } ],
            "audio": [ { "trackIndex": 0, "codec": "aac", "kbps": 192, "channels": 2, "normalize": true,
                         "loudnessTarget": -16, "truePeak": -1.5 } ],
            "subtitles": [ { "trackIndex": 0, "format": "webvtt" } ],
            "tonemapHdr": false, "deinterlace": false
          }
        }
        """;

    [Fact]
    public void Job_RoundTrips()
    {
        var job = JsonSerializer.Deserialize<Job>(JobJson, Json.Options)!;
        Assert.Equal("6f1c", job.Id);
        Assert.Equal("media/abcdef/", job.Output.Prefix);
        Assert.True(job.Output.ForcePathStyle); // absent: path style
        var aws = JsonSerializer.Deserialize<OutputTarget>(
            """{"endpoint":null,"region":"eu-west-1","bucket":"b","accessKeyId":"a","secretAccessKey":"s","prefix":"p","forcePathStyle":false}""", Json.Options)!;
        Assert.Null(aws.Endpoint);
        Assert.False(aws.ForcePathStyle);
        Assert.Equal(6000, job.Plan.Video[0].MaxKbps);
        Assert.Equal(-1.5, job.Plan.Audio[0].TruePeak);
        Assert.Equal("webvtt", job.Plan.Subtitles[0].Format);

        var again = JsonSerializer.Deserialize<Job>(JsonSerializer.Serialize(job, Json.Options), Json.Options)!;
        Assert.Equal(JsonSerializer.Serialize(job, Json.Options), JsonSerializer.Serialize(again, Json.Options));
    }

    [Fact]
    public void Progress_UsesCamelCaseAndStringEnums()
    {
        var json = JsonSerializer.Serialize(new ProgressRequest(JobPhase.Transcoding, 42.5, 1.25), Json.Options);
        Assert.Equal("""{"phase":"Transcoding","percent":42.5,"speed":1.25}""", json);
        Assert.Equal(JobPhase.Uploading, JsonSerializer.Deserialize<ProgressRequest>("""{"phase":"Uploading","percent":1}""", Json.Options)!.Phase);
    }

    [Fact]
    public void Heartbeat_ResponseSettings()
    {
        var response = JsonSerializer.Deserialize<HeartbeatResponse>("""{"settings":{"maxSlots":3,"cpuLimit":80}}""", Json.Options)!;
        Assert.Equal(3, response.Settings!.MaxSlots);
        Assert.Equal(80, response.Settings.CpuLimit);
        var request = JsonSerializer.Serialize(new HeartbeatRequest(2, ["j1"], new HostInfo { Cpu = "x", Memory = 8 }, "1.0.0"), Json.Options);
        Assert.Contains("\"running\":[\"j1\"]", request);
        Assert.Contains("\"host\":{", request);
    }

    [Fact]
    public void Heartbeat_SettingsReportUrl_OptionalAndNullable()
    {
        var with = JsonSerializer.Deserialize<HeartbeatResponse>("""{"settings":{"maxSlots":1,"cpuLimit":null,"reportUrl":"https://b.example"}}""", Json.Options)!;
        Assert.Equal("https://b.example", with.Settings!.ReportUrl);
        var without = JsonSerializer.Deserialize<HeartbeatResponse>("""{"settings":{"maxSlots":1,"cpuLimit":50}}""", Json.Options)!;
        Assert.Null(without.Settings!.ReportUrl);
        var nulled = JsonSerializer.Deserialize<HeartbeatResponse>("""{"settings":{"reportUrl":null}}""", Json.Options)!;
        Assert.Null(nulled.Settings!.ReportUrl);
    }

    [Fact]
    public void Options_CommandLineOverlaysAndPersists()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var config = Path.Combine(dir, "worker.json");
            File.WriteAllText(config, """{"server":"http://old:8780","token":"t","workerId":"w","slots":2}""");
            var line = CommandLine.Parse(["--config", config, "--server", "http://new:8780/", "--join", "s3cret"]);
            var (options, changed) = line.Resolve();
            Assert.True(changed);
            Assert.Equal("http://new:8780", options.Server);
            Assert.Equal("s3cret", options.JoinSecret);
            Assert.Equal(2, options.Slots);
            Assert.Null(options.Token); // new server: register again

            var same = CommandLine.Parse(["--config", config, "--slots", "2"]).Resolve();
            Assert.False(same.Changed);
            Assert.Equal("t", same.Options.Token);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

public class ManifestTests
{
    [Fact]
    public void Build_MapsOutputsToKeysUnderPrefix()
    {
        var outDir = Path.Combine(Path.GetTempPath(), "out-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(outDir, "subs"));
        var vtt = Path.Combine(outDir, "subs", "0.vtt");
        File.WriteAllText(vtt, "WEBVTT\n");
        try
        {
            static MergedOutput Merged(string file, string playlist, long size) => new()
            {
                File = file, Playlist = playlist, Size = size, InitLength = 100, DurationSeconds = 12, BitRate = 4_800_000,
                PeakBitRate = 9_000_000, Init = [], Segments = [], KbpsPerSecond = [],
            };

            var job = new Job
            {
                Id = "j", SourceSha256 = "sha", Source = new SourceRef { Url = "u" },
                Output = new OutputTarget { Endpoint = "e", Bucket = "b", AccessKeyId = "a", SecretAccessKey = "s", Prefix = "media/sha" },
                Plan = new JobPlan(),
            };
            var result = new TranscodeResult
            {
                Probe = new ProbeResult { DurationSeconds = 12.3456 },
                OutDir = outDir,
                BitrateFile = Path.Combine(outDir, "bitrate.json"),
                Video =
                [
                    new VideoResult(new VideoRung { Id = "1080-h265", Codec = "h265" }, 1920, 1080, 23.976, "hvc1.2.4.L120.90",
                        Merged(Path.Combine(outDir, "video", "1080-h265.mp4"), Path.Combine(outDir, "video", "1080-h265.m3u8"), 123)),
                ],
                Audio =
                [
                    new AudioResult(new AudioPlan { TrackIndex = 0 }, new ProbeStream { CodecType = "audio", Language = "jpn", IsDefault = true },
                        128, 2, -16, Merged(Path.Combine(outDir, "audio", "0.mp4"), Path.Combine(outDir, "audio", "0.m3u8"), 45)),
                ],
                Subtitles = [new SubtitleResult(0, "webvtt", new ProbeStream { CodecType = "subtitle", Language = "chi", IsForced = true }, vtt)],
            };

            var files = new List<ManifestFile> { new("media/sha/video/1080-h265.mp4", 123, "aa") };
            var m = ManifestBuilder.Build(job, result, files);

            Assert.Equal(12346, m.DurationMs);
            Assert.Equal("media/sha/video/1080-h265.mp4", m.Video[0].Key);
            Assert.Equal("media/sha/video/1080-h265.m3u8", m.Video[0].PlaylistKey);
            Assert.Equal(9_000_000, m.Video[0].PeakBitRate);
            Assert.Equal("media/sha/audio/0.mp4", m.Audio[0].Key);
            Assert.Equal(128_000, m.Audio[0].BitRate);
            Assert.Equal("mp4a.40.2", m.Audio[0].Codecs);
            Assert.Equal("jpn", m.Audio[0].Language);
            Assert.Equal(-16, m.Audio[0].Loudness);
            Assert.Equal("media/sha/subs/0.vtt", m.Subtitles[0].Key);
            Assert.True(m.Subtitles[0].IsForced);
            Assert.Equal(7, m.Subtitles[0].Size);
            Assert.Equal("media/sha/bitrate.json", m.BitrateKey);
            Assert.Same(files, m.Files);

            var json = JsonSerializer.Serialize(m, Json.Options);
            Assert.Contains("\"bitrateKey\":\"media/sha/bitrate.json\"", json);
            Assert.Contains("\"playlistKey\":", json);
        }
        finally
        {
            Directory.Delete(outDir, true);
        }
    }

    [Theory]
    [InlineData("media/x/", "media/x/")]
    [InlineData("media/x", "media/x/")]
    [InlineData("/media/x//", "media/x/")]
    [InlineData("", "")]
    public void NormalizePrefix(string prefix, string expected) => Assert.Equal(expected, ManifestBuilder.NormalizePrefix(prefix));
}
