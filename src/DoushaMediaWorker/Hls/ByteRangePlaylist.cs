using System.Globalization;
using System.Text;

namespace DoushaMediaWorker.Hls;

/// <summary>A segment inside the merged file: its byte range and duration in seconds.</summary>
public sealed record SegmentRange(long Offset, long Length, double Duration);

/// <summary>A VOD media playlist pointing into one fMP4 file with EXT-X-BYTERANGE.</summary>
public static class ByteRangePlaylist
{
    public static string Build(string uri, long initLength, IReadOnlyList<SegmentRange> segments)
    {
        static string I(long v) => v.ToString(CultureInfo.InvariantCulture);

        // EXTINF rounded to the nearest integer must not exceed the target duration (RFC 8216 4.3.3.1).
        var target = segments.Count == 0 ? 1 : Math.Max(1, segments.Max(s => (int)Math.Round(s.Duration, MidpointRounding.AwayFromZero)));
        var text = new StringBuilder();
        text.Append("#EXTM3U\n");
        text.Append("#EXT-X-VERSION:7\n");
        text.Append(CultureInfo.InvariantCulture, $"#EXT-X-TARGETDURATION:{target}\n");
        text.Append("#EXT-X-MEDIA-SEQUENCE:0\n");
        text.Append("#EXT-X-PLAYLIST-TYPE:VOD\n");
        text.Append("#EXT-X-INDEPENDENT-SEGMENTS\n");
        text.Append(CultureInfo.InvariantCulture, $"#EXT-X-MAP:URI=\"{uri}\",BYTERANGE=\"{I(initLength)}@0\"\n");
        foreach (var s in segments)
        {
            text.Append(CultureInfo.InvariantCulture, $"#EXTINF:{s.Duration:0.000000},\n");
            text.Append(CultureInfo.InvariantCulture, $"#EXT-X-BYTERANGE:{I(s.Length)}@{I(s.Offset)}\n");
            text.Append(uri).Append('\n');
        }

        text.Append("#EXT-X-ENDLIST\n");
        return text.ToString();
    }
}
