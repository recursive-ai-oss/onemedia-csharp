using RecursiveAI.OneMedia.Matroska;
using static RecursiveAI.OneMedia.Tests.Ebl;

namespace RecursiveAI.OneMedia.Tests;

public class MatroskaColourAndAlphaTests
{
    // A WebM file with one HDR10 VP9 track and one frame that carries an alpha plane as BlockAdditional.
    private static byte[] File() => Cat(
        El(0x1A45DFA3, S(0x4282, "webm")),
        El(0x18538067,
            El(0x1549A966, U(0x2AD7B1, 1_000_000)),
            El(0x1654AE6B, El(0xAE, U(0xD7, 1), U(0x73C5, 1), U(0x83, 1), S(0x86, "V_VP9"),
                El(0xE0, U(0xB0, 64), U(0xBA, 48), U(0x53C0, 1),
                    El(0x55B0, U(0x55B1, 9), U(0x55BA, 16), U(0x55BB, 9), U(0x55B9, 1), U(0x55BC, 1000), U(0x55BD, 400),
                        El(0x55D0, F64(0x55D1, 0.708), F64(0x55D9, 1000)))))),
            El(0x1F43B675, U(0xE7, 0),
                El(0xA0, Bin(0xA1, [0x81, 0, 0, 0, 1, 2, 3]), El(0x75A1, El(0xA6, U(0xEE, 1), Bin(0xA5, [7, 8, 9])))))));

    [Fact]
    public void TheColourElementDescribesTheTrack()
    {
        using MatroskaDemuxer demuxer = MatroskaDemuxer.Open(new MemoryMediaSource(File()));
        MediaTrack track = demuxer.Tracks[0];
        ColorInfoIs(track);
        MatroskaColour colour = demuxer.Entries[0].Video!.Value.Colour!;
        Assert.Equal((1000L, 400L), (colour.MaxCll, colour.MaxFall));
        Assert.Equal((0.708, 1000.0, null), (colour.Mastering!.RedX, colour.Mastering.LuminanceMax, colour.Mastering.RedY));
    }

    private static void ColorInfoIs(MediaTrack track)
    {
        Assert.Equal(new RecursiveAI.OneMedia.Codecs.ColorInfo(true, 9, 16, 9, false), track.Video!.Value.Color);
        Assert.Equal(track.Video!.Value.Color, track.DescribeCodec()!.Color);
        Assert.Equal("vp9", track.Rfc6381Codec());
    }

    [Fact]
    public void TheSegmentParserGivesTheAlphaPlaneAndTheColour()
    {
        using SegmentParser parser = new(MediaFormatId.Matroska);
        parser.Append(File());
        List<byte[]> alpha = [];
        SegmentEvent e;
        while ((e = parser.Read()) != SegmentEvent.NeedData)
        {
            if (e == SegmentEvent.Packet)
            {
                Assert.Equal([1, 2, 3], parser.Current.Data.ToArray());
                alpha.Add(parser.LastBlockAdditional.ToArray());
            }
        }

        Assert.Equal([7, 8, 9], Assert.Single(alpha));
        ColorInfoIs(parser.Tracks[0]);
    }
}
