using System.Text.Json;
using System.Text.Json.Serialization;

namespace DoushaMediaWorker.Protocol;

/// <summary>JSON settings of the dispatch protocol: camelCase, enums as strings (ARCHITECTURE §4).</summary>
public static class Json
{
    public static readonly JsonSerializerOptions Options = Create(false);
    public static readonly JsonSerializerOptions Indented = Create(true);

    static JsonSerializerOptions Create(bool indented)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = indented,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}

// ---- Job ----

public sealed record Job
{
    public required string Id { get; init; }
    public required string SourceSha256 { get; init; }
    public long SourceSize { get; init; }
    public required SourceRef Source { get; init; }
    public required OutputTarget Output { get; init; }
    public required JobPlan Plan { get; init; }
}

public sealed record SourceRef
{
    public required string Url { get; init; }
    public string? FileName { get; init; }
}

public sealed record OutputTarget
{
    /// <summary>S3-compatible service URL; null for AWS (then Region picks the endpoint).</summary>
    public string? Endpoint { get; init; }
    public string? Region { get; init; }
    public bool ForcePathStyle { get; init; } = true;
    public required string Bucket { get; init; }
    public required string AccessKeyId { get; init; }
    public required string SecretAccessKey { get; init; }
    public string? SessionToken { get; init; }
    public required string Prefix { get; init; }
}

public sealed record JobPlan
{
    public int SegmentSeconds { get; init; } = 6;
    public string Preset { get; init; } = "slow";
    public IReadOnlyList<VideoRung> Video { get; init; } = [];
    public IReadOnlyList<AudioPlan> Audio { get; init; } = [];
    public IReadOnlyList<SubtitlePlan> Subtitles { get; init; } = [];
    public bool TonemapHdr { get; init; }
    public bool Deinterlace { get; init; }
}

public sealed record VideoRung
{
    public required string Id { get; init; }
    public string Codec { get; init; } = "h265";
    public int Width { get; init; }
    public int Height { get; init; }
    public double Crf { get; init; } = 22;
    public int? MaxKbps { get; init; }
}

public sealed record AudioPlan
{
    /// <summary>Index among the source's audio streams (ffmpeg 0:a:N).</summary>
    public int TrackIndex { get; init; }
    public string Codec { get; init; } = "aac";
    public int Kbps { get; init; } = 192;
    public int Channels { get; init; } = 2;
    public bool Normalize { get; init; } = true;
    public double LoudnessTarget { get; init; } = -16;
    public double TruePeak { get; init; } = -1.5;
}

public sealed record SubtitlePlan
{
    /// <summary>Index among the source's subtitle streams (ffmpeg 0:s:N).</summary>
    public int TrackIndex { get; init; }
    public string Format { get; init; } = "webvtt";
}

// ---- Manifest ----

public sealed record Manifest
{
    public required string JobId { get; init; }
    public required string SourceSha256 { get; init; }
    public long DurationMs { get; init; }
    public IReadOnlyList<VideoOutput> Video { get; init; } = [];
    public IReadOnlyList<AudioOutput> Audio { get; init; } = [];
    public IReadOnlyList<SubtitleOutput> Subtitles { get; init; } = [];
    public string? BitrateKey { get; init; }
    public IReadOnlyList<ManifestFile> Files { get; init; } = [];
}

public sealed record VideoOutput
{
    public required string Id { get; init; }
    public required string Codec { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public double FrameRate { get; init; }
    public long BitRate { get; init; }
    public long PeakBitRate { get; init; }
    public required string Key { get; init; }
    public required string PlaylistKey { get; init; }
    public required string Codecs { get; init; }
    public long Size { get; init; }
}

public sealed record AudioOutput
{
    public int TrackIndex { get; init; }
    public required string Codec { get; init; }
    public int Channels { get; init; }
    public long BitRate { get; init; }
    public string? Language { get; init; }
    public string? Title { get; init; }
    public bool IsDefault { get; init; }
    public required string Key { get; init; }
    public required string PlaylistKey { get; init; }
    public required string Codecs { get; init; }
    public double? Loudness { get; init; }
    public long Size { get; init; }
}

public sealed record SubtitleOutput
{
    public int TrackIndex { get; init; }
    public required string Format { get; init; }
    public string? Language { get; init; }
    public string? Title { get; init; }
    public bool IsDefault { get; init; }
    public bool IsForced { get; init; }
    public required string Key { get; init; }
    public long Size { get; init; }
}

public sealed record ManifestFile(string Key, long Size, string Sha256);

// ---- Requests / responses ----

public sealed record HostInfo
{
    public string? Hostname { get; init; }
    public string? Os { get; init; }
    public string? Cpu { get; init; }
    public int Cores { get; init; }
    public long Memory { get; init; }
    public string? Gpu { get; init; }
}

public sealed record RegisterRequest(string JoinSecret, string Name, HostInfo Host);

public sealed record RegisterResponse(string WorkerId, string Token);

public sealed record HeartbeatRequest(int Slots, IReadOnlyList<string> Running, HostInfo Host, string Version);

public sealed record HeartbeatResponse(WorkerSettings? Settings);

public sealed record WorkerSettings(int? MaxSlots, int? CpuLimit, string? ReportUrl = null);

public sealed record ClaimRequest(int FreeSlots);

public enum JobPhase { Downloading, Transcoding, Merging, Uploading }

public sealed record ProgressRequest(JobPhase Phase, double Percent, double? Speed = null);

public sealed record CompleteRequest(Manifest Manifest);

public sealed record FailRequest(string Error, string? Log = null);

// ---- Remote report (backend /report/v1, used when MediaCenter is unreachable) ----

public sealed record ReportCompleteRequest(string Prefix, Manifest Manifest);

public sealed record ReportFailRequest(string Prefix, string Error, string? Log);

public sealed record ReportResponse(long Seq);
