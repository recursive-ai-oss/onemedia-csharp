using System.Buffers.Binary;
using RecursiveAI.OneMedia.Input;

namespace RecursiveAI.OneMedia.IsoBmff;

/// <summary>Where a movie fragment box lies in the file.</summary>
internal readonly record struct FragmentLocation(long Offset, long End)
{
    public bool IsNone => Offset < 0;

    public static FragmentLocation None => new(-1, -1);
}

/// <summary>Finds and loads the next movie fragment box at or after a file position.</summary>
internal interface IFragmentLoader
{
    ValueTask<FragmentLocation> LoadNextAsync(long position, MovieFragment into, CancellationToken cancellationToken);
}

internal sealed class SeekableFragmentLoader(IMediaSource source, MediaLimits limits, DefectLog defects) : IFragmentLoader
{
    public ValueTask<FragmentLocation> LoadNextAsync(long position, MovieFragment into, CancellationToken cancellationToken) =>
        new(LoadNext(position, into, cancellationToken));

    public FragmentLocation LoadNext(long position, MovieFragment into, CancellationToken cancellationToken)
    {
        long length = source.Length;
        while (position < length && BoxReader.TryRead(source, position, length, true, defects, out BoxHeader h, cancellationToken))
        {
            if (h.Type == BoxTypes.Moof)
            {
                int total = FragmentSizing.Check(h, limits);
                if (!into.Load(source, h.Offset, total, cancellationToken))
                {
                    defects.Add(DefectKind.Truncated, DefectSeverity.Error, h.Offset, "The source ends inside a movie fragment header box.");
                    return FragmentLocation.None;
                }

                return new FragmentLocation(h.Offset, h.End);
            }

            position = h.End;
        }

        return FragmentLocation.None;
    }
}

internal sealed class AsyncFragmentLoader(IAsyncMediaSource source, MediaLimits limits, DefectLog defects) : IFragmentLoader
{
    public async ValueTask<FragmentLocation> LoadNextAsync(long position, MovieFragment into, CancellationToken cancellationToken)
    {
        long length = source.Length;
        byte[] head = new byte[BoxReader.MaxHeaderBytes];
        while (position < length)
        {
            int n = await source.ReadAsync(position, head.AsMemory(0, (int)Math.Min(head.Length, length - position)), cancellationToken).ConfigureAwait(false);
            if (!BoxReader.TryParse(head.AsSpan(0, n), position, length, true, defects, out BoxHeader h))
            {
                break;
            }

            if (h.Type == BoxTypes.Moof)
            {
                int total = FragmentSizing.Check(h, limits);
                if (!await into.LoadAsync(source, h.Offset, total, cancellationToken).ConfigureAwait(false))
                {
                    defects.Add(DefectKind.Truncated, DefectSeverity.Error, h.Offset, "The source ends inside a movie fragment header box.");
                    return FragmentLocation.None;
                }

                return new FragmentLocation(h.Offset, h.End);
            }

            position = h.End;
        }

        return FragmentLocation.None;
    }
}

internal static class FragmentSizing
{
    public static int Check(BoxHeader h, MediaLimits limits)
    {
        long total = h.HeaderSize + h.PayloadSize;
        limits.CheckAllocation(total, h.Offset);
        if (total > Array.MaxLength)
        {
            throw new MediaLimitExceededException("MaxAllocationBytes", Array.MaxLength, total, h.Offset);
        }

        return (int)total;
    }
}

/// <summary>
/// Keyframe seeking in a fragmented file. Without an index every fragment's header is read from the start until the target is passed
/// (one header box per fragment, never the media data); the landing fragment is then reloaded and its earlier samples skipped.
/// </summary>
internal static class FragmentSeeker
{
    public static async ValueTask<MediaTime> SeekAsync(IsoBmffEngine engine, IFragmentLoader loader, long firstFragmentPosition, FragmentIndex? index, MediaTime target, SeekMode mode,
        Action<long> setNextPosition, CancellationToken cancellationToken)
    {
        TrackState[] states = engine.States;
        TrackState? primary = engine.PrimaryTrack();
        engine.ResetFragmentTimes();
        if (primary is null)
        {
            return MediaTime.Unknown;
        }

        long[] snapshot = new long[states.Length];
        long[] bestSnapshot = new long[states.Length];
        long bestMoof = -1, bestOffset = -1;
        MediaTime bestPts = MediaTime.Unknown;
        long position = firstFragmentPosition;
        if (index is { IsEmpty: false })
        {
            // Start at the fragment the index names, when it is a real fragment that states its own decode times; otherwise scan from the first.
            long hint = index.FindStart(primary.Track.Header.TrackId, target, primary.Info.Timescale);
            if (hint > firstFragmentPosition)
            {
                FragmentLocation at = await loader.LoadNextAsync(hint, engine.Fragment, cancellationToken).ConfigureAwait(false);
                if (!at.IsNone && at.Offset == hint)
                {
                    engine.BeginFragment(hint);
                    if (engine.Fragment.AllHaveBaseDts)
                    {
                        position = hint;
                    }
                }
            }
        }

        bool done = false;
        while (!done)
        {
            for (int i = 0; i < states.Length; i++)
            {
                snapshot[i] = states[i].NextFragmentDts;
            }

            FragmentLocation loc = await loader.LoadNextAsync(position, engine.Fragment, cancellationToken).ConfigureAwait(false);
            if (loc.IsNone)
            {
                break;
            }

            position = loc.End;
            engine.BeginFragment(loc.Offset);
            while (engine.TryNextFragmentSample(out PacketInfo p))
            {
                int traf = engine.LastFragmentTraf;
                long alike = engine.Fragment.Alike(traf);
                if (p.TrackIndex != primary.Info.Index || !p.IsKeyframe)
                {
                    engine.Fragment.SkipAlike(traf, alike, states);
                    continue;
                }

                if (mode == SeekMode.PreviousKeyframe)
                {
                    if (p.Pts > target && bestMoof >= 0)
                    {
                        done = true;
                        break;
                    }

                    if (p.Pts <= target || bestMoof < 0)
                    {
                        bestMoof = loc.Offset;
                        bestOffset = p.SourceRange.Offset;
                        bestPts = p.Pts;
                        snapshot.CopyTo(bestSnapshot, 0);
                    }
                }
                else if (p.Pts >= target)
                {
                    bestMoof = loc.Offset;
                    bestOffset = p.SourceRange.Offset;
                    bestPts = p.Pts;
                    snapshot.CopyTo(bestSnapshot, 0);
                    done = true;
                    break;
                }

                // Of the samples alike that follow, only the last that does not pass the target (or the first that reaches it) can matter.
                if (alike > 0)
                {
                    bool previous = mode == SeekMode.PreviousKeyframe;
                    long passed = Before(engine, p, alike, target, previous);
                    engine.Fragment.SkipAlike(traf, previous ? passed - 1 : passed, states);
                }
            }
        }

        if (bestMoof < 0)
        {
            setNextPosition(long.MaxValue);
            return MediaTime.Unknown;
        }

        for (int i = 0; i < states.Length; i++)
        {
            states[i].NextFragmentDts = bestSnapshot[i];
        }

        FragmentLocation again = await loader.LoadNextAsync(bestMoof, engine.Fragment, cancellationToken).ConfigureAwait(false);
        if (again.IsNone)
        {
            setNextPosition(long.MaxValue);
            return MediaTime.Unknown;
        }

        engine.BeginFragment(again.Offset);
        setNextPosition(again.End);
        engine.Fragment.SkipBefore(states, bestOffset);
        return bestPts;
    }

    // How many of the `count` samples alike after `p` start before the target; with `orAt`, at or before it and within the file.
    private static long Before(IsoBmffEngine engine, in PacketInfo p, long count, MediaTime target, bool orAt)
    {
        long low = 0, high = count;
        while (low < high)
        {
            long middle = low + ((high - low + 1) / 2);
            long timescale = p.Pts.Timescale;
            MediaTime pts = new(TimeBounds.Clamp((long)Int128.Min(p.Pts.Ticks + ((Int128)middle * p.Duration.Ticks), long.MaxValue), timescale), timescale);
            bool passed = orAt ? pts <= target && engine.EndsInFile(p.SourceRange.Offset + ((Int128)middle * p.Size), p.Size) : pts < target;
            if (passed)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        return low;
    }
}

/// <summary>Builds the raw bytes of a box header from a parsed one (used by the forward-only reader, which has already consumed them).</summary>
internal static class HeaderBytes
{
    public static int Write(BoxHeader h, Span<byte> destination)
    {
        if (h.HeaderSize == 16)
        {
            BinaryPrimitives.WriteUInt32BigEndian(destination, 1);
            BinaryPrimitives.WriteUInt32BigEndian(destination[4..], h.Type);
            BinaryPrimitives.WriteUInt64BigEndian(destination[8..], h.DeclaredSize);
            return 16;
        }

        BinaryPrimitives.WriteUInt32BigEndian(destination, (uint)(h.IsSizeInferred ? 0 : h.DeclaredSize));
        BinaryPrimitives.WriteUInt32BigEndian(destination[4..], h.Type);
        return 8;
    }
}
