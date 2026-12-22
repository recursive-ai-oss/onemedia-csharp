using OneAudio;
using RecursiveAI.OneMedia.Audio;
using RecursiveAI.OneMedia.Codecs;

namespace RecursiveAI.OneMedia.Tests.Audio;

// After a seek the packet source says where the first packet it returns begins.
public class SeekTests
{
    private static string Fixture(string name) => System.IO.Path.Combine(AppContext.BaseDirectory, "testdata", "audio", name);

    private static List<(byte[] Data, long End)> ReadPackets(MediaTrackPacketSource source)
    {
        List<(byte[], long)> packets = [];
        while (source.TryReadPacket(out OneAudio.PacketView p))
        {
            if (!p.IsHeader)
            {
                packets.Add((p.Data.ToArray(), p.EndFrame));
            }
        }

        return packets;
    }

    // Every packet of these files holds the same number of frames, so packet i begins at i * size - PrimingFrames.
    [Theory]
    [InlineData("opus.mka", 960)]
    [InlineData("opus.webm", 960)]
    [InlineData("opus-video.webm", 960)]
    [InlineData("opus.mp4", 960)]
    [InlineData("aac.m4a", 1024)]
    [InlineData("aac.mka", 1024)]
    [InlineData("flac.mka", 0)]
    public void SeekReportsWhereTheFirstPacketBegins(string file, int size)
    {
        using MediaFile media = Media.Open(Fixture(file));
        MediaTrackPacketSource source = MediaTrackPacketSource.Create(media.Demuxer!, media.Audio!);
        List<(byte[] Data, long End)> all = ReadPackets(source);
        if (size == 0)
        {
            // FLAC: STREAMINFO's maximum block size, the size of every block but the last (RFC 9639 §8.2), is bytes 2-3 of its body.
            byte[] id = Headers(media)[0];
            size = (id[19] << 8) | id[20];
        }

        int rate = media.Audio!.Codec.Name == "opus" ? 48000 : media.Audio.Audio!.Value.SampleRate;
        long end = (long)all.Count * size - source.PrimingFrames;
        for (long target = end - 1; target >= -source.PrimingFrames; target -= Math.Max(1, end / 23))
        {
            source.SeekToFrame(target, out long start);
            Assert.True(start <= target + rate / 1000, $"{file}: asked {target}, starts at {start}");
            List<(byte[] Data, long End)> rest = ReadPackets(source);
            int index = all.Count - rest.Count;
            Assert.Equal(all[index].Data, rest[0].Data);
            // Matroska timestamps are whole milliseconds.
            long expected = (long)index * size - source.PrimingFrames;
            Assert.InRange(start, expected - rate / 1000, expected + rate / 1000);
        }
    }

    private static byte[][] Headers(MediaFile media)
    {
        using MediaFile again = Media.Open(media.Audio!.Codec.Name == "flac" ? Fixture("flac.mka") : throw new InvalidOperationException());
        MediaTrackPacketSource source = MediaTrackPacketSource.Create(again.Demuxer!, again.Audio!);
        Assert.True(source.TryReadPacket(out OneAudio.PacketView p));
        return [p.Data.ToArray()];
    }

    [Fact]
    public void OpusInMp4KeepsItsEndTrimAfterASeek()
    {
        using MediaFile media = Media.Open(Fixture("opus.mp4"));
        MediaTrackPacketSource source = MediaTrackPacketSource.Create(media.Demuxer!, media.Audio!);
        List<(byte[] Data, long End)> all = ReadPackets(source);
        Assert.True(all[^1].End >= 0, "the fixture has no end trim");
        source.SeekToFrame(source.LengthFrames / 2, out _);
        List<(byte[] Data, long End)> rest = ReadPackets(source);
        Assert.Equal(all[^1].End, rest[^1].End);

        using MediaFile again = Media.Open(Fixture("opus.mp4"));
        MediaTrackPacketSource fresh = MediaTrackPacketSource.Create(again.Demuxer!, again.Audio!);
        using IAudioDecoder decoder = MediaAudioExtensions.CreateRegistry().GetCodec(fresh.Codec).CreateDecoder(fresh, new AudioLimits());
        long whole = Count(decoder);
        decoder.Seek(whole / 2);
        Assert.Equal(whole - whole / 2, Count(decoder));
    }

    private static long Count(IAudioDecoder decoder)
    {
        float[] buffer = new float[4096 * decoder.Format.Channels];
        long total = 0;
        int got;
        while ((got = decoder.Read(buffer)) > 0)
        {
            total += got;
        }

        return total;
    }
}
