using System.Buffers.Binary;
using RecursiveAI.OneMedia.IsoBmff;

namespace RecursiveAI.OneMedia.Tests.IsoBmffSupport;

// Movie fragments whose field boxes are shorter than their version and flags call for, and offsets at the edge of 64 bits.
public class IsoFragmentBoundsTests
{
    private static byte[] Box(string type, params byte[][] parts)
    {
        byte[] payload = parts.SelectMany(p => p).ToArray();
        return [.. U32((uint)payload.Length + 8), .. System.Text.Encoding.ASCII.GetBytes(type), .. payload];
    }

    private static byte[] U32(uint v)
    {
        byte[] b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        return b;
    }

    private static byte[] U64(ulong v) => [.. U32((uint)(v >> 32)), .. U32((uint)v)];

    private static byte[] Tfhd(uint flags, params byte[][] fields) => Box("tfhd", [U32(flags), U32(1), .. fields]);

    private static readonly byte[] Tfdt = Box("tfdt", U32(0), U32(0));

    // One sample of 4 bytes and 1024 ticks; the data offset points at the payload of the mdat that follows the moof.
    private static byte[] Trun(int moofLength) => Box("trun", U32(0x000301), U32(1), U32((uint)moofLength + 8), U32(1024), U32(4));

    // ftyp and moov of the AAC fixture (one track, id 1), then the fragment.
    private static byte[] File(params byte[][] trafChildren)
    {
        byte[] source = System.IO.File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "segments", "audio-aac.mp4"));
        int init = source.AsSpan().IndexOf("moof"u8) - 4;
        byte[] moof = Box("moof", Box("mfhd", U32(0), U32(1)), Box("traf", trafChildren));
        return [.. source[..init], .. moof, .. Box("mdat", [1, 2, 3, 4])];
    }

    private static int MoofLength(params byte[][] others) => 8 + 16 + 8 + others.Sum(o => o.Length) + 28;

    private static (int Packets, List<MediaDefect> Defects) Read(byte[] file, bool forward)
    {
        using IsoBmffDemuxer demuxer = forward
            ? IsoBmffDemuxer.Open(new StreamForwardSource(new MemoryStream(file)))
            : IsoBmffDemuxer.Open(new MemoryMediaSource(file));
        int packets = 0;
        while (demuxer.TryReadPacket(out _))
        {
            packets++;
        }

        if (!forward)
        {
            demuxer.Seek(new MediaTime(1, 1));
            demuxer.Seek(MediaTime.Zero);
            while (demuxer.TryReadPacket(out _))
            {
            }
        }

        return (packets, [.. demuxer.Defects]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheHandBuiltFragmentIsSound(bool forward)
    {
        byte[] tfhd = Tfhd(0x020000);
        (int packets, List<MediaDefect> defects) = Read(File(tfhd, Tfdt, Trun(MoofLength(tfhd, Tfdt))), forward);
        Assert.Equal(1, packets);
        Assert.Empty(defects);
    }

    public static TheoryData<uint, int> ShortHeaders => new()
    {
        // flags, payload bytes: each is shorter than the version, flags, track id and the optional fields the flags announce.
        { 0x020000, 4 }, { 0x000001, 8 }, { 0x000001, 12 }, { 0x020002, 8 }, { 0x020008, 8 }, { 0x020010, 8 }, { 0x020020, 8 }, { 0x02003A, 20 },
    };

    [Theory]
    [MemberData(nameof(ShortHeaders))]
    public void ATrackFragmentHeaderShorterThanItsFlagsIsADefect(uint flags, int payload)
    {
        byte[] full = [.. U32(flags), .. U32(1), .. new byte[24]];
        byte[] tfhd = Box("tfhd", full[..payload]);
        foreach (bool forward in new[] { false, true })
        {
            (int packets, List<MediaDefect> defects) = Read(File(tfhd, Tfdt, Trun(MoofLength(tfhd, Tfdt))), forward);
            Assert.Equal(0, packets);
            Assert.Contains(defects, d => d is { Code: "isobmff.tfhd-short", Severity: DefectSeverity.Error, Kind: DefectKind.Truncated });
        }
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(1, 8)]
    public void ADecodeTimeBoxShorterThanItsVersionIsADefectAndIsNotRead(byte version, int payload)
    {
        byte[] tfhd = Tfhd(0x020000);
        byte[] tfdt = Box("tfdt", new byte[] { version, 0, 0, 0, 0, 0, 0, 0 }[..payload]);
        foreach (bool forward in new[] { false, true })
        {
            using IsoBmffDemuxer demuxer = IsoBmffDemuxer.Open(new MemoryMediaSource(File(tfhd, tfdt, Trun(MoofLength(tfhd, tfdt)))));
            Assert.True(demuxer.TryReadPacket(out PacketView packet));
            Assert.Equal(0, packet.Info.Dts.Ticks);
            Assert.Contains(demuxer.Defects, d => d is { Code: "isobmff.tfdt-short", Severity: DefectSeverity.Error });
        }
    }

    [Theory]
    [InlineData(0x000301u, 4)]
    [InlineData(0x000001u, 8)]
    [InlineData(0x000004u, 8)]
    [InlineData(0x000305u, 12)]
    public void ATrackRunShorterThanItsFixedFieldsIsADefect(uint flags, int payload)
    {
        byte[] tfhd = Tfhd(0x020000);
        byte[] full = [.. U32(flags), .. U32(1), .. new byte[8]];
        byte[] trun = Box("trun", full[..payload]);

        // The box after the short one is what a reader without the check would take the missing fields from.
        byte[] next = Box("free", new byte[32]);
        foreach (bool forward in new[] { false, true })
        {
            (int packets, List<MediaDefect> defects) = Read(File(tfhd, Tfdt, trun, next), forward);
            Assert.Equal(0, packets);
            Assert.Contains(defects, d => d is { Code: "isobmff.trun-short", Severity: DefectSeverity.Error });

            // And with nothing at all after it.
            Assert.Contains(Read(File(tfhd, Tfdt, trun), forward).Defects, d => d.Code == "isobmff.trun-short");
        }
    }

    // The same offsets in the sample tables of a file without fragments (a co64 box).
    [Fact]
    public void AChunkOffsetThatWouldOverflowIsADefect()
    {
        byte[] source = System.IO.File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "segments", "audio-aac.mp4"));
        int moov = source.AsSpan().IndexOf("moov"u8) - 4;
        int end = moov + (int)BinaryPrimitives.ReadUInt32BigEndian(source.AsSpan(moov));
        byte[] file = [.. source[..moov], .. WithOneSample(source[moov..end], 0x7FFFFFFFFFFFFFFCUL)];
        using IsoBmffDemuxer demuxer = IsoBmffDemuxer.Open(new StreamMediaSource(new MemoryStream(file)));
        Assert.False(demuxer.TryReadPacket(out _));
        Assert.Contains(demuxer.Defects, d => d.Code == "isobmff.sample-past-eof");
    }

    // Rebuilds a movie box with a sample table of one 4-byte sample at the offset, and without its movie extends box.
    private static byte[] WithOneSample(byte[] box, ulong offset)
    {
        string type = System.Text.Encoding.ASCII.GetString(box, 4, 4);
        if (type is not ("moov" or "trak" or "mdia" or "minf" or "stbl"))
        {
            return box;
        }

        List<byte[]> children = [];
        for (int at = 8; at < box.Length;)
        {
            int size = (int)BinaryPrimitives.ReadUInt32BigEndian(box.AsSpan(at));
            string child = System.Text.Encoding.ASCII.GetString(box, at + 4, 4);
            if (child is not ("mvex" or "stts" or "stsc" or "stsz" or "stco"))
            {
                children.Add(WithOneSample(box[at..(at + size)], offset));
            }

            at += size;
        }

        if (type == "stbl")
        {
            children.Add(Box("stts", U32(0), U32(1), U32(1), U32(1024)));
            children.Add(Box("stsc", U32(0), U32(1), U32(1), U32(1), U32(1)));
            children.Add(Box("stsz", U32(0), U32(4), U32(1)));
            children.Add(Box("co64", U32(0), U32(1), U64(offset)));
        }

        return Box(type, [.. children]);
    }

    // Offsets whose sum with a sample's size passes long.MaxValue. A MemoryStream refuses a position past int.MaxValue, and a file refuses
    // one past what the system can express, so a bound check that wraps lets those exceptions out.
    [Theory]
    [InlineData(0x7FFFFFFFFFFFFFFEUL)]
    [InlineData(0x7FFFFFFFFFFFFFFCUL)]
    public void ASampleOffsetThatWouldOverflowIsADefect(ulong baseOffset)
    {
        byte[] tfhd = Tfhd(0x000001, U64(baseOffset));
        byte[] file = File(tfhd, Tfdt, Box("trun", U32(0x000301), U32(1), U32(0), U32(1024), U32(4)));
        string path = Path.GetTempFileName();
        try
        {
            System.IO.File.WriteAllBytes(path, file);
            foreach (Func<IsoBmffDemuxer> open in new Func<IsoBmffDemuxer>[]
            {
                () => IsoBmffDemuxer.Open(new MemoryMediaSource(file)),
                () => IsoBmffDemuxer.Open(new StreamMediaSource(new MemoryStream(file))),
                () => IsoBmffDemuxer.Open(FileMediaSource.Open(path)),
                () => IsoBmffDemuxer.Open(new StreamForwardSource(new MemoryStream(file))),
            })
            {
                using IsoBmffDemuxer demuxer = open();
                Assert.False(demuxer.TryReadPacket(out _));
                Assert.Contains(demuxer.Defects, d => d is { Code: "isobmff.sample-past-eof", Severity: DefectSeverity.Error });
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }
}
