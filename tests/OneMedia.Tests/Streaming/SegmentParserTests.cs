using System.Buffers.Binary;
using RecursiveAI.OneMedia.Fuzz;
using RecursiveAI.OneMedia.IsoBmff;
using RecursiveAI.OneMedia.Matroska;

namespace RecursiveAI.OneMedia.Tests.Streaming;

[Collection(AllocationMeasurements.Name)]
public class SegmentParserTests
{
    public static TheoryData<string> Fixtures =>
    [
        "video-180.mp4", "video-360.mp4", "audio-aac.mp4", "muxed.mp4",
        "video-vp9.webm", "video-vp9-360.webm", "audio-opus.webm", "audio-vorbis.webm", "muxed-known.webm", "muxed-known.webm+unknown", "muxed-vp9.webm", "muxed-vp9.webm+unknown",
        "video-vp9.webm+unknown",
    ];

    private sealed record Packet(int Track, long Pts, long Dts, MediaTime Duration, PacketAttributes Flags, long Offset, int Size, string Hash);

    private sealed record Seen(SegmentEvent Event, long Before, long After, Packet? Packet);

    // A name ending in "+unknown" is the file with every Cluster's size rewritten to "unknown", as a live muxer writes them.
    private static byte[] Load(string name)
    {
        byte[] data = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "segments", name.Split('+')[0]));
        if (name.EndsWith("+unknown", StringComparison.Ordinal))
        {
            foreach (var c in Elements(data).Where(e => e.Id == MatroskaIds.Cluster).ToList())
            {
                // All value bits of the size set (RFC 8794 §6.2), in the same number of bytes.
                int at = (int)c.Start + 4;
                int width = (int)(c.Header - at);
                data.AsSpan(at, width).Fill(0xFF);
                data[at] = (byte)(0xFF >> (width - 1));
            }
        }

        return data;
    }

    private static MediaFormatId FormatOf(string name) => name.Contains(".mp4", StringComparison.Ordinal) ? MediaFormatId.IsoBmff : MediaFormatId.Matroska;

    private static Packet Of(PacketView p, long offsetShift = 0) => new(p.Info.TrackIndex, p.Info.Pts.Ticks, p.Info.Dts.IsKnown ? p.Info.Dts.Ticks : long.MinValue,
        p.Info.Duration, p.Info.Flags, p.Info.SourceRange.Offset + offsetShift, p.Data.Length, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(p.Data)));

    // Appends the data in pieces of the sizes given and drains after each; Before and After are the bytes appended before and with that piece.
    private static List<Seen> Push(SegmentParser parser, byte[] data, Func<int> pieceSize)
    {
        List<Seen> seen = [];
        for (int at = 0; at < data.Length;)
        {
            int n = Math.Min(pieceSize(), data.Length - at);
            parser.Append(data.AsSpan(at, n));
            SegmentEvent e;
            while ((e = parser.Read()) != SegmentEvent.NeedData)
            {
                seen.Add(new Seen(e, at, at + n, e == SegmentEvent.Packet ? Of(parser.Current) : null));
            }

            at += n;
        }

        return seen;
    }

    private static List<Seen> PushWhole(SegmentParser parser, byte[] data) => Push(parser, data, () => int.MaxValue);

    private static List<Packet> Packets(IEnumerable<Seen> seen) => seen.Where(s => s.Packet is not null).Select(s => s.Packet!).ToList();

    private static List<Packet> Forward(string name, byte[] data)
    {
        using StreamForwardSource source = new(new MemoryStream(data));
        using IDemuxer demuxer = FormatOf(name) == MediaFormatId.IsoBmff ? IsoBmffDemuxer.Open(source) : MatroskaDemuxer.Open(source);
        List<Packet> packets = [];
        while (demuxer.TryReadPacket(out PacketView p))
        {
            packets.Add(Of(p));
        }

        return packets;
    }

    // The offset just past the element or box that completes the packet: a sample itself in MP4, the whole block element or group in WebM.
    private static long CompletedAt(string name, byte[] data, Packet p)
    {
        if (FormatOf(name) == MediaFormatId.IsoBmff)
        {
            return p.Offset + p.Size;
        }

        return Elements(data).Single(e => e.Id is MatroskaIds.SimpleBlock or MatroskaIds.BlockGroup && e.Start <= p.Offset && p.Offset < e.End).End;
    }

    // Segment and Cluster are entered; everything else is one element.
    private static List<(uint Id, long Start, long Header, long End)> Elements(byte[] data)
    {
        List<(uint, long, long, long)> all = [];
        for (int at = 0; at < data.Length;)
        {
            Assert.True(Ebml.TryReadId(data.AsSpan(at), out uint id, out int idLength));
            Assert.True(Ebml.TryReadSize(data.AsSpan(at + idLength), out long size, out int sizeLength));
            int header = idLength + sizeLength;
            long end = size < 0 ? -1 : at + header + size;
            all.Add((id, at, at + header, end));
            at = id is MatroskaIds.Segment or MatroskaIds.Cluster ? at + header : (int)end;
        }

        return all;
    }

    // The top-level boxes of an MP4 file.
    private static List<(string Type, int Start, int End)> Boxes(byte[] data)
    {
        List<(string, int, int)> all = [];
        for (int at = 0; at < data.Length;)
        {
            int size = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at));
            all.Add((System.Text.Encoding.ASCII.GetString(data, at + 4, 4), at, at + size));
            at += size;
        }

        return all;
    }

    private static (byte[] Init, List<byte[]> Segments) Split(string name)
    {
        byte[] data = Load(name);
        List<(int Start, int End)> ranges = [];
        if (FormatOf(name) == MediaFormatId.IsoBmff)
        {
            var boxes = Boxes(data);
            for (int i = 0; i < boxes.Count; i++)
            {
                if (boxes[i].Type == "moof")
                {
                    ranges.Add((boxes[i].Start, boxes[i + 1].End));
                }
            }
        }
        else
        {
            var elements = Elements(data);
            var clusters = elements.Where(e => e.Id == MatroskaIds.Cluster).ToList();
            foreach (var c in clusters)
            {
                long end = elements.Where(e => e.Start > c.Start && e.Id is MatroskaIds.Cluster or MatroskaIds.Cues).Select(e => e.Start).DefaultIfEmpty(data.Length).First();
                ranges.Add(((int)c.Start, (int)end));
            }
        }

        Assert.True(ranges.Count >= 3, name + " needs three segments");
        return (data[..ranges[0].Start], ranges.Select(r => data[r.Start..r.End]).ToList());
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void EverySplitGivesTheForwardReadersPacketsOnTheAppendThatCompletesThem(string name)
    {
        byte[] data = Load(name);
        List<Packet> expected = Forward(name, data);
        Random random = new(name.Length);
        Func<int>[] splits = [() => 1, () => random.Next(1, 12), () => random.Next(1, 4000), () => int.MaxValue];
        List<Packet>? first = null;
        foreach (Func<int> split in splits)
        {
            using SegmentParser parser = new(FormatOf(name));
            List<Seen> seen = Push(parser, data, split);
            List<Packet> actual = Packets(seen);
            Assert.Empty(parser.Defects);
            Assert.Equal(expected.Count, actual.Count);
            for (int i = 0; i < expected.Count; i++)
            {
                // The forward reader leaves Opus and Vorbis durations unknown where the file states none.
                Packet want = expected[i].Duration.IsKnown || parser.Tracks[actual[i].Track].Kind != TrackKind.Audio ? expected[i] : expected[i] with { Duration = actual[i].Duration };
                Assert.Equal(want, actual[i]);
                Assert.True(parser.Tracks[actual[i].Track].Kind != TrackKind.Audio || actual[i].Duration.IsKnown);
            }

            foreach (Seen s in seen.Where(s => s.Packet is not null))
            {
                long end = CompletedAt(name, data, s.Packet!);
                Assert.InRange(end, s.Before + 1, s.After);
            }

            first ??= actual;
            Assert.Equal(first, actual);
        }
    }

    // An independent check of the derived durations: ffmpeg's muxer spaced each audio packet from the next by what the earlier one decodes to.
    [Theory]
    [InlineData("audio-opus.webm")]
    [InlineData("audio-vorbis.webm")]
    [InlineData("muxed-known.webm")]
    [InlineData("muxed-vp9.webm")]
    public void DerivedAudioDurationsReachTheNextPacket(string name)
    {
        using SegmentParser parser = new(FormatOf(name));
        List<Seen> seen = PushWhole(parser, Load(name));
        int audio = parser.Tracks.Single(t => t.Kind == TrackKind.Audio).Index;
        List<Packet> packets = Packets(seen).Where(p => p.Track == audio).ToList();
        Assert.True(packets.Count > 20);

        // Block times are whole milliseconds; a Vorbis stream's first packet decodes to nothing, so its spacing may differ.
        for (int i = 1; i + 1 < packets.Count; i++)
        {
            long microseconds = packets[i].Duration.ToTicks(1_000_000, MediaRounding.NearestEven);
            Assert.InRange((packets[i + 1].Pts - packets[i].Pts) * 1000 - microseconds, -1500, 1500);
        }
    }

    [Theory]
    [InlineData("video-180.mp4", "video-360.mp4")]
    [InlineData("video-vp9.webm", "video-vp9-360.webm")]
    public void ASecondInitializationSegmentReplacesTheTracks(string small, string large)
    {
        (byte[] init1, List<byte[]> segments1) = Split(small);
        (byte[] init2, List<byte[]> segments2) = Split(large);
        using SegmentParser parser = new(FormatOf(small));

        Assert.Equal(1, PushWhole(parser, init1).Count(s => s.Event == SegmentEvent.InitializationSegment));
        Assert.Equal((320, 180), (parser.Tracks[0].Width, parser.Tracks[0].Height));
        CodecConfiguration before = parser.Tracks[0].Configuration;
        Assert.NotEmpty(Packets(PushWhole(parser, segments1[0])));

        List<Seen> second = PushWhole(parser, init2);
        Assert.Equal(SegmentEvent.InitializationSegment, Assert.Single(second).Event);
        Assert.Equal((640, 360), (parser.Tracks[0].Width, parser.Tracks[0].Height));
        if (FormatOf(small) == MediaFormatId.IsoBmff)
        {
            Assert.False(before.Data.Span.SequenceEqual(parser.Tracks[0].Configuration.Data.Span));
        }

        Assert.NotEmpty(Packets(PushWhole(parser, segments2[0])));
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void ALaterSegmentAfterTheInitializationSegmentKeepsItsOwnTimes(string name)
    {
        (byte[] init, List<byte[]> segments) = Split(name);
        using SegmentParser all = new(FormatOf(name));
        PushWhole(all, init);
        PushWhole(all, segments[0]);
        PushWhole(all, segments[1]);
        List<Packet> expected = Packets(PushWhole(all, segments[2]));

        using SegmentParser parser = new(FormatOf(name));
        PushWhole(parser, init);
        List<Packet> actual = Packets(PushWhole(parser, segments[2]));

        Assert.Empty(parser.Defects);
        // Source offsets count the bytes appended. A first short Vorbis block has no block before it to overlap, so its duration may differ.
        Assert.Equal(expected.Select(p => p with { Offset = 0, Duration = default }), actual.Select(p => p with { Offset = 0, Duration = default }));
        Assert.True(expected.Zip(actual).Count(p => p.First.Duration != p.Second.Duration) <= (name.Contains("vorbis", StringComparison.Ordinal) || name.StartsWith("muxed-known", StringComparison.Ordinal) ? 1 : 0));
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void ResetKeepsWholeFramesAndTheInitializationSegment(string name)
    {
        (byte[] init, List<byte[]> segments) = Split(name);
        using SegmentParser reference = new(FormatOf(name));
        PushWhole(reference, init);
        List<Packet> one = Packets(PushWhole(reference, segments[0]));
        using SegmentParser third = new(FormatOf(name));
        PushWhole(third, init);
        List<Packet> three = Packets(PushWhole(third, segments[2]));

        foreach (bool drain in new[] { true, false })
        {
            using SegmentParser parser = new(FormatOf(name));
            PushWhole(parser, init);
            byte[] half = segments[0][..(segments[0].Length / 2)];
            List<Packet> partial = drain ? Packets(PushWhole(parser, half)) : [];
            if (!drain)
            {
                parser.Append(half);
            }

            parser.Reset();
            Assert.Equal(SegmentEvent.NeedData, parser.Read());
            Assert.NotEmpty(parser.Tracks);
            List<Seen> after = PushWhole(parser, segments[2]);

            Assert.True(partial.Count < one.Count);
            Assert.Equal(one.Take(partial.Count), partial);
            Assert.Equal(SegmentEvent.MediaSegmentStart, after[0].Event);
            Assert.Equal(three.Select(p => p with { Offset = 0 }), Packets(after).Select(p => p with { Offset = 0 }));
        }
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void AnInitializationSegmentAloneIsReported(string name)
    {
        (byte[] init, _) = Split(name);
        using SegmentParser parser = new(FormatOf(name));
        int complete = FormatOf(name) == MediaFormatId.IsoBmff ? init.Length : (int)Elements(init).Single(e => e.Id == MatroskaIds.Tracks).End;
        parser.Append(init.AsSpan(0, complete - 1));
        List<SegmentEvent> events = [parser.Read()];
        Assert.Empty(parser.Tracks);
        List<Seen> seen = PushWhole(parser, init[(complete - 1)..]);
        Assert.Equal(SegmentEvent.NeedData, Assert.Single(events));
        Assert.Equal(SegmentEvent.InitializationSegment, Assert.Single(seen).Event);
        Assert.NotEmpty(parser.Tracks);
        Assert.True(parser.Duration.IsKnown || name.EndsWith("mp4", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void SegmentsStartAndEndAtTheirBytes(string name)
    {
        byte[] data = Load(name);
        List<long> starts = [], ends = [];
        if (FormatOf(name) == MediaFormatId.IsoBmff)
        {
            var boxes = Boxes(data);
            for (int i = 0; i < boxes.Count; i++)
            {
                if (boxes[i].Type == "moof")
                {
                    starts.Add(boxes[i].Start + 8);
                    ends.Add(boxes[i + 1].End);
                }
            }
        }
        else
        {
            var elements = Elements(data);
            foreach (var c in elements.Where(e => e.Id == MatroskaIds.Cluster))
            {
                starts.Add(c.Header);
                if (c.End >= 0)
                {
                    ends.Add(c.End);
                }
                else
                {
                    // Unknown size: the next top-level element's ID ends it, and the last one stays open.
                    var next = elements.Where(e => e.Start > c.Start && MatroskaIds.IsTopLevelOrSegmentChild(e.Id)).Take(1).ToList();
                    ends.AddRange(next.Select(e => e.Start + 4));
                }
            }
        }

        using SegmentParser bytewise = new(FormatOf(name));
        List<Seen> seen = Push(bytewise, data, () => 1);
        Assert.Equal(starts, seen.Where(s => s.Event == SegmentEvent.MediaSegmentStart).Select(s => s.After));
        Assert.Equal(ends, seen.Where(s => s.Event == SegmentEvent.MediaSegmentEnd).Select(s => s.After));

        using SegmentParser whole = new(FormatOf(name));
        Assert.Equal(seen.Select(s => (s.Event, s.Packet)), PushWhole(whole, data).Select(s => (s.Event, s.Packet)));

        // Start and end alternate, and packets come between them.
        bool inside = false;
        foreach (Seen s in seen.Where(s => s.Event != SegmentEvent.InitializationSegment))
        {
            Assert.Equal(s.Event == SegmentEvent.MediaSegmentStart, !inside);
            inside = s.Event != SegmentEvent.MediaSegmentEnd;
        }
    }

    [Theory]
    [InlineData("muxed.mp4")]
    [InlineData("muxed-vp9.webm+unknown")]
    [InlineData("audio-vorbis.webm")]
    [Trait("Browser", "allocation")]
    public void ReadingAllocatesNothingOnceWarm(string name)
    {
        AllocationGuard.RequireOptimised();
        (byte[] init, List<byte[]> segments) = Split(name);
        using SegmentParser parser = new(FormatOf(name));
        PushWhole(parser, init);
        long Pass()
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            int packets = 0;
            foreach (byte[] segment in segments)
            {
                for (int at = 0; at < segment.Length; at += 100)
                {
                    parser.Append(segment.AsSpan(at, Math.Min(100, segment.Length - at)));
                    SegmentEvent e;
                    while ((e = parser.Read()) != SegmentEvent.NeedData)
                    {
                        packets += e == SegmentEvent.Packet ? parser.Current.Data.Length > 0 ? 1 : 0 : 0;
                    }
                }
            }

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(packets > 20);

            // A Cluster of unknown size stays open until the next one; Reset closes it so the pass can repeat.
            parser.Reset();
            return allocated;
        }

        Pass();
        Assert.Equal(0, AllocationGuard.Best(Pass));
    }

    private static void Rejects(MediaFormatId format, params byte[][] appends)
    {
        using SegmentParser parser = new(format);
        Assert.Throws<MediaFormatException>(() =>
        {
            foreach (byte[] bytes in appends)
            {
                PushWhole(parser, bytes);
            }
        });

        // The failure stays until Reset.
        parser.Append([0]);
        Assert.Throws<MediaFormatException>(() => parser.Read());
        parser.Reset();
        Assert.Equal(SegmentEvent.NeedData, parser.Read());
    }

    // Changes one byte at an offset from the first occurrence of a box type.
    private static byte[] Patch(byte[] data, string type, int at, byte value)
    {
        byte[] copy = [.. data];
        int i = copy.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(type));
        Assert.True(i >= 0, type);
        copy[i + at] = value;
        return copy;
    }

    [Fact]
    public void WhatTheIsoByteStreamFormatForbidsThrows()
    {
        (byte[] init, List<byte[]> segments) = Split("video-180.mp4");
        byte[] segment = segments[0];
        var boxes = Boxes(segment);
        var header = Boxes(init);
        byte[] moov = init[header[1].Start..header[1].End];

        Rejects(MediaFormatId.IsoBmff, segment);                                     // before any initialization segment
        Rejects(MediaFormatId.IsoBmff, moov);                                        // no ftyp
        Rejects(MediaFormatId.IsoBmff, Patch(init, "mvex", 0, (byte)'M'));           // no mvex
        Rejects(MediaFormatId.IsoBmff, init, segment[boxes[1].Start..]);             // mdat with no moof
        Rejects(MediaFormatId.IsoBmff, init, Patch(segment, "tfdt", 0, (byte)'x'));  // no tfdt
        Rejects(MediaFormatId.IsoBmff, init, Patch(segment, "traf", 0, (byte)'x'));  // no traf
        Rejects(MediaFormatId.IsoBmff, init, Patch(segment, "tfhd", 7, 0x39));       // base data offset flag
        Rejects(MediaFormatId.IsoBmff, init, segment[..boxes[0].End], segment);      // samples missing
        Rejects(MediaFormatId.IsoBmff, Load("video-vp9.webm"));

        byte[] shortData = [.. segment[..(boxes[1].End - 10)]];
        BinaryPrimitives.WriteInt32BigEndian(shortData.AsSpan(boxes[1].Start), shortData.Length - boxes[1].Start);
        Rejects(MediaFormatId.IsoBmff, init, shortData);                             // mdat does not hold its samples
    }

    private static byte[] Element(uint id, params byte[][] parts)
    {
        byte[] payload = parts.SelectMany(p => p).ToArray();
        byte[] idBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(idBytes, id);
        byte[] size = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(size, (ulong)(uint)payload.Length | (1UL << 56));
        return [.. idBytes.SkipWhile(b => b == 0), .. size, .. payload];
    }

    private static byte[] WebmInit() =>
    [
        .. Element(MatroskaIds.Ebml, Element(MatroskaIds.DocType, "webm"u8.ToArray())),
        .. Element(MatroskaIds.Segment, Element(MatroskaIds.Info, Element(MatroskaIds.TimestampScale, [0x0F, 0x42, 0x40])),
            Element(MatroskaIds.Tracks, Element(MatroskaIds.TrackEntry,
                Element(MatroskaIds.TrackNumber, [1]), Element(MatroskaIds.TrackType, [2]), Element(MatroskaIds.CodecIdElement, "A_OPUS"u8.ToArray())))),
    ];

    private static readonly byte[] Timestamp = Element(MatroskaIds.Timestamp, [100]);

    // Track 1 at the given time: three Xiph-laced Opus frames of 20, 10 and 40 ms (TOC config 1, 0 and 2).
    private static byte[] Laced(byte time) => Element(MatroskaIds.SimpleBlock, [0x81, 0, time, 0x82, 2, 2, 3, 0x08, 0, 0x00, 0, 0, 0x10, 0]);

    [Fact]
    public void LacedOpusFramesGetDurationsAndFollowEachOther()
    {
        byte[] group = Element(MatroskaIds.BlockGroup, Element(MatroskaIds.Block, [0x81, 0, 70, 0x00, 0x08, 0]));
        using SegmentParser parser = new(MediaFormatId.Matroska);
        List<Seen> seen = Push(parser, [.. WebmInit(), .. Element(MatroskaIds.Cluster, Timestamp, Laced(0), group)], () => 1);

        Assert.Equal([100L, 120, 130, 170], Packets(seen).Select(p => p.Pts));
        Assert.Equal([960L, 480, 1920, 960], Packets(seen).Select(p => p.Duration.ToTicks(48000, MediaRounding.Floor)));
        Assert.Equal([2, 3, 2, 2], Packets(seen).Select(p => p.Size));
        Assert.Equal(SegmentEvent.MediaSegmentEnd, seen[^1].Event);
    }

    [Fact]
    public void WhatTheWebmByteStreamFormatForbidsThrows()
    {
        byte[] init = WebmInit();
        byte[] cluster = Element(MatroskaIds.Cluster, Timestamp, Laced(0));
        Rejects(MediaFormatId.Matroska, cluster);                                                             // before any initialization segment
        Rejects(MediaFormatId.Matroska, init, Element(MatroskaIds.Cluster, Laced(0), Timestamp));              // block before Timestamp
        Rejects(MediaFormatId.Matroska, init, Element(MatroskaIds.Cluster, Timestamp, Laced(9), Laced(1)));     // a track out of time order
        Rejects(MediaFormatId.Matroska, init, Element(MatroskaIds.SimpleBlock, [0x81, 0, 0, 0x80, 0]));        // block outside a Cluster
        Rejects(MediaFormatId.Matroska, init, Element(MatroskaIds.Cluster, Timestamp, Element(MatroskaIds.SimpleBlock, [0x81, 0, 0, 0x02, 9, 200])));
        Rejects(MediaFormatId.Matroska, init, new byte[] { 0, 0, 0, 0 });
        Rejects(MediaFormatId.Matroska, Load("video-180.mp4"));
    }

    [Fact]
    public void LimitsApply()
    {
        using SegmentParser parser = new(MediaFormatId.IsoBmff, new MediaLimits { MaxAllocationBytes = 100 });
        parser.Append(Load("video-180.mp4"));
        Assert.Throws<MediaLimitExceededException>(() => parser.Read());
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void MutatedAndTruncatedStreamsEndInEventsOrMediaExceptions(string name)
    {
        byte[] data = Load(name);
        Random random = new(12345 + name.Length);
        byte first = (byte)(FormatOf(name) == MediaFormatId.IsoBmff ? 0 : 1);
        for (int round = 0; round < 250; round++)
        {
            byte[] input = [first, (byte)random.Next(256), .. data];
            for (int i = random.Next(1, 6); i > 0; i--)
            {
                // Half of the damage lands in the headers at the front.
                int at = random.Next(2) == 0 ? random.Next(2, Math.Min(input.Length, 1500)) : random.Next(2, input.Length);
                input[at] = (byte)random.Next(256);
            }

            SegmentParserTarget.Run(round % 3 == 0 ? input.AsSpan(0, random.Next(2, input.Length)) : input);
        }
    }
}
