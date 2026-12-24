using RecursiveAI.OneMedia.Matroska;
using static RecursiveAI.OneMedia.Tests.Ebl;

namespace RecursiveAI.OneMedia.Tests;

// A seek steps back through the index to a keyframe. Damage and wrong positions must not keep it from the one reading from the start finds.
public class MatroskaDamagedSeekTests
{
    private sealed class CountingSource(byte[] data) : IMediaSource
    {
        public long BytesRead;

        public long Length => data.Length;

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

    private static byte[] Picture(short time, bool key, int size) => Simple(1, time, (byte)(key ? 0x80 : 0), new byte[size]);

    private static byte[] Picture2(short time, bool key, int size) => Simple(2, time, (byte)(key ? 0x80 : 0), new byte[size]);

    // A file whose index, after the tracks, holds the given times and positions; positions count from the first Cluster.
    private static byte[] Indexed(byte[] tracks, byte[] clusters, params (int Time, int At)[] points)
    {
        byte[] info = InfoElement();
        byte[] index = [];
        for (int pass = 0; pass < 4; pass++)
        {
            int first = info.Length + tracks.Length + index.Length;
            index = El(0x1C53BB6B, [.. points.Select(p => El(0xBB, U(0xB3, (ulong)p.Time), El(0xB7, U(0xF7, 1), U(0xF1, (ulong)(first + p.At)))))]);
        }

        return Cat(Header(), SegmentElement(info, tracks, index, clusters));
    }

    [Theory]
    [InlineData(false)] // damage that runs from the end of one Cluster over the header of the next
    [InlineData(true)] // a position in the index that points into the middle of a large block
    public void ASeekPastDamageLandsOnTheKeyframeThatReadingFromTheStartFinds(bool wrongPosition)
    {
        byte[] c0 = ClusterElement(0, Picture(0, true, 100));
        byte[] c1 = ClusterElement(1000, Picture(0, false, wrongPosition ? 200_000 : 100), Picture(10, false, 100));
        byte[] c2 = ClusterElement(2000, Picture(0, false, 200_000));
        byte[] c3 = ClusterElement(3000, Picture(0, false, 100), Picture(10, false, 100));
        int at1 = c0.Length, at2 = at1 + c1.Length, at3 = at2 + c2.Length;
        if (!wrongPosition)
        {
            c1.AsSpan(c1.Length - 150).Clear();
            c2.AsSpan(0, 50).Clear();
        }

        byte[] file = Indexed(TracksElement(Track(1, 1, "V_VP8")), Cat(c0, c1, c2, c3), (0, 0), (1000, at1), (2000, wrongPosition ? at1 + 1000 : at2), (3000, at3));

        using MatroskaDemuxer linear = MatroskaDemuxer.Open(new MemoryMediaSource(file));
        MediaTime target = new(3005, 1000);
        PacketInfo? expected = null;
        while (linear.TryReadPacket(out PacketView p))
        {
            if ((p.Info.Flags & PacketAttributes.Keyframe) != 0 && p.Info.Pts <= target)
            {
                expected = p.Info;
            }
        }

        var source = new CountingSource(file);
        using MatroskaDemuxer demuxer = MatroskaDemuxer.Open(source);
        demuxer.Seek(target);
        Assert.InRange(source.BytesRead, 1, 3L * file.Length);
        Assert.True(demuxer.TryReadPacket(out PacketView first));
        Assert.Equal((expected!.Value.Pts, expected.Value.SourceRange), (first.Info.Pts, first.Info.SourceRange));
    }

    // The second point names a later Cluster than the third does, and the keyframe lies between the two.
    [Fact]
    public void AnIndexOutOfOrderDoesNotHideAKeyframe()
    {
        byte[] c0 = ClusterElement(0, Picture(0, false, 100));
        byte[] c1 = ClusterElement(1000, Picture(0, false, 100));
        byte[] c2 = ClusterElement(1500, Picture(0, true, 100));
        byte[] c3 = ClusterElement(3000, Picture(0, false, 100));
        int at1 = c0.Length, at2 = at1 + c1.Length, at3 = at2 + c2.Length;
        byte[] file = Indexed(TracksElement(Track(1, 1, "V_VP8")), Cat(c0, c1, c2, c3), (0, 0), (1000, at3), (2000, at1), (2500, at2));
        using MatroskaDemuxer demuxer = MatroskaDemuxer.Open(new MemoryMediaSource(file));
        demuxer.Seek(new MediaTime(2005, 1000));
        Assert.True(demuxer.TryReadPacket(out PacketView p));
        Assert.Equal((new MediaTime(1500, 1000), true), (p.Info.Pts, (p.Info.Flags & PacketAttributes.Keyframe) != 0));
    }

    // One video track has its keyframe past the third point's place and the other only before the second's: the step back from the second
    // point stops there, and must still count the first track's keyframe.
    [Fact]
    public void AnIndexOutOfOrderDoesNotHideKeyframesOfTwoVideoTracks()
    {
        byte[] c0 = ClusterElement(0, Picture(0, false, 100), Picture2(0, true, 100));
        byte[] c1 = ClusterElement(1000, Picture(0, true, 100), Picture2(0, false, 100));
        byte[] c2 = ClusterElement(1500, Picture(0, false, 100), Picture2(0, false, 100));
        byte[] c3 = ClusterElement(3000, Picture(0, false, 100), Picture2(0, false, 100));
        int at1 = c0.Length, at2 = at1 + c1.Length, at3 = at2 + c2.Length;
        byte[] tracks = TracksElement(Track(1, 1, "V_VP8"), Track(2, 1, "V_VP8"));
        byte[] file = Indexed(tracks, Cat(c0, c1, c2, c3), (0, 0), (1000, at2), (2000, at1), (2500, at3));
        using MatroskaDemuxer demuxer = MatroskaDemuxer.Open(new MemoryMediaSource(file));
        demuxer.Seek(new MediaTime(2005, 1000));
        var first = new SortedDictionary<int, (long, bool)>();
        while (first.Count < 2 && demuxer.TryReadPacket(out PacketView p))
        {
            first.TryAdd(p.Info.TrackIndex, (p.Info.Pts.Ticks, (p.Info.Flags & PacketAttributes.Keyframe) != 0));
        }

        Assert.Equal([(1000L, true), (0L, true)], first.Values);
    }

    [Fact]
    public void IndexPointsInsideADamagedStretchDoNotEachScanToItsEnd()
    {
        byte[] c0 = ClusterElement(0, Picture(0, true, 100));
        byte[] damaged = new byte[1 << 20];
        byte[] last = ClusterElement(1000, Picture(0, false, 100));
        (int, int)[] points = [(0, 0), .. Enumerable.Range(1, 60).Select(i => (i, c0.Length + (i * 100))), (1000, c0.Length + damaged.Length)];
        byte[] file = Indexed(TracksElement(Track(1, 1, "V_VP8")), Cat(c0, damaged, last), points);
        var source = new CountingSource(file);
        using MatroskaDemuxer demuxer = MatroskaDemuxer.Open(source);
        demuxer.Seek(new MediaTime(1, 1));
        Assert.InRange(source.BytesRead, damaged.Length, 4L * file.Length);
        Assert.True(demuxer.TryReadPacket(out PacketView p));
        Assert.Equal(0, p.Info.Pts.Ticks);
    }

    // Every index point is a Cluster whose one block takes in all the points after it.
    [Fact]
    public void BlocksThatHoldTheIndexPointsAfterThemAreNotAllRead()
    {
        const int Units = 60, Unit = 25, Rest = 1 << 20;
        byte[] nested = new byte[(Units * Unit) + Rest];
        for (int i = 0; i < Units; i++)
        {
            long size = nested.Length - (i * Unit) - 21;
            Cat([0x1F, 0x43, 0xB6, 0x75], UnknownSize(), [0xA3], Size(size, 8), [0x82, 0, 0, 0x80]).CopyTo(nested, i * Unit);
        }

        byte[] tracks = TracksElement(Track(1, 1, "V_VP8"), Track(2, 2, "A_AAC"));
        byte[] file = Indexed(tracks, nested, [.. Enumerable.Range(0, Units).Select(i => (i, i * Unit))]);
        var source = new CountingSource(file);
        using MatroskaDemuxer demuxer = MatroskaDemuxer.Open(source);
        demuxer.Seek(new MediaTime(1, 1));
        Assert.InRange(source.BytesRead, Rest, 8L * file.Length);
    }
}
