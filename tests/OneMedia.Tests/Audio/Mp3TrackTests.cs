using OneAudio;
using OneAudio.Mp3;
using RecursiveAI.OneMedia.Audio;
using RecursiveAI.OneMedia.Codecs.MpegAudio;
using RecursiveAI.OneMedia.Playback;
using RecursiveAI.OneMedia.Tests.Avi;

namespace RecursiveAI.OneMedia.Tests.Audio;

// MP3 tracks of containers, against what OneAudio reads from the same frames as an .mp3 byte stream.
public class Mp3TrackTests
{
    private static string Fixture(string name) => System.IO.Path.Combine(AppContext.BaseDirectory, "testdata", "mp3", name);

    // The frames of an .mp3 file, its information frame first.
    private static List<byte[]> Frames(string name)
    {
        byte[] file = File.ReadAllBytes(Fixture(name));
        List<byte[]> frames = [];
        for (int at = 0; at < file.Length;)
        {
            if (MpegAudioFrameHeader.TryParse(file.AsSpan(at), out MpegAudioFrameHeader h) && at + h.FrameLength <= file.Length)
            {
                frames.Add(file[at..(at + h.FrameLength)]);
                at += h.FrameLength;
            }
            else
            {
                at++;
            }
        }

        return frames;
    }

    private static float[] ReadAll(IAudioDecoder d)
    {
        List<float> all = [];
        float[] buffer = new float[4096];
        for (int got; (got = d.Read(buffer)) > 0;)
        {
            all.AddRange(buffer.AsSpan(0, got * d.Format.Channels));
        }

        return [.. all];
    }

    // Every sample of every frame after the information frame, nothing trimmed.
    private static float[] Untrimmed(string name)
    {
        using Mp3Decoder d = Mp3Decoder.Open(new MemoryStream([.. Frames(name).Skip(1).SelectMany(f => f)]));
        return ReadAll(d);
    }

    // Reads through, then seeks about and compares each landing with the same place of the straight read.
    private static void AssertDecodes(IAudioDecoder decoder, float[] expected)
    {
        using IAudioDecoder d = decoder;
        Assert.Equal(expected, ReadAll(d));
        Assert.True(d.CanSeek);
        float[] buffer = new float[1500];
        foreach (int frame in new[] { 40000, 0, 1, 1151, 1152, 5000, 57001, expected.Length - 100, 30000 })
        {
            d.Seek(frame);
            int got = 0;
            while (got < buffer.Length && d.Read(buffer.AsSpan(got)) is > 0 and int n)
            {
                got += n;
            }

            Assert.Equal(expected.AsSpan(frame, Math.Min(buffer.Length, expected.Length - frame)), buffer.AsSpan(0, got));
        }
    }

    [Fact]
    public void TheMp3FileDecodesAsOneAudioReadsIt()
    {
        using Mp3Decoder own = Mp3Decoder.Open(File.OpenRead(Fixture("clip.mp3")));
        float[] expected = ReadAll(own);
        Assert.Equal(66150, expected.Length);
        using MediaFile media = Media.Open(Fixture("clip.mp3"));
        AssertDecodes(media.Decode(), expected);
    }

    // The edit list, and CodecDelay, give the encoder's and the decoder's delay together: 576 + 529. Matroska states no length but cuts the
    // end with its last block's DiscardPadding; the other containers state nothing, so everything is decoded.
    [Theory]
    [InlineData("clip.mp4", 1105, true)]
    [InlineData("clip.mka", 1105, false)]
    [InlineData("clip.ts", 0, false)]
    [InlineData("clip.mpg", 0, false)]
    [InlineData("clip.flv", 0, false)]
    [InlineData("clip.asf", 0, false)]
    public void ContainerTracksDecodeWithWhatTheContainerTrims(string name, int priming, bool stated)
    {
        float[] all = Untrimmed("clip.mp3");
        using MediaFile media = Media.Open(Fixture(name));
        int length = stated ? (int)media.Audio!.Duration.Rescale(44100, MediaRounding.Floor).Ticks : all.Length - priming - Discarded(name);
        Assert.InRange(length, 66150, all.Length - priming);
        IAudioDecoder decoder = media.Decode();
        Assert.Equal(stated ? length : -1, decoder.LengthFrames);
        AssertDecodes(decoder, all[priming..(priming + length)]);

        // The registry reaches these by their bytes too.
        if (name is "clip.mp4" or "clip.mka")
        {
            AssertDecodes(AudioDecoder.OpenFile(Fixture(name), AudioCodecs()), all[priming..(priming + length)]);
        }
    }

    private static int Discarded(string name)
    {
        using MediaFile media = Media.Open(Fixture(name));
        long frames = 0;
        while (media.Demuxer!.TryReadPacket(out PacketView p))
        {
            frames += p.Info.DiscardPadding.IsKnown ? p.Info.DiscardPadding.Rescale(44100, MediaRounding.NearestAwayFromZero).Ticks : 0;
        }

        return (int)frames;
    }

    private static AudioCodecRegistry AudioCodecs() => new AudioCodecRegistry().AddOneMedia().AddMp3();

    [Fact]
    public void ThePacketSourceServesAPlayerThatMakesItsOwnDecoder()
    {
        using MediaFile media = Media.Open(Fixture("clip.mp4"));
        using MediaTrackPacketSource source = MediaTrackPacketSource.Create(media.Demuxer!, media.Audio!);
        Assert.Equal((44100, 1, 1105), (source.SampleRate, source.Channels, source.PrimingFrames));
        Assert.True(source.TryReadPacket(out OneAudio.PacketView first));
        Assert.Equal(Frames("clip.mp3")[1], first.Data.ToArray());
    }

    // An AVI file that keeps the encoder's information frame as its first chunk, with one frame to a chunk or with chunks cut anywhere.
    [Theory]
    [InlineData("clip.mp3", 0, 0)]
    [InlineData("cbr.mp3", 0, 0)]
    [InlineData("cbr.mp3", 1000, 1)]
    [InlineData("cbr.mp3", 100, 1)]
    public void AviTracksDecodeAsTheMp3FileDoes(string name, int chunk, int sampleSize)
    {
        List<byte[]> frames = Frames(name);
        AviBuilder b = new() { WriteIdx1 = true };
        b.Streams.Add(sampleSize == 0
            ? new AviBuilder.StreamSpec("auds", "\0\0\0\0", 1152, 44100, 0, AviBuilder.Wave(0x55, 1, 44100, 1152, 0))
            : new AviBuilder.StreamSpec("auds", "\0\0\0\0", 1, 8000, 1, AviBuilder.Wave(0x55, 1, 44100, 1, 0)));
        IEnumerable<byte[]> chunks = chunk == 0 ? frames : frames.SelectMany(f => f).Chunk(chunk);
        foreach (byte[] data in chunks)
        {
            b.Chunks.Add(new AviBuilder.ChunkSpec(0, data, Kind: "wb"));
        }

        using Mp3Decoder own = Mp3Decoder.Open(File.OpenRead(Fixture(name)));
        float[] expected = ReadAll(own);
        using MediaFile media = MediaFile.Open(new MemoryMediaSource(b.Build()));
        IAudioDecoder decoder = media.Decode();
        Assert.Equal(expected.Length, decoder.LengthFrames);
        AssertDecodes(decoder, expected);
    }

    // A rip or a recording may start inside a frame: what precedes the first good frame is left out, and the rest decodes.
    [Theory]
    [InlineData("clip.mka")]
    [InlineData("clip.mp4")]
    public void ADamagedFirstFrameDoesNotLoseTheTrack(string name)
    {
        byte[] file = File.ReadAllBytes(Fixture(name));
        int at = file.AsSpan().IndexOf(Frames("clip.mp3")[1]);
        Assert.True(at >= 0);
        file[at] = 0;
        using MediaFile media = MediaFile.Open(new MemoryMediaSource(file));
        using IAudioDecoder decoder = media.Decode();
        float[] all = ReadAll(decoder);
        Assert.InRange(all.Length, 60000, 70000);
        float[] buffer = new float[1500];
        foreach (int frame in new[] { 40000, 0, 30000 })
        {
            decoder.Seek(frame);
            int got = 0;
            while (got < buffer.Length && decoder.Read(buffer.AsSpan(got)) is > 0 and int n)
            {
                got += n;
            }

            Assert.Equal(all.AsSpan(frame, buffer.Length), buffer.AsSpan(0, got));
        }
    }

    // LAME leaves the Info tag where it is when the frames carry a CRC.
    [Fact]
    public void TheInfoTagOfAProtectedFrameIsFoundWhereLameWritesIt()
    {
        byte[] file = File.ReadAllBytes(Fixture("clip.mp3"));
        file[file.AsSpan().IndexOf(Frames("clip.mp3")[0]) + 1] &= 0xFE; // protection_bit 0: a CRC follows the header
        using MediaFile media = MediaFile.Open(new MemoryMediaSource(file));
        using IAudioDecoder decoder = media.Decode();
        Assert.Equal(66150, decoder.LengthFrames);
    }

    [Fact]
    public void DamagedChunksEndInSamplesOrATypedError()
    {
        List<byte[]> frames = Frames("cbr.mp3");
        Random random = new(1);
        float[] buffer = new float[4096];
        for (int round = 0; round < 300; round++)
        {
            byte[] stream = [.. frames.Take(30).SelectMany(f => f)];
            for (int i = random.Next(1, 40); i > 0; i--)
            {
                stream[random.Next(round % 2 == 0 ? 0 : 200, stream.Length)] = (byte)(random.Next(3) == 0 ? 0xFF : random.Next(256));
            }

            AviBuilder b = new();
            b.Streams.Add(new AviBuilder.StreamSpec("auds", "\0\0\0\0", 1, 8000, 1, AviBuilder.Wave(0x55, 1, 44100, 1, 0)));
            foreach (byte[] data in stream.Chunk(random.Next(1, 700)))
            {
                b.Chunks.Add(new AviBuilder.ChunkSpec(0, data, Kind: "wb"));
            }

            try
            {
                using MediaFile media = MediaFile.Open(new MemoryMediaSource(b.Build()));
                using IAudioDecoder d = media.Decode();
                for (int reads = 0; d.Read(buffer) > 0; reads++)
                {
                    Assert.True(reads < 1000);
                }

                d.Seek(d.LengthFrames < 0 ? random.Next(20000) : random.NextInt64(d.LengthFrames + 1));
                d.Read(buffer);
            }
            catch (Exception e) when (e is AudioFormatException or UnsupportedAudioFormatException or MediaException)
            {
            }
        }
    }

    [Fact]
    public void TranscodingFromAnMp3TrackKeepsItsLength()
    {
        using MediaFile media = Media.Open(Fixture("clip.mp4"));
        long length = media.Audio!.Duration.Rescale(44100, MediaRounding.Floor).Ticks;
        using IAudioTranscode transcode = AudioTranscoder.Default.Begin(Fixture("clip.mp4"), media.Audio!, CodecId.Flac, 0, CancellationToken.None);
        long frames = 0;
        while (transcode.TryRead(out PacketView p))
        {
            frames += p.Info.Duration.Rescale(44100, MediaRounding.NearestAwayFromZero).Ticks;
        }

        Assert.Equal(length, frames);
    }
}
