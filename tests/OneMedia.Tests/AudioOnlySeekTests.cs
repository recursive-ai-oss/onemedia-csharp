using System.Buffers.Binary;
using RecursiveAI.OneMedia.Tests.Avi;
using static RecursiveAI.OneMedia.Tests.AsfBuilder;

namespace RecursiveAI.OneMedia.Tests;

// Sound often leads the pictures in a file. With the video switched off, a seek to the start must still find the first of the sound.
public class AudioOnlySeekTests
{
    private static byte[] Avi()
    {
        AviBuilder b = new() { WriteIdx1 = true };
        b.Streams.Add(new AviBuilder.StreamSpec("vids", "MJPG", 1, 10, 0, AviBuilder.Bitmap(8, 8, "MJPG")));
        b.Streams.Add(new AviBuilder.StreamSpec("auds", "\0\0\0\0", 1152, 44100, 0, AviBuilder.Wave(0x55, 1, 44100, 1152, 0)));
        b.Chunks.Add(new AviBuilder.ChunkSpec(1, [1, 1, 1, 1], Kind: "wb"));
        b.Chunks.Add(new AviBuilder.ChunkSpec(0, [9, 9], Kind: "dc"));
        b.Chunks.Add(new AviBuilder.ChunkSpec(1, [2, 2, 2, 2], Kind: "wb"));
        return b.Build();
    }

    private static byte[] Asf()
    {
        AsfBuilder b = new();
        b.AddFileProperties().AddAudioStream(1).AddVideoStream(2, "WMV3", 320, 240, false);
        b.AddPacket(true, new Payload(1, true, 1, 0, 4, 1000, [1, 1, 1, 1]));
        b.AddPacket(true, new Payload(2, true, 1, 0, 2, 1100, [9, 9]));
        b.AddPacket(true, new Payload(1, true, 2, 0, 4, 1200, [2, 2, 2, 2]));
        return b.Build();
    }

    private static byte[] Flv()
    {
        List<byte> file = [.. "FLV"u8, 1, 5, 0, 0, 0, 9, 0, 0, 0, 0];
        void Tag(byte type, int time, byte[] body)
        {
            byte[] size = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(size, 11 + body.Length);
            file.AddRange([type, 0, 0, (byte)body.Length, 0, 0, (byte)time, 0, 0, 0, 0, .. body, .. size]);
        }

        Tag(8, 0, [0x2F, 1, 1, 1, 1]); // MP3
        Tag(9, 100, [0x12, 9, 9]); // a Sorenson H.263 keyframe
        Tag(8, 200, [0x2F, 2, 2, 2, 2]);
        return [.. file];
    }

    [Theory]
    [InlineData("avi")]
    [InlineData("asf")]
    [InlineData("flv")]
    public void ASeekToTheStartFindsSoundThatLeadsTheVideo(string format)
    {
        byte[] file = format == "avi" ? Avi() : format == "asf" ? Asf() : Flv();
        using IDemuxer demuxer = MediaFormats.Create().Open(new MemoryMediaSource(file));
        int sound = demuxer.Tracks.Single(t => t.Kind == TrackKind.Audio).Index;
        int video = demuxer.Tracks.Single(t => t.Kind == TrackKind.Video).Index;

        // With the video read, the seek is by its keyframes; without, by the sound, and back again.
        foreach (bool withVideo in new[] { true, false })
        {
            demuxer.SetTrackEnabled(video, withVideo);
            demuxer.Seek(MediaTime.Zero);
            byte? first = null;
            while (first is null && demuxer.TryReadPacket(out PacketView p))
            {
                first = p.Info.TrackIndex == sound ? p.Data[0] : null;
            }

            Assert.Equal(withVideo ? (byte)2 : (byte)1, first);
        }
    }
}
