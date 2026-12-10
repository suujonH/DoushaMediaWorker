using DoushaMediaWorker.Hls;
using DoushaMediaWorker.Media;
using DoushaMediaWorker.Update;

namespace DoushaMediaWorker.Tests;

public class PlaylistTests
{
    [Fact]
    public void ByteRangePlaylist_PointsEverySegmentIntoOneFile()
    {
        var text = ByteRangePlaylist.Build("1080-h265.mp4", 812,
        [
            new SegmentRange(812, 1000, 6.006),
            new SegmentRange(1812, 2000, 6.006),
            new SegmentRange(3812, 500, 2.5),
        ]);

        Assert.Equal(
            "#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:6\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:VOD\n" +
            "#EXT-X-INDEPENDENT-SEGMENTS\n#EXT-X-MAP:URI=\"1080-h265.mp4\",BYTERANGE=\"812@0\"\n" +
            "#EXTINF:6.006000,\n#EXT-X-BYTERANGE:1000@812\n1080-h265.mp4\n" +
            "#EXTINF:6.006000,\n#EXT-X-BYTERANGE:2000@1812\n1080-h265.mp4\n" +
            "#EXTINF:2.500000,\n#EXT-X-BYTERANGE:500@3812\n1080-h265.mp4\n" +
            "#EXT-X-ENDLIST\n", text);
    }

    [Fact]
    public void ByteRangePlaylist_TargetDurationIsRoundedMaximum()
    {
        var text = ByteRangePlaylist.Build("a.mp4", 10, [new SegmentRange(10, 5, 6.6), new SegmentRange(15, 5, 4)]);
        Assert.Contains("#EXT-X-TARGETDURATION:7\n", text);
    }
}

public class LoudnessTests
{
    [Theory]
    [InlineData(192, 128_000L, 128)]
    [InlineData(192, 320_000L, 192)]
    [InlineData(192, null, 192)]
    [InlineData(192, 0L, 192)]
    [InlineData(192, 8_000L, 16)]
    public void CapKbps_NeverAboveSource(int requested, long? source, int expected) =>
        Assert.Equal(expected, Loudness.CapKbps(requested, source));

    [Fact]
    public void Parse_ReadsLastJsonBlock()
    {
        const string stderr = """
            [Parsed_loudnorm_0 @ 000001]
            {
            	"input_i" : "-27.61",
            	"input_tp" : "-4.47",
            	"input_lra" : "18.06",
            	"input_thresh" : "-39.20",
            	"output_i" : "-16.58",
            	"output_tp" : "-1.50",
            	"output_lra" : "14.78",
            	"output_thresh" : "-27.71",
            	"normalization_type" : "dynamic",
            	"target_offset" : "0.58"
            }
            """;
        var m = Loudness.Parse(stderr);
        Assert.Equal(new LoudnessMeasure(-27.61, -4.47, 18.06, -39.20, 0.58), m);
    }

    [Fact]
    public void Parse_SilenceGivesNull()
    {
        const string stderr = """{ "input_i" : "-inf", "input_tp" : "-inf", "input_lra" : "0.00", "input_thresh" : "-70.00", "target_offset" : "inf" }""";
        Assert.Null(Loudness.Parse(stderr));
    }
}

public class UpdaterTests
{
    [Theory]
    [InlineData("v1.2.0", "1.1.9", true)]
    [InlineData("v1.2.0", "1.2.0", false)]
    [InlineData("v1.2.0", "1.2.0-rc1", true)]
    [InlineData("v1.1.0", "1.2.0", false)]
    public void IsNewer(string candidate, string current, bool expected) =>
        Assert.Equal(expected, Updater.IsNewer(candidate, current));
}
