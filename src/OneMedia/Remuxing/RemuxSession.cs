using System.Buffers;
using System.Linq;
using RecursiveAI.OneMedia.Codecs;
using RecursiveAI.OneMedia.Codecs.Aac;
using RecursiveAI.OneMedia.Codecs.H264;
using RecursiveAI.OneMedia.Codecs.Hevc;
using RecursiveAI.OneMedia.IsoBmff;

namespace RecursiveAI.OneMedia.Remuxing;

/// <summary>
/// Writes the packets of an already-open container into a muxer: picks tracks, maps each codec configuration to the form the target stores,
/// repackages payloads where the framing differs (Annex B to length-prefixed, ADTS to raw), carries priming and edit information, and keeps
/// the list of everything that did not carry over. <see cref="Remuxer"/> drives one from a <see cref="MediaFile"/>; callers that filter or
/// retime packets (trim, split, concatenation) drive one themselves.
/// </summary>
/// <remarks>
/// <para>Give every packet of every wanted track to <see cref="WritePacket(in PacketInfo, ReadOnlySpan{byte}, CancellationToken)"/> in the order the output should store them, then call
/// <see cref="Finish"/>. Packets are copied before the call returns. Memory does not depend on the length of the input: the only packets held
/// back are those that arrive before every track's configuration is known, up to <see cref="RemuxOptions.ConfigurationProbeBytes"/>.</para>
/// <para>A session is not thread-safe. Disposing it before <see cref="Finish"/> abandons the output.</para>
/// </remarks>
public sealed class RemuxSession : IDisposable
{
    private enum Repack
    {
        None,
        AnnexB,
        Adts,
    }

    private sealed class TrackState(MediaTrack input)
    {
        /// <summary>Looks for caption data in the packets written, until it finds some.</summary>
        public Codecs.Captions.CaptionExtractor? CaptionProbe { get; set; }

        public bool CaptionsChecked { get; set; }

        public long CaptionProbed { get; set; }

        public MediaTrack Input { get; } = input;

        public bool Wanted { get; set; }

        public bool Dropped { get; set; }

        public int Out { get; set; } = -1;

        public Repack Mode { get; set; }

        /// <summary>False while the configuration still has to be derived from the stream (or the first packet decides the framing).</summary>
        public bool Resolved { get; set; }

        public bool FramingDecided { get; set; }

        public CodecConfiguration Derived { get; set; }

        public NalCodec Nal { get; set; }

        public ArrayBufferWriter<byte>? ParameterSetBytes { get; set; }

        public List<byte[]> KnownSets { get; } = [];

        public MediaTime Shift { get; set; }

        public long Packets { get; set; }

        public bool ReportedAnnexB { get; set; }

        public MediaTime NextPts { get; set; } = MediaTime.Unknown;

        public List<RemuxSession.Pending> Queue { get; } = [];

        public List<long> Sorted { get; } = [];

        public long QueueBytes { get; set; }

        public long TimeScale { get; set; }

        public long Lag { get; set; }

        public bool LagKnown { get; set; }

        public bool ReportedDerivedDts { get; set; }

        // True once the track's packets go through the decode-time derivation (and so are written late).
        public bool Derives { get; set; }

        public bool ReportedRetime { get; set; }

        public bool ReportedLeading { get; set; }
    }

    private readonly struct Held(PacketInfo info, byte[] data)
    {
        public PacketInfo Info { get; } = info;

        public byte[] Data { get; } = data;
    }

    private const int ParameterSetCap = 1 << 16;

    private readonly IReadOnlyList<MediaTrack> _inputTracks;
    private readonly Stream _output;
    private readonly RemuxFormat _format;
    private readonly RemuxOptions _options;
    private readonly List<TrackState> _tracks = [];
    private readonly List<RemuxLoss> _losses = [];
    private readonly List<string> _changes = [];
    private readonly List<string> _carried = [];
    private readonly HashSet<int> _unlisted = [];
    private readonly List<Held> _held = [];
    private long _heldBytes;
    private IMuxer? _muxer;
    private byte[]? _additional;
    private bool _started;
    private bool _finished;
    private byte[] _scratch = new byte[1 << 16];

    /// <summary>
    /// Creates a session. Nothing is written until the first packet or <see cref="Finish"/>.
    /// </summary>
    /// <param name="inputTracks">The tracks of the input, with their own <see cref="MediaTrack.Index"/> values; packets refer to these.</param>
    /// <param name="output">The destination. Seekable for the progressive MP4 layouts without a spool; otherwise any writable stream. Not closed.</param>
    /// <param name="format">The container to write.</param>
    /// <param name="options">Settings; defaults when null.</param>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="UnsupportedMediaException"><paramref name="format"/> has no muxer yet.</exception>
    public RemuxSession(IReadOnlyList<MediaTrack> inputTracks, Stream output, RemuxFormat format, RemuxOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(inputTracks);
        ArgumentNullException.ThrowIfNull(output);
        _inputTracks = inputTracks;
        _output = output;
        _format = format;
        _options = options ?? new RemuxOptions();
        if (_options.Edits is not null)
        {
            foreach (KeyValuePair<int, TrackEdit> e in _options.Edits)
            {
                if (e.Value.RotationDegrees is { } r and not (0 or 90 or 180 or 270))
                {
                    throw new ArgumentOutOfRangeException(nameof(options), $"Rotation must be 0, 90, 180 or 270, not {r}.");
                }
            }
        }

        _muxer = RemuxMuxers.Create(format, output, _options);
        foreach (MediaTrack t in inputTracks)
        {
            TrackState s = new(t);
            _tracks.Add(s);
            Select(s);
        }
    }

    /// <summary>
    /// Per-track ISO settings for the ISO targets: extra sample entry boxes, PCM layout, track id. Asked once per written input track when the output
    /// tracks are declared. <see cref="Remuxer"/> sets it from the input (see <see cref="Remuxer.IsoTrackOptionsFor"/>); callers that drive a session
    /// themselves may set it before the first packet. Ignored by the Matroska targets, which report the entry boxes they cannot write.
    /// </summary>
    internal Func<MediaTrack, IsoTrackOptions?>? IsoOptions { get; set; }

    /// <summary>Whether the packets of each input track are wanted, by input index. Turn the others off in the demuxer to skip reading them.</summary>
    public IReadOnlyList<bool> Wanted
    {
        get
        {
            bool[] w = new bool[_tracks.Count];
            for (int i = 0; i < w.Length; i++)
            {
                w[i] = _tracks[i].Wanted && !_tracks[i].Dropped;
            }

            return w;
        }
    }

    /// <summary>Adds an entry to the loss list (used by callers that know about things the session cannot see, such as tags).</summary>
    /// <param name="loss">The entry.</param>
    public void AddLoss(RemuxLoss loss)
    {
        ArgumentNullException.ThrowIfNull(loss);
        _losses.Add(loss);
    }

    /// <summary>Adds a plain-words entry to the list of changes.</summary>
    /// <param name="change">The sentence.</param>
    public void AddChange(string change)
    {
        ArgumentNullException.ThrowIfNull(change);
        _changes.Add(change);
    }

    private void Select(TrackState s)
    {
        MediaTrack t = s.Input;
        TrackEdit? edit = Edit(t.Index);
        bool wanted = edit is not { Drop: true } && (_options.Select?.Invoke(t) ?? true);
        s.Wanted = wanted;
        if (!wanted)
        {
            _losses.Add(new RemuxLoss(LossKind.Track, LossReason.Deselected, t.Index, Describe(t), "The track was left out on request."));
            return;
        }

        if (_format is RemuxFormat.MpegTs or RemuxFormat.M2ts)
        {
            // The transport stream muxer takes both framings itself (Annex B or length-prefixed NAL units, ADTS or raw AAC), so nothing is repackaged here.
            // Raw AAC with no AudioSpecificConfig cannot be given ADTS headers: the first packet shows which framing the track has.
            bool needsFraming = t.Kind == TrackKind.Audio && t.Codec == CodecId.Aac && t.Configuration.IsEmpty;
            s.Resolved = !needsFraming;
            s.FramingDecided = !needsFraming;
            return;
        }

        if (t.Kind is TrackKind.Video && t.Codec.Name is "h264" or "hevc")
        {
            bool stored = t.Configuration.Format is "avcC" or "hvcC" && !t.Configuration.IsEmpty;
            s.Nal = t.Codec == CodecId.H264 ? NalCodec.H264 : NalCodec.Hevc;
            // AVI written by copy from MP4 keeps the record after the bitmap header and length-prefixed samples.
            if (!stored && t.Configuration.Format == "bitmapinfoheader"
                && Avi.AviTracks.TryGetRecord(t.Codec, t.Configuration.Data.ToArray(), out string recordForm, out ReadOnlyMemory<byte> aviRecord))
            {
                s.Derived = new CodecConfiguration(aviRecord.ToArray(), recordForm);
                stored = true;
            }

            if (stored)
            {
                s.Resolved = true;
                s.FramingDecided = true;
            }
            else
            {
                s.Mode = Repack.AnnexB;
                s.ParameterSetBytes = new ArrayBufferWriter<byte>();
            }

            return;
        }

        if (t.Codec == CodecId.Aac && t.Kind == TrackKind.Audio)
        {
            // Whether the packets carry ADTS headers is known only from the first packet.
            return;
        }

        s.Resolved = true;
        s.FramingDecided = true;
    }

    // The ISO 'alac' box holds a version/flags word and the 24-byte ALACSpecificConfig. CAF and QuickTime movies store the cookie as atoms
    // (frma 'alac', then an 'alac' atom of that same content, then a terminator), and bare 24-byte configs also occur.
    private static byte[]? AlacBoxPayload(ReadOnlySpan<byte> cookie)
    {
        if (cookie.Length == 24)
        {
            byte[] r = new byte[28];
            cookie.CopyTo(r.AsSpan(4));
            return r;
        }

        int at = 0;
        while (at + 8 <= cookie.Length)
        {
            long size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(cookie[at..]);
            if (size < 8 || at + size > cookie.Length)
            {
                break;
            }

            if (cookie.Slice(at + 4, 4).SequenceEqual("alac"u8) && size == 36)
            {
                return cookie.Slice(at + 8, 28).ToArray();
            }

            at += (int)size;
        }

        return null;
    }

    private TrackEdit? Edit(int index) => _options.Edits is { } e && e.TryGetValue(index, out TrackEdit? edit) ? edit : null;

    // Muxers number tracks by the order they were added (output index) in their messages ("Track 2: ..."). A loss names the input track, so the
    // muxer's prefix is replaced by the input index the caller knows.
    private static string InputTrackMessage(string message, int inputIndex)
    {
        int colon = message.IndexOf(':', StringComparison.Ordinal);
        string rest = colon > 0 && message.StartsWith("Track ", StringComparison.Ordinal) && int.TryParse(message.AsSpan(6, colon - 6), out _) ? message[(colon + 1)..].TrimStart() : message;
        return $"Input track {inputIndex}: {rest}";
    }

    private static string Describe(MediaTrack t) => t.CodecTag is { Length: > 0 } tag ? $"{t.Kind} {t.Codec.Name} [{tag}]" : $"{t.Kind} {t.Codec.Name}";

    /// <summary>
    /// Writes one packet together with a BlockAdditional (BlockAddID 1), which Matroska output stores in a BlockGroup (WebVTT cue settings and identifiers
    /// travel this way) and ISO output does not write. The other rules are those of <see cref="WritePacket(in PacketInfo, ReadOnlySpan{byte}, CancellationToken)"/>.
    /// </summary>
    /// <param name="info">The packet; <see cref="PacketInfo.TrackIndex"/> is the <b>input</b> track index.</param>
    /// <param name="data">The payload. Copied before the call returns.</param>
    /// <param name="additional">The BlockAdditional bytes; empty for none. Copied.</param>
    /// <param name="cancellationToken">Checked before the packet is accepted.</param>
    /// <exception cref="InvalidOperationException">As for the overload without additions.</exception>
    /// <exception cref="MuxRefusedException">As for the overload without additions.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public void WritePacket(in PacketInfo info, ReadOnlySpan<byte> data, ReadOnlySpan<byte> additional, CancellationToken cancellationToken = default)
    {
        if (additional.IsEmpty)
        {
            WritePacket(in info, data, cancellationToken);
            return;
        }

        _additional = additional.ToArray();
        try
        {
            WritePacket(in info, data, cancellationToken);
        }
        finally
        {
            _additional = null;
        }
    }

    /// <summary>Writes one packet.</summary>
    /// <param name="info">The packet; <see cref="PacketInfo.TrackIndex"/> is the <b>input</b> track index.</param>
    /// <param name="data">The payload as the reader delivered it. Copied before the call returns.</param>
    /// <param name="cancellationToken">Checked before the packet is accepted.</param>
    /// <exception cref="InvalidOperationException">After <see cref="Finish"/>, or a negative track index. Packets of a track number past the list are skipped and reported once.</exception>
    /// <exception cref="MuxRefusedException">The muxer refused the packet (<see cref="MuxRefusalReason.NonMonotonicDts"/>, a missing time).</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public void WritePacket(in PacketInfo info, ReadOnlySpan<byte> data, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_finished)
        {
            throw new InvalidOperationException("The session is finished.");
        }

        if (info.TrackIndex < 0)
        {
            throw new InvalidOperationException($"Packet for track {info.TrackIndex}, which is not an input track.");
        }

        if (info.TrackIndex >= _tracks.Count)
        {
            // A reader met a stream after it had listed its tracks (a logical stream that begins late in an Ogg file, say): nothing declares it,
            // so its packets cannot be written. Say so once.
            if (_unlisted.Add(info.TrackIndex))
            {
                _losses.Add(new RemuxLoss(LossKind.Track, LossReason.NotInspected, info.TrackIndex, $"stream {info.TrackIndex}", "The input has packets of a stream that its track list does not declare; they were skipped."));
            }

            return;
        }

        TrackState s = _tracks[info.TrackIndex];
        if (!s.Wanted || s.Dropped)
        {
            return;
        }

        if (!_started)
        {
            Hold(s, info, data);
            if (AllResolved() || _heldBytes > _options.ConfigurationProbeBytes)
            {
                Start(cancellationToken);
            }

            return;
        }

        Emit(s, info, data, cancellationToken);
    }

    private void Hold(TrackState s, in PacketInfo info, ReadOnlySpan<byte> data)
    {
        _held.Add(new Held(info, data.ToArray()));
        _heldBytes += data.Length;
        if (!s.Resolved)
        {
            Probe(s, data);
        }
    }

    private bool _wantedChanged;

    /// <summary>True once after the set of wanted tracks changed because a track could not be written; the caller can then stop reading it.</summary>
    internal bool TakeWantedChange()
    {
        bool changed = _wantedChanged;
        _wantedChanged = false;
        return changed;
    }

    private bool AllResolved()
    {
        foreach (TrackState s in _tracks)
        {
            if (s.Wanted && !s.Dropped && !s.Resolved)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Looks at a packet of a track whose configuration or framing is not yet known.</summary>
    private void Probe(TrackState s, ReadOnlySpan<byte> data)
    {
        if (s.Mode == Repack.AnnexB)
        {
            ProbeAnnexB(s, data);
            return;
        }

        // AAC: the first packet decides the framing.
        if (!s.FramingDecided)
        {
            s.FramingDecided = true;
            bool adts = AdtsHeader.TryParse(data, out AdtsHeader h) && h.FrameLength <= data.Length;
            if (_format is RemuxFormat.MpegTs or RemuxFormat.M2ts)
            {
                s.Resolved = true;
                if (!adts)
                {
                    s.Wanted = false;
                    _losses.Add(new RemuxLoss(LossKind.Track, LossReason.MissingConfiguration, s.Input.Index, Describe(s.Input), "The AAC packets are raw access units and the track has no AudioSpecificConfig, so ADTS headers cannot be written."));
                }

                return;
            }

            s.Mode = adts ? Repack.Adts : Repack.None;
            if (adts && s.Input.Configuration.IsEmpty)
            {
                ArrayBufferWriter<byte> w = new();
                if (AdtsRepackager.TryCreateConfig(data, w))
                {
                    s.Derived = new CodecConfiguration(w.WrittenMemory.ToArray(), "asc");
                    _changes.Add($"Input track {s.Input.Index}: the AudioSpecificConfig was derived from the first ADTS header.");
                }
            }

            if (adts)
            {
                _changes.Add($"Input track {s.Input.Index}: ADTS headers were removed from the AAC packets; the configuration is stored once.");
            }

            s.Resolved = true;
        }
    }

    private void ProbeAnnexB(TrackState s, ReadOnlySpan<byte> data)
    {
        ArrayBufferWriter<byte> ps = s.ParameterSetBytes!;
        bool added = false;
        AnnexBReader r = new(data);
        while (r.TryRead(out ReadOnlySpan<byte> nal, out _, out _))
        {
            if (nal.Length == 0)
            {
                continue;
            }

            int type = NalUnit.GetType(s.Nal, nal);
            if (!NalUnit.IsParameterSet(s.Nal, type) || ps.WrittenCount + 4 + nal.Length > ParameterSetCap)
            {
                continue;
            }

            ReadOnlySpan<byte> start = [0, 0, 0, 1];
            start.CopyTo(ps.GetSpan(4));
            ps.Advance(4);
            nal.CopyTo(ps.GetSpan(nal.Length));
            ps.Advance(nal.Length);
            added = true;
        }

        if (!added)
        {
            return;
        }

        ArrayBufferWriter<byte> record = new();
        if (s.Nal == NalCodec.H264)
        {
            if (AvcDecoderConfigurationRecord.TryCreateFromAnnexB(ps.WrittenMemory, out AvcDecoderConfigurationRecord? avc) && avc is { PictureParameterSets.Count: > 0 })
            {
                avc.Write(record);
                foreach (ReadOnlyMemory<byte> u in avc.SequenceParameterSets.Concat(avc.PictureParameterSets).Concat(avc.SequenceParameterSetExtensions))
                {
                    s.KnownSets.Add(u.ToArray());
                }

                s.Derived = new CodecConfiguration(record.WrittenMemory.ToArray(), "avcC");
            }
        }
        else if (HevcDecoderConfigurationRecord.TryCreateFromAnnexB(ps.WrittenMemory, out HevcDecoderConfigurationRecord? hevc) && hevc is not null
            && hevc.Arrays.Any(a => a.NalUnitType == HevcNalType.Pps))
        {
            hevc.Write(record);
            foreach (HevcNalArray a in hevc.Arrays)
            {
                if (a.NalUnitType is HevcNalType.Vps or HevcNalType.Sps or HevcNalType.Pps)
                {
                    foreach (ReadOnlyMemory<byte> u in a.Units)
                    {
                        s.KnownSets.Add(u.ToArray());
                    }
                }
            }

            s.Derived = new CodecConfiguration(record.WrittenMemory.ToArray(), "hvcC");
        }

        if (!s.Derived.IsEmpty)
        {
            s.Resolved = true;
            _changes.Add($"Input track {s.Input.Index}: the {(s.Nal == NalCodec.H264 ? "avcC" : "hvcC")} record was built from the parameter sets in the stream, and NAL units were re-framed from Annex B to 4-byte lengths; parameter sets equal to the record's were moved out of the samples.");
        }
    }

    private void Start(CancellationToken cancellationToken)
    {
        _started = true;
        _wantedChanged = true;
        IMuxer muxer = _muxer!;
        foreach (TrackState s in _tracks)
        {
            if (!s.Wanted)
            {
                continue;
            }

            if (!s.Resolved)
            {
                s.Dropped = true;
                _losses.Add(new RemuxLoss(LossKind.Track, LossReason.MissingConfiguration, s.Input.Index, Describe(s.Input),
                    s.Mode == Repack.AnnexB
                        ? "The stream has no parameter sets within the first packets, so the sample entry cannot be built."
                        : "No packet arrived to show how the track is framed."));
                if (!_options.AllowDrop)
                {
                    throw new MuxRefusedException(MuxRefusalReason.MissingConfiguration, $"Input track {s.Input.Index}: no codec configuration could be derived.", s.Input.Index, s.Input.Codec);
                }

                continue;
            }

            MediaTrack declared = Declare(s);
            try
            {
                if (muxer is IsoMuxer iso)
                {
                    s.Out = iso.AddTrack(declared, IsoOptions?.Invoke(s.Input));
                }
                else if (muxer is RecursiveAI.OneMedia.Riff.WavMuxer wav)
                {
                    // The PCM layout the reader knows (AIFF and CAF byte order, FLV tags) comes through the same hook as for the ISO targets.
                    s.Out = wav.AddTrack(declared, new RecursiveAI.OneMedia.Riff.WavTrackOptions { Pcm = IsoOptions?.Invoke(s.Input)?.Pcm });
                }
                else
                {
                    s.Out = muxer.AddTrack(declared);
                    ReportUnwrittenEntryBoxes(s, declared);
                }

                ReportLostColour(s, declared);
            }
            catch (MuxRefusedException e) when (_options.AllowDrop)
            {
                s.Dropped = true;
                bool cmafFull = _format == RemuxFormat.Cmaf && _tracks.Exists(x => x.Out >= 0);
                _losses.Add(new RemuxLoss(LossKind.Track, cmafFull ? LossReason.TargetLimit : ReasonOf(e.Reason, s.Input), s.Input.Index, Describe(s.Input), InputTrackMessage(e.Message, s.Input.Index)));
            }
        }

        if (!_tracks.Exists(t => t.Out >= 0))
        {
            return;
        }

        foreach (Held h in _held)
        {
            TrackState s = _tracks[h.Info.TrackIndex];
            if (!s.Dropped)
            {
                Emit(s, h.Info, h.Data, cancellationToken);
            }
        }

        _held.Clear();
        _heldBytes = 0;
    }

    // The Matroska muxer writes no field-order, clean-aperture or HDR box of an ISO sample entry; the ISO path carries them. Of "colr" it
    // writes the codes and range, as the Colour element (not in WebM).
    private void ReportUnwrittenEntryBoxes(TrackState s, MediaTrack declared)
    {
        if (IsoOptions?.Invoke(s.Input)?.SampleEntryBoxes is not { Count: > 0 } all)
        {
            return;
        }

        ColorInfo? written = _format == RemuxFormat.Matroska && declared.DescribeCodec() is { Color: { IsSignalled: true } color } ? color : null;
        List<ReadOnlyMemory<byte>> boxes = all.Where(b => !IsWrittenColour(b.Span, written)).ToList();
        if (boxes.Count > 0)
        {
            string types = string.Join(' ', boxes.Select(b => System.Text.Encoding.ASCII.GetString(b.Span.Slice(4, 4))));
            _losses.Add(new RemuxLoss(LossKind.CodecField, LossReason.NotRepresentable, s.Input.Index, types, "The muxer does not write these sample entry boxes (field order, clean aperture, HDR metadata, or colour it cannot state: an ICC profile, codes other than the ones written)."));
        }
    }

    // True when the box is a "colr" whose codes are in the Colour element written, or that states none.
    private static bool IsWrittenColour(ReadOnlySpan<byte> box, ColorInfo? written) =>
        box.Length >= 8 && box.Slice(4, 4).SequenceEqual("colr"u8) && IsoBmffEngine.TryReadColour(box[8..], out ColorInfo? stated) && (stated is null || stated == written);

    // What the source container says of the colour and the output does not get.
    private void ReportLostColour(TrackState s, MediaTrack declared)
    {
        if (declared.Video is not { } video)
        {
            return;
        }

        if (s.Input.UncarriedColour is { } rest)
        {
            _losses.Add(new RemuxLoss(LossKind.CodecField, LossReason.NotWritten, s.Input.Index, "colour-metadata", $"The Colour element's {rest} is not written."));
        }

        // WebM has its own entry for the whole element, and the ISO muxer copies a "colr" box it is given.
        bool iso = _format is not (RemuxFormat.Matroska or RemuxFormat.WebM or RemuxFormat.MpegTs or RemuxFormat.M2ts);
        if (video.Color is not { } color || _format == RemuxFormat.WebM
            || (iso && IsoOptions?.Invoke(s.Input)?.SampleEntryBoxes?.Any(b => b.Length >= 8 && b.Span.Slice(4, 4).SequenceEqual("colr"u8)) == true))
        {
            return;
        }

        // Matroska writes what the track is described by; elsewhere only what the bitstream or configuration signals arrives.
        MediaTrack arrives = _format == RemuxFormat.Matroska ? declared : declared with { Video = video with { Color = null } };
        ColorInfo? output = arrives.DescribeCodec()?.Color;
        if (output is not { IsSignalled: true } o || o.Primaries != color.Primaries || o.Transfer != color.Transfer || o.Matrix != color.Matrix || (color.FullRange && !o.FullRange))
        {
            _losses.Add(new RemuxLoss(LossKind.CodecField, LossReason.NotWritten, s.Input.Index, "colour", "The colour codes and range the container states are not written, and the bitstream does not signal the same."));
        }
    }

    private static LossReason ReasonOf(MuxRefusalReason reason, MediaTrack t) => reason switch
    {
        MuxRefusalReason.UnsupportedCodec => t.IsProtected ? LossReason.Protected : LossReason.UnsupportedCodec,
        MuxRefusalReason.MissingConfiguration => LossReason.MissingConfiguration,
        MuxRefusalReason.InvalidConfiguration => LossReason.InvalidConfiguration,
        MuxRefusalReason.LimitExceeded => LossReason.TargetLimit,
        _ => LossReason.NotRepresentable,
    };

    private MediaTrack Declare(TrackState s)
    {
        MediaTrack t = s.Input;
        TrackEdit? edit = Edit(t.Index);
        CodecConfiguration config = s.Derived.IsEmpty ? t.Configuration : s.Derived;
        if (t.Codec == CodecId.Alac && s.Derived.IsEmpty && AlacBoxPayload(config.Data.Span) is { } alac && !alac.AsSpan().SequenceEqual(config.Data.Span))
        {
            config = new CodecConfiguration(alac, "alac");
            _changes.Add($"Input track {t.Index}: the ALAC magic cookie was unwrapped to the configuration the ISO 'alac' box holds.");
        }

        MediaTrack declared = t with { Configuration = config };
        if (edit?.Language is { } lang)
        {
            declared = declared with { Language = lang };
        }

        if (edit?.Name is { } name)
        {
            declared = declared with { Name = name };
        }

        if (edit?.Disposition is { } disposition)
        {
            declared = declared with { Disposition = disposition };
        }

        if (edit?.RotationDegrees is { } rotation && declared.Video is { } v)
        {
            declared = declared with { Video = v with { RotationDegrees = rotation } };
        }

        // Packet times that already have the priming taken off start at minus the priming (Ogg Opus). Muxers expect raw media times, with
        // the priming in the edit information, so every time moves forward by it.
        bool transportStream = _format is RemuxFormat.MpegTs or RemuxFormat.M2ts;
        if (t.Edit.PacketTimesIncludePriming && t.Edit.Priming.IsKnown && !t.Edit.Priming.IsZero && !transportStream)
        {
            s.Shift = t.Edit.Priming;
            declared = declared with { Edit = t.Edit with { PacketTimesIncludePriming = false } };
            _changes.Add($"Input track {t.Index}: packet times were moved forward by the priming ({t.Edit.Priming.Ticks}/{t.Edit.Priming.Timescale} s) so the first packet starts at zero; the priming is kept in the edit information.");
        }

        if (_format is RemuxFormat.Mp4 or RemuxFormat.M4a or RemuxFormat.M4v or RemuxFormat.Mov or RemuxFormat.ThreeGp or RemuxFormat.ThreeG2 or RemuxFormat.FragmentedMp4 or RemuxFormat.Cmaf)
        {
            TrackDisposition kept = declared.Disposition & (TrackDisposition.Disabled | TrackDisposition.Default);
            TrackDisposition lost = declared.Disposition & ~kept;
            if (lost != TrackDisposition.None)
            {
                _losses.Add(new RemuxLoss(LossKind.Disposition, LossReason.NotRepresentable, t.Index, lost.ToString(), "MP4 and QuickTime have no field for these disposition flags."));
            }
        }

        if (_format is RemuxFormat.MpegTs or RemuxFormat.M2ts)
        {
            if (declared.Video is { RotationDegrees: not 0 } turn)
            {
                _losses.Add(new RemuxLoss(LossKind.CodecField, LossReason.NotRepresentable, t.Index, "rotation", $"A transport stream has no display rotation field; the {turn.RotationDegrees} degree rotation is not carried."));
            }

            // The framing of the payload differs by design: a transport stream carries Annex B video and ADTS audio (ISO/IEC 14496-15, 14496-3).
            if (!t.Configuration.IsEmpty && t.Configuration.Format is "avcC" or "hvcC" or "vvcC")
            {
                _changes.Add($"Input track {t.Index}: packet bytes differ from the input by design: length prefixes became Annex B start codes, and the parameter sets from the {t.Configuration.Format} record are written in-band before keyframes that lack them (plus an access unit delimiter in front of each access unit, unless switched off).");
            }
            else if (t.Codec == CodecId.Aac && !t.Configuration.IsEmpty)
            {
                _changes.Add($"Input track {t.Index}: packet bytes differ from the input by design: an ADTS header was added in front of each AAC access unit.");
            }

            // A transport stream has no edit list: the start of the first edit (and the priming) moves the packet times instead, so the track
            // starts at presentation time zero as a player of the source would show it. Priming packets keep a time before zero.
            if (!t.Edit.PacketTimesIncludePriming)
            {
                MediaTime moved = t.PresentationTime(new MediaTime(0, t.Timescale)); // in the track timescale, so nothing rounds away
                if (moved.IsKnown && !moved.IsZero)
                {
                    s.Shift = moved;
                    _changes.Add($"Input track {t.Index}: times were moved by {moved.Ticks}/{moved.Timescale} s, the start of its first edit and its priming, because a transport stream has no edit list.");
                }
            }

            if (declared.Edit.Edits is { Count: > 1 } || declared.Edit.EndPadding is { IsKnown: true, IsZero: false })
            {
                _losses.Add(new RemuxLoss(LossKind.Timing, LossReason.NotRepresentable, t.Index, "edits", "A transport stream has no edit list: only the start of the first edit is applied; later edits, gaps and the end padding are not."));
            }

            if (declared.Disposition != TrackDisposition.None)
            {
                _losses.Add(new RemuxLoss(LossKind.Disposition, LossReason.NotRepresentable, t.Index, declared.Disposition.ToString(), "A transport stream has no field for track dispositions."));
            }
        }

        if (_format is RemuxFormat.Matroska or RemuxFormat.WebM)
        {
            if (declared.Video is { RotationDegrees: not 0 } rot)
            {
                _losses.Add(new RemuxLoss(LossKind.CodecField, LossReason.NotWritten, t.Index, "rotation", $"The Matroska muxer does not write the display rotation of {rot.RotationDegrees} degrees."));
            }

            if (t.Codec == CodecId.Aac && ((declared.Edit.Priming.IsKnown && !declared.Edit.Priming.IsZero) || declared.Edit.Edits is { Count: > 0 }))
            {
                _losses.Add(new RemuxLoss(LossKind.Timing, LossReason.NotWritten, t.Index, "aac-priming", "AAC priming and edit lists are not written to Matroska; players that do not drop the encoder delay start the track late."));
            }

            if (_format == RemuxFormat.WebM && t.Kind == TrackKind.Video)
            {
                _losses.Add(new RemuxLoss(LossKind.CodecField, LossReason.NotWritten, t.Index, "colour", "WebM output omits the Colour element and the SegmentUID (the validator used for the writer rejects them there)."));
            }

            _changes.Add($"Input track {t.Index}: BlockAdditions, interlacing and stereo mode are not written to Matroska.");
        }

        return declared;
    }

    // Matroska stores presentation times only, so its video packets arrive without decode times. The muxers need them, and with reordered
    // frames they are not the presentation times. A decode time is taken from the packets' presentation order: the k-th packet in decode
    // order gets the k-th smallest presentation time, moved back by one constant lag so that no packet decodes after it is due. Both are
    // judged over a short window of packets, which is held back; the lag is fixed from the first window.
    private const int ReorderWindow = 24;
    private const long ReorderByteCap = 32L << 20;

    internal sealed class Pending(PacketInfo info, byte[] data, int length)
    {
        public PacketInfo Info { get; } = info;

        public byte[] Data { get; } = data;

        public int Length { get; } = length;
    }

    private void Emit(TrackState s, in PacketInfo info, ReadOnlySpan<byte> data, CancellationToken cancellationToken)
    {
        if (s.Input.Kind != TrackKind.Video || info.Dts.IsKnown || !info.Pts.IsKnown)
        {
            EmitNow(s, info, data, cancellationToken);
            return;
        }

        s.Derives = true;
        byte[] copy = ArrayPool<byte>.Shared.Rent(Math.Max(data.Length, 1));
        data.CopyTo(copy);
        s.Queue.Add(new Pending(info, copy, data.Length));
        s.QueueBytes += data.Length;
        long pts = info.Pts.Ticks;
        if (s.TimeScale == 0)
        {
            s.TimeScale = info.Pts.Timescale;
        }

        if (info.Pts.Timescale != s.TimeScale)
        {
            pts = info.Pts.Rescale(s.TimeScale, MediaRounding.NearestAwayFromZero).Ticks;
        }

        int at = s.Sorted.BinarySearch(pts);
        s.Sorted.Insert(at < 0 ? ~at : at, pts);
        if (!s.LagKnown && (s.Queue.Count >= ReorderWindow || s.QueueBytes > ReorderByteCap))
        {
            FixLag(s);
        }

        while (s.LagKnown && (s.Queue.Count >= ReorderWindow || s.QueueBytes > ReorderByteCap) && s.Queue.Count > 0)
        {
            PopReordered(s, cancellationToken);
        }
    }

    private static void FixLag(TrackState s)
    {
        long lag = 0;
        for (int k = 0; k < s.Queue.Count; k++)
        {
            long pts = s.Queue[k].Info.Pts.Timescale == s.TimeScale ? s.Queue[k].Info.Pts.Ticks : s.Queue[k].Info.Pts.Rescale(s.TimeScale, MediaRounding.NearestAwayFromZero).Ticks;
            lag = Math.Max(lag, s.Sorted[k] - pts);
        }

        s.Lag = lag;
        s.LagKnown = true;
    }

    private void PopReordered(TrackState s, CancellationToken cancellationToken)
    {
        Pending head = s.Queue[0];
        s.Queue.RemoveAt(0);
        long dts = s.Sorted[0] - s.Lag;
        s.Sorted.RemoveAt(0);
        s.QueueBytes -= head.Length;
        if (!s.ReportedDerivedDts)
        {
            s.ReportedDerivedDts = true;
            _changes.Add($"Input track {s.Input.Index}: decode times were derived from the order of the presentation times, because the input stores none; presentation lags decoding by {s.Lag} of {s.TimeScale} s at most.");
        }

        try
        {
            EmitNow(s, head.Info with { Dts = new MediaTime(dts, s.TimeScale) }, head.Data.AsSpan(0, head.Length), cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(head.Data);
        }
    }

    private void DrainReordered(CancellationToken cancellationToken)
    {
        foreach (TrackState s in _tracks)
        {
            if (s.Queue.Count > 0 && !s.LagKnown)
            {
                FixLag(s);
            }

            while (s.Queue.Count > 0)
            {
                PopReordered(s, cancellationToken);
            }
        }
    }

    private void EmitNow(TrackState s, in PacketInfo info, ReadOnlySpan<byte> data, CancellationToken cancellationToken)
    {
        if (_format is RemuxFormat.MpegTs or RemuxFormat.M2ts && s.Packets == 0 && !info.Pts.IsKnown && !info.Dts.IsKnown)
        {
            // A transport stream capture can begin in the middle of a picture or frame that has no time stamp; there is nothing to place it at.
            if (!s.ReportedLeading)
            {
                s.ReportedLeading = true;
                _changes.Add($"Input track {s.Input.Index}: packets at the start with no time stamp were skipped.");
            }

            return;
        }

        ReadOnlySpan<byte> payload = data;
        switch (s.Mode)
        {
            case Repack.AnnexB:
                payload = ConvertAnnexB(s, data);
                break;
            case Repack.Adts:
                if (AdtsRepackager.TryGetRawData(data, out ReadOnlySpan<byte> raw))
                {
                    payload = raw;
                }
                else
                {
                    throw new MediaFormatException($"Input track {s.Input.Index}: a packet does not start with a complete ADTS frame.") { Offset = info.SourceRange.IsNone ? -1 : info.SourceRange.Offset };
                }

                break;
            default:
                break;
        }

        PacketInfo p = info with { TrackIndex = s.Out, Size = payload.Length };
        if (s.Shift.IsKnown && !s.Shift.IsZero)
        {
            if (p.Pts.IsKnown)
            {
                p = p with { Pts = p.Pts.Add(s.Shift, MediaRounding.NearestAwayFromZero) };
            }

            if (p.Dts.IsKnown)
            {
                p = p with { Dts = p.Dts.Add(s.Shift, MediaRounding.NearestAwayFromZero) };
            }
        }

        if (p.Pts.IsKnown && s.Input.Kind == TrackKind.Audio && s.Input.Codec.Name is "opus" or "ac3" or "aac" or "mp3")
        {
            p = RetimeLaced(s, p, data);
        }

        Route(s, p, payload, cancellationToken);
    }

    // A track whose decode times are derived is written about a window late. The other tracks' packets wait for it, so the output keeps the
    // order of the input's interleave (Matroska readers, browsers' MediaSource among them, expect block times that do not jump back across
    // tracks inside a Cluster). The wait is bounded by the same window and by ReorderByteCap.
    private readonly List<(TrackState Track, PacketInfo Info, byte[] Data, int Length)> _waiting = [];
    private long _waitingBytes;

    private void Route(TrackState s, PacketInfo p, ReadOnlySpan<byte> payload, CancellationToken cancellationToken)
    {
        if (s.Derives)
        {
            ReleaseWaiting(p.Pts.IsKnown ? p.Pts : p.Dts, cancellationToken);
            WriteNow(s, p, payload, cancellationToken);
        }
        else if (_tracks.Exists(t => t.Derives))
        {
            byte[] copy = ArrayPool<byte>.Shared.Rent(Math.Max(payload.Length, 1));
            payload.CopyTo(copy);
            _waiting.Add((s, p, copy, payload.Length));
            _waitingBytes += payload.Length;
            if (_waitingBytes > ReorderByteCap)
            {
                ReleaseWaiting(MediaTime.Unknown, cancellationToken);
            }
        }
        else
        {
            WriteNow(s, p, payload, cancellationToken);
        }
    }

    // Writes the waiting packets whose time is not after limit; an unknown limit releases all of them.
    private void ReleaseWaiting(MediaTime limit, CancellationToken cancellationToken)
    {
        int n = 0;
        try
        {
            for (; n < _waiting.Count; n++)
            {
                (TrackState t, PacketInfo info, byte[] data, int length) = _waiting[n];
                MediaTime at = info.Pts.IsKnown ? info.Pts : info.Dts;
                if (limit.IsKnown && at.IsKnown && at > limit)
                {
                    break;
                }

                WriteNow(t, info, data.AsSpan(0, length), cancellationToken);
                _waitingBytes -= length;
                ArrayPool<byte>.Shared.Return(data);
            }
        }
        finally
        {
            _waiting.RemoveRange(0, n);
        }
    }

    private void WriteNow(TrackState s, PacketInfo p, ReadOnlySpan<byte> payload, CancellationToken cancellationToken)
    {
        _options.Observer?.Invoke(p, payload);
        if (_additional is not null && _muxer is RecursiveAI.OneMedia.Matroska.MatroskaMuxer matroska)
        {
            matroska.WritePacket(p, payload, _additional, cancellationToken);
        }
        else
        {
            _muxer!.WritePacket(p, payload, cancellationToken);
        }

        s.Packets++;
        NoteCaptions(s, payload);
    }

    // Embedded captions (ATSC A/53 cc_data in H.264/HEVC SEI or MPEG-2 user data) live in the video samples, which are copied unchanged, so they
    // are carried. The report says so once per track, from the first sample that holds some.
    private void NoteCaptions(TrackState s, ReadOnlySpan<byte> payload)
    {
        if (s.CaptionsChecked || s.Input.Kind != TrackKind.Video)
        {
            return;
        }

        if (s.CaptionProbe is null)
        {
            s.CaptionProbe = s.Mode == Repack.AnnexB
                ? new Codecs.Captions.CaptionExtractor(s.Nal == NalCodec.H264 ? Codecs.Captions.CaptionCarriage.H264Sei : Codecs.Captions.CaptionCarriage.HevcSei, 4)
                : Codecs.Captions.CaptionExtractor.ForTrack(s.Input);
            if (s.CaptionProbe is null)
            {
                s.CaptionsChecked = true;
                return;
            }
        }

        var found = new List<Codecs.Captions.CcTriplet>();
        if (s.CaptionProbe.Extract(payload, found) > 0)
        {
            s.CaptionsChecked = true;
            _carried.Add($"Input track {s.Input.Index}: closed-caption data (ATSC A/53 cc_data: CEA-608/708) in the video samples was carried unchanged; first seen in packet {s.CaptionProbed + 1}.");
        }
        else if (++s.CaptionProbed >= 200_000)
        {
            s.CaptionsChecked = true;
        }
    }

    // Matroska stores one timestamp per block, and a laced block of audio frames without a DefaultDuration leaves its frames with the
    // block's time and no duration. The length of each frame is fixed by the codec (the Opus TOC byte, RFC 6716 §3.1; 1536 samples for
    // AC-3; 1024 for AAC; 1152 or 576 for MPEG audio), so a frame that would start before the previous one ended is placed where it ended.
    private PacketInfo RetimeLaced(TrackState s, PacketInfo p, ReadOnlySpan<byte> data)
    {
        if (!p.Duration.IsKnown && FrameLength(s.Input, data) is { } length)
        {
            p = p with { Duration = length };
            if (s.NextPts.IsKnown && p.Pts < s.NextPts)
            {
                MediaTime at = s.NextPts;
                p = p with { Pts = at, Dts = p.Dts.IsKnown ? at : p.Dts };
                if (!s.ReportedRetime)
                {
                    s.ReportedRetime = true;
                    _changes.Add($"Input track {s.Input.Index}: packets of laced blocks without a duration were spaced by their frame lengths.");
                }
            }
        }

        s.NextPts = p.Duration.IsKnown ? p.Pts.Add(p.Duration, MediaRounding.NearestAwayFromZero) : MediaTime.Unknown;
        return p;
    }

    private static MediaTime? FrameLength(MediaTrack t, ReadOnlySpan<byte> data)
    {
        int rate = t.Audio?.SampleRate ?? 0;
        switch (t.Codec.Name)
        {
            case "opus":
                return Codecs.Opus.OpusToc.TryGetSamples(data, out int samples) ? new MediaTime(samples, 48000) : null;
            case "ac3" when rate > 0 && data.Length > 2 && data[0] == 0x0B && data[1] == 0x77:
                return new MediaTime(1536, rate);
            case "aac" when rate > 0:
                return new MediaTime(1024, rate);
            case "mp3" when rate > 0:
                return new MediaTime(rate >= 32000 ? 1152 : 576, rate);
            default:
                return null;
        }
    }

    /// <summary>Annex B access unit to 4-byte length-prefixed NAL units, leaving out parameter sets that the sample entry already holds.</summary>
    private ReadOnlySpan<byte> ConvertAnnexB(TrackState s, ReadOnlySpan<byte> data)
    {
        // A packet made only of parameter sets keeps them, so that no sample is empty.
        bool anyKept = false;
        AnnexBReader scan = new(data);
        while (!anyKept && scan.TryRead(out ReadOnlySpan<byte> unit, out _, out _))
        {
            anyKept = unit.Length > 0 && !IsKnownSet(s, unit);
        }

        int at = 0;
        AnnexBReader r = new(data);
        while (r.TryRead(out ReadOnlySpan<byte> nal, out _, out _))
        {
            if (nal.Length == 0 || (anyKept && IsKnownSet(s, nal)))
            {
                continue;
            }

            if (at + 4L + nal.Length > _scratch.Length)
            {
                Array.Resize(ref _scratch, (int)Math.Min(Math.Max(_scratch.Length * 2L, at + 4L + nal.Length), int.MaxValue));
            }

            _scratch[at] = (byte)(nal.Length >> 24);
            _scratch[at + 1] = (byte)(nal.Length >> 16);
            _scratch[at + 2] = (byte)(nal.Length >> 8);
            _scratch[at + 3] = (byte)nal.Length;
            nal.CopyTo(_scratch.AsSpan(at + 4));
            at += 4 + nal.Length;
        }

        return _scratch.AsSpan(0, at);
    }

    private static bool IsKnownSet(TrackState s, ReadOnlySpan<byte> nal)
    {
        if (s.KnownSets.Count == 0 || !NalUnit.IsParameterSet(s.Nal, NalUnit.GetType(s.Nal, nal)))
        {
            return false;
        }

        foreach (byte[] k in s.KnownSets)
        {
            if (k.AsSpan().SequenceEqual(nal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Ends the current fragment of a fragmented MP4 or CMAF output now, so the next packet starts a new <c>moof</c>. Meant to be called from the
    /// <see cref="RemuxOptions.Observer"/> (which runs just before a packet is written) or between packets. Does nothing before the output has started,
    /// and for the other containers it only pushes buffered bytes to the destination.
    /// </summary>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <exception cref="InvalidOperationException">After <see cref="Finish"/>.</exception>
    public void EndFragment(CancellationToken cancellationToken = default)
    {
        if (_finished)
        {
            throw new InvalidOperationException("The session is finished.");
        }

        if (_started)
        {
            _muxer!.Flush(cancellationToken);
        }
    }

    /// <summary>
    /// True when the output is a transport stream and starting a new segment right before <paramref name="outputPacket"/> gives a decodable one (the packet is a
    /// keyframe of the stream's synchronisation track; see <see cref="RecursiveAI.OneMedia.MpegTs.MpegTsMuxer.CanStartSegmentAt"/>). False for every other container.
    /// </summary>
    /// <param name="outputPacket">The packet about to be written, as <see cref="RemuxOptions.Observer"/> receives it (its track index is the output track).</param>
    /// <returns>True when a segment may start here.</returns>
    public bool CanStartSegmentAt(in PacketInfo outputPacket) => _muxer is RecursiveAI.OneMedia.MpegTs.MpegTsMuxer ts && ts.CanStartSegmentAt(outputPacket);

    /// <summary>
    /// Ends the current segment of a transport stream output and continues in <paramref name="next"/>, as <see cref="RecursiveAI.OneMedia.MpegTs.MpegTsMuxer.StartSegment"/> does.
    /// Call it from the <see cref="RemuxOptions.Observer"/> or between packets. Does nothing for other containers.
    /// </summary>
    /// <param name="next">The new destination; writable, not closed by the session.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <exception cref="InvalidOperationException">After <see cref="Finish"/>.</exception>
    public void StartSegment(Stream next, CancellationToken cancellationToken = default)
    {
        if (_finished)
        {
            throw new InvalidOperationException("The session is finished.");
        }

        if (_muxer is RecursiveAI.OneMedia.MpegTs.MpegTsMuxer ts)
        {
            ts.StartSegment(next, cancellationToken);
        }
    }

    /// <summary>Completes the output and returns the report.</summary>
    /// <param name="cancellationToken">Cancels the write; the output is then incomplete.</param>
    /// <returns>What was written and what did not carry over.</returns>
    /// <exception cref="MuxRefusedException">Every track was left out, or the muxer could not complete the file.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public RemuxReport Finish(CancellationToken cancellationToken = default)
    {
        if (_finished)
        {
            throw new InvalidOperationException("The session is already finished.");
        }

        if (!_started)
        {
            Start(cancellationToken);
        }

        DrainReordered(cancellationToken);
        ReleaseWaiting(MediaTime.Unknown, cancellationToken);
        _finished = true;
        if (!_tracks.Exists(t => t.Out >= 0))
        {
            string why = _losses.Count > 0 ? " " + string.Join("; ", _losses.Where(l => l.Kind == LossKind.Track).Select(l => $"track {l.InputTrack}: {l.Reason}")) : string.Empty;
            throw new MuxRefusedException(MuxRefusalReason.UnsupportedCodec, "No track of the input can be written to this container." + why);
        }

        MuxReport mux = _muxer!.Finish(cancellationToken);
        List<RemuxTrackReport> tracks = [];
        foreach (TrackState s in _tracks)
        {
            tracks.Add(new RemuxTrackReport(s.Input.Index, s.Out, s.Packets, s.Mode switch { Repack.AnnexB => "annexb-to-length-prefixed", Repack.Adts => "adts-to-raw", _ => "none" }));
        }

        // A video track, or every audio track the input had, that was dropped for any reason but the caller's own choice.
        List<int> lost = [];
        bool anyAudioIn = false, anyAudioOut = false;
        foreach (TrackState s in _tracks)
        {
            if (s.Input.Kind == TrackKind.Audio && s.Wanted)
            {
                anyAudioIn = true;
                anyAudioOut |= s.Out >= 0;
            }
        }

        foreach (TrackState s in _tracks)
        {
            if (s.Wanted && s.Out < 0 && (s.Input.Kind == TrackKind.Video || (s.Input.Kind == TrackKind.Audio && anyAudioIn && !anyAudioOut)))
            {
                lost.Add(s.Input.Index);
            }
        }

        return new RemuxReport(mux, tracks, _losses, _changes, 0) { LostMediaTracks = lost, CarriedCaptions = _carried };
    }

    /// <summary>Releases the muxer. Without <see cref="Finish"/> the output stays incomplete.</summary>
    public void Dispose()
    {
        _muxer?.Dispose();
        _muxer = null;
    }

    /// <summary>The input tracks this session was made for.</summary>
    public IReadOnlyList<MediaTrack> InputTracks => _inputTracks;

    /// <summary>True once the output has started (the configurations are known and the tracks are declared).</summary>
    internal bool Started => _started;

    /// <summary>The destination stream.</summary>
    public Stream Output => _output;
}
