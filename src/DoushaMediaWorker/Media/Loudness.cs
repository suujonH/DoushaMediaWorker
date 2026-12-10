using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DoushaMediaWorker.Media;

/// <summary>What the first loudnorm pass measured.</summary>
public sealed record LoudnessMeasure(double InputI, double InputTp, double InputLra, double InputThresh, double TargetOffset);

/// <summary>EBU R128 two-pass loudnorm and the audio bit-rate rule (ARCHITECTURE §2).</summary>
public static partial class Loudness
{
    public const double Lra = 11;

    /// <summary>Output kbps = min(requested, source); never above the source. Unknown source rate: the requested one.</summary>
    public static int CapKbps(int requestedKbps, long? sourceBitRate)
    {
        if (requestedKbps <= 0) requestedKbps = 128;
        if (sourceBitRate is not > 0) return requestedKbps;
        var source = (int)Math.Min(int.MaxValue, sourceBitRate.Value / 1000);
        return Math.Max(16, Math.Min(requestedKbps, source));
    }

    public static string MeasureFilter(double target, double truePeak) =>
        string.Create(CultureInfo.InvariantCulture, $"loudnorm=I={target}:TP={truePeak}:LRA={Lra}:print_format=json");

    public static string ApplyFilter(double target, double truePeak, LoudnessMeasure m) =>
        string.Create(CultureInfo.InvariantCulture,
            $"loudnorm=I={target}:TP={truePeak}:LRA={Lra}:measured_I={m.InputI}:measured_TP={m.InputTp}:measured_LRA={m.InputLra}:measured_thresh={m.InputThresh}:offset={m.TargetOffset}:linear=true:print_format=none");

    [GeneratedRegex("""\{[^{}]*"input_i"[^{}]*\}""", RegexOptions.Singleline)]
    private static partial Regex JsonBlock();

    [GeneratedRegex(@"\[out#0/[^\]]*\][^\n]*?audio:(\d+(?:\.\d+)?)(KiB|kB)")]
    private static partial Regex CopiedAudio();

    /// <summary>Bytes of the copied track from ffmpeg's final stats of output 0 (ffmpeg 7+); null when not found.</summary>
    public static long? ParseCopiedBytes(string stderr)
    {
        var m = CopiedAudio().Match(stderr);
        if (!m.Success) return null;
        return (long)(double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 1024);
    }

    /// <summary>The measure from the first pass's stderr; null when absent or the track is silent (-inf).</summary>
    public static LoudnessMeasure? Parse(string stderr)
    {
        var match = JsonBlock().Matches(stderr).LastOrDefault();
        if (match is null) return null;
        using var doc = JsonDocument.Parse(match.Value);
        double? Get(string name)
        {
            var s = doc.RootElement.TryGetProperty(name, out var v) ? v.GetString() : null;
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : null;
        }

        var i = Get("input_i");
        var tp = Get("input_tp");
        var lra = Get("input_lra");
        var thresh = Get("input_thresh");
        var offset = Get("target_offset");
        if (i is null || tp is null || lra is null || thresh is null || offset is null || i < -70) return null;
        return new LoudnessMeasure(i.Value, tp.Value, lra.Value, thresh.Value, offset.Value);
    }
}
