using RecursiveAI.OneMedia.Codecs;

namespace RecursiveAI.OneMedia;

/// <summary>What a track carries.</summary>
public enum TrackKind
{
    /// <summary>The container does not say, or the track type is not recognised.</summary>
    Unknown = 0,

    /// <summary>Moving pictures.</summary>
    Video,

    /// <summary>Sound.</summary>
    Audio,

    /// <summary>Text or bitmap subtitles and captions.</summary>
    Subtitle,

    /// <summary>Timed data that is neither of the above: timecode, telemetry, timed metadata, chapters.</summary>
    Data,
}

/// <summary>Flags describing how a player should treat a track.</summary>
[Flags]
public enum TrackDisposition
{
    /// <summary>No flags.</summary>
    None = 0,

    /// <summary>Preferred track of its kind when the viewer has not chosen.</summary>
    Default = 1 << 0,

    /// <summary>Shown even when subtitles are off (foreign-language parts only).</summary>
    Forced = 1 << 1,

    /// <summary>In the original language of the work.</summary>
    Original = 1 << 2,

    /// <summary>Commentary track.</summary>
    Commentary = 1 << 3,

    /// <summary>Made for the hearing impaired (captions, with sound descriptions).</summary>
    HearingImpaired = 1 << 4,

    /// <summary>Made for the visually impaired (audio description).</summary>
    VisualImpaired = 1 << 5,

    /// <summary>A dub in another language.</summary>
    Dub = 1 << 6,

    /// <summary>Lyrics.</summary>
    Lyrics = 1 << 7,

    /// <summary>Karaoke.</summary>
    Karaoke = 1 << 8,

    /// <summary>A still picture (cover art) stored as a video track, not part of the timeline.</summary>
    AttachedPicture = 1 << 9,

    /// <summary>The container marks the track as disabled.</summary>
    Disabled = 1 << 10,
}

/// <summary>
/// Names a compression format, independently of the container that carries it. Compare by <see cref="Name"/>. Audio names are
/// plain lowercase strings (<c>aac</c>, <c>opus</c>, <c>amr-nb</c>…) so that adapters to audio libraries can map them one to one.
/// </summary>
/// <param name="Name">Short lowercase name, for example <c>h264</c>. Empty means unknown.</param>
public readonly record struct CodecId(string Name)
{
    /// <summary>The codec is not known or not recognised.</summary>
    public static CodecId Unknown => new("");

    /// <summary>H.264 / AVC.</summary>
    public static CodecId H264 => new("h264");
    /// <summary>H.265 / HEVC.</summary>
    public static CodecId Hevc => new("hevc");
    /// <summary>H.266 / VVC.</summary>
    public static CodecId Vvc => new("vvc");
    /// <summary>AV1.</summary>
    public static CodecId Av1 => new("av1");
    /// <summary>VP8.</summary>
    public static CodecId Vp8 => new("vp8");
    /// <summary>VP9.</summary>
    public static CodecId Vp9 => new("vp9");
    /// <summary>MPEG-2 video (H.262).</summary>
    public static CodecId Mpeg2Video => new("mpeg2video");
    /// <summary>Motion JPEG.</summary>
    public static CodecId Mjpeg => new("mjpeg");
    /// <summary>MPEG-4 part 2 visual.</summary>
    public static CodecId Mpeg4 => new("mpeg4");
    /// <summary>Windows Media Video version 1.</summary>
    public static CodecId Wmv1 => new("wmv1");
    /// <summary>Windows Media Video version 2.</summary>
    public static CodecId Wmv2 => new("wmv2");
    /// <summary>Windows Media Video 9 (WMV3), simple and main profiles.</summary>
    public static CodecId Wmv3 => new("wmv3");
    /// <summary>SMPTE 421M VC-1 (WMV9 advanced profile, "WVC1").</summary>
    public static CodecId Vc1 => new("vc1");

    /// <summary>AAC.</summary>
    public static CodecId Aac => new("aac");
    /// <summary>MPEG audio Layer III.</summary>
    public static CodecId Mp3 => new("mp3");
    /// <summary>Opus.</summary>
    public static CodecId Opus => new("opus");
    /// <summary>Vorbis.</summary>
    public static CodecId Vorbis => new("vorbis");
    /// <summary>FLAC.</summary>
    public static CodecId Flac => new("flac");
    /// <summary>Dolby Digital (AC-3).</summary>
    public static CodecId Ac3 => new("ac3");
    /// <summary>Dolby Digital Plus (E-AC-3).</summary>
    public static CodecId Eac3 => new("eac3");
    /// <summary>AMR narrowband.</summary>
    public static CodecId AmrNb => new("amr-nb");
    /// <summary>AMR wideband.</summary>
    public static CodecId AmrWb => new("amr-wb");
    /// <summary>Uncompressed PCM; the sample layout is in the track's audio info and configuration.</summary>
    public static CodecId Pcm => new("pcm");
    /// <summary>MPEG-1/2 audio layer II.</summary>
    public static CodecId Mp2 => new("mp2");
    /// <summary>Windows Media Audio version 1 (format tag 0x0160).</summary>
    public static CodecId WmaV1 => new("wmav1");
    /// <summary>Windows Media Audio version 2 (format tag 0x0161).</summary>
    public static CodecId WmaV2 => new("wmav2");
    /// <summary>Windows Media Audio Professional (format tag 0x0162).</summary>
    public static CodecId WmaPro => new("wmapro");
    /// <summary>Windows Media Audio Lossless (format tag 0x0163).</summary>
    public static CodecId WmaLossless => new("wmalossless");
    /// <summary>Windows Media Audio Voice (format tags 0x000A and 0x000B).</summary>
    public static CodecId WmaVoice => new("wmavoice");

    /// <summary>Apple Lossless (ALAC).</summary>
    public static CodecId Alac => new("alac");
    /// <summary>Microsoft ADPCM.</summary>
    public static CodecId AdpcmMs => new("adpcm-ms");
    /// <summary>IMA ADPCM as stored in WAVE (format tag 0x0011).</summary>
    public static CodecId AdpcmImaWav => new("adpcm-ima-wav");
    /// <summary>IMA ADPCM as stored in QuickTime, AIFF-C and CAF (<c>ima4</c>).</summary>
    public static CodecId AdpcmImaQt => new("adpcm-ima-qt");

    /// <summary>3GPP timed text (tx3g).</summary>
    public static CodecId TimedText => new("tx3g");
    /// <summary>WebVTT.</summary>
    public static CodecId WebVtt => new("webvtt");
    /// <summary>SubRip text.</summary>
    public static CodecId SubRip => new("subrip");

    /// <summary>True for <see cref="Unknown"/>.</summary>
    public bool IsUnknown => string.IsNullOrEmpty(Name);

    /// <inheritdoc />
    public override string ToString() => Name ?? string.Empty;
}

/// <summary>
/// The codec setup bytes a container stores for a track, kept exactly as stored. This layer does not interpret them; the codec
/// header layer parses them.
/// </summary>
/// <param name="Data">The bytes. For AAC this is the AudioSpecificConfig (ISO/IEC 14496-3 §1.6.2.1) as stored. Empty when the
/// container stores none.</param>
/// <param name="Format">How <paramref name="Data"/> is laid out, so a reader of the bytes knows what it holds: for example
/// <c>avcC</c>, <c>hvcC</c>, <c>av1C</c>, <c>asc</c>, <c>dOps</c>, <c>CodecPrivate</c>. Lowercase or as the container spells it;
/// null when empty or unspecified.</param>
public readonly record struct CodecConfiguration(ReadOnlyMemory<byte> Data, string? Format = null)
{
    /// <summary>True when there are no bytes.</summary>
    public bool IsEmpty => Data.IsEmpty;
}

/// <summary>Audio parameters as the container declares them. Zero means the container does not say.</summary>
/// <param name="SampleRate">Samples per second per channel, in Hz.</param>
/// <param name="Channels">Channel count.</param>
/// <param name="BitsPerSample">Bits per sample for PCM and lossless codecs.</param>
public readonly record struct AudioTrackInfo(int SampleRate, int Channels, int BitsPerSample = 0);

/// <summary>Video parameters as the container declares them. Zero means the container does not say.</summary>
/// <param name="Width">Coded width in pixels (before the pixel aspect ratio and rotation are applied).</param>
/// <param name="Height">Coded height in pixels.</param>
/// <param name="RotationDegrees">Clockwise rotation to apply for display: 0, 90, 180 or 270.</param>
/// <param name="PixelAspectNumerator">Pixel aspect ratio numerator (1 for square pixels).</param>
/// <param name="PixelAspectDenominator">Pixel aspect ratio denominator (1 for square pixels).</param>
/// <param name="FrameRateNumerator">Nominal frame rate numerator, 0 if unknown or variable.</param>
/// <param name="FrameRateDenominator">Nominal frame rate denominator, 0 if unknown or variable.</param>
public readonly record struct VideoTrackInfo(
    int Width,
    int Height,
    int RotationDegrees = 0,
    int PixelAspectNumerator = 1,
    int PixelAspectDenominator = 1,
    int FrameRateNumerator = 0,
    int FrameRateDenominator = 0)
{
    /// <summary>
    /// The colour description the container states (the Matroska <c>Colour</c> element or the MP4 <c>colr</c> box), or null. <see cref="MediaTrack.DescribeCodec"/>
    /// reports it when the codec's own configuration signals none.
    /// </summary>
    public Codecs.ColorInfo? Color { get; init; }
}

/// <summary>
/// One segment of an edit list: a stretch of the track's media placed on the presentation timeline.
/// </summary>
/// <param name="MediaStart">Where in the track's media the segment starts, or <see cref="MediaTime.Unknown"/> for an empty edit
/// (a gap; ISO/IEC 14496-12 §8.6.6 marks it with a media_time of -1).</param>
/// <param name="Duration">How long the segment lasts on the presentation timeline.</param>
public readonly record struct EditSegment(MediaTime MediaStart, MediaTime Duration)
{
    /// <summary>True when the segment is a gap with no media.</summary>
    public bool IsEmpty => !MediaStart.IsKnown;
}

/// <summary>
/// How a track's raw media timeline maps onto what a player should present: decoder delay to drop at the start, padding to drop at
/// the end, and where the first presented sample lands. All times are zero when the container says nothing.
/// </summary>
/// <param name="Priming">Media time at the start of the decoded output to discard: encoder delay or pre-skip, from an edit list's
/// first media_time, a Matroska CodecDelay or an Opus pre-skip.</param>
/// <param name="EndPadding">Media time at the end of the decoded output to discard, from a Matroska DiscardPadding or an edit
/// list that stops short of the media's end.</param>
/// <param name="StartTime">Where the first presented sample sits on the file's timeline: positive when an initial empty edit or a
/// start offset delays the track.</param>
/// <param name="Edits">The edit list as stored, for readers that need the full mapping; null when the container has none.</param>
public readonly record struct TrackEditInfo(
    MediaTime Priming = default,
    MediaTime EndPadding = default,
    MediaTime StartTime = default,
    IReadOnlyList<EditSegment>? Edits = null)
{
    /// <summary>
    /// True when the container's packet times already have <see cref="Priming"/> taken off: the first packet then sits at minus the priming,
    /// as an Ogg Opus granule position minus the pre-skip does (RFC 7845 §4.4). <see cref="MediaTrack.PresentationTime(MediaTime, MediaRounding)"/>
    /// then does not subtract it a second time. False (the default) for containers whose packet times start at the raw media time.
    /// </summary>
    public bool PacketTimesIncludePriming { get; init; }
}

/// <summary>
/// One track (stream) of a container as the neutral model sees it: immutable, built by the format reader when the file is opened.
/// </summary>
public sealed record MediaTrack
{
    /// <summary>Position of the track in the container's own order; the value <see cref="PacketInfo.TrackIndex"/> refers to.</summary>
    public required int Index { get; init; }

    /// <summary>The container's identifier for the track: an ISO track_ID, a Matroska TrackNumber, a transport-stream PID, an AVI stream number. Not necessarily unique across containers.</summary>
    public long Id { get; init; }

    /// <summary>What the track carries.</summary>
    public required TrackKind Kind { get; init; }

    /// <summary>The compression format, or <see cref="CodecId.Unknown"/>.</summary>
    public CodecId Codec { get; init; }

    /// <summary>The container's own name for the codec, for diagnostics and round-tripping: a sample-entry FourCC such as <c>avc1</c>, a Matroska CodecID such as <c>V_MPEG4/ISO/AVC</c>.</summary>
    public string? CodecTag { get; init; }

    /// <summary>The codec setup bytes the container stores.</summary>
    public CodecConfiguration Configuration { get; init; }

    /// <summary>Ticks per second of the track's own clock (the media timescale in ISO, 10^9 / TimestampScale in Matroska). Packet times of this track are expressed in it.</summary>
    public required long Timescale { get; init; }

    /// <summary>Track duration in presentation time, or <see cref="MediaTime.Unknown"/>.</summary>
    public MediaTime Duration { get; init; } = MediaTime.Unknown;

    /// <summary>
    /// The length of the track's media as stored, before edit lists and gapless trimming: what <see cref="Edit"/> is applied to. The same as
    /// <see cref="Duration"/> except where the reader applies them to that (ISO base media files that are not fragmented).
    /// </summary>
    public MediaTime MediaDuration
    {
        get => _mediaDuration ?? Duration;
        init => _mediaDuration = value;
    }

    private readonly MediaTime? _mediaDuration;

    // True when Duration is what a gapless tag says is presented.
    internal bool IsGaplessTrimmed { get; init; }

    // What a Matroska Colour element states beyond the codes and range, in words, for a remux report; null when nothing.
    internal string? UncarriedColour { get; init; }

    /// <summary>Priming, end padding and start placement.</summary>
    public TrackEditInfo Edit { get; init; }

    /// <summary>ISO 639-2/T or BCP 47 language code as stored (for example <c>eng</c>, <c>und</c>), or null.</summary>
    public string? Language { get; init; }

    /// <summary>The track's title or handler name, or null.</summary>
    public string? Name { get; init; }

    /// <summary>Playback hints.</summary>
    public TrackDisposition Disposition { get; init; }

    /// <summary>Audio parameters; null for other kinds or when the container gives none.</summary>
    public AudioTrackInfo? Audio { get; init; }

    /// <summary>Video parameters; null for other kinds or when the container gives none.</summary>
    public VideoTrackInfo? Video { get; init; }

    /// <summary>Coded width in pixels, before pixel aspect ratio and rotation: <see cref="Video"/>'s <c>Width</c>. Null when the track has no video info. 0 when the container does not say.</summary>
    public int? Width => Video?.Width;

    /// <summary>Coded height in pixels: <see cref="Video"/>'s <c>Height</c>. Null when the track has no video info. 0 when the container does not say.</summary>
    public int? Height => Video?.Height;

    /// <summary>Clockwise rotation to apply for display (0, 90, 180 or 270): <see cref="Video"/>'s <c>RotationDegrees</c>. Null when the track has no video info.</summary>
    public int? RotationDegrees => Video?.RotationDegrees;

    /// <summary>
    /// Nominal frame rate in frames per second, a display value (use <see cref="Video"/>'s numerator and denominator for exact arithmetic). Null when the track has
    /// no video info or the container gives no rate (zero or variable).
    /// </summary>
    public double? FrameRate => Video is { FrameRateNumerator: > 0, FrameRateDenominator: > 0 } v ? (double)v.FrameRateNumerator / v.FrameRateDenominator : null;

    /// <summary>Samples per second per channel, in Hz: <see cref="Audio"/>'s <c>SampleRate</c>. Null when the track has no audio info. 0 when the container does not say.</summary>
    public int? SampleRate => Audio?.SampleRate;

    /// <summary>Channel count: <see cref="Audio"/>'s <c>Channels</c>. Null when the track has no audio info. 0 when the container does not say.</summary>
    public int? Channels => Audio?.Channels;

    /// <summary>
    /// Average bit rate in bits per second, or 0 when it is not known. Most readers report what the container declares. For a progressive ISO file (MP4, MOV, 3GP)
    /// it is the sizes of all the track's samples times 8, divided by the track's media duration, rounded down (the figure ffprobe prints as <c>bit_rate</c>),
    /// worked out from the sample size table the first time it is read (the table is read then, not when the file is opened);
    /// the average the sample entry declares (<c>esds</c> or <c>btrt</c>) is used when the table or the duration is missing.
    /// </summary>
    public long BitRate
    {
        get
        {
            if (_bitRateSource is { } source)
            {
                _bitRateSource = null;
                long computed = source();
                if (computed > 0)
                {
                    _bitRate = computed;
                }
            }

            return _bitRate;
        }
        init
        {
            _bitRate = value;
            _bitRateSource = null;
        }
    }

    private long _bitRate;
    private Func<long>? _bitRateSource;

    /// <summary>Works the bit rate out on first use; a result of 0 or less keeps the value set through <see cref="BitRate"/>.</summary>
    internal Func<long>? BitRateSource
    {
        init => _bitRateSource = value;
    }

    /// <summary>
    /// What the container's reader learned about the codec from parameter sets inside the stream itself, for formats that carry no
    /// configuration record (an H.264 track in MPEG-TS or AVI has its SPS and PPS in the first access unit and no <c>avcC</c>). Null when
    /// the reader did not look, or <see cref="Configuration"/> already describes the codec. <see cref="DescribeCodec"/> falls back to it.
    /// </summary>
    public CodecParameters? StreamParameters { get; init; }

    /// <summary>
    /// Describes the track's codec from its configuration (see <see cref="CodecParameterReader.TryDescribe(CodecId, CodecConfiguration, out CodecParameters?)"/>)
    /// and, for AAC, adds what only the container's declared rate can show: when the configuration shows no SBR and the container declares
    /// twice its rate, <see cref="CodecParameters.ContainerDeclaresDoubleRate"/> is set and <see cref="CodecParameters.SampleRate"/> is the declared
    /// rate. That is a hint only: the container may declare a rate the stream does not use.
    /// </summary>
    /// <returns>The description, or null when the codec has no configuration form here or the bytes do not parse. Never throws.</returns>
    public CodecParameters? DescribeCodec()
    {
        if (!CodecParameterReader.TryDescribe(Codec, Configuration, out CodecParameters? p) || p is null)
        {
            p = StreamParameters;
        }

        if (Video?.Color is { } color && p?.Color.IsSignalled != true)
        {
            p = (p ?? new CodecParameters { Codec = Codec }) with { Color = color with { FullRange = color.FullRange || p?.Color.FullRange == true } };
        }

        if (p is null)
        {
            return null;
        }

        if (Codec == CodecId.Aac && !p.SbrPresent && p.CoreSampleRate > 0 && Audio is { } a && a.SampleRate == 2 * p.CoreSampleRate)
        {
            return p with { ContainerDeclaresDoubleRate = true, SbrSignalling = SbrSignalling.ContainerRate, SampleRate = a.SampleRate };
        }

        return p;
    }

    /// <summary>
    /// The track's <c>codecs</c> parameter in the form of RFC 6381, as used in MIME types, HLS and DASH manifests and <c>MediaSource.isTypeSupported</c>:
    /// <see cref="CodecParameters.Rfc6381"/> when the configuration yields one, else a fixed string for codecs that have one without a configuration.
    /// </summary>
    /// <remarks>
    /// Without a configuration: VP8 is <c>vp8</c> and VP9 <c>vp9</c> (such a track has no configuration record to build the <c>vp08.PP.LL.DD</c> or <c>vp09.PP.LL.DD</c> form from), and the
    /// ISO timed-text sample entries are named by their sample entry code, as RFC 6381 §3.3 says for the ISO base media file format family:
    /// <c>tx3g</c> (3GPP timed text), <c>wvtt</c> (WebVTT) and <c>stpp</c> (XML subtitles; the TTML profile suffix such as <c>.ttml.im1t</c> is not derived, because
    /// this library does not read the sample entry's namespace and schema strings). QuickTime <c>text</c>, Matroska text codecs (SRT, SSA/ASS, WebVTT,
    /// USF) and bitmap subtitles (PGS) have no registered string, so the result is null for them; none is invented.
    /// </remarks>
    /// <returns>The string, or null when the codec has none or the configuration does not parse. Never throws.</returns>
    public string? Rfc6381Codec()
    {
        if (DescribeCodec()?.Rfc6381 is { } described)
        {
            // RFC 6381 §3.3 names the sample entry, so a file whose parameter sets travel in the stream (hev1, avc3) says so;
            // browsers treat the two forms differently.
            return (Codec.Name, CodecTag) switch
            {
                ("hevc", "hev1") when described.StartsWith("hvc1.", StringComparison.Ordinal) => string.Concat("hev1", described.AsSpan(4)),
                ("h264", "avc3") when described.StartsWith("avc1.", StringComparison.Ordinal) => string.Concat("avc3", described.AsSpan(4)),
                // A VP9 level of 0 means the level is not known (a frame header carries none); browsers reject vp09.PP.00.DD, and the
                // short name is accepted by all of them.
                ("vp9", _) when described.StartsWith("vp09.", StringComparison.Ordinal) && described.AsSpan(8, 2).SequenceEqual("00") => "vp9",
                _ => described,
            };
        }

        if (Codec == CodecId.Vp8)
        {
            return "vp8";
        }

        if (Codec == CodecId.Vp9)
        {
            // A VP9 track without a configuration record (WebM carries none): the short name the WebM project documents, since the
            // vp09.PP.LL.DD form needs the profile, level and depth a configuration record states.
            return "vp9";
        }

        return (Codec.Name, CodecTag) switch
        {
            ("tx3g", "tx3g") => "tx3g",
            ("webvtt", "wvtt") => "wvtt",
            ("ttml", "stpp") => "stpp",
            _ => null,
        };
    }

    /// <summary>
    /// Where a packet's first sample sits on the presentation timeline once the track's edit information is applied:
    /// <c>Pts - Edit.Priming + Edit.StartTime</c>, in the packet time's own timescale.
    /// </summary>
    /// <remarks>
    /// <para><see cref="TrackEditInfo.Priming"/> is subtracted for every container (unless <see cref="TrackEditInfo.PacketTimesIncludePriming"/> says the packet times already carry it, as in Ogg Opus): an ISO edit list's first <c>media_time</c> (ISO/IEC 14496-12
    /// §8.6.6), a Matroska <c>CodecDelay</c> (RFC 9559, "subtracted from each block timestamp"), an Opus pre-skip, an MP3 encoder delay. So the first
    /// audio packet of an AAC track with 2112 samples of delay lands at minus 2112 samples: the decoder drops that much output, and the first
    /// audible sample is at zero.</para>
    /// <para><see cref="TrackEditInfo.StartTime"/> is added only when the track has an edit list (<see cref="TrackEditInfo.Edits"/> is not null),
    /// where it is the length of the leading empty edits that delay the track. Transport and program streams also fill <c>StartTime</c>, with the
    /// track's first time stamp, but their packet times already carry it, so nothing is added for them.</para>
    /// <para>Only the first non-empty edit is applied; later segments of a multi-segment edit list (cuts, repeats) are not mapped. Read
    /// <see cref="TrackEditInfo.Edits"/> for those. The result is not clamped: a packet that precedes the first presented sample has a
    /// negative time, and carries <see cref="PacketAttributes.Discard"/> when it ends before it.</para>
    /// </remarks>
    /// <param name="pts">A packet's <see cref="PacketInfo.Pts"/> (or any media time of this track).</param>
    /// <param name="rounding">How to round when the priming or start time is not a whole number of <paramref name="pts"/>'s ticks. Default: nearest, ties away from zero.</param>
    /// <returns>The presentation time, or <see cref="MediaTime.Unknown"/> when <paramref name="pts"/> is unknown.</returns>
    /// <exception cref="OverflowException">The result does not fit in 64 bits.</exception>
    public MediaTime PresentationTime(MediaTime pts, MediaRounding rounding = MediaRounding.NearestAwayFromZero)
    {
        if (!pts.IsKnown)
        {
            return MediaTime.Unknown;
        }

        MediaTime t = pts;
        if (Edit.Priming.IsKnown && !Edit.Priming.IsZero && !Edit.PacketTimesIncludePriming)
        {
            t = t.Subtract(Edit.Priming, rounding);
        }

        if (Edit.Edits is not null && Edit.StartTime.IsKnown && !Edit.StartTime.IsZero)
        {
            t = t.Add(Edit.StartTime, rounding);
        }

        return t;
    }

    /// <summary>A packet's presentation time on the track's timeline; see <see cref="PresentationTime(MediaTime, MediaRounding)"/>.</summary>
    /// <param name="packet">The packet, from this track.</param>
    /// <param name="rounding">How to round an inexact result.</param>
    /// <returns>The time of the packet's <see cref="PacketInfo.Pts"/> after priming and start placement.</returns>
    public MediaTime PresentationTime(in PacketInfo packet, MediaRounding rounding = MediaRounding.NearestAwayFromZero) => PresentationTime(packet.Pts, rounding);

    /// <summary>Number of packets (samples, frames) when the container's index says, else -1.</summary>
    public long PacketCount { get; init; } = -1;

    /// <summary>
    /// True when <see cref="Duration"/> is known to cover only part of the track: an ISO file with movie fragments states the duration of the
    /// samples in its movie box, not of those in the fragments after it (ISO/IEC 14496-12 §8.8). It is not an end for the track's samples.
    /// Defaults to false.
    /// </summary>
    public bool DurationIsPartial { get; init; }

    /// <summary>True when the track's samples are encrypted or protected by DRM. Metadata remains readable; packets are delivered as stored.</summary>
    public bool IsProtected { get; init; }
}
