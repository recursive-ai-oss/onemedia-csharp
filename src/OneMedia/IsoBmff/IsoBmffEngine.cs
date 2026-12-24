using System.Runtime.CompilerServices;
using System.Globalization;
using RecursiveAI.OneMedia.Codecs;
using RecursiveAI.OneMedia.Codecs.Aac;
using RecursiveAI.OneMedia.Input;

namespace RecursiveAI.OneMedia.IsoBmff;

/// <summary>Per-track reading state shared by the demuxers.</summary>
internal sealed class TrackState
{
    public int Unreadable; // samples in a row that could not be delivered

    public long ReadCount, ReadBytes, ReadEnd; // packets with data read since the last seek, their bytes, and where the furthest ends

    public required IsoTrack Track { get; init; }

    public required MediaTrack Info { get; init; }

    public SampleCursor? Cursor { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>Decode time where the next fragment's samples for this track continue when it has no <c>tfdt</c>.</summary>
    public long NextFragmentDts { get; set; }

    /// <summary>The media time of the first edit's start, in media units: packets that end at or before it are flagged as discardable.</summary>
    public long EditStartTicks { get; init; }

    /// <summary>
    /// For video, the stretches of media the edit list presents, sorted and not touching, in media units; a sample outside all of them is flagged as
    /// discardable. Null for other tracks, fragmented files and tracks without edits, where only <see cref="EditStartTicks"/> applies.
    /// </summary>
    public (long Start, long End)[]? Presented { get; init; }

    /// <summary>One tick of the movie timescale, in media units rounded up: the rounding a segment duration can carry.</summary>
    public long EditRounding { get; init; }

    /// <summary>Decode time just past the samples the movie box itself describes: where fragments continue when they carry no <c>tfdt</c> (hybrid files).</summary>
    public long FragmentStartDts { get; set; }

    /// <summary>True for PCM audio, whose table samples are single sample frames that are joined into packets (see <see cref="IsoBmffEngine.TryNextTableSample"/>).</summary>
    public bool GroupFrames { get; init; }

    /// <summary>
    /// QuickTime audio whose table samples are single audio samples of a packetised format (IMA 4:1, u-law, ...): the sample size in the table is a
    /// placeholder of one byte, and the real packet is <c>BytesPerFrame</c> bytes for <c>SamplesPerPacket</c> samples, by sample description (1-based).
    /// Null for every other track.
    /// </summary>
    public (int SamplesPerPacket, int BytesPerFrame)[]? SamplePackets { get; init; }

    /// <summary>
    /// PCM whose sample table counts sample frames but states a size of one byte for each (QuickTime sound description version 1, as written by
    /// several compact cameras): the bytes in one frame, by sample description (1-based). Null when the table sizes are the frame sizes.
    /// </summary>
    public int[]? PcmFrameBytes { get; init; }

    public bool ReportedRange { get; set; }
}

/// <summary>
/// The packet logic shared by the synchronous, asynchronous and forward-only demuxers: tracks from the movie model, packet descriptions
/// from the sample tables or from the movie fragment in memory, and seeking. It performs no payload reads.
/// </summary>
internal sealed class IsoBmffEngine
{
    private const int FramesPerPacket = 1024;
    private const int MaxFrameBytes = 64;
    private readonly DefectLog _defects;
    private readonly MediaLimits _limits;
    private readonly long _fileLength;
    private readonly bool _fragmentedFileAllowed;

    public IsoBmffEngine(IsoMovie movie, FileTypeBox? fileType, IMediaSource tableSource, long fileLength, MediaLimits limits, DefectLog defects, MediaTime sidxDuration)
    {
        Movie = movie;
        _defects = defects;
        _limits = limits;
        _fileLength = fileLength;
        _fragmentedFileAllowed = movie.IsFragmented;
        bool qt = fileType?.IsQuickTime ?? false;
        States = new TrackState[movie.Tracks.Count];
        MediaTrack[] infos = new MediaTrack[movie.Tracks.Count];
        bool gaplessUsed = false;
        long constantBytes = 0;
        for (int i = 0; i < States.Length; i++)
        {
            IsoTrack t = movie.Tracks[i];
            MediaTrack info = BuildTrack(t, movie, qt, sidxDuration, tableSource, ref gaplessUsed, out long editStart);
            infos[i] = info;
            // With one size for every sample the count is only a number in a box: hold it to the samples the file could contain, each byte
            // once across the tracks, and one more so that the first sample past the end is still reported.
            long count = t.SampleCount;
            uint constant = t.Layout.ConstantSize;
            if (constant > 0 && fileLength != long.MaxValue)
            {
                long fit = Math.Max(0, fileLength - constantBytes) / constant;
                if (count > fit + 1)
                {
                    count = fit + 1;
                    defects.Add(DefectKind.Truncated, DefectSeverity.Error, movie.Range.Offset, $"Track {info.Index} declares more samples than the file has bytes for.", "isobmff.sample-count");
                }

                constantBytes += Math.Min(count, fit) * constant;
            }

            SampleCursor? cursor = t.HasSampleTable && t.SampleCount > 0 ? new SampleCursor(t.Layout, tableSource, defects, fileLength, movie.Range.Offset, count) : null;
            States[i] = new TrackState { Track = t, Info = info, Cursor = cursor, EditStartTicks = editStart, GroupFrames = info.Kind == TrackKind.Audio && info.Codec == CodecId.Pcm, SamplePackets = SamplePacketsOf(t, info.Kind, info.Codec), PcmFrameBytes = PcmFrameBytesOf(t, info.Kind, info.Codec),
                Presented = info.Kind == TrackKind.Video && !movie.IsFragmented ? PresentedRanges(t, movie.Header.Timescale, info.Timescale) : null,
                EditRounding = ((info.Timescale - 1) / Math.Max(1L, movie.Header.Timescale)) + 1 };
            if (t.ExternalEntries is not null)
            {
                defects.Add(DefectKind.Unsupported, DefectSeverity.Error, movie.Range.Offset, $"Track {info.Index} keeps media in another file (an external data reference); those samples are not read.", "isobmff.external-data");
            }
            if (cursor is not null && !cursor.IsValid)
            {
                States[i].Cursor = null;
            }
        }

        Tracks = infos;
        Duration = ComputeDuration(movie, infos, sidxDuration);
        if (Duration.IsKnown && !TimeBounds.Allows(Duration.Ticks, Duration.Timescale))
        {
            Duration = MediaTime.Unknown;
            _defects.Add(DefectKind.InvalidValue, DefectSeverity.Warning, 0, "The stated duration is out of range and is ignored.", "isobmff.time-range");
        }

        FindFragmentStarts();
        ResetFragmentTimes();
    }

    // QuickTime File Format, sound sample description version 1: when the sample table counts audio samples (a constant table size of one byte),
    // a packet of SamplesPerPacket samples takes BytesPerFrame bytes in its chunk. MP3-in-QuickTime descriptions are left out: their bytes per frame
    // is an average, so the real frame boundaries are only known to an MP3 parser.
    private static (int, int)[]? SamplePacketsOf(IsoTrack t, TrackKind kind, CodecId codec)
    {
        if (kind != TrackKind.Audio || t.Layout.ConstantSize != 1 || codec == CodecId.Mp3 || codec == CodecId.Pcm)
        {
            return null;
        }

        (int, int)[] result = new (int, int)[t.SampleEntries.Count];
        bool any = false;
        for (int i = 0; i < result.Length; i++)
        {
            SampleEntry e = t.SampleEntries[i];
            if (e.SoundVersion == 1 && e.SamplesPerPacket > 1 && e.BytesPerFrame > 0)
            {
                result[i] = (e.SamplesPerPacket, e.BytesPerFrame);
                any = true;
            }
        }

        return any ? result : null;
    }

    // QuickTime File Format, sound sample description version 1: a "sample" of uncompressed audio is one frame of BytesPerFrame bytes. Some writers
    // state the table size of that sample as 1 (the stsz sample_size field is a placeholder), so the frame size comes from the description.
    // Observed in files from compact cameras whose sowt tracks list 4 bytes per frame for a table size of 1.
    private static int[]? PcmFrameBytesOf(IsoTrack t, TrackKind kind, CodecId codec)
    {
        if (kind != TrackKind.Audio || codec != CodecId.Pcm || t.Layout.ConstantSize != 1)
        {
            return null;
        }

        int[] result = new int[t.SampleEntries.Count];
        bool any = false;
        for (int i = 0; i < result.Length; i++)
        {
            SampleEntry e = t.SampleEntries[i];
            // Only a description that states the frame size, or names a linear PCM format, is trusted: the sample size field of u-law and A-law
            // descriptions says 16 bits for one-byte frames. Observed: version 0 "sowt" with a table size of 1 and ffprobe packets of 1024 frames.
            int frame = e.SoundVersion == 1 ? e.BytesPerFrame : 0;
            if (frame <= 1 && e.Format is "sowt" or "twos" or "in24" or "in32" or "fl32" or "fl64")
            {
                frame = e.ChannelCount * ((e.SampleSizeBits + 7) / 8);
            }

            if (frame is > 1 and <= MaxFrameBytes)
            {
                result[i] = frame;
                any = true;
            }
        }

        return any ? result : null;
    }

    // Seeking lands on a table sample; for packetised QuickTime audio the packet starts at the last multiple of samples-per-packet in its chunk.
    private static void SnapToPacket(TrackState s)
    {
        if (s.SamplePackets is not { } packets || s.Cursor is not { IsValid: true } c)
        {
            return;
        }

        int d = c.Current.DescriptionIndex;
        if (d >= 1 && d <= packets.Length && packets[d - 1].SamplesPerPacket > 1)
        {
            long back = (c.Current.Offset - c.ChunkStartOffset) % packets[d - 1].SamplesPerPacket;
            if (back > 0)
            {
                c.SeekToSample(c.Current.Index - back);
            }
        }
    }

    public IsoMovie Movie { get; }

    /// <summary>
    /// Sets every track's running fragment decode time to the end of the samples in the movie box (zero for a file with none).
    /// A fragment without <c>tfdt</c> continues from there (§8.8.12: the decode time of a track fragment without one follows the previous sample).
    /// </summary>
    public void ResetFragmentTimes()
    {
        _claimed = 0;
        _claimedUpTo = -1;
        foreach (TrackState s in States)
        {
            s.NextFragmentDts = s.FragmentStartDts;
        }
    }

    private void FindFragmentStarts()
    {
        if (!_fragmentedFileAllowed)
        {
            return;
        }

        foreach (TrackState s in States)
        {
            if (s.Cursor is { IsValid: true } c && c.SampleCount > 0)
            {
                if (c.SeekToSample(c.SampleCount - 1))
                {
                    s.FragmentStartDts = c.Current.Dts + c.Current.Duration;
                }

                // Back to the start also when the tables end before the last sample: what they do describe is read.
                c.SeekToSample(0);
            }
        }
    }

    /// <summary>The track a seek is measured on: the first enabled video track, else the first enabled track.</summary>
    public TrackState? PrimaryTrack()
    {
        TrackState? primary = null;
        foreach (TrackState s in States)
        {
            if (!s.Enabled)
            {
                continue;
            }

            if (s.Info.Kind == TrackKind.Video)
            {
                return s;
            }

            primary ??= s;
        }

        return primary;
    }

    public TrackState[] States { get; }

    public IReadOnlyList<MediaTrack> Tracks { get; }

    public MediaTime Duration { get; }

    public MovieFragment Fragment { get; } = new();

    private bool _reportedTimeRange;
    private long _claimed;
    private long _claimedUpTo = -1;
    private const long UnknownLengthAllowance = 16 << 20;

    public bool IsFragmented => _fragmentedFileAllowed;

    /// <summary>Description index (1-based) of the sample last returned, for files with several sample descriptions per track.</summary>
    public int LastDescriptionIndex { get; private set; }

    private static MediaTime ComputeDuration(IsoMovie movie, MediaTrack[] tracks, MediaTime sidx)
    {
        uint ts = movie.Header.Timescale;
        if (ts != 0 && movie.Header.Duration is > 0 and < long.MaxValue)
        {
            return new MediaTime((long)movie.Header.Duration, ts);
        }

        if (ts != 0 && movie.FragmentDuration > 0)
        {
            return new MediaTime(movie.FragmentDuration, ts);
        }

        if (sidx.IsKnown)
        {
            return sidx;
        }

        MediaTime best = MediaTime.Unknown;
        foreach (MediaTrack t in tracks)
        {
            if (t.Duration.IsKnown && (!best.IsKnown || t.Duration > best))
            {
                best = t.Duration;
            }
        }

        return best;
    }

    private static MediaTrack BuildTrack(IsoTrack t, IsoMovie movie, bool quickTime, MediaTime sidxDuration, IMediaSource tableSource, ref bool gaplessUsed, out long editStart)
    {
        TrackKind kind = t.HandlerType switch
        {
            "vide" => TrackKind.Video,
            "soun" => TrackKind.Audio,
            "text" or "sbtl" or "subt" or "clcp" or "subp" => TrackKind.Subtitle,
            "meta" or "tmcd" or "hint" or "data" or "gpmd" => TrackKind.Data,
            _ => TrackKind.Unknown,
        };
        SampleEntry? entry = t.SampleEntries.Count > 0 ? t.SampleEntries[0] : null;
        long timescale = t.Media.Timescale == 0 ? 1 : t.Media.Timescale;
        CodecId codec = entry is null ? CodecId.Unknown : IsoCodecMap.Map(entry.OriginalFormat, entry.Configuration);
        if (kind == TrackKind.Unknown && entry is not null)
        {
            kind = codec.IsUnknown ? TrackKind.Unknown : TrackKind.Data;
        }

        MediaTime duration = t.Media.Duration is 0 or ulong.MaxValue || t.Media.Duration > long.MaxValue ? MediaTime.Unknown : new MediaTime((long)t.Media.Duration, timescale);
        if (!duration.IsKnown && t.Media.Duration == 0 && !movie.IsFragmented)
        {
            duration = MediaTime.Zero;
        }

        if (duration.IsKnown && !TimeBounds.Allows(duration.Ticks, timescale))
        {
            duration = MediaTime.Unknown;
        }

        TrackEditInfo edit = BuildEditInfo(t, movie, timescale, kind, codec, entry, duration, ref gaplessUsed, out editStart, out MediaTime gapless);
        // What is presented, as against what the media holds. A fragmented file's movie box states neither for the fragments, so it is left alone.
        MediaTime presented = duration;
        if (!movie.IsFragmented)
        {
            if (gapless.IsKnown)
            {
                presented = gapless;
            }
            else if (t.Edits.Count > 0 && EditedDuration(t, movie.Header.Timescale, timescale, duration) is { IsKnown: true } edited)
            {
                presented = edited;
            }
        }

        AudioTrackInfo? audio = null;
        VideoTrackInfo? video = null;
        if (kind == TrackKind.Audio && entry is not null)
        {
            int rate = entry.SampleRate > 0 ? entry.SampleRate : (int)Math.Min(timescale, int.MaxValue);
            int channels = entry.ChannelCount;
            if (entry.OriginalFormat is "samr" or "sawb")
            {
                // 3GPP TS 26.244 §8.3 (AMRSampleEntry): the channel count and sample rate fields are not meaningful (files write 2 channels and the
                // media timescale); AMR-NB and AMR-WB are mono at 8 and 16 kHz.
                rate = entry.OriginalFormat == "samr" ? 8000 : 16000;
                channels = 1;
            }

            else if (IsoCodecMap.TryGetObjectType(entry.Configuration, out int objectType) && objectType == 0xE1)
            {
                // Object type 0xE1 is QCELP speech (3GPP2 C.S0050 carriage in MP4), always one channel; files state two in the entry (observed in a 3G2 file
                // that another tool reports as mono).
                channels = 1;
            }
            else if (codec == CodecId.Aac && entry.Configuration.Format == "esds" && EsDescriptor.TryParse(entry.Configuration.Data, out EsDescriptor? aacEs)
                && !aacEs!.DecoderSpecificInfo.IsEmpty && AudioSpecificConfig.TryParse(aacEs.DecoderSpecificInfo.Span, out AudioSpecificConfig asc) && asc.Channels > 0)
            {
                // ISO/IEC 14496-3 §1.6.2.1: the AudioSpecificConfig is what the decoder is configured with, so its channel count is the stream's. The
                // sample entry's ChannelCount is informative (14496-12 §12.2.3) and some writers fix it at 2: observed in a mono screen recording
                // whose entry says 2 where ffprobe and MediaInfo say mono.
                channels = asc.Channels;
            }

            audio = new AudioTrackInfo(rate, channels, entry.SampleSizeBits);
        }
        else if (kind == TrackKind.Video)
        {
            int w = entry?.Width > 0 ? entry.Width : (int)(t.Header.Width >> 16);
            int h = entry?.Height > 0 ? entry.Height : (int)(t.Header.Height >> 16);
            if ((w == 0 || h == 0) && entry is not null && CodecParameterReader.TryDescribe(codec, entry.Configuration, out CodecParameters? coded) && coded is { Width: > 0, Height: > 0 })
            {
                // Neither the sample entry nor the track header states a size (observed in a file whose muxer left both zero): the sequence parameter set does.
                w = coded.Width;
                h = coded.Height;
            }
            int pn = 1, pd = 1;
            ExtensionBox? pasp = entry?.FindExtension(BoxTypes.Pasp);
            if (pasp is not null && pasp.Payload.Length >= 8)
            {
                uint hs = Be.U32(pasp.Payload.Span, 0), vs = Be.U32(pasp.Payload.Span, 4);
                if (hs is > 0 and <= int.MaxValue && vs is > 0 and <= int.MaxValue)
                {
                    pn = (int)hs;
                    pd = (int)vs;
                }
            }

            (int fn, int fd) = FrameRate(t, timescale, duration, tableSource);
            video = new VideoTrackInfo(w, h, t.Header.RotationDegrees, pn, pd, fn, fd) { Color = ColorOf(entry) };
        }

        // Default: the first enabled track of its kind (within its alternate group when it has one); disabled tracks are marked as such.
        TrackDisposition disposition = TrackDisposition.None;
        if (!t.Header.IsEnabled)
        {
            disposition |= TrackDisposition.Disabled;
        }
        else if (IsFirstEnabledOfKind(t, movie, kind))
        {
            disposition |= TrackDisposition.Default;
        }

        return new MediaTrack
        {
            Index = t.Index,
            Id = t.Header.TrackId,
            Kind = kind,
            Codec = codec,
            CodecTag = entry?.OriginalFormat,
            Configuration = entry?.Configuration ?? default,
            Timescale = timescale,
            Duration = presented,
            MediaDuration = duration,
            IsGaplessTrimmed = !movie.IsFragmented && gapless.IsKnown,
            BitRate = DeclaredBitRate(entry),
            BitRateSource = movie.IsFragmented ? null : SampleSizeBitRate(t, timescale, duration, tableSource),
            Edit = edit,
            Language = t.Media.Language,
            Name = string.IsNullOrEmpty(t.HandlerName) ? null : t.HandlerName,
            Disposition = disposition,
            Audio = audio,
            Video = video,
            PacketCount = movie.IsFragmented || (kind == TrackKind.Audio && codec == CodecId.Pcm) || SamplePacketsOf(t, kind, codec) is not null ? -1 : t.SampleCount,
            IsProtected = entry?.IsProtected ?? false,
            DurationIsPartial = movie.IsFragmented && duration.IsKnown,
        };
    }

    private static ColorInfo? ColorOf(SampleEntry? entry)
    {
        foreach (ExtensionBox box in entry?.Extensions ?? [])
        {
            if (box.TypeName == "colr" && TryReadColour(box.Payload.Span, out ColorInfo? color))
            {
                return color;
            }
        }

        return null;
    }

    // ISO/IEC 14496-12 §12.1.5: a "colr" box of type nclx holds H.273 codes and a range flag; QuickTime's nclc holds the codes alone. False for
    // any other type (an ICC profile). The description is null when an nclc box leaves all three codes unspecified.
    internal static bool TryReadColour(ReadOnlySpan<byte> payload, out ColorInfo? color)
    {
        color = null;
        bool nclx = payload.Length >= 11 && payload.StartsWith("nclx"u8);
        if (!nclx && !(payload.Length >= 10 && payload.StartsWith("nclc"u8)))
        {
            return false;
        }

        // H.273 code points are eight bits; anything else is read as unspecified.
        static int Code(uint v) => v <= 255 ? (int)v : 2;
        int primaries = Code(Be.U16(payload, 4)), transfer = Code(Be.U16(payload, 6)), matrix = Code(Be.U16(payload, 8));
        if (nclx || primaries != 2 || transfer != 2 || matrix != 2)
        {
            color = new ColorInfo(true, primaries, transfer, matrix, nclx && (payload[10] & 0x80) != 0);
        }

        return true;
    }

    // The track's average bit rate worked out from its sample size table, read when the property is first used and not before, so opening a file
    // costs no more reads for it. ffprobe's bit_rate for these files is the sum of the sample sizes times 8 over the media duration, rounded down;
    // the sample entry's declared average is the fallback when there is no table or duration. Returns 0 when the table cannot be read.
    private static Func<long>? SampleSizeBitRate(IsoTrack t, long timescale, MediaTime duration, IMediaSource source)
    {
        SampleTableLayout layout = t.Layout;
        if (!layout.HasSizes || layout.SampleCount <= 0 || !duration.IsKnown || duration.Ticks <= 0 || timescale <= 0)
        {
            return null;
        }

        return () =>
        {
            try
            {
                long total = 0;
                if (layout.ConstantSize != 0)
                {
                    total = (long)layout.ConstantSize * layout.SampleCount;
                }
                else if (layout.SizeTable.IsPresent)
                {
                    long entries = layout.SizeTable.Count;
                    TableWindow sizes = new(source, layout.SizeTable.Offset, ((entries * layout.SizeFieldBits) + 7) / 8);
                    for (long i = 0; i < entries; i++)
                    {
                        uint size;
                        bool ok;
                        switch (layout.SizeFieldBits)
                        {
                            case 32:
                                ok = sizes.TryU32(i * 4, out size);
                                break;
                            case 16:
                                ok = sizes.TryU16(i * 2, out size);
                                break;
                            case 8:
                                ok = sizes.TryU8(i, out byte b8);
                                size = b8;
                                break;
                            default:
                                // §8.7.3.3: 4-bit sizes, the first of each pair in the high nibble.
                                ok = sizes.TryU8(i / 2, out byte b4);
                                size = (uint)((i & 1) == 0 ? b4 >> 4 : b4 & 0xF);
                                break;
                        }

                        if (!ok)
                        {
                            return 0;
                        }

                        total += size;
                    }
                }

                return (long)(((UInt128)(ulong)total * 8 * (ulong)timescale) / (ulong)duration.Ticks);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or MediaException)
            {
                // The file was closed before the first use, or the table cannot be read: the declared average stands.
                return 0;
            }
        };
    }

    // The average bit rate the sample entry declares: the avgBitrate of an MPEG-4 elementary stream descriptor (ISO/IEC 14496-1 §7.2.6.6, in
    // esds) or of a BitRateBox (ISO/IEC 14496-12 §8.5.2.2, btrt: bufferSizeDB, maxBitrate, avgBitrate). 0 when neither is present or
    // the value is zero. It is the fallback for the average worked out from the sample sizes (see SampleSizeBitRate).
    private static long DeclaredBitRate(SampleEntry? entry)
    {
        if (entry is null)
        {
            return 0;
        }

        if (entry.Configuration.Format == "esds" && EsDescriptor.TryParse(entry.Configuration.Data, out EsDescriptor? es) && es is { AvgBitrate: > 0 })
        {
            return es.AvgBitrate;
        }

        ExtensionBox? btrt = entry.FindExtension(BoxTypes.Btrt);
        if (btrt is not null && btrt.Payload.Length >= 12)
        {
            uint avg = Be.U32(btrt.Payload.Span, 8);
            return avg;
        }

        return 0;
    }

    // §8.3.1: tracks of one alternate group are alternatives of each other (only one plays); QuickTime players pick the first enabled.
    private static bool IsFirstEnabledOfKind(IsoTrack t, IsoMovie movie, TrackKind kind)
    {
        int group = t.Header.AlternateGroup;
        foreach (IsoTrack other in movie.Tracks)
        {
            if (other.Index >= t.Index)
            {
                break;
            }

            if (other.Header.IsEnabled && KindOf(other.HandlerType) == kind && (group == 0 || other.Header.AlternateGroup == group))
            {
                return false;
            }
        }

        return true;
    }

    private static TrackKind KindOf(string handler) => handler switch
    {
        "vide" => TrackKind.Video,
        "soun" => TrackKind.Audio,
        "text" or "sbtl" or "subt" or "clcp" or "subp" => TrackKind.Subtitle,
        _ => TrackKind.Unknown,
    };

    private static (int Numerator, int Denominator) FrameRate(IsoTrack t, long timescale, MediaTime duration, IMediaSource source)
    {
        (long samples, UInt128 ticks) = DecodeDeltas(t, source);
        if (samples == 0)
        {
            (samples, ticks) = (t.SampleCount, duration.IsKnown && duration.Ticks > 0 ? (ulong)duration.Ticks : 0);
        }

        if (samples <= 1 || ticks == 0)
        {
            return (0, 0);
        }

        // Average rate: samples per media duration, reduced.
        System.Numerics.BigInteger num = (System.Numerics.BigInteger)samples * timescale;
        System.Numerics.BigInteger den = (System.Numerics.BigInteger)ticks;
        System.Numerics.BigInteger g = System.Numerics.BigInteger.GreatestCommonDivisor(num, den);
        num /= g;
        den /= g;
        return num > int.MaxValue || den > int.MaxValue ? (0, 0) : ((int)num, (int)den);
    }

    // ISO/IEC 14496-12 §8.6.6: each non-empty edit presents the media from media_time for segment_duration; zero leaves it open to the end.
    private static (long Start, long End)[]? PresentedRanges(IsoTrack t, uint movieTimescale, long timescale)
    {
        List<(long Start, long End)> ranges = [];
        foreach (EditListEntry e in t.Edits)
        {
            if (e.IsEmpty)
            {
                continue;
            }

            long start = Math.Max(0, TimeBounds.Clamp(e.MediaTime, timescale));
            long length = e.SegmentDuration == 0 || movieTimescale == 0 ? long.MaxValue
                : e.RateInteger == 0 && e.RateFraction == 0 ? 1 // a dwell shows the one sample at media_time
                : Rescaled(new MediaTime((long)Math.Min(e.SegmentDuration, long.MaxValue / 2), movieTimescale), timescale);
            ranges.Add((start, length >= long.MaxValue - start ? long.MaxValue : start + length));
        }

        if (ranges.Count == 0)
        {
            return null;
        }

        ranges.Sort();
        int kept = 0;
        for (int i = 1; i < ranges.Count; i++)
        {
            if (ranges[i].Start <= ranges[kept].End)
            {
                ranges[kept] = (ranges[kept].Start, Math.Max(ranges[kept].End, ranges[i].End));
            }
            else
            {
                ranges[++kept] = ranges[i];
            }
        }

        ranges.RemoveRange(kept + 1, ranges.Count - kept - 1);
        return [.. ranges];
    }

    private static bool IsPresented((long Start, long End)[] ranges, long pts, long duration, long rounding)
    {
        // The last range that starts before the sample ends is the only one that can show it.
        Int128 sampleEnd = (Int128)pts + Math.Max(1, duration);
        int low = 0, high = ranges.Length;
        while (low < high)
        {
            int middle = (low + high) >> 1;
            if (ranges[middle].Start < sampleEnd)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        // Less than the rounding of the segment duration (and than half the sample) inside the end does not count.
        return low > 0 && (Int128)ranges[low - 1].End - pts > Math.Max(0, Math.Min(rounding, duration / 2));
    }

    // The length of the edited timeline: every segment, empty ones included. Unknown when the list presents no media or cannot be measured.
    private static MediaTime EditedDuration(IsoTrack t, uint movieTimescale, long timescale, MediaTime media)
    {
        if (movieTimescale == 0)
        {
            return MediaTime.Unknown;
        }

        UInt128 total = 0;
        long rest = 0; // open-ended edits, in media units
        bool any = false;
        foreach (EditListEntry e in t.Edits)
        {
            any |= !e.IsEmpty;
            if (e.SegmentDuration != 0)
            {
                total += e.SegmentDuration;
            }
            else if (!e.IsEmpty)
            {
                if (!media.IsKnown)
                {
                    return MediaTime.Unknown;
                }

                rest = Math.Max(rest, media.Ticks - Math.Clamp(e.MediaTime, 0, media.Ticks));
            }
        }

        if (!any || total > (ulong)TimeBounds.Limit(movieTimescale))
        {
            return MediaTime.Unknown;
        }

        long ticks = Rescaled(new MediaTime((long)total, movieTimescale), timescale);
        ticks = ticks >= long.MaxValue - rest ? long.MaxValue : ticks + rest;
        return TimeBounds.Allows(ticks, timescale) ? new MediaTime(ticks, timescale) : MediaTime.Unknown;
    }

    // §8.6.1.2: the decoding time to sample table gives each sample's duration. Their sum is the media's length without composition offsets,
    // which some writers add to the media header's duration.
    private static (long Samples, UInt128 Ticks) DecodeDeltas(IsoTrack t, IMediaSource source)
    {
        if (!t.Layout.Stts.IsPresent)
        {
            return default;
        }

        long left = t.SampleCount;
        UInt128 ticks = 0;
        TableWindow table = new(source, t.Layout.Stts.Offset, t.Layout.Stts.Count * 8);
        for (long i = 0; i < t.Layout.Stts.Count && left > 0; i++)
        {
            if (!table.TryU32(i * 8, out uint count) || !table.TryU32((i * 8) + 4, out uint delta))
            {
                return default;
            }

            long used = Math.Min(left, count);
            left -= used;
            ticks += (UInt128)(ulong)used * delta;
        }

        return (t.SampleCount - left, ticks);
    }

    private static TrackEditInfo BuildEditInfo(IsoTrack t, IsoMovie movie, long timescale, TrackKind kind, CodecId codec, SampleEntry? entry, MediaTime mediaDuration,
        ref bool gaplessUsed, out long editStartTicks, out MediaTime gaplessDuration)
    {
        editStartTicks = 0;
        gaplessDuration = MediaTime.Unknown;
        long movieScale = movie.Header.Timescale == 0 ? 1 : movie.Header.Timescale;
        List<EditSegment> segments = [];
        long startTicks = 0; // leading empty edits, in movie timescale units
        MediaTime priming = MediaTime.Zero;
        MediaTime endPadding = MediaTime.Zero;
        bool leading = true;
        bool havePriming = false;
        int nonEmpty = 0;
        EditListEntry lastNonEmpty = default;
        foreach (EditListEntry e in t.Edits)
        {
            long dur = TimeBounds.Clamp(e.SegmentDuration > long.MaxValue ? long.MaxValue : (long)e.SegmentDuration, movieScale);
            long mediaTime = TimeBounds.Clamp(e.MediaTime, timescale);
            segments.Add(new EditSegment(e.IsEmpty ? MediaTime.Unknown : new MediaTime(mediaTime, timescale), new MediaTime(dur, movieScale)));
            if (e.IsEmpty)
            {
                if (leading)
                {
                    startTicks = TimeBounds.Limit(movieScale) - startTicks < dur ? TimeBounds.Limit(movieScale) : startTicks + dur;
                }

                continue;
            }

            leading = false;
            nonEmpty++;
            lastNonEmpty = e;
            if (!havePriming)
            {
                havePriming = true;
                priming = new MediaTime(Math.Max(0, mediaTime), timescale);
                editStartTicks = Math.Max(0, mediaTime);
            }
        }

        if (nonEmpty == 1 && lastNonEmpty.SegmentDuration > 0 && mediaDuration.IsKnown && mediaDuration.Ticks > 0)
        {
            // The edit covers [media_time, media_time + segment) of the media; what lies past it is padding to drop.
            long segment = Rescaled(new MediaTime((long)Math.Min(lastNonEmpty.SegmentDuration, long.MaxValue / 2), movieScale), timescale);
            long padTicks = mediaDuration.Ticks - TimeBounds.Clamp(lastNonEmpty.MediaTime, timescale) - TimeBounds.Clamp(segment, timescale);
            if (padTicks > 0 && segment >= 0)
            {
                endPadding = new MediaTime(TimeBounds.Clamp(padTicks, timescale), timescale);
            }
        }

        // The iTunes gapless tag describes the first audio track's encoder delay and padding exactly; it wins over the edit list.
        if (kind == TrackKind.Audio && !gaplessUsed && movie.GaplessInfo is { } smpb && entry is not null && TryParseGapless(smpb, out long delay, out long padding, out long frames))
        {
            int rate = entry.SampleRate > 0 ? entry.SampleRate : (int)Math.Min(timescale, int.MaxValue);
            if (rate > 0 && (delay + padding + frames) > 0)
            {
                gaplessUsed = true;
                priming = new MediaTime(TimeBounds.Clamp(Rescaled(new MediaTime(delay, rate), timescale), timescale), timescale);
                endPadding = new MediaTime(TimeBounds.Clamp(Rescaled(new MediaTime(padding, rate), timescale), timescale), timescale);

                // The frame count, when the media can hold it; otherwise what the delay and padding leave of the media.
                long length = frames > 0 ? Rescaled(new MediaTime(frames, rate), timescale) : long.MaxValue;
                if (mediaDuration.IsKnown && length > mediaDuration.Ticks)
                {
                    length = Math.Max(0, mediaDuration.Ticks - priming.Ticks - endPadding.Ticks);
                }

                long start = Rescaled(new MediaTime(startTicks, movieScale), timescale);
                if (length <= TimeBounds.Limit(timescale) && start <= TimeBounds.Limit(timescale) - length)
                {
                    gaplessDuration = new MediaTime(start + length, timescale);
                }
            }
        }

        _ = codec;
        return new TrackEditInfo(priming, endPadding, new MediaTime(startTicks, movieScale), segments);
    }

    // iTunSMPB: " 00000000 <delay> <padding> <valid frames, 64-bit> ..." with every field in hexadecimal (observed in files written by iTunes and ffmpeg).
    internal static bool TryParseGapless(string text, out long delay, out long padding, out long frames)
    {
        delay = padding = frames = 0;
        string[] f = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return f.Length >= 4
            && long.TryParse(f[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out delay)
            && long.TryParse(f[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out padding)
            && long.TryParse(f[3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out frames)
            && delay >= 0 && padding >= 0 && frames >= 0;
    }

    // Rescaling that saturates instead of throwing, for values read from files.
    private static long Rescaled(MediaTime value, long timescale) =>
        value.TryRescale(timescale, MediaRounding.NearestAwayFromZero, out MediaTime r) ? r.Ticks : long.MaxValue / 4;

    public void SetTrackEnabled(int index, bool enabled)
    {
        if ((uint)index >= (uint)States.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        States[index].Enabled = enabled;
    }

    /// <summary>Takes the next sample (lowest file offset) from the sample tables of the enabled tracks.</summary>
    public bool TryNextTableSample(out PacketInfo info)
    {
        while (true)
        {
            TrackState? best = null;
            long bestOffset = long.MaxValue;
            foreach (TrackState s in States)
            {
                if (s.Enabled && s.Cursor is { IsValid: true } c && c.Current.Offset < bestOffset)
                {
                    best = s;
                    bestOffset = c.Current.Offset;
                }
            }

            if (best is null)
            {
                info = default;
                return false;
            }

            SampleCursor cursor = best.Cursor!;
            TableSample sample = cursor.Current;
            long chunkStart = cursor.ChunkStartOffset;
            long offset = sample.Offset;
            cursor.MoveNext();
            long duration = sample.Duration;
            int size = sample.Size;
            if (best.GroupFrames && size == 1 && best.PcmFrameBytes is { } tableFrames && sample.DescriptionIndex >= 1 && sample.DescriptionIndex <= tableFrames.Length && tableFrames[sample.DescriptionIndex - 1] > 1)
            {
                // The table lists one placeholder byte per frame: frames are bytesPerFrame apart in the chunk and join into packets as below.
                int bytesPerFrame = tableFrames[sample.DescriptionIndex - 1];
                offset = chunkStart + ((sample.Offset - chunkStart) * bytesPerFrame);
                size = bytesPerFrame;
                int frames = 1;
                while (frames < FramesPerPacket && cursor.IsValid && cursor.ChunkStartOffset == chunkStart && cursor.Current.Offset == sample.Offset + frames
                    && cursor.Current.DescriptionIndex == sample.DescriptionIndex && cursor.Current.Size == 1)
                {
                    size += bytesPerFrame;
                    duration += cursor.Current.Duration;
                    frames++;
                    cursor.MoveNext();
                }
            }
            else if (best.GroupFrames && size is > 0 and <= MaxFrameBytes)
            {
                // PCM is stored one sample frame per table sample (QuickTime sound sample descriptions); a packet of one frame is useless, so the frames
                // that follow each other in a chunk are joined, up to 1024 frames per packet, the size most players and tools use. A packet never crosses
                // a chunk boundary, even where the next chunk happens to start right after this one: observed in 24-bit multi-track recordings,
                // where ffprobe ends a packet at the end of every chunk.
                int frames = 1;
                while (frames < FramesPerPacket && cursor.IsValid && cursor.ChunkStartOffset == chunkStart && cursor.Current.Offset == sample.Offset + size && cursor.Current.DescriptionIndex == sample.DescriptionIndex
                    && cursor.Current.Size is > 0 and <= MaxFrameBytes)
                {
                    size += cursor.Current.Size;
                    duration += cursor.Current.Duration;
                    frames++;
                    cursor.MoveNext();
                }
            }

            if (best.SamplePackets is { } packets && sample.DescriptionIndex >= 1 && sample.DescriptionIndex <= packets.Length && packets[sample.DescriptionIndex - 1].SamplesPerPacket > 1)
            {
                // Join the samples of one chunk into packets of up to 1024 samples (a whole number of the format's packets), as other tools do.
                (int perPacket, int bytesPerFrame) = packets[sample.DescriptionIndex - 1];
                // The table counts samples one byte each, so the offset within the chunk is in samples; packets are bytesPerFrame bytes apart.
                offset = chunkStart + ((sample.Offset - chunkStart) / perPacket * bytesPerFrame);
                int maxSamples = Math.Max(perPacket, FramesPerPacket / perPacket * perPacket);
                int samples = 1;
                while (samples < maxSamples && cursor.IsValid && cursor.ChunkStartOffset == chunkStart && cursor.Current.DescriptionIndex == sample.DescriptionIndex)
                {
                    duration += cursor.Current.Duration;
                    samples++;
                    cursor.MoveNext();
                }

                size = (int)Math.Min(int.MaxValue, ((samples + (long)perPacket - 1) / perPacket) * bytesPerFrame);
            }

            LastDescriptionIndex = sample.DescriptionIndex;
            if (Describe(best, offset, size, sample.Dts, sample.CompositionOffset, duration, sample.IsSync, sample.IsDisposable, out info))
            {
                best.Unreadable = 0;
                return true;
            }

            // A table can list hundreds of millions of samples, and a count checked against an untrue length does not stop them.
            if (++best.Unreadable > 1 << 20)
            {
                cursor.SeekToSample(long.MaxValue);
            }
        }
    }

    /// <summary>
    /// A sample of this track could not be read whole: the source ends here, whatever length it states, and the samples the tables or the
    /// fragment in memory list after it are not there either. A seek positions the tables again.
    /// </summary>
    public void EndTrack(int trackIndex)
    {
        States[trackIndex].Cursor?.SeekToSample(long.MaxValue);
        Fragment.EndTrack(trackIndex);
    }

    // Allowed beyond twice the file, for muxers that store a repeated sample once. Kept small: a sample can hold many frames of almost no bytes
    // (AMR), so that a few megabytes of shared bytes are hours of audio to decode.
    private const long SharedBytes = 64 << 10;
    private const int SharingTracks = 8; // how many times over the tracks together may use the same bytes
    private long _readCount, _readBytes, _readEnd; // the same as a track's, over all tracks

    /// <summary>
    /// Counts a packet whose bytes were read. Samples of a track with data of their own cannot outnumber, nor add up to more than, the bytes up
    /// to where the furthest of them ends; samples that share bytes can, without end where the source overstates its length. False ends the track. Tracks may well
    /// share their media data, so each is counted alone, and all together only against <see cref="SharingTracks"/> times those bytes; past that every track ends.
    /// </summary>
    public bool CountRead(in PacketInfo info)
    {
        if (info.Size == 0)
        {
            return true;
        }

        TrackState s = States[info.TrackIndex];
        s.ReadEnd = Math.Max(s.ReadEnd, info.SourceRange.Offset + info.Size);
        s.ReadBytes += info.Size;
        _readEnd = Math.Max(_readEnd, s.ReadEnd);
        _readBytes += info.Size;
        bool together = ++_readCount <= SharingTracks * _readEnd && _readBytes <= SharingTracks * _readEnd + SharedBytes;
        if (++s.ReadCount <= s.ReadEnd && s.ReadBytes <= 2 * s.ReadEnd + SharedBytes && together)
        {
            return true;
        }

        for (int i = 0; i < States.Length; i++)
        {
            if (!together || i == info.TrackIndex)
            {
                EndTrack(i);
            }
        }

        _defects.Add(DefectKind.Inconsistent, DefectSeverity.Error, info.SourceRange.Offset, "Samples use the same bytes over and over; the track ends here.", "isobmff.sample-reuse");
        return false;
    }

    /// <summary>Takes the next sample from the movie fragment in memory.</summary>
    public bool TryNextFragmentSample(out PacketInfo info)
    {
        while (Fragment.Peek(States, out FragmentSample f, out int traf))
        {
            Fragment.Advance(traf, f, States);
            LastDescriptionIndex = f.DescriptionIndex;
            // §8.8.3.1 / §8.8.8: bit 16 of the sample flags is sample_is_non_sync_sample; is_depended_on is bits 23-22.
            bool sync = (f.Flags & 0x10000) == 0;
            bool disposable = ((f.Flags >> 22) & 3) == 2;
            if (Describe(States[f.TrackIndex], f.Offset, f.Size, f.Dts, f.CompositionOffset, f.Duration, sync, disposable, out info))
            {
                LastFragmentTraf = traf;
                return true;
            }

            // Samples alike lie further on, so what refused this one refuses them too, except an offset still before the start of the file.
            long alike = Fragment.Alike(traf);
            if (alike > 0)
            {
                Fragment.SkipAlike(traf, f.Offset < 0 && f.Size > 0 ? Math.Min(alike, -(f.Offset + 1) / f.Size) : alike, States);
            }
        }

        Fragment.DrainDisabled(States);
        info = default;
        return false;
    }

    /// <summary>The track fragment of the sample <see cref="TryNextFragmentSample"/> last gave.</summary>
    public int LastFragmentTraf { get; private set; }

    /// <summary>True when a sample of <paramref name="size"/> bytes at <paramref name="offset"/> ends within the file.</summary>
    public bool EndsInFile(Int128 offset, int size) => offset <= _fileLength - size;

    private bool Describe(TrackState s, long offset, int size, long dts, long cto, long duration, bool sync, bool disposable, out PacketInfo info)
    {
        info = default;
        // The offsets of media kept in another file mean nothing here (the open already reported it).
        if (s.Track.ExternalEntries is { } external && external[Math.Clamp(LastDescriptionIndex - 1, 0, external.Length - 1)])
        {
            return false;
        }

        if (size < 0 || offset < 0 || size > _limits.MaxPacketBytes)
        {
            Report(s, offset, "A sample is larger than the packet size limit.", DefectKind.LimitReached);
            return false;
        }

        // Written as a subtraction: an offset from the file can be so large that adding the size to it wraps around.
        if (offset > _fileLength - size)
        {
            // The data this sample points at was cut off; later samples of the track are usually cut off too, so say so once.
            Report(s, offset, "A sample lies beyond the end of the file.", DefectKind.Truncated);
            return false;
        }

        long timescale = s.Info.Timescale;
        long pts = dts + cto;
        PacketAttributes flags = PacketAttributes.None;
        if (sync)
        {
            flags |= PacketAttributes.Keyframe;
        }

        if (disposable)
        {
            flags |= PacketAttributes.Disposable;
        }

        if (s.Presented is { } ranges ? !IsPresented(ranges, pts, duration, s.EditRounding) : s.EditStartTicks > 0 && pts + duration <= s.EditStartTicks)
        {
            // No edit presents this sample (encoder priming before the first one, or video the edits cut): it is decoded but not shown.
            flags |= PacketAttributes.Discard;
        }

        if (!TimeBounds.Allows(pts, timescale) || !TimeBounds.Allows(dts, timescale) || !TimeBounds.Allows(duration, timescale))
        {
            if (!_reportedTimeRange)
            {
                _reportedTimeRange = true;
                _defects.Add(DefectKind.InvalidValue, DefectSeverity.Warning, offset, "A sample time is out of range and is limited.", "isobmff.time-range");
            }

            pts = TimeBounds.Clamp(pts, timescale);
            dts = TimeBounds.Clamp(dts, timescale);
            duration = TimeBounds.Clamp(duration, timescale);
        }

        info = new PacketInfo(s.Info.Index, new MediaTime(pts, timescale), new MediaTime(dts, timescale), new MediaTime(duration, timescale), flags, new ByteRange(offset, size), size);
        return true;
    }

    private void Report(TrackState s, long offset, string message, DefectKind kind)
    {
        if (!s.ReportedRange)
        {
            s.ReportedRange = true;
            _defects.Add(kind, DefectSeverity.Error, offset, $"Track {s.Info.Index}: {message}", kind == DefectKind.Truncated ? "isobmff.sample-past-eof" : "isobmff.sample-limit");
        }
    }

    /// <summary>Loads a movie fragment from the bytes in <see cref="Fragment"/> and starts iterating it.</summary>
    public void BeginFragment(long moofOffset)
    {
        // Samples declared by count alone take their bytes from the file, each byte once: what the fragments before this one claimed is gone.
        // With no length to go by (a stream), the bytes passed so far and one large fragment stand in.
        long total = _fileLength == long.MaxValue ? moofOffset + UnknownLengthAllowance : _fileLength;
        bool first = moofOffset > _claimedUpTo;
        long used = Fragment.Parse(moofOffset, Movie.Tracks, States, _defects, _limits, Math.Max(0, first ? total - _claimed : total));
        if (first)
        {
            _claimed += used;
            _claimedUpTo = moofOffset;
        }

        Fragment.Rewind(States);
    }

    /// <summary>
    /// Positions the table-based tracks for a seek. The primary track (the first enabled video track, else the first enabled track) lands on a
    /// sync sample at or before (or after) the target; the others land on their last sync sample not after the primary's landing time.
    /// </summary>
    /// <returns>The presentation time the primary track lands on, or <see cref="MediaTime.Unknown"/> when no track has a table.</returns>
    public MediaTime SeekTables(MediaTime target, SeekMode mode)
    {
        // Reading starts over from where the seek lands.
        foreach (TrackState s in States)
        {
            s.ReadCount = s.ReadBytes = s.ReadEnd = 0;
        }

        _readCount = _readBytes = _readEnd = 0;

        TrackState? primary = null;
        foreach (TrackState s in States)
        {
            if (!s.Enabled || s.Cursor is null)
            {
                continue;
            }

            if (s.Info.Kind == TrackKind.Video)
            {
                primary = s;
                break;
            }

            primary ??= s;
        }

        if (primary is null)
        {
            return MediaTime.Unknown;
        }

        SampleCursor pc = primary.Cursor!;
        long ts = primary.Info.Timescale;
        // Decode times in the sample tables start at zero, so a target before the start (a rewind passes one far in the past) means the first sample.
        long targetTicks = target.TryRescale(ts, MediaRounding.Floor, out MediaTime scaled) ? Math.Max(scaled.Ticks, 0) : (target.Ticks < 0 ? 0 : long.MaxValue / 4);
        long found = pc.FindSampleByDecodeTime(targetTicks);
        long sync = mode == SeekMode.PreviousKeyframe ? pc.SyncAtOrBefore(found) : pc.SyncAtOrAfter(found);
        if (mode == SeekMode.PreviousKeyframe)
        {
            // A sync sample's presentation time can lie after its decode time; step back to one that does not pass the target.
            if (sync > 0 && pc.SeekToSample(sync) && pc.Current.Dts + pc.Current.CompositionOffset > targetTicks)
            {
                long shown = pc.LastSyncShownBy(sync - 1, targetTicks);
                sync = shown >= 0 ? shown : pc.SyncAtOrBefore(0);
            }
        }
        else if (sync >= 0 && pc.SeekToSample(sync) && pc.Current.Dts + pc.Current.CompositionOffset < targetTicks)
        {
            long next = pc.SyncAtOrAfter(sync + 1);
            sync = next;
        }

        if (sync < 0 || !pc.SeekToSample(sync))
        {
            // Nothing at or after the target: leave every table cursor at its end.
            foreach (TrackState s in States)
            {
                s.Cursor?.SeekToSample(long.MaxValue);
            }

            return MediaTime.Unknown;
        }

        SnapToPacket(primary);
        MediaTime landing = new(pc.Current.Dts + pc.Current.CompositionOffset, ts);
        MediaTime landingDts = new(pc.Current.Dts, ts);
        foreach (TrackState s in States)
        {
            if (s == primary || s.Cursor is null || !s.Enabled)
            {
                continue;
            }

            long t = landingDts.TryRescale(s.Info.Timescale, MediaRounding.Floor, out MediaTime other) ? other.Ticks : long.MaxValue / 4;
            long sample = s.Cursor.FindSampleByDecodeTime(t);
            s.Cursor.SeekToSample(s.Cursor.SyncAtOrBefore(sample));
            SnapToPacket(s);
        }

        return landing;
    }
}
