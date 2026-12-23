using System.Buffers.Binary;
using RecursiveAI.OneMedia.Audio;
using RecursiveAI.OneMedia.Matroska;
using static RecursiveAI.OneMedia.Tests.Ebl;

namespace RecursiveAI.OneMedia.Tests;

// Seeking the sound of a file whose Cues index only its video, as WebM files usually do.
public class MatroskaAudioSeekTests
{
    private const int Clusters = 40;
    private const int VideoBytes = 20_000;

    // One Cluster a second: a video keyframe at its start and an Opus packet 10 ms later.
    private static (byte[] File, int[] ClusterOffsets) Build()
    {
        byte[] head = El(0x1A45DFA3, S(0x4282, "webm"));
        byte[] info = El(0x1549A966, U(0x2AD7B1, 1_000_000));
        byte[] opusHead = [.. "OpusHead"u8, 1, 1, 0, 0, 0x80, 0xBB, 0, 0, 0, 0, 0];
        byte[] tracks = El(0x1654AE6B,
            El(0xAE, U(0xD7, 1), U(0x73C5, 1), U(0x83, 1), S(0x86, "V_VP9"), El(0xE0, U(0xB0, 64), U(0xBA, 48))),
            El(0xAE, U(0xD7, 2), U(0x73C5, 2), U(0x83, 2), S(0x86, "A_OPUS"), Bin(0x63A2, opusHead), El(0xE1, F64(0xB5, 48000), U(0x9F, 1))));
        byte[][] clusters = [.. Enumerable.Range(0, Clusters).Select(k => El(0x1F43B675, U(0xE7, (ulong)(k * 1000)),
            Bin(0xA3, [0x81, 0, 0, 0x80, .. new byte[VideoBytes]]), Bin(0xA3, [0x82, 0, 10, 0x80, 0xFC, 1, 2, 3])))];

        // The Cues state where the Clusters are, which depends on the Cues' own length: settle it by building them again.
        byte[] cues = [];
        int[] offsets = new int[Clusters];
        for (int pass = 0; pass < 4; pass++)
        {
            int at = info.Length + tracks.Length + cues.Length;
            for (int k = 0; k < Clusters; k++)
            {
                offsets[k] = at;
                at += clusters[k].Length;
            }

            cues = El(0x1C53BB6B, [.. Enumerable.Range(0, Clusters).Select(k => El(0xBB, U(0xB3, (ulong)(k * 1000)), El(0xB7, U(0xF7, 1), U(0xF1, (ulong)offsets[k]))))]);
        }

        byte[] body = Cat([info, tracks, cues, .. clusters]);
        byte[] file = Cat(head, El(0x18538067, body));
        int start = file.Length - body.Length;
        return (file, [.. offsets.Select(o => o + start)]);
    }

    private sealed class CountingSource(byte[] data) : IMediaSource, IAsyncMediaSource
    {
        public List<(long Offset, int Count)> Reads { get; } = [];

        public long Length => data.Length;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => default;

        public int Read(long offset, Span<byte> destination, CancellationToken cancellationToken = default)
        {
            int n = (int)Math.Max(0, Math.Min(destination.Length, data.Length - offset));
            data.AsSpan((int)Math.Min(offset, data.Length), n).CopyTo(destination);
            Reads.Add((offset, n));
            return n;
        }

        public ValueTask<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default) =>
            new(Read(offset, destination.Span, cancellationToken));
    }

    // Nothing between the second Cluster and the third before the target may be read.
    private static void AssertNothingBetweenWasRead(CountingSource source, int[] clusters, int target) =>
        Assert.DoesNotContain(source.Reads, r => r.Offset + r.Count > clusters[3] && r.Offset < clusters[target - 3]);

    [Theory]
    [InlineData(30_500, 30_010)] // the Cluster of the Cue holds the target
    [InlineData(30_002, 29_010)] // its sound starts after the target: the one before
    [InlineData(5, 10)] // before the first packet
    public void SeekingTheSoundAloneUsesTheVideoCues(int targetMs, int firstMs)
    {
        (byte[] file, int[] clusters) = Build();
        CountingSource source = new(file);
        using MatroskaDemuxer demuxer = MatroskaDemuxer.Open(source);
        demuxer.SetTrackEnabled(0, false);
        source.Reads.Clear();
        demuxer.Seek(new MediaTime(targetMs, 1000));
        Assert.True(demuxer.TryReadPacket(out PacketView packet));
        Assert.Equal(new MediaTime(firstMs, 1000), packet.Info.Pts);
        if (targetMs > 1000)
        {
            AssertNothingBetweenWasRead(source, clusters, 30);
        }
    }

    [Fact]
    public async Task SeekingTheSoundAloneUsesTheVideoCuesAsynchronously()
    {
        (byte[] file, int[] clusters) = Build();
        CountingSource source = new(file);
        await using MatroskaAsyncDemuxer demuxer = await MatroskaAsyncDemuxer.OpenAsync((IAsyncMediaSource)source, cancellationToken: TestContext.Current.CancellationToken);
        demuxer.SetTrackEnabled(0, false);
        source.Reads.Clear();
        await demuxer.SeekAsync(new MediaTime(30_002, 1000), cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(await demuxer.ReadPacketAsync(TestContext.Current.CancellationToken));
        Assert.Equal(new MediaTime(29_010, 1000), demuxer.Current.Info.Pts);
        AssertNothingBetweenWasRead(source, clusters, 30);
    }

    [Fact]
    public void SeekToFrameLandsAtOrBeforeTheFrame()
    {
        (byte[] file, int[] clusters) = Build();
        CountingSource source = new(file);
        using MatroskaDemuxer demuxer = MatroskaDemuxer.Open(source);
        using MediaTrackPacketSource packets = MediaTrackPacketSource.Create(demuxer, demuxer.Tracks[1]);
        source.Reads.Clear();
        packets.SeekToFrame(30 * 48000 + 96, out long start);
        Assert.Equal(29 * 48000 + 480, start);
        AssertNothingBetweenWasRead(source, clusters, 30);
    }
}
