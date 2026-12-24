using System.Buffers.Binary;
using RecursiveAI.OneMedia.IsoBmff;
using RecursiveAI.OneMedia.Matroska;
using RecursiveAI.OneMedia.Tests.IsoBmffSupport;
using static RecursiveAI.OneMedia.Tests.Ebl;
using static RecursiveAI.OneMedia.Tests.IsoBmffSupport.Mp4Builder;

namespace RecursiveAI.OneMedia.Tests;

// Small files that could cost far more than their size: the packets, bytes and reads are bounded, whatever the time they take.
public class DemuxCostTests
{
    private sealed class CountingSource(byte[] data, long? length = null) : IMediaSource
    {
        public long BytesRead;

        public long Length => length ?? data.Length;

        public int Read(long offset, Span<byte> destination, CancellationToken cancellationToken = default)
        {
            int n = (int)Math.Clamp(data.Length - offset, 0, destination.Length);
            if (n > 0)
            {
                data.AsSpan((int)offset, n).CopyTo(destination);
            }

            BytesRead += n;
            return n;
        }

        public void Dispose()
        {
        }
    }

    private static byte[] Film(params byte[][] children) => Ebl.Cat(Header(), SegmentElement([InfoElement(), .. children]));

    [Fact]
    public void FixedSizeLacesWithNoFrameBytesGiveNoPackets()
    {
        byte[] laced = Simple(1, 0, 0x84, [255]); // 256 frames of no bytes
        byte[] file = Film(TracksElement(Track(1, 2, "A_AAC")), ClusterElement(0, [.. Enumerable.Repeat(laced, 1000), Simple(1, 1, 0x80, [1, 2])]));
        using MatroskaDemuxer demuxer = MatroskaDemuxer.Open(new MemoryMediaSource(file));
        Assert.True(demuxer.TryReadPacket(out PacketView p));
        Assert.Equal(2, p.Data.Length);
        Assert.False(demuxer.TryReadPacket(out _));
        Assert.NotEmpty(demuxer.Defects);
    }

    // Xiph (1) and EBML (3) lacing give a frame of no bytes for one byte of lace header: the header put back must not multiply that.
    [Theory]
    [InlineData(1, 256, 0)]
    [InlineData(3, 256, 0)]
    [InlineData(1, 30, 256)]
    [InlineData(3, 30, 256)]
    public void EmptyLacedFramesDoNotEachGetALongStrippedHeader(int lacing, int stripped, int expected)
    {
        // 256 frames: Xiph states 255 sizes of zero; EBML states a first size of zero and 254 differences of zero.
        byte[] lace = lacing == 1 ? [255, .. new byte[255]] : [255, 0x80, .. Enumerable.Repeat((byte)0xBF, 254)];
        byte[] encodings = El(0x6D80, El(0x6240, El(0x5034, U(0x4254, 3), El(0x4255, new byte[stripped]))));
        byte[] file = Film(TracksElement(Track(1, 2, "A_AAC", encodings)), ClusterElement(0, Simple(1, 0, (byte)(0x80 | (lacing << 1)), lace)));
        using MatroskaDemuxer demuxer = MatroskaDemuxer.Open(new MemoryMediaSource(file));
        int packets = 0;
        while (demuxer.TryReadPacket(out PacketView p))
        {
            Assert.Equal(stripped, p.Data.Length);
            packets++;
        }

        Assert.Equal(expected, packets);
    }

    // Real header stripping removes a few bytes; the bytes are copied in front of every frame.
    [Theory]
    [InlineData(256, 258)]
    [InlineData(257, 2)]
    public void AStrippedHeaderIsPutBackOnlyUpToALimit(int stripped, int expected)
    {
        byte[] encodings = El(0x6D80, El(0x6240, El(0x5034, U(0x4254, 3), El(0x4255, new byte[stripped]))));
        byte[] file = Film(TracksElement(Track(1, 2, "A_AAC", encodings)), ClusterElement(0, Simple(1, 0, 0x80, [1, 2])));
        using MatroskaDemuxer demuxer = MatroskaDemuxer.Open(new MemoryMediaSource(file));
        Assert.True(demuxer.TryReadPacket(out PacketView p));
        Assert.Equal(expected, p.Data.Length);
    }

    // Cue times that go back and forth between the start of the file and its end, and a video track with nothing to resume at.
    [Fact]
    public void ASeekThroughAnIndexOutOfOrderDoesNotReadTheSameClustersAgainAndAgain()
    {
        byte[] tracks = TracksElement(Track(1, 2, "A_AAC"), Track(2, 1, "V_VP8"));
        byte[] small = ClusterElement(0);
        const int Smalls = 64;
        byte[] big = ClusterElement(100, [.. Enumerable.Repeat(Simple(1, 0, 0x80, new byte[20]), 20_000)]);
        byte[] info = InfoElement();
        byte[] index = [];
        for (int pass = 0; pass < 4; pass++)
        {
            long first = info.Length + tracks.Length + index.Length;
            long last = first + (Smalls * small.Length) + big.Length;
            byte[] Point(int time, long at) => El(0xBB, U(0xB3, (ulong)time), El(0xB7, U(0xF7, 2), U(0xF1, (ulong)at)));
            index = El(0x1C53BB6B, [.. Enumerable.Range(0, Smalls).SelectMany(i => new[] { Point(2 * i, first + (i * small.Length)), Point((2 * i) - 1 + 2, last) }).SkipLast(1)]);
        }

        byte[] file = Ebl.Cat(Header(), SegmentElement([info, tracks, index, .. Enumerable.Repeat(small, Smalls), big, small]));
        var source = new CountingSource(file);
        using MatroskaDemuxer demuxer = MatroskaDemuxer.Open(source);
        demuxer.Seek(new MediaTime(1_000_000, 1));
        Assert.InRange(source.BytesRead, big.Length, 6L * file.Length);
    }

    [Fact]
    public void TracksThatAllUseTheSameBytesEndTogether()
    {
        const int Tracks = 32, Samples = 400, Size = 1000;
        TrackSpec[] specs = [.. Enumerable.Range(1, Tracks).Select(id => new TrackSpec { Id = (uint)id, SampleCount = Samples, SamplesPerChunk = 1, SizeOf = _ => Size })];
        byte[] file = Build(specs, moovFirst: true).ToArray(specs);
        // Every chunk of every track is made the first chunk of the first.
        uint chunk = 0;
        for (int at = 0, found; (found = file.AsSpan(at).IndexOf("stco"u8)) >= 0; at += found + 4)
        {
            for (int i = 0; i < Samples; i++)
            {
                Span<byte> entry = file.AsSpan(at + found + 12 + (4 * i), 4);
                chunk = chunk == 0 ? BinaryPrimitives.ReadUInt32BigEndian(entry) : chunk;
                BinaryPrimitives.WriteUInt32BigEndian(entry, chunk);
            }
        }

        using IsoBmffDemuxer demuxer = IsoBmffDemuxer.Open(new CountingSource(file, 1L << 40));
        for (int pass = 0; pass < 2; pass++)
        {
            long bytes = 0;
            while (demuxer.TryReadPacket(out PacketView p))
            {
                bytes += p.Data.Length;
            }

            // 64 KiB beyond eight times the bytes used, which end with the one chunk.
            Assert.InRange(bytes, 64 << 10, (64 << 10) + (8 * (chunk + Size)) + Size);
            demuxer.Seek(MediaTime.Zero);
        }

        Assert.Contains(demuxer.Defects, d => d.Code == "isobmff.sample-reuse");
    }

    [Fact]
    public void ScatteredSmallSamplesDoNotHaveAWindowReadForEach()
    {
        const int Samples = 3000, Places = 64, Step = 16 << 10;
        TrackSpec[] specs = [new TrackSpec { SampleCount = Samples, SamplesPerChunk = 1, SizeOf = _ => 1 }];
        byte[] built = Build(specs, moovFirst: true).ToArray(specs);
        byte[] file = new byte[built.Length + (Places * Step)];
        built.CopyTo(file, 0);
        int table = built.AsSpan().IndexOf("stco"u8) + 12;
        for (int i = 0; i < Samples; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(table + (4 * i)), (uint)(built.Length + (i % Places * Step)));
        }

        var source = new CountingSource(file);
        using IsoBmffDemuxer demuxer = IsoBmffDemuxer.Open(source);
        long before = source.BytesRead;
        int packets = 0;
        while (demuxer.TryReadPacket(out _))
        {
            packets++;
        }

        Assert.Equal(Samples, packets);
        Assert.InRange(source.BytesRead - before, Samples, (4 << 20) + (4 * Samples) + (64 << 10));
    }
}
