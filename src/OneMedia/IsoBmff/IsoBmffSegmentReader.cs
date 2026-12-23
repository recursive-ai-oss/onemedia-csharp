using System.Buffers.Binary;

namespace RecursiveAI.OneMedia.IsoBmff;

// SegmentParser for fragmented MP4: "ISO BMFF Byte Stream Format" (W3C) over ISO/IEC 14496-12. An initialization segment is ftyp then moov;
// a media segment is an optional styp, one moof and one or more mdat. The movie and fragment boxes are read by the same code as the demuxer's.
internal sealed class IsoBmffSegmentReader(MediaLimits limits, DefectLog defects) : SegmentReader(limits, defects)
{
    private IsoBmffEngine? _engine;
    private bool _sawFileType;   // an initialization segment has begun and its movie box has not arrived
    private bool _inSegment;
    private bool _haveFragment;  // the segment's moof has been read
    private bool _inMediaData;
    private bool _ending;        // every sample is out; the segment ends with the media data box
    private bool _sawFragment;   // since the last initialization segment
    private long _mediaDataStart, _mediaDataEnd;
    private int _dataLength;
    private int _emptySamples;

    public override ReadOnlySpan<byte> Data => Slice(_dataLength);

    public override void Reset()
    {
        base.Reset();
        _sawFileType = _inSegment = _haveFragment = _inMediaData = _ending = _sawFragment = false;
        _engine?.Fragment.Clear();
    }

    public override SegmentEvent Read()
    {
        while (true)
        {
            if (!Skip())
            {
                return SegmentEvent.NeedData;
            }

            if (_ending)
            {
                _ending = _inSegment = _haveFragment = false;
                return SegmentEvent.MediaSegmentEnd;
            }

            if (_inMediaData)
            {
                if (ReadSample() is { } sample)
                {
                    return sample;
                }

                continue;
            }

            if (ReadBox() is { } next)
            {
                return next;
            }
        }
    }

    // Null when the state changed and the caller should carry on.
    private SegmentEvent? ReadSample()
    {
        IsoBmffEngine engine = _engine!;
        bool any = engine.Fragment.Peek(engine.States, out FragmentSample sample, out _);
        if (!any || sample.Offset >= _mediaDataEnd)
        {
            SkipBytes = _mediaDataEnd - Position;
            _inMediaData = false;
            _ending = !any;
            return null;
        }

        // The earlier samples have been dropped, so a sample that starts before the buffered bytes cannot be produced.
        if (sample.Offset < Position || sample.Offset < _mediaDataStart || sample.Size > _mediaDataEnd - sample.Offset)
        {
            throw Invalid(DefectKind.Inconsistent, Position, "A track run refers to data outside the media data box, or before data already read.");
        }

        Limits.CheckPacket(sample.Size, sample.Offset);

        SkipBytes = sample.Offset - Position;
        if (!Skip() || Available < sample.Size)
        {
            return SegmentEvent.NeedData;
        }

        // A few bytes of a track run without sample sizes can declare millions of empty samples, which no media data would pay for.
        if (sample.Size == 0 && ++_emptySamples > Limits.MaxLacedFrames)
        {
            throw Invalid(DefectKind.InvalidValue, sample.Offset, "A movie fragment describes thousands of empty samples.");
        }

        if (!engine.TryNextFragmentSample(out PacketInfo info))
        {
            throw Invalid(DefectKind.InvalidValue, sample.Offset, "A sample of the movie fragment cannot be read.");
        }

        CheckParsed();
        Info = info;
        _dataLength = info.Size;
        return SegmentEvent.Packet;
    }

    private SegmentEvent? ReadBox()
    {
        ReadOnlySpan<byte> head = Buffered;
        if (head.Length < 8)
        {
            return SegmentEvent.NeedData;
        }

        uint size = BinaryPrimitives.ReadUInt32BigEndian(head);
        uint type = BinaryPrimitives.ReadUInt32BigEndian(head[4..]);
        if (head[4..8].ContainsAnyExceptInRange((byte)0x20, (byte)0x7E))
        {
            throw Invalid(DefectKind.InvalidValue, Position, "The data is not an ISO BMFF box: its type is not text.");
        }

        if (size == 0)
        {
            throw Invalid(DefectKind.InvalidSize, Position, "A box that runs to the end of the file has no end in a segmented stream.");
        }

        int needed = (size == 1 ? 16 : 8) + (type == BoxTypes.Uuid ? 16 : 0);
        if (head.Length < needed)
        {
            return SegmentEvent.NeedData;
        }

        if (!BoxReader.TryParse(head[..needed], Position, long.MaxValue, false, Parsed, out BoxHeader box))
        {
            CheckParsed();
            throw Invalid(DefectKind.InvalidSize, Position, "A box header has an impossible size.");
        }

        CheckParsed();
        switch (box.Type)
        {
            case BoxTypes.Ftyp:
                RequireBetweenSegments("file type box");
                _sawFileType = true;
                break;
            case BoxTypes.Moov:
                RequireBetweenSegments("movie box");
                if (!_sawFileType)
                {
                    throw Invalid(DefectKind.InvalidOrder, Position, "An initialization segment is a file type box then a movie box; the file type box is missing.");
                }

                if (!TryTakeWhole(box, out byte[]? movie))
                {
                    return SegmentEvent.NeedData;
                }

                ReadMovie(box, movie);
                return SegmentEvent.InitializationSegment;
            case BoxTypes.Styp:
                RequireInitialization();
                if (_haveFragment)
                {
                    throw Invalid(DefectKind.Truncated, Position, "A media segment begins before the last one's media data is complete.");
                }

                SkipBytes = box.End - Position;
                if (!_inSegment)
                {
                    _inSegment = true;
                    return SegmentEvent.MediaSegmentStart;
                }

                return null;
            case BoxTypes.Moof:
                RequireInitialization();
                if (_haveFragment)
                {
                    throw Invalid(DefectKind.Truncated, Position, "A movie fragment begins before the media data of the last one is complete.");
                }

                if (!_inSegment)
                {
                    _inSegment = true;
                    return SegmentEvent.MediaSegmentStart;
                }

                return ReadFragment(box) ? null : SegmentEvent.NeedData;
            case BoxTypes.Mdat:
                if (_haveFragment)
                {
                    Consume(box.HeaderSize);
                    _mediaDataStart = Position;
                    _mediaDataEnd = box.End;
                    _inMediaData = true;
                    return null;
                }

                // A further media data box after the segment's samples are all out is passed over; one with no fragment before it is not.
                if (_inSegment || !_sawFragment)
                {
                    throw Invalid(DefectKind.InvalidOrder, Position, "A media data box comes without a movie fragment box before it.");
                }

                break;
        }

        SkipBytes = box.End - Position;
        return null;
    }

    private void RequireBetweenSegments(string what)
    {
        if (_inSegment)
        {
            throw Invalid(DefectKind.InvalidOrder, Position, $"A {what} comes inside a media segment.");
        }
    }

    private void RequireInitialization()
    {
        if (_engine is null || _sawFileType)
        {
            throw Invalid(DefectKind.InvalidOrder, Position, "A media segment comes before a complete initialization segment.");
        }
    }

    // The moov or moof box, once all of it is buffered.
    private bool TryTakeWhole(in BoxHeader box, out byte[] bytes)
    {
        int total = FragmentSizing.Check(box, Limits);
        if (Available < total)
        {
            bytes = [];
            return false;
        }

        // The movie box is kept: the track model reads from it for as long as it is in force.
        bytes = box.Type == BoxTypes.Moov ? Slice(total).ToArray() : [];
        return true;
    }

    private void ReadMovie(BoxHeader box, byte[] bytes)
    {
        RangeMemorySource memory = new(bytes, bytes.Length, box.Offset, box.End);
        BoxNode moov = new BoxTree(memory, Limits, Parsed).CreateNode(box);
        IsoMovie movie = MovieReader.Read(moov, memory, Limits, Parsed, false);
        CheckParsed();
        if (!movie.IsFragmented)
        {
            throw Invalid(DefectKind.MissingRequired, box.Offset, "The movie box has no movie extends box, so no movie fragments can follow it.");
        }

        if (movie.Tracks.Count == 0)
        {
            throw Invalid(DefectKind.MissingRequired, box.Offset, "The movie box has no tracks.");
        }

        foreach (IsoTrack track in movie.Tracks)
        {
            if (track.SampleCount > 0)
            {
                throw Invalid(DefectKind.Inconsistent, box.Offset, "The movie box of an initialization segment describes samples.");
            }
        }

        RequireSelfContained(moov);
        IsoBmffEngine engine = new(movie, null, memory, long.MaxValue, Limits, Parsed, MediaTime.Unknown);
        CheckParsed();
        _engine = engine;
        Tracks = engine.Tracks;
        Duration = movie.FragmentDuration > 0 && movie.Header.Timescale > 0 && TimeBounds.Allows(movie.FragmentDuration, movie.Header.Timescale) ? new MediaTime(movie.FragmentDuration, movie.Header.Timescale) : MediaTime.Unknown;
        _sawFileType = _sawFragment = false;
        Consume(bytes.Length);
    }

    // ISO BMFF byte stream format, media segment rules: external data references are an error. §8.7.2: flag 1 marks data in the same file.
    private static void RequireSelfContained(BoxNode moov)
    {
        foreach (BoxNode trak in moov.EnumerateChildren())
        {
            if (trak.Type != BoxTypes.Trak || trak.Find(BoxTypes.Mdia)?.Find(BoxTypes.Minf)?.Find(BoxTypes.Dinf)?.Find(BoxTypes.Dref) is not { } dref)
            {
                continue;
            }

            byte[] p = dref.ReadPayload(4096);
            for (int at = 8; at + 12 <= p.Length;)
            {
                if (MovieReader.NamesAnotherFile(p.AsSpan(at)))
                {
                    throw Invalid(DefectKind.Unsupported, dref.Offset, "A track's media data is in another file (an external data reference).");
                }

                uint size = BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(at));
                if (size < 12 || size > p.Length - at)
                {
                    break;
                }

                at += (int)size;
            }
        }
    }

    private bool ReadFragment(in BoxHeader box)
    {
        if (!TryTakeWhole(box, out _))
        {
            return false;
        }

        int total = (int)(box.End - box.Offset);
        ReadOnlySpan<byte> moof = Slice(total);
        ValidateFragment(moof[box.HeaderSize..], box.Offset + box.HeaderSize);
        IsoBmffEngine engine = _engine!;
        moof.CopyTo(engine.Fragment.RentBuffer(total));
        engine.BeginFragment(box.Offset);
        CheckParsed();
        Consume(total);
        _haveFragment = _sawFragment = true;
        _emptySamples = 0;
        return true;
    }

    // What the byte stream format requires of a movie fragment, and the field lengths the fragment reader relies on: a track fragment box in it, each
    // with tfhd and tfdt, and movie-fragment relative addressing.
    private void ValidateFragment(ReadOnlySpan<byte> moof, long offset)
    {
        int trafs = 0;
        bool allBaseIsMoof = true;
        for (int at = 0; at < moof.Length;)
        {
            ReadOnlySpan<byte> box = ChildBox(moof[at..], offset + at, out uint type, out int header);
            if (type == BoxTypes.Traf)
            {
                // Finding the next sample looks at every track fragment, so their number is held to that of tracks.
                Limits.CheckTracks(++trafs, offset + at);
                allBaseIsMoof &= ValidateTrackFragment(box[header..], offset + at + header);
            }

            at += box.Length;
        }

        if (trafs == 0)
        {
            throw Invalid(DefectKind.MissingRequired, offset, "The movie fragment has no track fragment box.");
        }

        if (trafs > 1 && !allBaseIsMoof)
        {
            throw Invalid(DefectKind.InvalidValue, offset, "The movie fragment does not use movie-fragment relative addressing (default-base-is-moof).");
        }
    }

    // True when the track fragment header has default-base-is-moof.
    private static bool ValidateTrackFragment(ReadOnlySpan<byte> traf, long offset)
    {
        uint headerFlags = 0;
        bool haveHeader = false, haveDecodeTime = false, haveRun = false;
        for (int at = 0; at < traf.Length;)
        {
            ReadOnlySpan<byte> box = ChildBox(traf[at..], offset + at, out uint type, out int header);
            ReadOnlySpan<byte> p = box[header..];
            uint flags = p.Length >= 4 ? BinaryPrimitives.ReadUInt32BigEndian(p) & 0xFFFFFF : 0;
            if (header != 8 && (type == BoxTypes.Tfhd || type == BoxTypes.Tfdt || type == BoxTypes.Trun))
            {
                throw Invalid(DefectKind.Unsupported, offset + at, "A track fragment field box has a 64-bit size.");
            }

            if (type == BoxTypes.Tfhd)
            {
                if (haveHeader)
                {
                    throw Invalid(DefectKind.Duplicate, offset + at, "A track fragment has two header boxes.");
                }

                int length = 8 + ((flags & 0x2) != 0 ? 4 : 0) + ((flags & 0x8) != 0 ? 4 : 0) + ((flags & 0x10) != 0 ? 4 : 0) + ((flags & 0x20) != 0 ? 4 : 0);
                if ((flags & 0x1) != 0)
                {
                    throw Invalid(DefectKind.InvalidValue, offset + at, "A track fragment uses a base data offset, not movie-fragment relative addressing.");
                }

                if (p.Length < length)
                {
                    throw Invalid(DefectKind.Truncated, offset + at, "A track fragment header box is too short for its flags.");
                }

                headerFlags = flags;
                haveHeader = true;
            }
            else if (type == BoxTypes.Tfdt)
            {
                if (p.Length < (p.Length > 0 && p[0] == 1 ? 12 : 8))
                {
                    throw Invalid(DefectKind.Truncated, offset + at, "A track fragment decode time box is too short.");
                }

                haveDecodeTime = true;
            }
            else if (type == BoxTypes.Trun)
            {
                int fixedLength = 8 + ((flags & 0x1) != 0 ? 4 : 0) + ((flags & 0x4) != 0 ? 4 : 0);
                if (!haveHeader || p.Length < fixedLength)
                {
                    throw Invalid(DefectKind.Truncated, offset + at, "A track run box is too short or comes before the track fragment header.");
                }

                if (!haveRun && (flags & 0x1) == 0)
                {
                    throw Invalid(DefectKind.InvalidValue, offset + at, "The first track run of a track fragment has no data offset.");
                }

                uint count = BinaryPrimitives.ReadUInt32BigEndian(p[4..]);
                int entry = new TrunRun { Flags = flags }.EntrySize;
                if ((long)count * entry > p.Length - fixedLength)
                {
                    throw Invalid(DefectKind.Truncated, offset + at, "A track run declares more samples than it holds.");
                }
                haveRun = true;
            }

            at += box.Length;
        }

        if (!haveHeader || !haveDecodeTime)
        {
            throw Invalid(DefectKind.MissingRequired, offset, haveHeader ? "A track fragment has no decode time box (tfdt)." : "A track fragment has no header box.");
        }

        return (headerFlags & 0x20000) != 0;
    }

    private static ReadOnlySpan<byte> ChildBox(ReadOnlySpan<byte> rest, long offset, out uint type, out int header)
    {
        if (rest.Length >= 8)
        {
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(rest);
            type = BinaryPrimitives.ReadUInt32BigEndian(rest[4..]);
            header = 8;
            if (size == 1 && rest.Length >= 16)
            {
                size = BinaryPrimitives.ReadUInt64BigEndian(rest[8..]);
                header = 16;
            }

            if (size >= (ulong)header && size <= (ulong)rest.Length)
            {
                return rest[..(int)size];
            }
        }

        throw Invalid(DefectKind.SizeExceedsParent, offset, "A box inside the movie fragment has an impossible size.");
    }
}
