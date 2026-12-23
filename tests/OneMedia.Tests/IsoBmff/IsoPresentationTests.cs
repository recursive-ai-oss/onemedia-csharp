using System.Buffers.Binary;
using System.Text;
using RecursiveAI.OneMedia.Tests.IsoBmffSupport;
using static RecursiveAI.OneMedia.Tests.IsoBmffSupport.Mp4Builder;

namespace RecursiveAI.OneMedia.Tests;

// What an MP4 file presents: edit lists, gapless trimming, external media, and the descriptions that go with a track.
public class IsoPresentationTests
{
    // Sets the duration field of the version 0 "mvhd" or "mdhd" box, the first of its kind in the file.
    private static void SetDuration(byte[] file, string box, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(file.AsSpan().IndexOf(Encoding.Latin1.GetBytes(box)) + 20), value);

    private static MediaFile Open(TrackSpec track, uint mediaDuration, byte[]? moovBoxes = null)
    {
        byte[] file = Build([track], true, extraMoovBoxes: moovBoxes).ToArray([track]);
        SetDuration(file, "mvhd", 0);
        SetDuration(file, "mdhd", mediaDuration);
        return MediaFile.Open(new MemoryMediaSource(file));
    }

    private static List<(long Pts, bool Discard)> Packets(MediaFile media)
    {
        List<(long, bool)> packets = [];
        while (media.Demuxer!.TryReadPacket(out PacketView p))
        {
            packets.Add((p.Info.Pts.Ticks, (p.Info.Flags & PacketAttributes.Discard) != 0));
        }

        return packets;
    }

    [Fact]
    public void MediaKeptInAnotherFileIsReportedAndNotRead()
    {
        TrackSpec here = new() { Id = 1, SampleCount = 3 };
        TrackSpec elsewhere = new() { Id = 2, Handler = "soun", SampleCount = 3, DataReferenceFlags = 0, DataReferenceLocation = "other.mp4" };
        byte[] file = Build([here, elsewhere], true).ToArray([here, elsewhere]);
        using MediaFile media = MediaFile.Open(new MemoryMediaSource(file));
        Assert.Contains(media.Defects, d => d.Kind == DefectKind.Unsupported && d.Code == "isobmff.external-data");
        int count = 0;
        while (media.Demuxer!.TryReadPacket(out PacketView p))
        {
            Assert.Equal(0, p.Info.TrackIndex);
            count++;
        }

        Assert.Equal(3, count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AnUnflaggedReferenceThatNamesNoFileIsThisFile(string? location)
    {
        TrackSpec video = new() { SampleCount = 3, DataReferenceFlags = 0, DataReferenceLocation = location };
        using MediaFile media = Open(video, 120);
        Assert.DoesNotContain(media.Defects, d => d.Code == "isobmff.external-data");
        Assert.Equal(3, Packets(media).Count);
    }

    [Theory]
    [InlineData("nclx", true)]
    [InlineData("nclc", false)]
    public void TheColourBoxDescribesTheTrack(string type, bool fullRange)
    {
        byte[] colr = Box("colr", Encoding.ASCII.GetBytes(type), U16(9), U16(16), U16(9), type == "nclx" ? [0x80] : []);
        byte[] plain = DefaultVideoEntry();
        byte[] entry = Box("avc1", plain[8..], colr);
        TrackSpec video = new() { SampleCount = 2, SampleEntries = entry };
        using MediaFile media = Open(video, 80);
        RecursiveAI.OneMedia.Codecs.ColorInfo expected = new(true, 9, 16, 9, fullRange);
        Assert.Equal(expected, media.Tracks[0].Video!.Value.Color);
        Assert.Equal(expected, media.Tracks[0].DescribeCodec()!.Color);
    }

    [Fact]
    public void FrameRateComesFromTheSampleDurations()
    {
        // The media header counts the composition offset too.
        TrackSpec video = new() { SampleCount = 10, DurationOf = _ => 100, CompositionOffsetOf = _ => 100 };
        using MediaFile media = Open(video, 1100);
        VideoTrackInfo info = media.Tracks[0].Video!.Value;
        Assert.Equal((10, 1), (info.FrameRateNumerator, info.FrameRateDenominator));
    }

    [Fact]
    public void AnEditThatEndsEarlySetsTheDurationAndDiscardsTheFramesPastIt()
    {
        TrackSpec video = new() { SampleCount = 5, Edits = [(120, 40)] };
        using MediaFile media = Open(video, 200);
        Assert.Equal(new MediaTime(120, 1000), media.Tracks[0].Duration);
        Assert.Equal(new MediaTime(200, 1000), media.Tracks[0].MediaDuration);
        Assert.Equal(TimeSpan.FromMilliseconds(120), media.Duration);
        Assert.Equal([(0, true), (40, false), (80, false), (120, false), (160, true)], Packets(media));
    }

    [Fact]
    public void ALeadingEmptyEditCountsInTheDuration()
    {
        TrackSpec video = new() { SampleCount = 3, Edits = [(100, -1), (120, 0)] };
        using MediaFile media = Open(video, 120);
        Assert.Equal(new MediaTime(220, 1000), media.Tracks[0].Duration);
        Assert.Equal(TimeSpan.FromMilliseconds(220), media.Duration);
        Assert.DoesNotContain(Packets(media), p => p.Discard);
    }

    [Fact]
    public void FramesBetweenEditsAreDiscarded()
    {
        TrackSpec video = new() { SampleCount = 6, Edits = [(80, 0), (80, 160)] };
        using MediaFile media = Open(video, 240);
        Assert.Equal(new MediaTime(160, 1000), media.Tracks[0].Duration);
        Assert.Equal([false, false, true, true, false, false], Packets(media).Select(p => p.Discard));
    }

    [Fact]
    public void TheGaplessTagSetsTheDurationToTheRealFrames()
    {
        static byte[] Data(string text) => Box("data", U32(1, 0), Encoding.UTF8.GetBytes(text));
        byte[] tag = Box("----", Full("mean", 0, 0, Encoding.UTF8.GetBytes("com.apple.iTunes")), Full("name", 0, 0, Encoding.UTF8.GetBytes("iTunSMPB")),
            Data(" 00000000 00000840 000001F4 00000000000005CC 00000000 00000000"));
        byte[] udta = Box("udta", Full("meta", 0, 0, Full("hdlr", 0, 0, U32(0), Encoding.Latin1.GetBytes("mdir"), new byte[13]), Box("ilst", tag)));
        TrackSpec audio = new() { Handler = "soun", Timescale = 44100, SampleCount = 4, DurationOf = _ => 1024 };
        using MediaFile media = Open(audio, 4096, udta);
        Assert.Equal(new MediaTime(1484, 44100), media.Tracks[0].Duration);
        Assert.Equal(new MediaTime(4096, 44100), media.Tracks[0].MediaDuration);
    }

    [Fact]
    public void TheExtendedLanguageTagOverridesTheMediaHeader()
    {
        TrackSpec audio = new() { Handler = "soun", SampleCount = 2, ExtraMediaBoxes = Full("elng", 0, 0, Encoding.ASCII.GetBytes("pt-BR\0")) };
        using MediaFile media = Open(audio, 80);
        Assert.Equal("pt-BR", media.Tracks[0].Language);
    }

    [Theory]
    [InlineData(0x40, "mp4a.40.2")]
    [InlineData(0x67, "mp4a.67")]
    public void TheAacCodecStringNamesTheObjectType(byte objectType, string expected)
    {
        byte[] esds = Full("esds", 0, 0, [3, 0x19, 0, 1, 0, 4, 0x11, objectType, 0x15, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 5, 2, 0x12, 0x10, 6, 1, 2]);
        byte[] entry = Box("mp4a", new byte[6], U16(1), new byte[8], U16(2), U16(16), U16(0), U16(0), U32(44100u << 16), esds);
        TrackSpec audio = new() { Handler = "soun", SampleCount = 2, SampleEntries = entry };
        using MediaFile media = Open(audio, 80);
        Assert.Equal(expected, media.Tracks[0].Rfc6381Codec());
    }
}
