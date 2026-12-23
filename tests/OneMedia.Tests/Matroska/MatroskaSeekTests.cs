using RecursiveAI.OneMedia.Matroska;
using static RecursiveAI.OneMedia.Tests.Ebl;

namespace RecursiveAI.OneMedia.Tests;

// Where a seek lands: on a keyframe at or before the target, with sound from at or before it.
public class MatroskaSeekTests
{
    // Ten Clusters of 200 ms in time order: pictures every 40 ms with a keyframe every 400 ms, sound every 128 ms. A packet of sound that
    // begins before a Cluster does is in the Cluster before, ahead of the keyframe.
    private static byte[] Film((int Time, int Cluster)[]? cues, int cueShift = 0)
    {
        byte[] info = El(0x1549A966, U(0x2AD7B1, 1_000_000));
        byte[] opusHead = [.. "OpusHead"u8, 1, 1, 0, 0, 0x80, 0xBB, 0, 0, 0, 0, 0];
        byte[] tracks = El(0x1654AE6B,
            El(0xAE, U(0xD7, 1), U(0x73C5, 1), U(0x83, 1), S(0x86, "V_VP9"), El(0xE0, U(0xB0, 64), U(0xBA, 48))),
            El(0xAE, U(0xD7, 2), U(0x73C5, 2), U(0x83, 2), S(0x86, "A_OPUS"), Bin(0x63A2, opusHead), El(0xE1, F64(0xB5, 48000), U(0x9F, 1))));
        byte[][] clusters = [.. Enumerable.Range(0, 10).Select(c =>
        {
            List<(int Time, byte[] Block)> blocks = [];
            for (int ms = c * 200; ms < (c + 1) * 200; ms += 40)
            {
                blocks.Add((ms, Bin(0xA3, [0x81, 0, (byte)(ms - (c * 200)), (byte)(ms % 400 == 0 ? 0x80 : 0), 1, 2, 3])));
            }

            for (int ms = 0; ms < 2000; ms += 128)
            {
                if (ms >= c * 200 && ms < (c + 1) * 200)
                {
                    blocks.Add((ms, Bin(0xA3, [0x82, 0, (byte)(ms - (c * 200)), 0x80, 0xFC, 1, 2])));
                }
            }

            return El(0x1F43B675, [U(0xE7, (ulong)(c * 200)), .. blocks.OrderBy(b => b.Time).Select(b => b.Block)]);
        })];

        byte[] index = [];
        for (int pass = 0; cues is not null && pass < 4; pass++)
        {
            int first = info.Length + tracks.Length + index.Length;
            index = El(0x1C53BB6B, [.. cues.Select(q => El(0xBB, U(0xB3, (ulong)q.Time), El(0xB7, U(0xF7, 1), U(0xF1, (ulong)(first + clusters.Take(q.Cluster).Sum(x => x.Length) + cueShift)))))]);
        }

        return Cat(El(0x1A45DFA3, S(0x4282, "webm")), El(0x18538067, [info, tracks, index, .. clusters]));
    }

    private static readonly (int, int)[] Cued = [(0, 0), (400, 2), (800, 4), (1200, 6), (1600, 8)];

    // The first picture and the first sound after a seek, in milliseconds, and whether the picture is a keyframe.
    private static (long Picture, bool Key, long? Sound) Seek(byte[] file, int ms, bool sound = true)
    {
        using MatroskaDemuxer demuxer = MatroskaDemuxer.Open(new MemoryMediaSource(file));
        demuxer.SetTrackEnabled(1, sound);
        demuxer.Seek(new MediaTime(ms, 1000));
        (long Time, bool Key)? picture = null;
        long? heard = null;
        while ((picture is null || (sound && heard is null)) && demuxer.TryReadPacket(out PacketView p))
        {
            long time = p.Info.Pts.Rescale(1000, MediaRounding.NearestAwayFromZero).Ticks;
            if (p.Info.TrackIndex == 0)
            {
                picture ??= (time, (p.Info.Flags & PacketAttributes.Keyframe) != 0);
            }
            else
            {
                heard ??= time;
            }
        }

        Assert.NotNull(picture);
        return (picture.Value.Time, picture.Value.Key, heard);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WithoutCuesASeekStartsAtAKeyframe(bool sound)
    {
        (long picture, bool key, long? heard) = Seek(Film(null), 1000, sound);
        Assert.Equal((800L, true), (picture, key));
        Assert.True(!sound || heard <= 1000, $"sound from {heard}");
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1000, 0)] // no point names a later place before the target, and finding one would take reading every Cluster
    public void ACueIndexThatStartsPastTheTargetDoesNotJumpForward(int target, int expected)
    {
        (long picture, bool key, long? heard) = Seek(Film([(1600, 8)]), target);
        Assert.Equal(((long)expected, true), (picture, key));
        Assert.True(heard <= target, $"sound from {heard}");
    }

    [Fact]
    public void TheSoundStoredAheadOfTheKeyframeIsNotLost()
    {
        // The packet from 768 ms to 896 ms holds 800 ms and is in the Cluster before the keyframe's.
        (long picture, bool key, long? heard) = Seek(Film(Cued), 800);
        Assert.Equal((800L, true), (picture, key));
        // Cues name every second Cluster, so reading starts two back and runs through that packet.
        Assert.True(heard <= 768, $"sound from {heard}");
    }

    [Fact]
    public void ACueThatPointsInsideAClusterIsLeftAside()
    {
        (long picture, bool key, long? heard) = Seek(Film(Cued, cueShift: 3), 1000);
        Assert.Equal((800L, true), (picture, key));
        Assert.True(heard <= 1000);
    }
}
