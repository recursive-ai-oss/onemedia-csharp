using OneAudio;
using OneAudio.Aac;
using RecursiveAI.OneMedia.Audio;
using RecursiveAI.OneMedia.AudioStreams;
using static RecursiveAI.OneMedia.Tests.AudioStreams.AudioStreamTestData;

namespace RecursiveAI.OneMedia.Tests.AudioStreams;

/// <summary>A raw stream that goes on in another format: every sound before the change, then a typed error; a stray header or two stays junk.</summary>
public class AudioStreamChangeTests
{
    private const string Code = "audio.stream-change";

    // Silent Layer III frames: a header over zeroed side information and main data.
    private static byte[] Silence(int rate, int frames)
    {
        (byte b1, byte b2, int length) = rate switch
        {
            44100 => ((byte)0xFB, (byte)0x90, 417),
            48000 => ((byte)0xFB, (byte)0x94, 384),
            _ => ((byte)0xF3, (byte)0x90, 261), // 22.05 kHz, MPEG-2
        };
        byte[] frame = new byte[length];
        (frame[0], frame[1], frame[2]) = (0xFF, b1, b2);
        return Concat(Enumerable.Repeat(frame, frames).ToArray());
    }

    // ADTS AAC-LC frames of silence: a channel pair (or one channel) with no scale factor bands, then the end element (ISO/IEC 14496-3 §4.4).
    private static byte[] SilentAac(int frequencyIndex, int channels, int frames)
    {
        string ics = new string('0', 8 + 1 + 2 + 1 + 6 + 1) + "000";
        string bits = channels == 2 ? "001" + "0000" + "0" + ics + ics + "111" : "000" + "0000" + ics + "111";
        bits = bits.PadRight((bits.Length + 7) / 8 * 8, '0');
        byte[] frame = new byte[7 + (bits.Length / 8)];
        for (int i = 0; i < bits.Length; i += 8)
        {
            frame[7 + (i / 8)] = Convert.ToByte(bits.Substring(i, 8), 2);
        }

        (frame[0], frame[1]) = (0xFF, 0xF1);
        frame[2] = (byte)(0x40 | (frequencyIndex << 2));
        frame[3] = (byte)(channels << 6);
        frame[4] = (byte)(frame.Length >> 3);
        frame[5] = (byte)(((frame.Length & 7) << 5) | 0x1F);
        frame[6] = 0xFC;
        return Concat(Enumerable.Repeat(frame, frames).ToArray());
    }

    private static (long Frames, Exception? Error) Drain(IAudioDecoder decoder, int framesPerRead)
    {
        float[] buffer = new float[framesPerRead * decoder.Format.Channels];
        long total = 0;
        try
        {
            for (int n; (n = decoder.Read(buffer)) > 0;)
            {
                total += n;
            }
        }
        catch (UnsupportedAudioFormatException e)
        {
            return (total, e);
        }

        return (total, null);
    }

    private static MediaFile OpenFile(byte[] data) => Media.Open(new MemoryStream(data));

    // 1152 ends a read exactly at the change; 4096 ends one across it.
    [Theory]
    [InlineData(44100, 48000, false, 1152)]
    [InlineData(44100, 48000, true, 4096)]
    [InlineData(48000, 22050, false, 4096)]
    [InlineData(22050, 44100, true, 576)]
    public void Mp3DecodesAllBeforeAChangeOfRateAndThenFails(int first, int second, bool xing, int framesPerRead)
    {
        int perFrame = first == 22050 ? 576 : 1152;
        byte[] head = xing ? XingSilence(first, 40) : [];
        using MediaFile media = OpenFile(Concat(head, Silence(first, 40), Silence(second, 40)));
        for (int pass = 0; pass < 2; pass++)
        {
            using IAudioDecoder decoder = media.Decode();
            (long frames, Exception? error) = Drain(decoder, framesPerRead);
            Assert.Equal(40 * perFrame, frames);
            Assert.NotNull(error);
        }

        Assert.Contains(media.Demuxer!.Defects, d => d.Code == Code);
        Assert.DoesNotContain(media.Demuxer!.Defects, d => d.Code == "audio.junk");
    }

    private static byte[] XingSilence(int rate, int count)
    {
        byte[] frame = Silence(rate, 1);
        int at = 4 + (rate >= 32000 ? 32 : 17);
        "Xing"u8.CopyTo(frame.AsSpan(at));
        (frame[at + 7], frame[at + 11]) = (1, (byte)count);
        return frame;
    }

    // The LAME gapless values end the sound at the first header's count; what follows is looked at all the same.
    [Theory]
    [InlineData(48000, true)]
    [InlineData(44100, false)]
    public void Mp3WithGaplessValuesEndsAtItsCountAndReportsAnotherRate(int second, bool fails)
    {
        byte[] part = Silence(44100, 40);
        using MediaFile media = OpenFile(Concat(XingFrame(40, part.Length, lame: true, delay: 576, padding: 1500), part, Silence(second, 40)));
        using IAudioDecoder decoder = media.Decode();
        (long frames, Exception? error) = Drain(decoder, 4096);
        Assert.Equal((40 * 1152) - 576 - 1500, frames);
        Assert.Equal(fails, error is not null);
    }

    [Theory]
    [InlineData(1, 10, false)]
    [InlineData(2, 10, false)]
    [InlineData(3, 10, true)]
    [InlineData(1, 0, false)]
    [InlineData(2, 0, true)]
    [InlineData(3, 0, true)]
    public void ThreeFramesOrTwoAtTheEndMakeAChange(int others, int after, bool change)
    {
        using MpegAudioDemuxer demuxer = MpegAudioDemuxer.Open(new MemoryMediaSource(Concat(Silence(44100, 10), Silence(48000, others), Silence(44100, after))));
        Assert.Equal(change ? 10 : 10 + after, Packets(demuxer).Count);
        Assert.Equal([change ? Code : "audio.junk"], demuxer.Defects.Select(d => d.Code));
    }

    [Fact]
    public void AChangeBehindALongStretchOfDamageIsFound()
    {
        // The first frame of the new stream lands at the end of a window of the resynchronisation search.
        byte[] junk = new byte[(12 * 1024) - 100];
        byte[] file = Concat(Silence(44100, 10), junk, Silence(48000, 10));
        using MpegAudioDemuxer demuxer = MpegAudioDemuxer.Open(new MemoryMediaSource(file));
        Assert.Equal(10, Packets(demuxer).Count);
        Assert.Equal(["audio.junk", Code], demuxer.Defects.Select(d => d.Code));
    }

    [Fact]
    public void SeekingAndReadingAgainEndAtTheSameChange()
    {
        using MpegAudioDemuxer demuxer = MpegAudioDemuxer.Open(new MemoryMediaSource(Concat(Silence(44100, 10), Silence(48000, 10))));
        Assert.Equal(10, Packets(demuxer).Count);
        Assert.Empty(Packets(demuxer));
        Assert.Equal(new MediaTime(9 * 1152, 44100), demuxer.Seek(new MediaTime(1_000_000, 44100)));
        Assert.Single(Packets(demuxer));
        demuxer.Seek(new MediaTime(0, 44100));
        Assert.Equal(10, Packets(demuxer).Count);
        Assert.Single(demuxer.Defects);
    }

    [Fact]
    public void APlayersOwnDecoderGetsTheErrorFromThePacketSource()
    {
        using MediaFile media = OpenFile(Concat(Silence(44100, 10), Silence(48000, 10)));
        using MediaTrackPacketSource source = MediaTrackPacketSource.Create(media.Demuxer!, media.Audio!);
        int packets = 0;
        Assert.Throws<UnsupportedAudioFormatException>(() =>
        {
            while (source.TryReadPacket(out _))
            {
                packets++;
            }
        });
        Assert.Equal(10, packets);
    }

    [Theory]
    [InlineData(3, 2)] // 48 kHz
    [InlineData(4, 1)] // mono
    public void AdtsDecodesAllBeforeAChangeAndThenFails(int frequencyIndex, int channels)
    {
        using MediaFile media = OpenFile(Concat(SilentAac(4, 2, 40), SilentAac(frequencyIndex, channels, 40)));
        using IAudioDecoder decoder = media.Decode(out _);
        (long frames, Exception? error) = Drain(decoder, 1024);
        Assert.Equal(40 * 1024, frames);
        Assert.NotNull(error);
        Assert.False(decoder.SbrDataIgnored());
        Assert.Single(media.Demuxer!.Defects, d => d.Code == Code);
    }

    [Fact]
    public void AdtsOfOneFormatKeepsOneAudiosDecoder()
    {
        using MediaFile media = OpenFile(SilentAac(4, 2, 40));
        using IAudioDecoder decoder = media.Decode();
        Assert.IsType<AacDecoder>(decoder);
        Assert.Equal((40 * 1024L, (Exception?)null), Drain(decoder, 1024));
        Assert.Empty(media.Demuxer!.Defects);
    }
}
