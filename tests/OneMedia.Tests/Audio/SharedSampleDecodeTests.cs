using System.Buffers.Binary;
using RecursiveAI.OneMedia.Audio;

namespace RecursiveAI.OneMedia.Tests.Audio;

// Small MP4 files whose chunks are all the same bytes: the audio to decode is bounded by the size of the file, not by its sample tables.
public class SharedSampleDecodeTests
{
    private static byte[] Box(string type, params byte[][] parts)
    {
        byte[] body = [.. parts.SelectMany(p => p)];
        return [.. U32((uint)(8 + body.Length)), .. System.Text.Encoding.ASCII.GetBytes(type), .. body];
    }

    private static byte[] U32(params uint[] values)
    {
        byte[] b = new byte[4 * values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4 * i), values[i]);
        }

        return b;
    }

    // One chunk of `perChunk` equal samples, listed `chunks` times at the same place; the media data comes first.
    private static byte[] Movie(byte[] entry, byte[] sample, int perChunk, int chunks, uint rate, uint duration)
    {
        byte[] ftyp = Box("ftyp", "isom"u8.ToArray(), U32(0));
        byte[] mdat = Box("mdat", [.. Enumerable.Range(0, perChunk).SelectMany(_ => sample)]);
        uint count = (uint)(perChunk * chunks);
        byte[] stbl = Box("stbl",
            Box("stsd", U32(0, 1), entry),
            Box("stts", U32(0, 1, count, duration)),
            Box("stsc", U32(0, 1, 1, (uint)perChunk, 1)),
            Box("stsz", U32(0, 0, count), U32([.. Enumerable.Repeat((uint)sample.Length, (int)count)])),
            Box("stco", U32(0, (uint)chunks), U32([.. Enumerable.Repeat((uint)ftyp.Length + 8, chunks)])));
        byte[] mdia = Box("mdia",
            Box("mdhd", U32(0, 0, 0, rate, count * duration, 0)),
            Box("hdlr", U32(0, 0), "soun"u8.ToArray(), U32(0, 0, 0), [0]),
            Box("minf", stbl));
        byte[] tkhd = Box("tkhd", U32(7, 0, 0, 1, 0, count * duration), new byte[60]);
        byte[] mvhd = Box("mvhd", U32(0, 0, 0, rate, count * duration), new byte[76], U32(2));
        return [.. ftyp, .. mdat, .. Box("moov", mvhd, Box("trak", tkhd, mdia))];
    }

    private static byte[] SoundEntry(string type, uint rate, byte[] config) =>
        Box(type, [0, 0, 0, 0, 0, 0, 0, 1], new byte[8], [0, 1, 0, 16, 0, 0, 0, 0], U32(rate << 16), config);

    // Decodes, giving up once past the bound so that a failure does not take minutes.
    private static long Frames(byte[] file, long bound)
    {
        using MediaFile media = MediaFile.Open(new MemoryMediaSource(file));
        using var decoder = media.Decode();
        float[] buffer = new float[4096 * decoder.Format.Channels];
        long frames = 0;
        for (int got; frames <= bound && (got = decoder.Read(buffer)) > 0;)
        {
            frames += got;
        }

        return frames;
    }

    // An AMR sample may hold any number of frames, here 4,096 frames of one byte that say there is no data: 20 ms of audio each.
    [Fact]
    public void SharedAmrWbSamplesOfManyFramesDecodeInProportionToTheFile()
    {
        byte[] damr = Box("damr", "test"u8.ToArray(), [0, 0x81, 0xFF, 0, 1]);
        byte[] sample = [.. Enumerable.Repeat((byte)0x7C, 4096)];
        byte[] file = Movie(SoundEntry("sawb", 16000, damr), sample, 1, 1100, 16000, 4096 * 320);
        // Twice the bytes used and 64 KiB, at one frame a byte.
        long bound = 320L * ((2 * file.Length) + (64 << 10) + sample.Length);
        Assert.InRange(Frames(file, bound), 4096 * 320, bound);
    }

    // AAC has one frame to a sample, so the number of samples is what is bounded: no more than the bytes up to where they end.
    [Fact]
    public void SharedAacSamplesOfAFewBytesDecodeInProportionToTheFile()
    {
        // AudioSpecificConfig: AAC-LC, 44.1 kHz, one channel. The sample is a silent frame.
        byte[] esds = Box("esds", U32(0), [3, 25, 0, 1, 0, 4, 17, 0x40, 0x15, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 5, 2, 0x12, 0x08, 6, 1, 2]);
        byte[] file = Movie(SoundEntry("mp4a", 44100, esds), [0x01, 0x18, 0x20, 0x07], 2000, 600, 44100, 1024);
        long bound = 1024L * file.Length;
        Assert.InRange(Frames(file, bound), 1024 * 2000, bound);
    }
}
