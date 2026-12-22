namespace RecursiveAI.OneMedia;

// The format-specific half of SegmentParser: the appended bytes not yet used up, and the state machine over them.
internal abstract class SegmentReader(MediaLimits limits, DefectLog defects)
{
    private byte[] _buffer = [];
    private int _start;

    // Bytes still to be dropped before parsing continues (a box or element nobody needs, or the rest of a media data box).
    protected long SkipBytes;

    protected MediaLimits Limits { get; } = limits;

    // Where structure parsers report; see CheckParsed.
    protected DefectLog Parsed { get; } = new(limits);

    // Offset in the stream of the first buffered byte.
    protected long Position { get; private set; }

    protected int Available { get; private set; }

    protected ReadOnlySpan<byte> Buffered => _buffer.AsSpan(_start, Available);

    public IReadOnlyList<MediaTrack> Tracks { get; protected set; } = [];

    public MediaTime Duration { get; protected set; } = MediaTime.Unknown;

    public PacketInfo Info { get; protected set; }

    public abstract ReadOnlySpan<byte> Data { get; }

    public virtual ReadOnlySpan<byte> BlockAdditional => default;

    public abstract SegmentEvent Read();

    public virtual void Reset()
    {
        Consume(Available);
        SkipBytes = 0;
        Parsed.Clear();
    }

    public void Release()
    {
        _buffer = [];
        _start = 0;
        Available = 0;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        // Bytes that are going to be skipped anyway are never buffered.
        if (Available == 0 && SkipBytes > 0)
        {
            int dropped = (int)Math.Min(SkipBytes, data.Length);
            SkipBytes -= dropped;
            Position += dropped;
            data = data[dropped..];
        }

        if (data.IsEmpty)
        {
            return;
        }

        if (_buffer.Length - _start - Available < data.Length)
        {
            long needed = (long)Available + data.Length;
            if (needed > Array.MaxLength)
            {
                throw new MediaLimitExceededException(nameof(MediaLimits.MaxAllocationBytes), Array.MaxLength, needed, Position);
            }

            // Grow only when the live bytes would fill more than half, so that moving them to the front stays cheap per byte appended.
            byte[] target = needed * 2 <= _buffer.Length ? _buffer : new byte[(int)Math.Min(Array.MaxLength, Math.Max(4096, needed * 2))];
            Buffered.CopyTo(target);
            _buffer = target;
            _start = 0;
        }

        data.CopyTo(_buffer.AsSpan(_start + Available));
        Available += data.Length;
    }

    protected ReadOnlySpan<byte> Slice(int length) => _buffer.AsSpan(_start, length);

    protected void Consume(int count)
    {
        _start += count;
        Available -= count;
        Position += count;
        if (Available == 0)
        {
            _start = 0;
        }
    }

    // Drops what it can of SkipBytes; true when nothing is left to skip.
    protected bool Skip()
    {
        if (SkipBytes > 0)
        {
            int n = (int)Math.Min(SkipBytes, Available);
            Consume(n);
            SkipBytes -= n;
        }

        return SkipBytes == 0;
    }

    // The structure parsers are tolerant and report what is wrong; here an error ends the parse, and warnings are kept for the caller.
    protected void CheckParsed()
    {
        if (Parsed.Count == 0 && !Parsed.HasErrors)
        {
            return;
        }

        MediaDefect? error = null;
        foreach (MediaDefect defect in Parsed)
        {
            defects.Add(defect);
            if (error is null && defect.Severity == DefectSeverity.Error)
            {
                error = defect;
            }
        }

        bool failed = Parsed.HasErrors;
        Parsed.Clear();
        if (failed)
        {
            throw new MediaFormatException(error ?? new MediaDefect(DefectKind.Other, DefectSeverity.Error, Position, "The segment is damaged."));
        }
    }

    protected static MediaFormatException Invalid(DefectKind kind, long offset, string message) =>
        new(new MediaDefect(kind, DefectSeverity.Error, offset, message));
}
