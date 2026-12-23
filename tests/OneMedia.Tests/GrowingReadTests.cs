using System.Buffers.Binary;
using RecursiveAI.OneMedia.Asf;
using RecursiveAI.OneMedia.Avi;
using RecursiveAI.OneMedia.Flac;
using RecursiveAI.OneMedia.Flv;
using RecursiveAI.OneMedia.Tests.Avi;

namespace RecursiveAI.OneMedia.Tests;

// Past the first step a buffer grows while it is filled: what was already in it must still be there, in valid files.
public class GrowingReadTests
{
    private const int Big = 9 << 20;

    // Differs from one position to the next, so bytes that are lost, repeated or moved show.
    private static byte[] Pattern(int length, int seed)
    {
        byte[] b = new byte[length];
        new Random(seed).NextBytes(b);
        return b;
    }

    private static List<byte[]> Packets(IDemuxer demuxer)
    {
        using (demuxer)
        {
            List<byte[]> packets = [];
            while (demuxer.TryReadPacket(out PacketView p))
            {
                packets.Add(p.Data.ToArray());
            }

            Assert.DoesNotContain(demuxer.Defects, d => d.Severity == DefectSeverity.Error);
            return packets;
        }
    }

    private static StreamForwardSource Forward(byte[] file) => new(new MemoryStream(file));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnAviHeaderListAndChunkArriveWhole(bool forward)
    {
        AviBuilder avi = new() { InfoList = AviBuilder.List("LIST", "INFO", AviBuilder.Chunk("ICMT", Pattern(Big, 1))) };
        avi.Streams.Add(new("vids", "MJPG", 1, 25, 0, AviBuilder.Bitmap(64, 48, "MJPG")));
        byte[][] chunks = [Pattern(100, 2), Pattern(Big + 1, 3), Pattern(101, 4)];
        avi.Chunks.AddRange(chunks.Select(c => new AviBuilder.ChunkSpec(0, c)));
        byte[] file = avi.Build();

        List<byte[]> read = Packets(forward ? AviDemuxer.Open(Forward(file)) : AviDemuxer.Open(new MemoryMediaSource(file)));

        Assert.Equal(chunks, read);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnAsfPacketAndObjectArriveWhole(bool forward)
    {
        byte[] video = Pattern(Big, 5);
        const int Fragment = 400;
        AsfBuilder asf = new();
        // With a seekable source, the largest packet stated is over the first step, so the packet buffer grows too.
        asf.AddFileProperties(minPacket: AsfBuilder.PacketSize, maxPacket: forward ? AsfBuilder.PacketSize : 8u << 20).AddVideoStream(1);
        for (int at = 0; at < Big; at += Fragment)
        {
            asf.AddPacket(false, new AsfBuilder.Payload(1, true, 1, (uint)at, Big, 1000, video[at..Math.Min(Big, at + Fragment)]));
        }

        byte[] file = asf.Build();

        List<byte[]> read = Packets(forward ? AsfDemuxer.Open(Forward(file)) : AsfDemuxer.Open(new MemoryMediaSource(file)));

        Assert.Equal(video, Assert.Single(read));
    }

    private static byte[] FlvTag(byte type, byte[] data, int ms)
    {
        byte[] tag = new byte[11 + data.Length + 4];
        BinaryPrimitives.WriteUInt32BigEndian(tag, (uint)data.Length);
        tag[0] = type;
        BinaryPrimitives.WriteUInt32BigEndian(tag.AsSpan(4), (uint)ms << 8);
        data.CopyTo(tag, 11);
        BinaryPrimitives.WriteUInt32BigEndian(tag.AsSpan(11 + data.Length), (uint)(11 + data.Length));
        return tag;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnFlvTagArrivesWhole(bool forward)
    {
        byte[][] frames = [Pattern(100, 6), Pattern(Big, 7), Pattern(101, 8)];
        byte[] file = [.. "FLV"u8, 1, 4, 0, 0, 0, 9, 0, 0, 0, 0, .. frames.SelectMany((f, i) => FlvTag(8, [0x2F, .. f], i * 26))];

        List<byte[]> read = Packets(forward ? FlvDemuxer.Open(Forward(file)) : FlvDemuxer.Open(new MemoryMediaSource(file)));

        Assert.Equal(frames, read);
    }

    private static byte[] SyncSafe(int n) => [(byte)((n >> 21) & 0x7F), (byte)((n >> 14) & 0x7F), (byte)((n >> 7) & 0x7F), (byte)(n & 0x7F)];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFlacId3TagAndCommentBlockArriveWhole(bool forward)
    {
        byte[] flac = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "xiph-flv", "tags.flac"));
        string value = new([.. Pattern(Big, 9).Select(b => (char)('a' + (b % 26)))]);
        byte[] entry = System.Text.Encoding.ASCII.GetBytes("BIG=" + value);
        byte[] comment = new byte[12 + entry.Length]; // empty vendor, one comment
        BinaryPrimitives.WriteInt32LittleEndian(comment.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(comment.AsSpan(8), entry.Length);
        entry.CopyTo(comment, 12);

        // An ID3v2.4 tag with one large text frame, then the marker, STREAMINFO, the comment block and the original audio.
        byte[] text = [3, .. "ID\0"u8, .. System.Text.Encoding.ASCII.GetBytes(value)];
        byte[] id3 = [.. "ID3"u8, 4, 0, 0, .. SyncSafe(text.Length + 10), .. "TXXX"u8, .. SyncSafe(text.Length), 0, 0, .. text];
        int audio = 4;
        bool last;
        do
        {
            last = (flac[audio] & 0x80) != 0;
            audio += 4 + ((flac[audio + 1] << 16) | (flac[audio + 2] << 8) | flac[audio + 3]);
        }
        while (!last);

        byte[] info = flac[..42];
        info[4] &= 0x7F;
        byte[] file = [.. id3, .. info, 0x84, (byte)(comment.Length >> 16), (byte)(comment.Length >> 8), (byte)comment.Length, .. comment, .. flac[audio..]];

        using FlacDemuxer demuxer = forward ? FlacDemuxer.Open(Forward(file)) : FlacDemuxer.Open(new MemoryMediaSource(file));
        var tags = demuxer.ReadMetadata().NativeTags;
        Assert.Equal(value, tags.Single(t => t.Key == "BIG").Text);
        Assert.Equal(id3, tags.Single(t => t.Key == "ID3v2").ReadValue());
        Assert.Equal(Packets(FlacDemuxer.Open(new MemoryMediaSource(flac))), Packets(demuxer));
    }
}
