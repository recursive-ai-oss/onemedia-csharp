using RecursiveAI.OneMedia.Codecs.Opus;
using RecursiveAI.OneMedia.Codecs.Vorbis;

namespace RecursiveAI.OneMedia.Matroska;

// SegmentParser for WebM and Matroska: "WebM Byte Stream Format" (W3C) over RFC 9559. An initialization segment is the EBML header, the Segment
// header, Info and Tracks; a media segment is one Cluster. Tracks and blocks are read by the same code as the demuxer's.
internal sealed class MatroskaSegmentReader(MediaLimits limits, DefectLog defects) : SegmentReader(limits, defects)
{
    private const long UnknownEnd = long.MaxValue;

    private enum State { Header, Segment, SegmentHead, Clusters, Cluster }

    // What a track's audio durations are derived from when the file does not state them.
    private sealed class AudioTiming
    {
        public VorbisModes? Vorbis;
        public int Rate;
        public bool Opus;
        public int LastBlockSize;
    }

    private State _state;
    private MatroskaReader? _reader;   // of the latest complete initialization segment
    private AudioTiming[] _timing = [];
    private bool _webm;

    // The initialization segment being read.
    private bool _pendingWebm;
    private MatroskaInfo? _info;
    private long _segmentEnd;

    // The Cluster being read.
    private long _clusterEnd;
    private long _clusterTimestamp;
    private bool _haveTimestamp;
    private long[] _lastBlockTime = [];   // by track, within the Cluster
    private long _laceSamples;

    public override ReadOnlySpan<byte> Data => _reader!.CurrentData;

    public override ReadOnlySpan<byte> BlockAdditional => _reader!.LastBlockAdditional;

    public override void Reset()
    {
        base.Reset();
        _state = _reader is null ? State.Header : State.Clusters;
        _info = null;
        _reader?.DiscardBlock();
        foreach (AudioTiming t in _timing)
        {
            t.LastBlockSize = 0;
        }
    }

    public override SegmentEvent Read()
    {
        while (true)
        {
            if (_reader is not null && _state == State.Cluster && _reader.TryEmitPacket())
            {
                CheckParsed();
                Info = WithDuration(_reader.CurrentInfo);
                return SegmentEvent.Packet;
            }

            if (!Skip())
            {
                return SegmentEvent.NeedData;
            }

            if (_state == State.Cluster && Position >= _clusterEnd)
            {
                _state = State.Clusters;
                return SegmentEvent.MediaSegmentEnd;
            }

            if (ReadElement() is { } next)
            {
                return next;
            }
        }
    }

    // Null when something was consumed or the state changed and the caller should carry on.
    private SegmentEvent? ReadElement()
    {
        ReadOnlySpan<byte> head = Buffered;
        if (head.IsEmpty)
        {
            return SegmentEvent.NeedData;
        }

        // RFC 8794 §4: the number of leading zero bits of the first byte gives the length of an ID (at most 4 bytes) and of a size (at most 8).
        int idLength = int.LeadingZeroCount(head[0]) - 23;
        if (idLength > Ebml.MaxIdLength)
        {
            throw Invalid(DefectKind.InvalidValue, Position, "The data is not an EBML element: its ID is not valid.");
        }

        if (head.Length < idLength)
        {
            return SegmentEvent.NeedData;
        }

        if (!Ebml.TryReadId(head, out uint id, out _))
        {
            throw Invalid(DefectKind.InvalidValue, Position, "The data is not an EBML element: its ID is not valid.");
        }

        // A Cluster of unknown size ends where the next top-level element begins, which its ID alone tells.
        if (_state == State.Cluster && MatroskaIds.IsTopLevelOrSegmentChild(id))
        {
            if (_clusterEnd != UnknownEnd)
            {
                throw Invalid(DefectKind.Inconsistent, Position, "A top-level element begins inside a Cluster of known size.");
            }

            _state = State.Clusters;
            return SegmentEvent.MediaSegmentEnd;
        }

        if (head.Length == idLength)
        {
            return SegmentEvent.NeedData;
        }

        int sizeLength = int.LeadingZeroCount(head[idLength]) - 23;
        if (sizeLength > Ebml.MaxSizeLength)
        {
            throw Invalid(DefectKind.InvalidSize, Position, "An element size is not valid EBML.");
        }

        if (head.Length < idLength + sizeLength)
        {
            return SegmentEvent.NeedData;
        }

        if (!Ebml.TryReadSize(head[idLength..], out long size, out _))
        {
            throw Invalid(DefectKind.InvalidSize, Position, "An element size is not valid EBML.");
        }

        int length = idLength + sizeLength;
        return _state switch
        {
            State.Header => ReadEbmlHeader(id, size, length),
            State.Segment => ReadSegmentHeader(id, size, length),
            State.SegmentHead => ReadSegmentHead(id, size, length),
            State.Clusters => ReadBetweenClusters(id, size, length),
            _ => ReadClusterChild(id, size, length),
        };
    }

    private SegmentEvent? SkipElement(long size, int headerLength)
    {
        if (size < 0)
        {
            throw Invalid(DefectKind.InvalidSize, Position, "Only the Segment and a Cluster may have an unknown size.");
        }

        SkipBytes = headerLength + size;
        return null;
    }

    // The length of a whole element that has to be buffered, or -1 while it is not all there.
    private int Whole(long size, int headerLength)
    {
        if (size < 0)
        {
            throw Invalid(DefectKind.InvalidSize, Position, "Only the Segment and a Cluster may have an unknown size.");
        }

        Limits.CheckAllocation(size, Position);
        long total = headerLength + size;
        if (total > Array.MaxLength)
        {
            throw new MediaLimitExceededException(nameof(MediaLimits.MaxAllocationBytes), Array.MaxLength, total, Position);
        }

        return Available < total ? -1 : (int)total;
    }

    private SegmentEvent? ReadEbmlHeader(uint id, long size, int headerLength)
    {
        if (id != MatroskaIds.Ebml)
        {
            throw Invalid(DefectKind.InvalidOrder, Position, "An initialization segment starts with an EBML header; a media segment cannot come before one.");
        }

        if (size is < 0 or > 1 << 20)
        {
            throw Invalid(DefectKind.InvalidSize, Position, "The EBML header has an impossible size.");
        }

        int total = Whole(size, headerLength);
        if (total < 0)
        {
            return SegmentEvent.NeedData;
        }

        MatroskaHeader header = MatroskaParser.ParseHeader(Slice(total)[headerLength..], Position + headerLength, Parsed);
        CheckParsed();
        if (header.EbmlReadVersion > 1 || header.MaxIdLength > Ebml.MaxIdLength || header.MaxSizeLength > Ebml.MaxSizeLength)
        {
            throw new UnsupportedMediaException("The EBML header asks for a newer EBML version or longer IDs or sizes than this reader supports.");
        }

        if (header.DocType is not ("matroska" or "webm"))
        {
            throw Invalid(DefectKind.Unsupported, Position, "The DocType is not webm or matroska.");
        }

        _pendingWebm = header.DocType == "webm";
        _state = State.Segment;
        Consume(total);
        return null;
    }

    private SegmentEvent? ReadSegmentHeader(uint id, long size, int headerLength)
    {
        if (id is MatroskaIds.Void or MatroskaIds.Crc32)
        {
            return SkipElement(size, headerLength);
        }

        if (id != MatroskaIds.Segment)
        {
            throw Invalid(DefectKind.InvalidOrder, Position, "The EBML header is not followed by a Segment.");
        }

        _segmentEnd = size < 0 ? UnknownEnd : Position + headerLength + size;
        _info = null;
        _state = State.SegmentHead;
        Consume(headerLength);
        return null;
    }

    private SegmentEvent? ReadSegmentHead(uint id, long size, int headerLength)
    {
        if (id is MatroskaIds.Cluster or MatroskaIds.Ebml or MatroskaIds.Segment)
        {
            throw Invalid(DefectKind.MissingRequired, Position, "The initialization segment ends before its Info and Tracks elements.");
        }

        if (id is not (MatroskaIds.Info or MatroskaIds.Tracks))
        {
            return SkipElement(size, headerLength);
        }

        if (id == MatroskaIds.Tracks && _info is null)
        {
            throw Invalid(DefectKind.InvalidOrder, Position, "The Tracks element comes before the Info element.");
        }

        int total = Whole(size, headerLength);
        if (total < 0)
        {
            return SegmentEvent.NeedData;
        }

        ReadOnlySpan<byte> payload = Slice(total)[headerLength..];
        long offset = Position + headerLength;
        MatroskaParser.VerifyCrc(payload, offset, Parsed, id == MatroskaIds.Info ? "Info" : "Tracks");
        if (id == MatroskaIds.Info)
        {
            _info = MatroskaParser.ParseInfo(payload, offset, Parsed);
            CheckParsed();
            Consume(total);
            return null;
        }

        if (Position + total > _segmentEnd)
        {
            throw Invalid(DefectKind.SizeExceedsParent, Position, "The Segment's size does not reach to the end of its Tracks element.");
        }

        List<MatroskaTrackEntry> entries = MatroskaParser.ParseTracks(payload, offset, Parsed, Limits);
        CheckParsed();
        if (entries.Count == 0)
        {
            throw Invalid(DefectKind.MissingRequired, Position, "The Tracks element declares no tracks.");
        }

        MatroskaReader reader = new(Limits, Parsed);
        reader.LoadInitialization(_info!, entries);
        CheckParsed();
        _reader = reader;
        _webm = _pendingWebm;
        _timing = Array.ConvertAll(reader.Tracks, TimingOf);
        _lastBlockTime = new long[_timing.Length];
        Tracks = reader.Tracks;
        Duration = _info!.Duration;
        _info = null;
        _state = State.Clusters;
        Consume(total);
        return SegmentEvent.InitializationSegment;
    }

    private SegmentEvent? ReadBetweenClusters(uint id, long size, int headerLength)
    {
        switch (id)
        {
            case MatroskaIds.Cluster:
                _clusterEnd = size < 0 ? UnknownEnd : Position + headerLength + size;
                _clusterTimestamp = 0;
                _haveTimestamp = false;
                _lastBlockTime.AsSpan().Fill(long.MinValue);
                _state = State.Cluster;
                Consume(headerLength);
                return SegmentEvent.MediaSegmentStart;
            case MatroskaIds.Ebml:
                _state = State.Header;
                return null;
            case MatroskaIds.SeekHead or MatroskaIds.Cues or MatroskaIds.Chapters or MatroskaIds.Tags or MatroskaIds.Attachments
                or MatroskaIds.Void or MatroskaIds.Crc32:
                return SkipElement(size, headerLength);
            default:
                throw Invalid(DefectKind.InvalidOrder, Position, "Only a Cluster, an EBML header or an element without frames can follow a media segment.");
        }
    }

    private SegmentEvent? ReadClusterChild(uint id, long size, int headerLength)
    {
        if (size < 0 || (_clusterEnd != UnknownEnd && size > _clusterEnd - Position - headerLength))
        {
            throw Invalid(DefectKind.SizeExceedsParent, Position, "An element inside a Cluster has an unknown size or runs past the Cluster.");
        }

        bool group = id == MatroskaIds.BlockGroup;
        if (id == MatroskaIds.Timestamp)
        {
            if (size > 8)
            {
                throw Invalid(DefectKind.InvalidValue, Position, "The Cluster Timestamp is not a valid unsigned integer.");
            }

            int length = Whole(size, headerLength);
            if (length < 0)
            {
                return SegmentEvent.NeedData;
            }

            Ebml.TryReadUnsigned(Slice(length)[headerLength..], out ulong timestamp);
            _clusterTimestamp = (long)Math.Min(timestamp, long.MaxValue);
            _haveTimestamp = true;
            Consume(length);
            return null;
        }

        if (!group && id != MatroskaIds.SimpleBlock)
        {
            return SkipElement(size, headerLength);
        }

        if (!_haveTimestamp)
        {
            throw Invalid(DefectKind.InvalidOrder, Position, "A block comes before the Cluster's Timestamp.");
        }

        Limits.CheckPacket(size, Position);
        long total = headerLength + size;
        if (total > Array.MaxLength)
        {
            throw new MediaLimitExceededException(nameof(MediaLimits.MaxPacketBytes), Array.MaxLength, total, Position);
        }

        if (Available < total)
        {
            return SegmentEvent.NeedData;
        }

        _laceSamples = 0;
        bool loaded = _reader!.LoadBlock(Slice((int)total)[headerLength..], Position + headerLength, group, _clusterTimestamp);
        CheckParsed();
        if (!loaded && !_reader.SkippedBlock)
        {
            throw Invalid(DefectKind.InvalidValue, Position, "A block cannot be read.");
        }

        if (loaded && _webm)
        {
            // WebM byte stream format: blocks are in increasing time order. Checked track by track: common muxers put the tracks of a
            // Cluster a few milliseconds out of order with each other when one has a codec delay.
            ref long last = ref _lastBlockTime[_reader.BlockTrack];
            if (_reader.BlockRelativeTimestamp < last)
            {
                throw Invalid(DefectKind.InvalidOrder, Position, "The blocks of a track are not in time order.");
            }

            last = _reader.BlockRelativeTimestamp;
        }

        Consume((int)total);
        return null;
    }

    private static AudioTiming TimingOf(MediaTrack track)
    {
        AudioTiming timing = new() { Opus = track.Codec == CodecId.Opus, Rate = 48000 };
        if (track.Codec == CodecId.Vorbis
            && VorbisXiphLacing.TrySplit(track.Configuration.Data, out ReadOnlyMemory<byte> identification, out _, out ReadOnlyMemory<byte> setup)
            && VorbisIdentificationHeader.TryParse(identification.Span, out VorbisIdentificationHeader header)
            && header.SampleRate > 0
            && VorbisModes.TryParse(setup.Span, in header, out VorbisModes? modes))
        {
            timing.Vorbis = modes;
            timing.Rate = header.SampleRate;
        }

        return timing;
    }

    // Opus and Vorbis packets state their own length (the TOC byte, RFC 6716 §3.1; the block size, Vorbis I §1.3.2.3). Where the file gives no
    // duration it comes from there, and the later frames of a lace are placed after the earlier ones.
    private PacketInfo WithDuration(PacketInfo info)
    {
        AudioTiming timing = _timing[info.TrackIndex];
        int samples = 0;
        if (timing.Opus)
        {
            _ = OpusToc.TryGetSamples(_reader!.CurrentData, out samples);
        }
        else if (timing.Vorbis is { } modes && modes.TryGetBlockSize(_reader!.CurrentData, out int blockSize))
        {
            samples = VorbisModes.GetOutputSamples(modes.PreviousBlockSize(_reader.CurrentData, blockSize, timing.LastBlockSize), blockSize);
            timing.LastBlockSize = blockSize;
        }

        if (info.Duration.IsKnown || samples <= 0)
        {
            return info;
        }

        if (_laceSamples > 0)
        {
            MediaTime offset = new MediaTime(_laceSamples, timing.Rate).Rescale(info.Pts.Timescale, MediaRounding.TowardZero);
            MediaTime pts = new(info.Pts.Ticks + offset.Ticks, info.Pts.Timescale);
            info = info with { Pts = pts, Dts = info.Dts.IsKnown ? pts : info.Dts };
        }

        _laceSamples += samples;
        return info with { Duration = new MediaTime(samples, timing.Rate) };
    }
}
