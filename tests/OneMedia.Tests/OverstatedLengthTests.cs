using System.Buffers.Binary;
using RecursiveAI.OneMedia.IsoBmff;
using RecursiveAI.OneMedia.Matroska;
using RecursiveAI.OneMedia.Ogg;
using RecursiveAI.OneMedia.Tests.IsoBmffSupport;
using static RecursiveAI.OneMedia.Tests.IsoBmffSupport.Mp4Builder;

namespace RecursiveAI.OneMedia.Tests;

// A source's length can be what a web server's header says. Time and memory follow the bytes that arrive, not that number.
public class OverstatedLengthTests
{
    private const long Claimed = 1L << 40;

    private sealed class Overstated(byte[] data) : IMediaSource, IAsyncMediaSource
    {
        private int _reads;

        public long Length => Claimed;

        public int Read(long offset, Span<byte> destination, CancellationToken cancellationToken = default)
        {
            Assert.True(++_reads < 2000, "The reader goes on reading past the end of the source.");
            int n = (int)Math.Clamp(data.Length - offset, 0, destination.Length);
            if (n > 0)
            {
                data.AsSpan((int)offset, n).CopyTo(destination);
            }

            return n;
        }

        public ValueTask<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default) => new(Read(offset, destination.Span, cancellationToken));

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => default;
    }

    private static byte[] Movie(TrackSpec track)
    {
        Layout layout = Build([track], moovFirst: true);
        return layout.ToArray([track]);
    }

    // Writes a 32-bit field of the first box of a type; the offset counts from the end of the type.
    private static void Patch(byte[] file, string box, int at, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(file.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(box)) + 4 + at), value);

    private static int Count(IDemuxer demuxer)
    {
        int packets = 0;
        while (demuxer.TryReadPacket(out _))
        {
            packets++;
        }

        return packets;
    }

    [Fact]
    public async Task SampleTablesThatListFarMoreThanTheSourceHoldsEndWhereItDoes()
    {
        byte[] file = Movie(new TrackSpec { SampleCount = 10, SamplesPerChunk = 10, ConstantSizeBox = true });
        Patch(file, "stsz", 8, 100_000_000);
        Patch(file, "stts", 8, 100_000_000);
        Patch(file, "stsc", 12, 100_000_000);

        using (IsoBmffDemuxer demuxer = IsoBmffDemuxer.Open(new Overstated(file)))
        {
            Assert.Equal(10, Count(demuxer));
            demuxer.Seek(new MediaTime(1000, 1));
            Assert.Equal(0, Count(demuxer));
            demuxer.Seek(MediaTime.Zero);
            Assert.Equal(10, Count(demuxer));
        }

        await using IsoBmffAsyncDemuxer later = await IsoBmffAsyncDemuxer.OpenAsync(new Overstated(file));
        int packets = 0;
        while (await later.ReadPacketAsync())
        {
            packets++;
        }

        Assert.Equal(10, packets);
    }

    [Fact]
    public void AnOggPageListingEndsWithTheSource() =>
        Assert.Empty(OggPages.Enumerate(new Overstated(new byte[100])));

    [Fact]
    public void ATrackRunThatListsFarMoreThanTheSourceHoldsEndsWhereItDoes()
    {
        byte[] source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "segments", "audio-aac.mp4"));
        int init = source.AsSpan().IndexOf("moof"u8) - 4;
        // Track 1, default sample size 4, and a run of a million samples with no per-sample fields.
        byte[] moof = Box("moof", Full("mfhd", 0, 0, U32(1)), Box("traf", Full("tfhd", 0, 0x020010, U32(1, 4)), Full("tfdt", 0, 0, U32(0)), Full("trun", 0, 0x000001, U32(1_000_000, 0))));
        Patch(moof, "trun", 8, (uint)moof.Length + 8);
        using IsoBmffDemuxer demuxer = IsoBmffDemuxer.Open(new Overstated([.. source[..init], .. moof, .. Box("mdat", new byte[40])]));
        Assert.Equal(10, Count(demuxer));
    }

    [Theory]
    [InlineData("sample")]
    [InlineData("moof")]
    [InlineData("tracks")]
    public void AStatedSizeDoesNotSizeTheBuffer(string what)
    {
        byte[] file;
        if (what == "sample")
        {
            file = Movie(new TrackSpec { SampleCount = 1 });
            Patch(file, "stsz", 12, 200 << 20);
        }
        else if (what == "moof")
        {
            byte[] source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "segments", "audio-aac.mp4"));
            int init = source.AsSpan().IndexOf("moof"u8) - 4;
            file = [.. source[..init], .. U32(60 << 20), .. "moof"u8, .. new byte[100]];
        }
        else
        {
            file = Ebl.Cat(
                Ebl.El(Ebl.EbmlHeader, Ebl.S(0x4282, "webm")),
                Ebl.Id(Ebl.Segment), Ebl.UnknownSize(),
                Ebl.Id(Ebl.Tracks), Ebl.Size(60 << 20), new byte[100]);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            using IDemuxer demuxer = what == "tracks" ? MatroskaDemuxer.Open(new Overstated(file)) : IsoBmffDemuxer.Open(new Overstated(file));
            Assert.Equal(0, Count(demuxer));
        }
        catch (MediaException)
        {
        }

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 8 << 20);
    }

    [Fact]
    public async Task ASampleLargerThanTheFirstStepArrivesWhole()
    {
        const int Size = 9 << 20;
        TrackSpec track = new() { SampleCount = 2, SizeOf = _ => Size };
        byte[] file = Movie(track);
        byte[] expected = [.. Enumerable.Repeat(PayloadByte(1, 1), Size)];

        using (IsoBmffDemuxer demuxer = IsoBmffDemuxer.Open(new MemoryMediaSource(file)))
        {
            Assert.True(demuxer.TryReadPacket(out _));
            Assert.True(demuxer.TryReadPacket(out PacketView packet));
            Assert.True(packet.Data.SequenceEqual(expected));
        }

        await using IsoBmffAsyncDemuxer later = await IsoBmffAsyncDemuxer.OpenAsync(new Overstated(file));
        Assert.True(await later.ReadPacketAsync());
        Assert.True(await later.ReadPacketAsync());
        Assert.True(later.Current.Data.SequenceEqual(expected));
        Assert.False(await later.ReadPacketAsync());
    }
}
