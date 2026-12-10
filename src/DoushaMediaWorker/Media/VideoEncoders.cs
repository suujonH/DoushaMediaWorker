using System.Globalization;

namespace DoushaMediaWorker.Media;

/// <summary>Encoder arguments of the video rungs.</summary>
public static class VideoEncoders
{
    public const string TenBit = "yuv420p10le";
    public const string EightBit = "yuv420p";

    static string F(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>
    /// An IDR at the start of every segment (closed GOP) and none forced elsewhere, so every segment starts on an IDR
    /// and a restart at a segment boundary produces the same cut points.
    /// </summary>
    public static IReadOnlyList<string> Keyframes(int segmentSeconds) =>
    [
        "-force_key_frames", string.Create(CultureInfo.InvariantCulture, $"expr:gte(t,n_forced*{segmentSeconds})"),
        "-g", "99999",
        "-forced-idr", "1",
    ];

    /// <summary>x265 10-bit at a CRF; with a cap the VBV holds the rate under it (buffer twice the cap).</summary>
    public static IReadOnlyList<string> X265(string preset, double crf, int? maxKbps, int segmentSeconds)
    {
        var x265 = "open-gop=0:log-level=error";
        if (maxKbps is > 0 and var cap)
            x265 += string.Create(CultureInfo.InvariantCulture, $":vbv-maxrate={cap}:vbv-bufsize={cap * 2}");
        return
        [
            .. Keyframes(segmentSeconds),
            "-c:v", "libx265", "-preset", preset, "-crf", F(crf), "-flags", "+cgop",
            "-x265-params", x265, "-profile:v", "main10", "-pix_fmt", TenBit, "-tag:v", "hvc1",
        ];
    }

    /// <summary>x264 8-bit High at a CRF; level and reference frames follow from size and frame rate, VBV keeps to the level.</summary>
    public static IReadOnlyList<string> X264(string preset, double crf, int? maxKbps, int width, int height, double frameRate, int segmentSeconds)
    {
        if (maxKbps <= 0) maxKbps = null;
        var level = AvcLevels.For(width, height, frameRate, maxKbps);
        var refs = AvcLevels.Refs(preset, level, width, height);
        var rate = maxKbps is { } cap ? Math.Min(cap, level.MaxKbps) : level.MaxKbps;
        var buffer = maxKbps is { } cap2 ? Math.Min(cap2 * 2, level.MaxCpbKbits) : level.MaxCpbKbits;
        var x264 = string.Create(CultureInfo.InvariantCulture,
            $"level={level.Idc / 10}.{level.Idc % 10}:ref={refs}:vbv-maxrate={rate}:vbv-bufsize={buffer}");
        return
        [
            .. Keyframes(segmentSeconds),
            "-c:v", "libx264", "-preset", preset, "-crf", F(crf), "-flags", "+cgop",
            "-x264-params", x264, "-profile:v", "high", "-pix_fmt", EightBit, "-tag:v", "avc1",
        ];
    }
}

/// <summary>An H.264 level with its High-profile limits (Idc 41 = level 4.1).</summary>
public sealed record AvcLevel(int Idc, int MaxMbps, int MaxFrameMbs, int MaxDpbMbs, int MaxKbps, int MaxCpbKbits);

public static class AvcLevels
{
    public static readonly IReadOnlyList<AvcLevel> Table =
    [
        new(30, 40500, 1620, 8100, 12500, 12500),
        new(31, 108000, 3600, 18000, 17500, 17500),
        new(32, 216000, 5120, 20480, 25000, 25000),
        new(41, 245760, 8192, 32768, 62500, 78125),
        new(42, 522240, 8704, 34816, 62500, 78125),
        new(50, 589824, 22080, 110400, 168750, 168750),
        new(51, 983040, 36864, 184320, 300000, 300000),
        new(52, 2073600, 36864, 184320, 300000, 300000),
    ];

    public static int FrameMbs(int width, int height) => ((width + 15) / 16) * ((height + 15) / 16);

    /// <summary>The lowest level that holds the size, frame rate and cap.</summary>
    public static AvcLevel For(int width, int height, double frameRate, int? maxKbps)
    {
        var mbs = FrameMbs(width, height);
        long w = (width + 15) / 16, h = (height + 15) / 16;
        foreach (var level in Table)
        {
            if (mbs <= level.MaxFrameMbs
                && w * w <= 8L * level.MaxFrameMbs && h * h <= 8L * level.MaxFrameMbs
                && mbs * frameRate <= level.MaxMbps + 1e-6
                && (maxKbps ?? 0) <= level.MaxKbps)
                return level;
        }

        throw new ArgumentException(string.Create(CultureInfo.InvariantCulture, $"H.264 没有能容纳 {width}x{height}@{frameRate} 的级别"));
    }

    public static int Refs(string preset, AvcLevel level, int width, int height)
    {
        var presetRefs = preset switch
        {
            "ultrafast" or "superfast" or "veryfast" => 1,
            "faster" or "fast" => 2,
            "medium" => 3,
            "slow" => 5,
            "slower" => 8,
            "veryslow" or "placebo" => 16,
            _ => 3,
        };
        return Math.Clamp(Math.Min(presetRefs, level.MaxDpbMbs / FrameMbs(width, height)), 1, 16);
    }
}

/// <summary>RFC 6381 codec strings read from init segments.</summary>
public static class CodecStrings
{
    /// <summary>hvc1.2.4.L120.90 style, from the hvcC box.</summary>
    public static string? Hevc(ReadOnlySpan<byte> init)
    {
        var box = init.IndexOf("hvcC"u8);
        var p = box + 4;
        if (box < 0 || p + 13 > init.Length) return null;

        var b = init[p + 1];
        var space = b >> 6;
        var tier = (b >> 5) & 1;
        var profile = b & 31;
        var compat = ((uint)init[p + 2] << 24) | ((uint)init[p + 3] << 16) | ((uint)init[p + 4] << 8) | init[p + 5];
        uint reversed = 0;
        for (var i = 0; i < 32; i++)
        {
            reversed = (reversed << 1) | (compat & 1);
            compat >>= 1;
        }

        var constraints = init.Slice(p + 6, 6).ToArray().ToList();
        while (constraints.Count > 0 && constraints[^1] == 0) constraints.RemoveAt(constraints.Count - 1);
        var level = init[p + 12];

        var text = new System.Text.StringBuilder("hvc1.");
        if (space > 0) text.Append("ABC"[space - 1]);
        text.Append(profile.ToString(CultureInfo.InvariantCulture)).Append('.');
        text.Append(reversed.ToString("X", CultureInfo.InvariantCulture)).Append('.');
        text.Append(tier == 1 ? 'H' : 'L').Append(level.ToString(CultureInfo.InvariantCulture));
        foreach (var c in constraints) text.Append('.').Append(c.ToString("X2", CultureInfo.InvariantCulture));
        return text.ToString();
    }

    /// <summary>avc1.640029 style, from the avcC box.</summary>
    public static string? Avc(ReadOnlySpan<byte> init)
    {
        var box = init.IndexOf("avcC"u8);
        var p = box + 4;
        if (box < 0 || p + 4 > init.Length || init[p] != 1) return null;
        return "avc1." + init[p + 1].ToString("X2", CultureInfo.InvariantCulture)
                       + init[p + 2].ToString("X2", CultureInfo.InvariantCulture)
                       + init[p + 3].ToString("X2", CultureInfo.InvariantCulture);
    }

    public static string Video(string codec, ReadOnlySpan<byte> init, int height) => codec == "h264"
        ? Avc(init) ?? "avc1.640028"
        : Hevc(init) ?? height switch
        {
            <= 720 => "hvc1.2.4.L93.90",
            <= 1080 => "hvc1.2.4.L120.90",
            <= 2160 => "hvc1.2.4.L150.90",
            _ => "hvc1.2.4.L153.90",
        };

    public static string Audio(string codec) => codec switch
    {
        "opus" => "Opus",
        "flac" => "fLaC",
        _ => "mp4a.40.2",
    };
}
