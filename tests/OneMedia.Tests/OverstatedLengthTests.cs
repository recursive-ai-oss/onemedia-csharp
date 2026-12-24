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

    // Transport and program streams seek by bisecting the length: far past the data the search finds nothing and comes back.
    [Theory]
    [InlineData("h264-aac.ts")]
    [InlineData("mpeg2-mp2.ts")]
    [InlineData("mpeg1-mp2.mpg")]
    [InlineData("mpeg2-mp2.vob")]
    public void SeekingATransportOrProgramStreamEndsWhereTheSourceDoes(string name)
    {
        byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "mpeg", name));
        using IDemuxer truthful = MediaFormats.Create().Open(new MemoryMediaSource(file));
        using IDemuxer demuxer = MediaFormats.Create().Open(new Overstated(file));
        foreach (SeekMode mode in new[] { SeekMode.PreviousKeyframe, SeekMode.NextKeyframe })
        {
            foreach (long seconds in new long[] { 0, 1, 1_000_000 })
            {
                Assert.Equal(truthful.Seek(new MediaTime(seconds, 1), mode), demuxer.Seek(new MediaTime(seconds, 1), mode));
            }
        }
    }

    // One AAC track, one fragment: `runs` track runs without per-sample fields, all pointing at the start of the media data.
    private static byte[] Counted(int runs, uint count, uint size, int data)
    {
        byte[] source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "segments", "audio-aac.mp4"));
        byte[] Moof(int at) => Box("moof", Full("mfhd", 0, 0, U32(1)), Box("traf",
            [Full("tfhd", 0, 0x020038, U32(1, 1024, size, Key)), Full("tfdt", 0, 0, U32(0)), .. Enumerable.Range(0, runs).Select(_ => Full("trun", 0, 0x000001, U32(count, (uint)at)))]));
        return [.. source[..(source.AsSpan().IndexOf("moof"u8) - 4)], .. Moof(Moof(0).Length + 8), .. Box("mdat", new byte[data])];
    }

    private static string Line(PacketView p) => $"{p.Info.Pts.Ticks} {p.Info.SourceRange.Offset} {p.Data.Length}";

    private static List<string> Lines(IsoBmffDemuxer demuxer)
    {
        List<string> lines = [];
        while (demuxer.TryReadPacket(out PacketView p))
        {
            lines.Add(Line(p));
            Assert.True(lines.Count < 100_000, "Far more packets than the file has bytes.");
        }

        return lines;
    }

    private static int Segmented(byte[] file)
    {
        using SegmentParser parser = new(MediaFormatId.IsoBmff);
        parser.Append(file);
        int packets = 0;
        for (SegmentEvent e = parser.Read(); e != SegmentEvent.NeedData; e = parser.Read())
        {
            packets += e == SegmentEvent.Packet ? 1 : 0;
            Assert.True(packets < 100_000, "Far more packets than the file has bytes.");
        }

        return packets;
    }

    // A run of empty samples gives as many as it counts up to the 20 bytes of its box.
    [Theory]
    [InlineData(1, 3u, 3, false)]
    [InlineData(1, 20u, 20, false)]
    [InlineData(1, 21u, 20, false)]
    [InlineData(40, 30_000_000u, 800, false)]
    [InlineData(40, 30_000_000u, 800, true)]
    public async Task RunsThatOnlyCountEmptySamplesGiveNoMoreThanTheirBoxesHaveBytes(int runs, uint count, int expected, bool overstated)
    {
        byte[] file = Counted(runs, count, size: 0, data: 16);
        IMediaSource Source() => overstated ? new Overstated(file) : new MemoryMediaSource(file);

        using IsoBmffDemuxer demuxer = IsoBmffDemuxer.Open(Source());
        List<string> read = Lines(demuxer);
        Assert.Equal(expected, read.Count);
        Assert.Equal(expected < (long)runs * count, demuxer.Defects.Any(d => d.Code == "isobmff.trun-count"));
        Assert.Equal(expected, Segmented(file));

        await using IsoBmffAsyncDemuxer later = await IsoBmffAsyncDemuxer.OpenAsync(new Overstated(file));
        int packets = 0;
        while (await later.ReadPacketAsync())
        {
            packets++;
        }

        Assert.Equal(expected, packets);

        // A seek gives the end of what reading from the start gives.
        using IsoBmffDemuxer seeking = IsoBmffDemuxer.Open(new MemoryMediaSource(file));
        foreach (long sample in new long[] { 0, 1, 2, expected / 2, expected - 1, expected, 1_000_000 })
        {
            seeking.Seek(new MediaTime(sample * 1024, seeking.Tracks[0].Timescale));
            List<string> rest = Lines(seeking);
            Assert.Equal(read.TakeLast(rest.Count), rest);
            Assert.True(sample >= expected || rest.Count >= expected - sample);
        }
    }

    // With the true length the runs can claim each byte once. A source that overstates it must not let them claim the same bytes again and again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunsThatShareTheirBytesGiveNoMorePacketsThanTheFileHasBytes(bool overstated)
    {
        byte[] file = Counted(runs: 100, count: 1000, size: 1, data: 1000);
        using IsoBmffDemuxer demuxer = IsoBmffDemuxer.Open(overstated ? new Unbounded(file) : new MemoryMediaSource(file));
        for (int pass = 0; pass < 2; pass++)
        {
            Assert.InRange(Lines(demuxer).Count, 1000, file.Length);
            demuxer.Seek(MediaTime.Zero);
        }

        Assert.Equal(overstated, demuxer.Defects.Any(d => d.Code == "isobmff.sample-reuse"));
    }

    // Files that are in order, at the edges of what the count of packets allows: empty samples with entries of their own first, samples of one
    // byte, the media data ahead of the movie box or behind it, and four tracks whose chunks are the same bytes.
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 4)]
    [InlineData(true, 4)]
    public void PacketsOfSoundFilesAreAllRead(bool moovFirst, int tracks)
    {
        const int Empty = 2000, Ones = 3000;
        TrackSpec[] specs = [.. Enumerable.Range(1, tracks).Select(id => new TrackSpec
        {
            Id = (uint)id, SampleCount = Empty + Ones, SamplesPerChunk = Empty + Ones, SizeOf = i => i < Empty ? 0 : 1,
        })];
        byte[] file = Build(specs, moovFirst).ToArray(specs);
        // Every track's one chunk is made the first track's.
        List<int> chunks = [];
        for (int at = 0, found; (found = file.AsSpan(at).IndexOf("stco"u8)) >= 0; at += found + 4)
        {
            chunks.Add(at + found + 12);
        }

        Assert.Equal(tracks, chunks.Count);
        chunks.ForEach(at => file.AsSpan(chunks[0], 4).CopyTo(file.AsSpan(at)));

        using IsoBmffDemuxer demuxer = IsoBmffDemuxer.Open(new MemoryMediaSource(file));
        for (int pass = 0; pass < 2; pass++)
        {
            Assert.Equal(tracks * (Empty + Ones), Lines(demuxer).Count);
            demuxer.Seek(MediaTime.Zero);
        }

        Assert.DoesNotContain(demuxer.Defects, d => d.Code == "isobmff.sample-reuse");
    }

    // Every chunk at the same place: each sample lies in the file, and together they would have a small part of it read many times over.
    [Fact]
    public void SamplesThatShareLargeStretchesOfBytesEndTheTrack()
    {
        const int Samples = 300, Size = 64 * 1024;
        TrackSpec[] specs = [new TrackSpec { SampleCount = Samples, SamplesPerChunk = 1, SizeOf = i => Size - (i & 1) }];
        byte[] file = Build(specs, moovFirst: false).ToArray(specs);
        int table = file.AsSpan().IndexOf("stco"u8) + 12;
        for (int i = 1; i < Samples; i++)
        {
            file.AsSpan(table, 4).CopyTo(file.AsSpan(table + 4 * i));
        }

        using IsoBmffDemuxer demuxer = IsoBmffDemuxer.Open(new MemoryMediaSource(file));
        for (int pass = 0; pass < 2; pass++)
        {
            // Four megabytes beyond twice the bytes used.
            Assert.InRange(Lines(demuxer).Count, 60, 80);
            demuxer.Seek(MediaTime.Zero);
        }

        Assert.Contains(demuxer.Defects, d => d.Code == "isobmff.sample-reuse");
    }

    // Sizes the source does not hold are not sizes of zero.
    [Fact]
    public void ASampleSizeTableThatCannotBeReadEndsTheTrack()
    {
        byte[] file = Movie(new TrackSpec { SampleCount = 10, SamplesPerChunk = 10 });
        int entries = file.AsSpan().IndexOf("stsz"u8) + 16;
        using IsoBmffDemuxer demuxer = IsoBmffDemuxer.Open(new Unbounded(file, entries + 20, entries + 40));
        List<string> read = Lines(demuxer);
        Assert.Equal(5, read.Count);
        Assert.Contains(demuxer.Defects, d => d.Code == "isobmff.stsz-short");
        foreach (long tick in Enumerable.Range(0, 60).Select(i => (long)i * 10))
        {
            demuxer.Seek(new MediaTime(tick, demuxer.Tracks[0].Timescale));
            List<string> rest = Lines(demuxer);
            Assert.Equal(read.TakeLast(rest.Count), rest);
        }

        demuxer.Seek(MediaTime.Zero);
        Assert.Equal(read, Lines(demuxer));
    }

    // Overstates its length, without a limit on reads; the bytes of a hole cannot be read.
    private sealed class Unbounded(byte[] data, int holeFrom = int.MaxValue, int holeTo = int.MaxValue) : IMediaSource
    {
        public long Length => Claimed;

        public int Read(long offset, Span<byte> destination, CancellationToken cancellationToken = default)
        {
            long end = offset >= holeTo ? data.Length : Math.Min(data.Length, offset >= holeFrom ? offset : holeFrom);
            int n = (int)Math.Clamp(end - offset, 0, destination.Length);
            if (n > 0)
            {
                data.AsSpan((int)offset, n).CopyTo(destination);
            }

            return n;
        }

        public void Dispose()
        {
        }
    }
}
