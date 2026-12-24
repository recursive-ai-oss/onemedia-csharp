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

            // Four megabytes beyond eight times the bytes used, which end with the one chunk.
            Assert.InRange(bytes, 4 << 20, (4 << 20) + (8 * (chunk + Size)) + Size);
            demuxer.Seek(MediaTime.Zero);
        }

        Assert.Contains(demuxer.Defects, d => d.Code == "isobmff.sample-reuse");
    }
}
