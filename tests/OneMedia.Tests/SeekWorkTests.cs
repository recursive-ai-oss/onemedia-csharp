using System.Buffers.Binary;
using RecursiveAI.OneMedia.Avi;
using RecursiveAI.OneMedia.IsoBmff;
using RecursiveAI.OneMedia.MpegTs;
using RecursiveAI.OneMedia.Tests.IsoBmffSupport;
using RecursiveAI.OneMedia.Tests.Avi;
using static RecursiveAI.OneMedia.Tests.AsfBuilder;

namespace RecursiveAI.OneMedia.Tests;

// One seek reads no more than a few times the file, however the keyframes, the index and the times are laid out, and lands where the
// keyframes say.
public class SeekWorkTests
{
    private sealed class Counting(byte[] data) : IMediaSource
    {
        public long Bytes { get; set; }

        public long Limit { get; set; } = long.MaxValue;

        public long Length => data.Length;

        public int Read(long offset, Span<byte> destination, CancellationToken cancellationToken = default)
        {
            int n = (int)Math.Clamp(data.Length - offset, 0, destination.Length);
            if (n > 0)
            {
                data.AsSpan((int)offset, n).CopyTo(destination);
                Bytes += n;
                Assert.True(Bytes <= Limit, $"A seek read more than {Limit} bytes of a file of {data.Length}.");
            }

            return n;
        }

        public void Dispose()
        {
        }
    }

    private static MediaTime Measured(IDemuxer demuxer, Counting source, MediaTime target, SeekMode mode = SeekMode.PreviousKeyframe)
    {
        source.Bytes = 0;
        source.Limit = 8 * source.Length;
        MediaTime landed = demuxer.Seek(target, mode);
        source.Limit = long.MaxValue;
        return landed;
    }

    // Every sample has its own composition offset entry and presents far after it decodes; one chunk holds them all.
    [Theory]
    [InlineData(4000)]
    [InlineData(8000)]
    [InlineData(200_000)]
    public void SteppingBackToAnMp4SyncSampleIsOnePass(int samples)
    {
        Mp4Builder.TrackSpec track = new() { SampleCount = samples, SamplesPerChunk = samples, SizeOf = _ => 1, CompositionOffsetOf = i => i == 0 ? 0 : 100_000_000 + (i & 1) };
        Counting source = new(Mp4Builder.Build([track], moovFirst: true).ToArray([track]));
        using IsoBmffDemuxer demuxer = IsoBmffDemuxer.Open(source);
        Assert.Equal(0, Measured(demuxer, source, new MediaTime((samples - 1) * 40L, 1000)).Ticks);
    }

    [Fact]
    public void SteppingBackToAnMp4SyncSampleLandsOnTheLastOneShownByTheTarget()
    {
        Random random = new(1);
        for (int round = 0; round < 200; round++)
        {
            int samples = random.Next(1, 60);
            int[] offsets = [.. Enumerable.Range(0, samples).Select(_ => random.Next(4) * random.Next(200))];
            int[] durations = [.. Enumerable.Range(0, samples).Select(_ => random.Next(3) * 20)];
            bool[] sync = [.. Enumerable.Range(0, samples).Select(_ => random.Next(3) == 0)];
            sync[random.Next(samples)] = true;
            Mp4Builder.TrackSpec track = new()
            {
                SampleCount = samples, SamplesPerChunk = random.Next(1, 8), DurationOf = i => (uint)durations[i], CompositionOffsetOf = i => offsets[i / 3 * 3], IsSync = i => sync[i],
            };
            using IsoBmffDemuxer demuxer = IsoBmffDemuxer.Open(new MemoryMediaSource(Mp4Builder.Build([track], moovFirst: true).ToArray([track])));
            long[] dts = [.. Enumerable.Range(0, samples).Select(i => (long)durations.Take(i).Sum())];
            for (long target = 0; target <= dts[^1] + 700; target += 13)
            {
                // The last sample decoded by the target, the sync sample at or before it, then back to one that is shown by then.
                int found = Math.Max(0, Array.FindLastIndex(dts, d => d <= target));
                int first = Array.IndexOf(sync, true);
                int from = Math.Max(first, Array.FindLastIndex(sync, found, s => s));
                int land = first;
                for (int i = from; i >= 0; i--)
                {
                    if (sync[i] && dts[i] + offsets[i / 3 * 3] <= target)
                    {
                        land = i;
                        break;
                    }
                }

                MediaTime landed = demuxer.Seek(new MediaTime(target, 1000));
                Assert.True(dts[land] + offsets[land / 3 * 3] == landed.Ticks, $"round {round} target {target}: expected sample {land}, landed at {landed.Ticks}");
            }
        }
    }

    private static byte[] Asf(int packets, Func<int, bool> key, Func<int, uint> timeMs, int[] index)
    {
        AsfBuilder b = new();
        b.AddFileProperties().AddVideoStream(1, "WMV3", 320, 240, false);
        for (int i = 0; i < packets; i++)
        {
            b.AddPacket(false, new Payload(1, key(i), (uint)(i & 255), 0, 100, 1000 + timeMs(i), new byte[100]));
        }

        b.AddSimpleIndex(10_000, index);
        return b.Build();
    }

    // The only keyframe comes last, so no index entry has one at or before the wanted time.
    [Theory]
    [InlineData(2000)]
    [InlineData(4000)]
    public void RetryingEarlierAsfIndexEntriesReadsEachPacketOnce(int packets)
    {
        Counting source = new(Asf(packets, i => i == packets - 1, i => i == packets - 1 ? 1_000_000u : (uint)i, [.. Enumerable.Range(0, packets)]));
        using IDemuxer demuxer = MediaFormats.Create().Open(source);
        Assert.Equal(new MediaTime(1_000_000, 1000), Measured(demuxer, source, new MediaTime(packets, 1000)));
    }

    [Fact]
    public void RetryingEarlierAsfIndexEntriesLandsOnTheSameKeyframe()
    {
        Random random = new(2);
        for (int round = 0; round < 100; round++)
        {
            int packets = random.Next(2, round < 50 ? 60 : 600);
            int rare = round % 2 == 0 ? 8 : 150;
            bool[] key = [.. Enumerable.Range(0, packets).Select(_ => random.Next(rare) == 0)];
            key[random.Next(packets)] = true;
            // Entries in no particular order, many of them past the packet they should name.
            int[] index = [.. Enumerable.Range(0, packets + 3).Select(_ => random.Next(packets))];
            using IDemuxer demuxer = MediaFormats.Create().Open(new MemoryMediaSource(Asf(packets, i => key[i], i => (uint)(i * 2), index)));
            for (int wanted = 0; wanted < (packets * 2) + 4; wanted += packets < 60 ? 1 : 17)
            {
                int expected = Array.FindLastIndex(key, k => k) is var last && Enumerable.Range(0, packets).Where(i => key[i] && i * 2 <= wanted).DefaultIfEmpty(-1).Last() is var at && at >= 0 ? at : Array.IndexOf(key, true);
                Assert.True(expected * 2 == demuxer.Seek(new MediaTime(wanted, 1000)).Ticks, $"round {round} wanted {wanted}: expected packet {expected}, keys up to {last}");
                Assert.True(demuxer.TryReadPacket(out PacketView p));
                Assert.Equal(expected * 2, p.Info.Pts.Ticks);
            }
        }
    }

    // H.264 access units of one size, one every 3000 ticks of the 90 kHz clock from 90000.
    private static byte[] AccessUnit(bool key, int size)
    {
        byte[] au = new byte[size];
        au.AsSpan().Fill(0xAA);
        new byte[] { 0, 0, 0, 1, 0x09, 0xF0, 0, 0, 0, 1, (byte)(key ? 0x65 : 0x41), 0x88 }.CopyTo(au, 0);
        return au;
    }

    private static byte[] Pes(byte[] au, long pts, bool stated)
    {
        byte[] head = [0, 0, 1, 0xE0, 0, 0, 0x80, 0x80, 5,
            (byte)(0x21 | ((pts >> 29) & 0x0E)), (byte)(pts >> 22), (byte)(1 | (pts >> 14)), (byte)(pts >> 7), (byte)(1 | (pts << 1))];
        if (stated)
        {
            BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(4), (ushort)(head.Length - 6 + au.Length));
        }

        return [.. head, .. au];
    }

    private const int AccessUnitBytes = 18_000;

    private static byte[] Transport(int frames, Func<int, bool> key)
    {
        MemoryStream file = new();
        int[] counters = new int[0x2000];
        void Packets(int pid, ReadOnlySpan<byte> payload)
        {
            Span<byte> p = stackalloc byte[188];
            for (int at = 0; at < payload.Length;)
            {
                int n = Math.Min(184, payload.Length - at);
                p.Fill(0xFF);
                p[0] = 0x47;
                p[1] = (byte)((at == 0 ? 0x40 : 0) | (pid >> 8));
                p[2] = (byte)pid;
                p[3] = (byte)((n < 184 ? 0x30 : 0x10) | (counters[pid]++ & 15));
                if (n < 184)
                {
                    p[4] = (byte)(183 - n);
                    if (n < 183)
                    {
                        p[5] = 0;
                    }
                }

                payload.Slice(at, n).CopyTo(p[(188 - n)..]);
                file.Write(p);
                at += n;
            }
        }

        void Table(int pid, byte[] section)
        {
            byte[] all = [0, .. section, 0, 0, 0, 0];
            BinaryPrimitives.WriteUInt32BigEndian(all.AsSpan(all.Length - 4), Mpeg2Crc.Compute(section));
            Packets(pid, all);
        }

        Table(0, [0, 0xB0, 13, 0, 1, 0xC1, 0, 0, 0, 1, 0xF0, 0x00]);
        Table(0x1000, [2, 0xB0, 18, 0, 1, 0xC1, 0, 0, 0xE1, 0x00, 0xF0, 0x00, 0x1B, 0xE1, 0x00, 0xF0, 0x00]);
        for (int i = 0; i < frames; i++)
        {
            Packets(0x100, Pes(AccessUnit(key(i), AccessUnitBytes), 90000 + (i * 3000L), stated: false));
        }

        return file.ToArray();
    }

    private static byte[] Program(int frames, Func<int, bool> key)
    {
        MemoryStream file = new();
        for (int i = 0; i < frames; i++)
        {
            file.Write([0, 0, 1, 0xBA, 0x44, 0x00, 0x04, 0x00, 0x04, 0x01, 0x01, 0x89, 0xC3, 0xF8]);
            file.Write(Pes(AccessUnit(key(i), AccessUnitBytes), 90000 + (i * 3000L), stated: true));
        }

        return file.ToArray();
    }

    // Only the first frame is a keyframe: the search starts near the target and has to go all the way back.
    [Theory]
    [InlineData(false, 2400)]
    [InlineData(false, 4800)]
    [InlineData(true, 2400)]
    [InlineData(true, 4800)]
    public void SteppingBackThroughATransportOrProgramStreamDoesNotReadItOverAndOver(bool program, int frames)
    {
        Counting source = new(program ? Program(frames, i => i == 0) : Transport(frames, i => i == 0));
        using IDemuxer demuxer = MediaFormats.Create().Open(source);
        Assert.Equal(90000, Measured(demuxer, source, new MediaTime(90000 + ((frames - 2) * 3000L), 90000)).Ticks);
    }

    // Keyframes further apart than a step back.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SteppingBackThroughATransportOrProgramStreamLandsOnTheSameKeyframe(bool program)
    {
        const int frames = 2000, apart = 700, first = 5;
        static bool Key(int i) => i % apart == first;
        using IDemuxer demuxer = MediaFormats.Create().Open(new MemoryMediaSource(program ? Program(frames, Key) : Transport(frames, Key)));
        foreach (SeekMode mode in new[] { SeekMode.PreviousKeyframe, SeekMode.NextKeyframe })
        {
            foreach (int frame in new[] { 0, 4, 5, 6, 300, 704, 705, 706, 1000, 1404, 1405, 1700, 1999, 2500 })
            {
                int previous = Math.Max(first, ((frame - first + apart) / apart * apart) - apart + first);
                int next = Math.Max(first, (frame - first + apart - 1) / apart * apart + first);
                // With no keyframe left after the target, the search for the next one ends on the first.
                int expected = mode == SeekMode.PreviousKeyframe ? Math.Min(previous, first + ((frames - 1 - first) / apart * apart)) : next < frames ? next : first;
                MediaTime landed = demuxer.Seek(new MediaTime(90000 + (frame * 3000L), 90000), mode);
                // A program stream with no keyframe on the wanted side says so; a transport stream lands on the first one.
                if (program && (mode == SeekMode.PreviousKeyframe ? frame < first : next >= frames))
                {
                    Assert.False(landed.IsKnown);
                    continue;
                }

                Assert.Equal(90000 + (expected * 3000L), landed.Ticks);
                Assert.True(demuxer.TryReadPacket(out PacketView p));
                Assert.Equal(90000 + (expected * 3000L), p.Info.Pts.Ticks);
            }
        }
    }

    // AVI walks the chunk headers from the start, once to find the keyframe and once to set the clocks.
    [Theory]
    [InlineData(20_000)]
    [InlineData(40_000)]
    public void SeekingAnAviFileWalksItTwiceAtMost(int chunks)
    {
        AviBuilder b = new();
        b.Streams.Add(new AviBuilder.StreamSpec("vids", "XVID", 1, 25, 0, AviBuilder.Bitmap(64, 48, "XVID")));
        for (int i = 0; i < chunks; i++)
        {
            b.Chunks.Add(new AviBuilder.ChunkSpec(0, new byte[100], Key: i == 0));
        }

        Counting source = new(b.Build());
        using AviDemuxer demuxer = AviDemuxer.Open(source);
        Assert.Equal(0, Measured(demuxer, source, new MediaTime(chunks, 25)).Ticks);
    }

    private static byte[] Element(uint id, params byte[][] parts)
    {
        byte[] body = [.. parts.SelectMany(p => p)];
        List<byte> element = [.. BitConverter.GetBytes(id).Reverse().SkipWhile(b => b == 0)];
        element.AddRange([0x10, (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length]);
        element.AddRange(body);
        return [.. element];
    }

    // A WebM file of small Clusters, each holding one video block that is not a keyframe, and then a zero byte where an element should start.
    private static byte[] DamagedClusters(int clusters)
    {
        byte[] video = Element(0xAE, Element(0xD7, [1]), Element(0x83, [1]), Element(0x86, "V_VP8"u8.ToArray()), Element(0xE0, Element(0xB0, [64]), Element(0xBA, [48])));
        List<byte> file = [.. Element(0x1A45DFA3, Element(0x4282, "webm"u8.ToArray())), 0x18, 0x53, 0x80, 0x67, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
        file.AddRange(Element(0x1549A966, Element(0x2AD7B1, [0x0F, 0x42, 0x40])));
        file.AddRange(Element(0x1654AE6B, video));
        for (int i = 0; i < clusters; i++)
        {
            byte[] time = Element(0xE7, [(byte)(i >> 8), (byte)i]), block = Element(0xA3, [0x81, 0, 0, 0, 1]);
            file.AddRange(Element(0x1F43B675, time, block, [0]));
        }

        return [.. file];
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(2000)]
    public void DamagedMatroskaClustersAreNotReadOverAndOver(int clusters)
    {
        Counting source = new(DamagedClusters(clusters));
        source.Limit = 4 * source.Length;
        using IDemuxer demuxer = MediaFormats.Create().Open(source);
        int packets = 0;
        while (demuxer.TryReadPacket(out _))
        {
            packets++;
        }

        Assert.Equal(clusters, packets);
        foreach (int wanted in new[] { 0, 500, clusters - 1, 1_000_000 })
        {
            source.Bytes = 0;
            int expected = Math.Min(wanted, clusters - 1);
            Assert.Equal(new MediaTime(expected, 1000), demuxer.Seek(new MediaTime(wanted, 1000)));
            Assert.True(demuxer.TryReadPacket(out PacketView p));
            Assert.Equal(expected, p.Info.Pts.Ticks * 1000 / p.Info.Pts.Timescale);
        }
    }

    // Every third chunk header is overwritten, so reading has to look for the next one each time.
    [Theory]
    [InlineData(1000)]
    [InlineData(4000)]
    public void DamagedAviChunksAreNotReadOverAndOver(int chunks)
    {
        AviBuilder b = new() { WriteIdx1 = false };
        b.Streams.Add(new AviBuilder.StreamSpec("vids", "XVID", 1, 25, 0, AviBuilder.Bitmap(64, 48, "XVID")));
        for (int i = 0; i < chunks; i++)
        {
            b.Chunks.Add(new AviBuilder.ChunkSpec(0, new byte[100], Key: true));
        }

        byte[] file = b.Build();
        for (int at = file.AsSpan().IndexOf("00dc"u8), i = 0; i < chunks; at += 108, i++)
        {
            if (i % 3 == 1)
            {
                file.AsSpan(at, 4).Fill(1);
            }
        }

        Counting source = new(file);
        source.Limit = 4 * source.Length;
        using AviDemuxer demuxer = AviDemuxer.Open(source);
        int packets = 0;
        while (demuxer.TryReadPacket(out _))
        {
            packets++;
        }

        Assert.Equal(chunks - (chunks / 3), packets);
    }
}

