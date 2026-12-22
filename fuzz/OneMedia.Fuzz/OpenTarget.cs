using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using RecursiveAI.OneMedia;

namespace RecursiveAI.OneMedia.Fuzz;

/// <summary>
/// Fuzz target for the public way in: <c>Media.Open</c> and its asynchronous and forward-only forms, then packets, seeks and everything
/// the file object reads about the media, and <see cref="SegmentParser"/> fed the same bytes in pieces. The first input byte picks the way in (see <see cref="Ways"/>), the second the options
/// (bit 0: small limits; bit 1: seek first); the rest is the file. Anything other than a <see cref="MediaException"/> escaping is a
/// finding, and so is an input that takes more time or allocates more than its size accounts for.
/// </summary>
internal static class OpenTarget
{
    /// <summary>0 path, 1 FileStream, 2 MemoryStream, 3 memory, 4 path async, 5 ranged async, 6 ranged async of unknown length,
    /// 7 forward-only stream, 8 MemoryStream async, 9 memory async, 10 SegmentParser appended to in pieces.</summary>
    public const int Ways = 11;

    private const int Pushed = 10;

    [ThreadStatic]
    private static string? s_path;

    public static void Register(Dictionary<string, FuzzTarget> targets)
    {
        targets["open-mp4"] = Run;
        targets["open-mkv"] = Run;

        // The push parser alone, whatever the first byte says.
        targets["open-segments"] = input =>
        {
            if (input.Length >= 2)
            {
                Run(Pushed, input[1], input[2..].ToArray());
            }
        };
    }

    public static void Run(ReadOnlySpan<byte> input)
    {
        if (input.Length < 2)
        {
            return;
        }

        Run(input[0] % Ways, input[1], input[2..].ToArray());
    }

    public static void Run(int way, int flags, byte[] file)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        long started = Stopwatch.GetTimestamp();
        Exercise(way, flags, file);
        double seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Generous floors for start-up costs (static tables, pools, the JIT), then room in proportion to the input.
        long memoryBudget = (128L << 20) + (2048L * file.Length);
        double timeBudget = 8 + (file.Length / 50_000.0);
        if (allocated > memoryBudget)
        {
            throw new FuzzBudgetException($"allocated {allocated} bytes for {file.Length} bytes of input (way {way}, flags {flags})");
        }

        if (seconds > timeBudget)
        {
            throw new FuzzBudgetException($"took {seconds:F1} s for {file.Length} bytes of input (way {way}, flags {flags})");
        }
    }

    private static void Exercise(int way, int flags, byte[] file)
    {
        MediaOpenOptions? options = (flags & 1) != 0
            ? new MediaOpenOptions { Limits = new MediaLimits { MaxAllocationBytes = 4 << 20, MaxElementCount = 100_000, MaxStructureDepth = 24, MaxPacketBytes = 1 << 20, MaxSampleTableEntries = 100_000 } }
            : null;
        bool seekFirst = (flags & 2) != 0;
        try
        {
            if (way == Pushed)
            {
                Push(flags, options?.Limits, file);
                return;
            }

            if (way is 0 or 1 or 4)
            {
                s_path ??= Path.Combine(Path.GetTempPath(), $"onemedia-open-{Environment.ProcessId}-{Environment.CurrentManagedThreadId}.bin");
                File.WriteAllBytes(s_path, file);
            }

            if (way is 4 or 5 or 6 or 8 or 9)
            {
                ExerciseAsync(way, options, seekFirst, file).GetAwaiter().GetResult();
                return;
            }

            using MediaFile media = way switch
            {
                0 => options is null ? Media.Open(s_path!) : MediaFile.Open(FileMediaSource.Open(s_path!), options: options),
                1 => options is null ? Media.Open(File.OpenRead(s_path!)) : MediaFile.Open(new StreamMediaSource(File.OpenRead(s_path!)), options: options),
                2 => options is null ? Media.Open(new MemoryStream(file)) : MediaFile.Open(new StreamMediaSource(new MemoryStream(file)), options: options),
                3 => options is null ? Media.Open((ReadOnlyMemory<byte>)file) : MediaFile.Open(new MemoryMediaSource(file), options: options),
                _ => options is null ? Media.Open(new ForwardOnlyStream(file)) : MediaFile.Open(new StreamForwardSource(new ForwardOnlyStream(file)), options: options),
            };
            IDemuxer demuxer = media.Demuxer!;
            if (seekFirst)
            {
                SeekAndDrain(media, demuxer);
            }

            Drain(demuxer, 4000);
            SeekAndDrain(media, demuxer);
            Describe(media);
            ReadOnDemand(media);
        }
        catch (MediaException)
        {
            // Typed rejection of bad data.
        }
        catch (MediaReadStateException) when (way == 7)
        {
            // A forward-only source cannot go back to what it has passed.
        }
    }

    // Bit 1 of the flags picks small or mixed piece sizes; a failed parse is reset and fed the rest, as a player would.
    private static void Push(int flags, MediaLimits? limits, byte[] file)
    {
        bool mkv = file is [0x1A, 0x45, ..] or [0x1F, 0x43, ..];
        using SegmentParser parser = new(mkv ? MediaFormatId.Matroska : MediaFormatId.IsoBmff, limits);
        uint state = (uint)file.Length * 2654435761u + (uint)flags;
        int events = 0;
        for (int at = 0; at < file.Length;)
        {
            state = (state * 1103515245) + 12345;
            int piece = (flags & 2) != 0 ? 1 + (int)((state >> 8) % 16) : (state >> 16) % 4 == 0 ? 1 + (int)((state >> 8) % 8192) : (int)((state >> 8) % 300);
            piece = Math.Min(piece, file.Length - at);
            parser.Append(file.AsSpan(at, piece));
            at += piece;
            try
            {
                SegmentEvent e;
                while ((e = parser.Read()) != SegmentEvent.NeedData)
                {
                    if (++events > 200_000)
                    {
                        throw new FuzzBudgetException($"more than {events} events from {at} bytes");
                    }

                    if (e == SegmentEvent.InitializationSegment)
                    {
                        foreach (MediaTrack t in parser.Tracks)
                        {
                            _ = t.ToString();
                        }

                        _ = parser.Duration;
                    }
                    else if (e == SegmentEvent.Packet)
                    {
                        _ = parser.Current.Data.Length;
                    }
                }
            }
            catch (MediaException)
            {
                parser.Reset();
            }
        }

        foreach (MediaDefect defect in parser.Defects)
        {
            _ = defect.ToString();
        }
    }

    private static void Drain(IDemuxer demuxer, int max)
    {
        for (int i = 0; i < max && demuxer.TryReadPacket(out _); i++)
        {
        }
    }

    private static MediaTime[] Targets(MediaTime duration) =>
    [
        MediaTime.Zero,
        new MediaTime(500, 1000),
        new MediaTime(1500, 1000),
        new MediaTime(3_600_000, 1000),
        duration.IsKnown ? duration : new MediaTime(1, 1),
    ];

    private static void SeekAndDrain(MediaFile media, IDemuxer demuxer)
    {
        if (!demuxer.CanSeek)
        {
            return;
        }

        foreach (MediaTime target in Targets(demuxer.Duration))
        {
            demuxer.Seek(target);
            Drain(demuxer, 50);
            demuxer.Seek(target, SeekMode.NextKeyframe);
            Drain(demuxer, 50);
        }

        if (media.Tracks.Count > 1)
        {
            demuxer.SetTrackEnabled(0, false);
            demuxer.Seek(new MediaTime(100, 1000));
            Drain(demuxer, 50);
            demuxer.SetTrackEnabled(0, true);
        }

        demuxer.Seek(MediaTime.Zero);
    }

    // What is known without reading further.
    private static void Describe(MediaFile media)
    {
        _ = media.Duration;
        _ = media.TracksDuration;
        _ = media.Video;
        _ = media.Audio;
        foreach (MediaTrack t in media.Tracks)
        {
            _ = t.ToString();
        }

        foreach (MediaDefect defect in media.Defects)
        {
            _ = defect.ToString();
        }
    }

    // What reads further, one by one so that one typed refusal does not hide the rest.
    private static void ReadOnDemand(MediaFile media)
    {
        Attempt(() =>
        {
            var metadata = media.Metadata;
            _ = metadata.Tags.Title;
            _ = metadata.Chapters.Count;
            foreach (var tag in metadata.NativeTags)
            {
                _ = tag.ToString();
            }

            foreach (var xmp in metadata.XmpPackets)
            {
                _ = xmp;
            }
        });
        Attempt(() =>
        {
            _ = media.Facts;
            _ = media.CaptureTime.ToString();
            _ = media.Location.ToString();
            _ = media.Device.ToString();
            _ = media.Rotation.ToString();
        });
        Attempt(() => _ = media.Telemetry.Count);
        Attempt(() =>
        {
            foreach (var track in media.Subtitles)
            {
                _ = track.Cues.Count;
            }
        });
        Attempt(() => _ = media.Events.Count);
        Attempt(() => _ = media.CanPlay(RecursiveAI.OneMedia.Playback.BrowserProfiles.Chrome));
    }

    private static void Attempt(Action read)
    {
        try
        {
            read();
        }
        catch (MediaException)
        {
        }
        catch (MediaReadStateException)
        {
        }
    }

    private static async Task ExerciseAsync(int way, MediaOpenOptions? options, bool seekFirst, byte[] file)
    {
        ValueTask<int> Read(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            // What a range request past the end answers, whatever the offset.
            int n = offset >= file.Length ? 0 : (int)Math.Min(destination.Length, file.Length - offset);
            if (n > 0)
            {
                file.AsSpan((int)offset, n).CopyTo(destination.Span);
            }

            // Offsets no range request can express are the library's to stop.
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            _ = checked(offset + destination.Length);
            return new ValueTask<int>(n);
        }

        MediaFile media = way switch
        {
            4 => options is null ? await Media.OpenAsync(s_path!) : await MediaFile.OpenAsync(FileMediaSource.Open(s_path!), options: options),
            5 => options is null ? await Media.OpenAsync(file.Length, Read) : await MediaFile.OpenAsync(new RangedMediaSource(file.Length, Read), options: options),
            6 => options is null ? await Media.OpenAsync(-1, Read) : await MediaFile.OpenAsync(new RangedMediaSource(-1, Read), options: options),
            8 => await MediaFile.OpenAsync(new StreamMediaSource(new MemoryStream(file)), options: options),
            _ => await MediaFile.OpenAsync(new MemoryMediaSource(file), options: options),
        };
        await using (media)
        {
            IAsyncDemuxer demuxer = media.AsyncDemuxer!;
            if (seekFirst)
            {
                await SeekAndDrainAsync(media, demuxer);
            }

            await DrainAsync(demuxer, 4000);
            await SeekAndDrainAsync(media, demuxer);
            Describe(media);
            try
            {
                var metadata = await media.ReadMetadataAsync();
                _ = metadata.Chapters.Count;
            }
            catch (MediaException)
            {
            }

            ReadOnDemand(media);
        }
    }

    private static async Task DrainAsync(IAsyncDemuxer demuxer, int max)
    {
        for (int i = 0; i < max && await demuxer.ReadPacketAsync(); i++)
        {
        }
    }

    private static async Task SeekAndDrainAsync(MediaFile media, IAsyncDemuxer demuxer)
    {
        if (!demuxer.CanSeek)
        {
            return;
        }

        foreach (MediaTime target in Targets(demuxer.Duration))
        {
            await demuxer.SeekAsync(target);
            await DrainAsync(demuxer, 50);
            await demuxer.SeekAsync(target, SeekMode.NextKeyframe);
            await DrainAsync(demuxer, 50);
        }

        if (media.Tracks.Count > 1)
        {
            demuxer.SetTrackEnabled(0, false);
            await demuxer.SeekAsync(new MediaTime(100, 1000));
            await DrainAsync(demuxer, 50);
            demuxer.SetTrackEnabled(0, true);
        }

        await demuxer.SeekAsync(MediaTime.Zero);
    }

    private sealed class ForwardOnlyStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public override bool CanSeek => false;
    }
}

/// <summary>An input that cost more time or memory than its size accounts for.</summary>
internal sealed class FuzzBudgetException(string message) : Exception(message);
