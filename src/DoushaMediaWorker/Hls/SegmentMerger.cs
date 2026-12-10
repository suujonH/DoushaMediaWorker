using System.Globalization;
using System.Text.RegularExpressions;
using DoushaMediaWorker.Media;

namespace DoushaMediaWorker.Hls;

/// <summary>The result of merging one output's segments.</summary>
public sealed record MergedOutput
{
    public required string File { get; init; }
    public required string Playlist { get; init; }
    public long Size { get; init; }
    public long InitLength { get; init; }
    public double DurationSeconds { get; init; }
    public long BitRate { get; init; }
    public long PeakBitRate { get; init; }
    public required byte[] Init { get; init; }
    public required IReadOnlyList<SegmentRange> Segments { get; init; }

    /// <summary>Kilobits in each second of the timeline.</summary>
    public required IReadOnlyList<long> KbpsPerSecond { get; init; }
}

/// <summary>Joins init.mp4 + NNNNN.m4s of a segment directory into one fMP4 file and writes its byte-range playlist.</summary>
public static partial class SegmentMerger
{
    public const string FirstInit = "init0.mp4";

    [GeneratedRegex(@"^(\d+)\.m4s$")]
    private static partial Regex SegmentName();

    /// <summary>The complete segment files of dir in order (numbers 0..n-1 without gaps; anything after a gap is ignored).</summary>
    public static List<string> Segments(string dir)
    {
        if (!Directory.Exists(dir)) return [];
        var byNumber = new Dictionary<int, string>();
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            var m = SegmentName().Match(Path.GetFileName(file));
            if (m.Success) byNumber[int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)] = file;
        }

        var list = new List<string>();
        for (var i = 0; byNumber.TryGetValue(i, out var f); i++) list.Add(f);
        return list;
    }

    public static MergedOutput Merge(string segmentDir, string outFile, string playlistFile)
    {
        // A resumed run rewrites init.mp4; the first run's copy (init0.mp4) matches the earliest segments.
        var initPath = Path.Combine(segmentDir, FirstInit);
        if (!File.Exists(initPath)) initPath = Path.Combine(segmentDir, "init.mp4");
        var init = File.ReadAllBytes(initPath);
        var timing = Fmp4.ReadInit(init);
        var files = Segments(segmentDir);
        if (files.Count == 0) throw new InvalidDataException($"{segmentDir} 没有分段");

        Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
        var tmp = outFile + ".tmp";
        var ranges = new List<SegmentRange>();
        var bitsPerSecond = new List<long>();
        long offset = init.Length;
        long mediaBytes = 0;
        double total = 0, peak = 0;
        var sequence = 1;
        long? end = null;

        using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            output.Write(init);
            foreach (var file in files)
            {
                var data = File.ReadAllBytes(file);
                // Lay the fragments end to end: the first keeps its decode time, the rest follow without gap.
                var samples = Fmp4.ReadSamples(data, timing, end);
                if (samples.Count > 0) end = samples[^1].DecodeTime + samples[^1].Duration;
                sequence = Fmp4.RenumberFragments(data, sequence);
                output.Write(data);

                var duration = samples.Sum(s => (double)s.Duration) / timing.Timescale;
                ranges.Add(new SegmentRange(offset, data.Length, duration));
                offset += data.Length;
                mediaBytes += data.Length;
                total += duration;
                if (duration > 0) peak = Math.Max(peak, data.Length * 8.0 / duration);

                foreach (var s in samples)
                {
                    var second = (int)Math.Max(0, Math.Floor((double)s.DecodeTime / timing.Timescale));
                    while (bitsPerSecond.Count <= second) bitsPerSecond.Add(0);
                    bitsPerSecond[second] += s.Size * 8L;
                }
            }
        }

        File.Move(tmp, outFile, true);
        var playlist = ByteRangePlaylist.Build(Path.GetFileName(outFile), init.Length, ranges);
        File.WriteAllText(playlistFile, playlist);

        return new MergedOutput
        {
            File = outFile,
            Playlist = playlistFile,
            Size = offset,
            InitLength = init.Length,
            DurationSeconds = total,
            BitRate = total > 0 ? (long)Math.Round(mediaBytes * 8 / total) : 0,
            PeakBitRate = (long)Math.Round(peak),
            Init = init,
            Segments = ranges,
            KbpsPerSecond = bitsPerSecond.Select(b => (long)Math.Round(b / 1000.0)).ToList(),
        };
    }
}
