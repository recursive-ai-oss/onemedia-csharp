using RecursiveAI.OneMedia.IsoBmff;

namespace RecursiveAI.OneMedia.Smoke;

/// <summary>Pushes a fragmented MP4 and a tiny WebM into the segment parser a few bytes at a time.</summary>
internal static class SegmentSmoke
{
    public static void Run(Action<string, bool> check)
    {
        using MemoryStream output = new();
        using (IsoMuxer mux = new(output, new IsoMuxOptions { Layout = IsoLayout.Fragmented, FragmentDuration = new MediaTime(1, 4) }))
        {
            int audio = mux.AddTrack(new MediaTrack
            {
                Index = 0,
                Kind = TrackKind.Audio,
                Codec = CodecId.Aac,
                Configuration = new CodecConfiguration(new byte[] { 0x12, 0x10 }, "asc"),
                Timescale = 44100,
                Audio = new AudioTrackInfo(44100, 2),
            });
            byte[] payload = new byte[32];
            for (int i = 0; i < 40; i++)
            {
                MediaTime at = new(i * 1024L, 44100);
                mux.WritePacket(new PacketInfo(audio, at, at, new MediaTime(1024, 44100), PacketAttributes.Keyframe, ByteRange.None, payload.Length), payload);
            }

            mux.Finish();
        }

        check("segments mp4", Push(MediaFormatId.IsoBmff, output.ToArray()) == (1, 40));

        // EBML header (webm), a Segment of unknown size with Info and one Opus track, then a Cluster with one block.
        byte[] webm = Convert.FromHexString(
            "1A45DFA3874282847765626D"
            + "18538067FF"
            + "1549A966872AD7B1830F4240"
            + "1654AE6B90AE8ED781018381028686415F4F505553"
            + "1F43B675FFE78100A3858100008008");
        check("segments webm", Push(MediaFormatId.Matroska, webm) == (1, 1));
    }

    private static (int Initializations, int Packets) Push(MediaFormatId format, byte[] data)
    {
        using SegmentParser parser = new(format);
        int initializations = 0, packets = 0;
        for (int at = 0; at < data.Length; at += 7)
        {
            parser.Append(data.AsSpan(at, Math.Min(7, data.Length - at)));
            SegmentEvent e;
            while ((e = parser.Read()) != SegmentEvent.NeedData)
            {
                initializations += e == SegmentEvent.InitializationSegment ? 1 : 0;
                packets += e == SegmentEvent.Packet ? 1 : 0;
            }
        }

        return (initializations, packets);
    }
}
