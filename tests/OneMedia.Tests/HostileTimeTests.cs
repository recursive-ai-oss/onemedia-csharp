using RecursiveAI.OneMedia.Matroska;
using static RecursiveAI.OneMedia.Tests.IsoBmffSupport.Mp4Builder;

namespace RecursiveAI.OneMedia.Tests;

// Times and durations no real file has, at the edge of 64 bits: nothing but a MediaException may come out.
public class HostileTimeTests
{
    private static byte[] Mp4(ulong movieDuration = 1, ulong mediaDuration = 1, ulong? editDuration = null, long editMediaTime = 0, uint sampleSize = 4, uint sampleCount = 1)
    {
        byte[] ftyp = Box("ftyp", "isom"u8.ToArray(), U32(0));
        byte[] mvhd = Full("mvhd", 1, 0, U64(0), U64(0), U32(1), U64(movieDuration), new byte[80]);
        byte[] tkhd = Full("tkhd", 0, 3, U32(0, 0, 1, 0, 1), new byte[60]);
        byte[] edts = editDuration is { } d
            ? Box("edts", Full("elst", 1, 0, U32(2), U64(d), U64(unchecked((ulong)editMediaTime)), U32(0x10000), U64(d), U64(unchecked((ulong)editMediaTime)), U32(0x10000)))
            : [];
        byte[] mdhd = Full("mdhd", 1, 0, U64(0), U64(0), U32(1), U64(mediaDuration), U32(0));
        byte[] hdlr = Full("hdlr", 0, 0, U32(0), "soun"u8.ToArray(), new byte[13]);
        byte[] entry = Box("mp4a", new byte[6], U16(1), new byte[8], U16(2), U16(16), U32(0), U32(44100u << 16));
        byte[] Stbl(uint offset) => Box("stbl",
            Full("stsd", 0, 0, U32(1), entry),
            Full("stts", 0, 0, U32(1, sampleCount, 1)),
            Full("stsc", 0, 0, U32(1, 1, sampleCount, 1)),
            Full("stsz", 0, 0, U32(sampleSize, sampleCount)),
            Full("stco", 0, 0, U32(1, offset)));
        byte[] Moov(uint offset) => Box("moov", mvhd, Box("trak", tkhd, edts, Box("mdia", mdhd, hdlr, Box("minf", Stbl(offset)))));
        uint data = (uint)(ftyp.Length + Moov(0).Length + 8);
        return Cat(ftyp, Moov(data), Box("mdat", [1, 2, 3, 4]));
    }

    private static byte[] Mkv(double duration, ulong scale = 1_000_000_000) =>
        Ebl.Cat(Ebl.Header(), Ebl.SegmentElement(Ebl.InfoElement(scale, duration), Ebl.TracksElement(Ebl.Track(1, 2, "A_AAC")), Ebl.ClusterElement(0, Ebl.Simple(1, 0, 0x80, Ebl.Fill(4, 1)))));

    // Everything a caller does with the times of an open file.
    private static void UseTimes(byte[] file)
    {
        using MediaFile media = Media.Open((ReadOnlyMemory<byte>)file);
        _ = media.Duration;
        _ = media.TracksDuration;
        _ = media.ExactDuration;
        _ = media.Facts;
        _ = media.CanPlay(RecursiveAI.OneMedia.Playback.BrowserProfiles.Chrome);
        IDemuxer demuxer = media.Demuxer!;
        while (demuxer.TryReadPacket(out _))
        {
        }

        foreach (MediaTime target in new[] { demuxer.Duration, new MediaTime(3600, 1), MediaTime.Zero })
        {
            if (target.IsKnown)
            {
                demuxer.Seek(target);
                demuxer.Seek(target, SeekMode.NextKeyframe);
                demuxer.TryReadPacket(out _);
            }
        }
    }

    [Theory]
    [InlineData(1UL << 62, 1UL, null)]
    [InlineData((ulong)long.MaxValue - 1, 1UL, null)]
    [InlineData(1UL, 1UL << 62, null)]
    [InlineData(1UL, 1UL, 1UL << 62)]
    [InlineData(1UL, 1UL, ulong.MaxValue)]
    [InlineData(0UL, 1UL << 62, 1UL << 62)]
    public void HugeMp4Durations(ulong movie, ulong media, ulong? edit) => UseTimes(Mp4(movie, media, edit));

    [Theory]
    [InlineData(long.MaxValue)]
    [InlineData(long.MinValue)]
    [InlineData(1L << 62)]
    public void HugeMp4EditMediaTime(long mediaTime) => UseTimes(Mp4(editDuration: 5, editMediaTime: mediaTime));

    [Theory]
    [InlineData(1e300)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NaN)]
    [InlineData(-1e300)]
    [InlineData(1e15)]
    public void HugeMatroskaDuration(double duration)
    {
        UseTimes(Mkv(duration));
        UseTimes(Mkv(duration, 1));
    }

    [Fact]
    public void ExifFractionAtTheEndOfTheCalendar()
    {
        // IFD0 points at the Exif IFD, which has DateTimeOriginal with a fraction and SubSecTimeOriginal with another.
        byte[] date = "9999:12:31 23:59:59.9999999\0"u8.ToArray();
        byte[] U16le(int v) => [(byte)v, (byte)(v >> 8)];
        byte[] U32le(int v) => [.. U16le(v), .. U16le(v >> 16)];
        byte[] tiff =
        [
            .. "II"u8, .. U16le(42), .. U32le(8),
            .. U16le(1), .. U16le(0x8769), .. U16le(4), .. U32le(1), .. U32le(26), .. U32le(0),
            .. U16le(2), .. U16le(0x9003), .. U16le(2), .. U32le(date.Length), .. U32le(56),
            .. U16le(0x9291), .. U16le(2), .. U32le(4), .. "999\0"u8, .. U32le(0),
            .. date,
        ];
        Assert.True(Exif.ExifBlock.TryParse(tiff, 0, MediaLimits.Default, new DefectLog(), out Exif.ExifBlock block));
        Assert.Single(block.ToEvidence().CaptureTime);
    }

    [Fact]
    public async Task RangedSourceOfUnknownLengthKeepsUnreachableOffsetsFromTheDelegate()
    {
        List<(long Offset, int Length)> asked = [];
        await using RangedMediaSource source = new(-1, (offset, destination, _) =>
        {
            asked.Add((offset, destination.Length));
            return ValueTask.FromResult(destination.Length);
        });
        Assert.Equal(0, await source.ReadAsync(long.MaxValue - 1, new byte[16]));
        Assert.Equal(0, await source.ReadAsync(1L << 60, new byte[16]));
        Assert.Equal(4, await source.ReadAsync((1L << 60) - 4, new byte[16]));
        Assert.Equal([((1L << 60) - 4, 4)], asked);
    }

    [Fact]
    public void LastCaptionFrameWithoutADurationInATimescaleThatDoesNotDivideNtsc()
    {
        // One NTSC frame (1001/30000 s), the stand-in length, is not a whole number of 600ths.
        global::RecursiveAI.OneMedia.Captions.EmbeddedCaptions captions = global::RecursiveAI.OneMedia.Captions.EmbeddedCaptions.Decode([new(new MediaTime(1, 600), MediaTime.Unknown, new global::RecursiveAI.OneMedia.Codecs.Captions.CcTriplet[] { new(true, 0, 0x94, 0x20) })]);
        Assert.NotNull(captions);
    }

    // A forward-only source has no length to check a size against: what is allocated follows what arrives.
    private static long AllocatedReadingForwardOnly(byte[] file)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            using Stream stream = new ForwardOnly(file);
            using MediaFile media = Media.Open(stream);
            while (media.Demuxer!.TryReadPacket(out _))
            {
            }
        }
        catch (MediaException)
        {
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private sealed class ForwardOnly(byte[] data) : MemoryStream(data, writable: false)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public void ForwardOnlySampleThatNeverArrivesIsNotAllocatedInFull() => Assert.True(AllocatedReadingForwardOnly(Mp4(sampleSize: 200 << 20)) < 8 << 20);

    [Theory]
    [InlineData("moov")]
    [InlineData("moof")]
    public void ForwardOnlyBoxThatNeverArrivesIsNotAllocatedInFull(string type)
    {
        byte[] file = Mp4();
        byte[] claim = Cat(U32(60 << 20), System.Text.Encoding.ASCII.GetBytes(type), new byte[64]);
        // The moof follows a sound movie box with a movie extends box; the moov stands in place of it.
        byte[] head = type == "moov" ? Box("ftyp", "isom"u8.ToArray(), U32(0)) : System.IO.File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "segments", "audio-aac.mp4"));
        if (type == "moof")
        {
            head = head[..(head.AsSpan().IndexOf("moof"u8) - 4)];
        }

        Assert.True(AllocatedReadingForwardOnly(Cat(head, claim)) < 8 << 20);
    }

    [Fact]
    public void ForwardOnlyMatroskaElementThatNeverArrivesIsNotAllocatedInFull()
    {
        // Tracks claiming 60 MiB (an eight-byte size) in a Segment of unknown size.
        byte[] file = Ebl.Cat(Ebl.Header(), [0x18, 0x53, 0x80, 0x67, 0xFF], Ebl.InfoElement(), [0x16, 0x54, 0xAE, 0x6B, 0x01, 0, 0, 0, 0x03, 0xC0, 0, 0], new byte[64]);
        Assert.True(AllocatedReadingForwardOnly(file) < 8 << 20);
    }

    // A count costs nothing to declare: the work done for it must follow the size of the file.
    private static (int Packets, List<DefectKind> Defects) ReadAll(byte[] file)
    {
        using MediaFile media = Media.Open((ReadOnlyMemory<byte>)file);
        int packets = 0;
        while (packets <= 100_000 && media.Demuxer!.TryReadPacket(out _))
        {
            packets++;
        }

        return (packets, [.. media.Defects.Select(d => d.Kind)]);
    }

    [Fact]
    public void MoreSamplesInTheTableThanTheFileHasBytesFor()
    {
        byte[] file = Mp4(sampleCount: 100_000_000);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        (int packets, List<DefectKind> defects) = ReadAll(file);
        Assert.InRange(packets, 1, file.Length);
        Assert.Contains(DefectKind.Truncated, defects);
        Assert.True(clock.Elapsed.TotalSeconds < 2);
    }

    [Theory]
    [InlineData(0u, 1)]
    [InlineData(1u, 1)]
    [InlineData(4u, 1)]
    [InlineData(0u, 200)]
    public void TrackRunsDeclaringMoreSamplesThanTheFileHasBytesFor(uint size, int runs)
    {
        byte[] source = System.IO.File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "segments", "audio-aac.mp4"));
        byte[] init = source[..(source.AsSpan().IndexOf("moof"u8) - 4)];
        // tfhd: default size; each trun has a count and nothing per sample.
        byte[] tfhd = Full("tfhd", 0, 0x020018, U32(1, 1, size));
        byte[] trun = Full("trun", 0, 0, U32(100_000_000));
        byte[] moof = Box("moof", Full("mfhd", 0, 0, U32(1)), Box("traf", [tfhd, .. Enumerable.Repeat(trun, runs)]));
        byte[] file = Cat(init, moof, Box("mdat", new byte[16]), moof, Box("mdat", new byte[16]));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        (int packets, List<DefectKind> defects) = ReadAll(file);
        Assert.InRange(packets, 0, file.Length);
        Assert.Contains(DefectKind.Truncated, defects);
        Assert.True(clock.Elapsed.TotalSeconds < 2);
    }

    [Fact]
    public void MoreTrackFragmentsInOneMovieFragmentThanAnyFileHas()
    {
        byte[] source = System.IO.File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "testdata", "segments", "audio-aac.mp4"));
        byte[] init = source[..(source.AsSpan().IndexOf("moof"u8) - 4)];
        byte[] traf = Box("traf", Full("tfhd", 0, 0x020000, U32(1)));
        byte[] moof = Box("moof", [Full("mfhd", 0, 0, U32(1)), .. Enumerable.Repeat(traf, 2000)]);
        (_, List<DefectKind> defects) = ReadAll(Cat(init, moof, Box("mdat", new byte[16])));
        Assert.Contains(DefectKind.LimitReached, defects);
    }

    [Fact]
    public void TinySubtitlePicturesThatClaimAFullScreenEachStopAtTheBudget()
    {
        // A DVD subpicture unit of 30 bytes, no pixel data, for a 1920 x 1080 display area: start, area, pixel offsets, end.
        byte[] spu =
        [
            0, 30, 0, 6, 0, 0,
            0, 0, 0, 6,
            0x05, 0x00, 0x07, 0x7F, 0x00, 0x04, 0x37,
            0x06, 0, 4, 0, 4,
            0x03, 0x01, 0x23,
            0x04, 0xFF, 0xF0,
            0x01,
            0xFF,
        ];
        global::RecursiveAI.OneMedia.Captions.VobSubDecoder decoder = new();
        long pictures = 0;
        Assert.Throws<MediaLimitExceededException>(() =>
        {
            for (int i = 0; i < 1000; i++)
            {
                pictures += decoder.Decode(spu, new MediaTime(i, 1)).Count;
            }
        });
        Assert.InRange(pictures, 1, 20);
    }

    [Fact]
    public void CompressedId3FramesDoNotGetTheMemoryTheyOnlyClaim()
    {
        // ID3v2.4, 40 comment frames, each compressed, stating 8 MiB and holding two bytes of text.
        using MemoryStream packed = new();
        using (System.IO.Compression.ZLibStream z = new(packed, System.IO.Compression.CompressionMode.Compress, leaveOpen: true))
        {
            z.Write("\u0003a"u8);
        }

        static byte[] Syncsafe(int v) => [(byte)(v >> 21 & 127), (byte)(v >> 14 & 127), (byte)(v >> 7 & 127), (byte)(v & 127)];
        byte[] data = packed.ToArray();
        byte[] frame = Cat("TIT2"u8.ToArray(), Syncsafe(data.Length + 4), [0, 9], Syncsafe(8 << 20), data);
        byte[] body = Cat([.. Enumerable.Repeat(frame, 40)]);
        byte[] tag = Cat("ID3"u8.ToArray(), [4, 0, 0], Syncsafe(body.Length), body);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(global::RecursiveAI.OneMedia.Tags.Id3.Id3Tag.TryRead(new MemoryMediaSource(tag), 0, out _, MediaLimits.Default, new DefectLog()));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 8 << 20);
    }

    [Fact]
    public async Task MatroskaTagsThatClaimMoreThanTheFileAreNotAllocatedInFull()
    {
        // Tags claiming 200 MiB before the first Cluster.
        byte[] file = Ebl.Cat(Ebl.Header(), [0x18, 0x53, 0x80, 0x67, 0xFF], Ebl.InfoElement(), Ebl.TracksElement(Ebl.Track(1, 2, "A_AAC")),
            Ebl.ClusterElement(0, Ebl.Simple(1, 0, 0x80, Ebl.Fill(4, 1))), [0x12, 0x54, 0xC3, 0x67, 0x01, 0, 0, 0, 0x0C, 0x80, 0, 0], new byte[64]);
        byte[] early = Ebl.Cat(Ebl.Header(), [0x18, 0x53, 0x80, 0x67, 0xFF], Ebl.InfoElement(), Ebl.TracksElement(Ebl.Track(1, 2, "A_AAC")),
            [0x12, 0x54, 0xC3, 0x67, 0x01, 0, 0, 0, 0x0C, 0x80, 0, 0], new byte[64]);
        foreach (byte[] one in new[] { file, early })
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            try
            {
                await using MediaFile media = await MediaFile.OpenAsync(new MemoryMediaSource(one));
                await media.ReadMetadataAsync();
            }
            catch (MediaException)
            {
            }

            Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 8 << 20);
        }
    }

    [Fact]
    public void StrippedHeaderTooLongToBeOneIsNotPutBackOnEveryFrame()
    {
        byte[] encodings = Ebl.El(0x6D80, Ebl.El(0x6240, Ebl.El(0x5034, Ebl.U(0x4254, 3), Ebl.Bin(0x4255, new byte[5000]))));
        byte[] file = Ebl.Cat(Ebl.Header(), Ebl.SegmentElement(Ebl.InfoElement(), Ebl.TracksElement(Ebl.Track(1, 2, "A_AAC", encodings)), Ebl.ClusterElement(0, Ebl.Simple(1, 0, 0x80, Ebl.Fill(4, 1)))));
        using MediaFile media = Media.Open((ReadOnlyMemory<byte>)file);
        Assert.True(media.Demuxer!.TryReadPacket(out PacketView packet));
        Assert.Equal(4, packet.Data.Length);
        Assert.Contains(media.Defects, d => d.Kind == DefectKind.Unsupported);
    }
}
