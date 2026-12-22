using System;
using RecursiveAI.OneMedia;

namespace RecursiveAI.OneMedia.Fuzz;

/// <summary>
/// Fuzz target for <see cref="SegmentParser"/>. The first input byte picks the format (bit 0) and the second the split sizes; the rest is the
/// byte stream. It is parsed appended whole and appended in pieces, which must give the same events, and once more with resets in between.
/// Anything other than a <see cref="MediaException"/> escaping, or a difference between the two splits, is a finding.
/// </summary>
internal static class SegmentParserTarget
{
    private static readonly MediaLimits Limits = new() { MaxAllocationBytes = 1 << 20, MaxPacketBytes = 1 << 20, MaxElementCount = 10_000, MaxTracks = 16, MaxSampleTableEntries = 20_000, MaxLacedFrames = 256 };

    public static void Run(ReadOnlySpan<byte> input)
    {
        if (input.Length < 2)
        {
            return;
        }

        MediaFormatId format = (input[0] & 1) == 0 ? MediaFormatId.IsoBmff : MediaFormatId.Matroska;
        uint seed = input[1] * 2654435761u + 1;
        ReadOnlySpan<byte> data = input[2..];

        ulong whole = Parse(format, data, 0, false);
        ulong pieces = Parse(format, data, seed, false);
        if (whole != pieces)
        {
            throw new InvalidOperationException("Splitting the input changed what was parsed.");
        }

        _ = Parse(format, data, seed, true);
    }

    // A hash of the events and packets, and of how the parse ended.
    private static ulong Parse(MediaFormatId format, ReadOnlySpan<byte> data, uint seed, bool reset)
    {
        using SegmentParser parser = new(format, Limits);
        ulong hash = 14695981039346656037;
        int at = 0;
        uint state = seed;
        int events = 0;
        while (at < data.Length)
        {
            int take = data.Length - at;
            if (seed != 0)
            {
                state = (state * 1103515245) + 12345;
                int piece = (state >> 16) % 4 == 0 ? (int)((state >> 8) % 700) : (int)((state >> 8) % 9);
                take = Math.Min(take, piece);
            }

            parser.Append(data.Slice(at, take));
            at += take;
            if (reset && (state >> 20) % 13 == 0)
            {
                parser.Reset();
            }

            try
            {
                SegmentEvent e;
                while ((e = parser.Read()) != SegmentEvent.NeedData && events++ < 100_000)
                {
                    Mix(ref hash, (ulong)e);
                    if (e == SegmentEvent.Packet)
                    {
                        PacketView p = parser.Current;
                        Mix(ref hash, (ulong)p.Info.Pts.Ticks);
                        Mix(ref hash, (ulong)p.Info.Duration.Ticks);
                        Mix(ref hash, (ulong)p.Info.SourceRange.Offset);
                        foreach (byte b in p.Data)
                        {
                            Mix(ref hash, b);
                        }
                    }
                }
            }
            catch (MediaException e)
            {
                Mix(ref hash, (ulong)e.GetType().Name.Length);
                if (!reset)
                {
                    return hash;
                }

                parser.Reset();
            }
        }

        return hash;
    }

    private static void Mix(ref ulong hash, ulong value) => hash = (hash ^ value) * 1099511628211;
}
