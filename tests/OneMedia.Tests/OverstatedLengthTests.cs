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

    // One AAC track: each fragment has two runs of `count` samples, the first of each with flags of its own. A run either states its samples by
    // count alone, or lists a size for each, which is the same file read one sample at a time.
    private static byte[] Fragmented(int count, bool listed, uint firstFlags, uint restFlags, int fragments)
    {
        byte[] source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "segments", "audio-aac.mp4"));
        List<byte> file = [.. source[..(source.AsSpan().IndexOf("moof"u8) - 4)]];
        for (int f = 0; f < fragments; f++)
        {
            byte[] Run(int dataOffset) => Full("trun", 0, listed ? 0x000205u : 0x000005u,
                Cat(U32((uint)count, (uint)dataOffset, firstFlags), listed ? U32([.. Enumerable.Repeat(4u, count)]) : []));

            byte[] Moof(int data) => Box("moof", Full("mfhd", 0, 0, U32((uint)f + 1)), Box("traf",
                Full("tfhd", 0, 0x020038, U32(1, 1024, 4, restFlags)), Full("tfdt", 0, 0, U32((uint)(f * 2 * count * 1024))), Run(data), Run(data + (count * 4))));

            byte[] moof = Moof(0);
            file.AddRange(Moof(moof.Length + 8));
            file.AddRange(Box("mdat", [.. Enumerable.Range(0, 2 * count).SelectMany(i => U32((uint)((f << 16) | i)))]));
        }

        return [.. file];
    }

    private static List<string> Seeks(IMediaSource source)
    {
        using IsoBmffDemuxer demuxer = IsoBmffDemuxer.Open(source);
        List<string> seen = [];
        foreach (SeekMode mode in new[] { SeekMode.PreviousKeyframe, SeekMode.NextKeyframe })
        {
            for (long sample = -1; sample < 1300; sample += 37)
            {
                foreach (long tick in new[] { (sample * 1024) - 1, sample * 1024, (sample * 1024) + 1 })
                {
                    string line = $"{mode} {tick}: {demuxer.Seek(new MediaTime(tick, demuxer.Tracks[0].Timescale), mode).Ticks}";
                    for (int i = 0; i < 3 && demuxer.TryReadPacket(out PacketView p); i++)
                    {
                        line += $" / {p.Info.Pts.Ticks} {p.Info.IsKeyframe} {Convert.ToHexString(p.Data)}";
                    }

                    seen.Add(line);
                }
            }
        }

        return seen;
    }

    private const uint Key = 0x02000000, NotKey = 0x01010000;

    [Theory]
    [InlineData(Key, Key, 0)]
    [InlineData(Key, NotKey, 0)]
    [InlineData(NotKey, Key, 0)]
    [InlineData(Key, Key, 250)] // cut inside the last fragment's data
    public void SeekingInRunsStatedByCountLandsWhereListedRunsDo(uint first, uint rest, int cut)
    {
        byte[] counted = Fragmented(200, listed: false, first, rest, fragments: 3);
        byte[] listed = Fragmented(200, listed: true, first, rest, fragments: 3);

        Assert.Equal(Seeks(new MemoryMediaSource(listed.AsMemory(0, listed.Length - cut))), Seeks(new MemoryMediaSource(counted.AsMemory(0, counted.Length - cut))));
    }

    // Far more samples than could be walked one at a time within the time given, on any machine.
    [Fact]
    public async Task SeekingDoesNotWalkTheSamplesARunOnlyCounts()
    {
        byte[] source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "segments", "audio-aac.mp4"));
        int init = source.AsSpan().IndexOf("moof"u8) - 4;
        byte[] run = Full("trun", 0, 0, U32(100_000_000));
        byte[] moof = Box("moof", Full("mfhd", 0, 0, U32(1)), Box("traf",
            [Full("tfhd", 0, 0x020018, U32(1, 1024, 4)), Full("tfdt", 0, 0, U32(0)), .. Enumerable.Repeat(run, 40)]));
        byte[] file = [.. source[..init], .. moof, .. Box("mdat", new byte[16])];

        await Task.Run(() =>
        {
            using IsoBmffDemuxer demuxer = IsoBmffDemuxer.Open(new Overstated(file));
            foreach (SeekMode mode in new[] { SeekMode.PreviousKeyframe, SeekMode.NextKeyframe })
            {
                demuxer.Seek(new MediaTime(1, 1), mode);
                demuxer.Seek(new MediaTime(4_611_686_018, 1), mode);
            }
        }).WaitAsync(TimeSpan.FromSeconds(30));
    }

    // A composition offset larger than the target sends a seek back over every sample that shares it.
    [Fact]
    public async Task SeekingDoesNotStepBackOverTheSamplesATableOnlyCounts()
    {
        byte[] file = Movie(new TrackSpec { SampleCount = 10, SamplesPerChunk = 10, ConstantSizeBox = true, CompositionOffsetOf = _ => 1 << 30 });
        Patch(file, "stsz", 8, 100_000_000);
        Patch(file, "stts", 8, 100_000_000);
        Patch(file, "stsc", 12, 100_000_000);
        Patch(file, "ctts", 8, 100_000_000);

        await Task.Run(() =>
        {
            using IsoBmffDemuxer demuxer = IsoBmffDemuxer.Open(new Overstated(file));
            for (int i = 0; i < 20; i++)
            {
                Assert.Equal(1 << 30, demuxer.Seek(new MediaTime(1_000_000, 1)).Ticks);
            }
        }).WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void SeekingStopsSummingSizesWhereTheSizeTableEnds()
    {
        TrackSpec track = new() { SampleCount = 10, SamplesPerChunk = 10 };
        byte[] file = Build([track], moovFirst: false).ToArray([track]);
        // The movie box and everything down to the size table state far more than is there, the table last in what arrives.
        foreach (string box in new[] { "moov", "trak", "mdia", "minf", "stbl", "stsz" })
        {
            Patch(file, box, -8, 0x7000_0000);
        }

        Patch(file, "stsz", 8, 90_000_000);
        Patch(file, "stts", 8, 90_000_000);
        Patch(file, "stsc", 12, 90_000_000);
        // The size table is moved behind the other tables, and only its first ten entries are kept.
        int at = file.AsSpan().IndexOf("stsz"u8) - 4;
        byte[] sizes = file[at..(at + 8 + 12 + 40)]; // header, fields, ten sizes
        byte[] moved = [.. file[..at], .. file[(at + sizes.Length)..], .. sizes];
        using IsoBmffDemuxer demuxer = IsoBmffDemuxer.Open(new Overstated(moved));
        demuxer.Seek(new MediaTime(3_000_000, 1));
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
