using System.Runtime.ExceptionServices;
using RecursiveAI.OneMedia.IsoBmff;
using RecursiveAI.OneMedia.Matroska;

namespace RecursiveAI.OneMedia;

/// <summary>What <see cref="SegmentParser.Read"/> found in the bytes appended so far.</summary>
public enum SegmentEvent
{
    /// <summary>Nothing more can be produced until more bytes are appended.</summary>
    NeedData,

    /// <summary>
    /// An initialization segment is complete (the movie box of fragmented MP4, the Tracks element of WebM or Matroska).
    /// <see cref="SegmentParser.Tracks"/> and <see cref="SegmentParser.Duration"/> now describe it.
    /// </summary>
    InitializationSegment,

    /// <summary>A media segment has begun: a <c>styp</c> or <c>moof</c> box header, or a Cluster header.</summary>
    MediaSegmentStart,

    /// <summary>A packet is in <see cref="SegmentParser.Current"/>.</summary>
    Packet,

    /// <summary>
    /// The media segment has ended. For MP4 that is the end of the media data box that holds the fragment's last sample; for a Cluster of known
    /// size, its last byte; for a Cluster of unknown size, the ID of the next top-level element, so the last one of a stream does not end.
    /// </summary>
    MediaSegmentEnd,
}

/// <summary>
/// A push parser for fragmented MP4 and WebM/Matroska byte streams that arrive in pieces, in the segment formats that Media Source Extensions
/// define. The caller appends whatever bytes it has, then calls <see cref="Read"/> until it returns <see cref="SegmentEvent.NeedData"/>. Everything
/// runs synchronously on the calling thread. Each packet is produced as soon as all its bytes have been appended.
/// </summary>
/// <remarks>
/// <para>
/// Unlike the demuxers, this parser does not read past damage: input that is invalid, or that the byte stream formats require to be rejected,
/// throws, and every later <see cref="Read"/> throws again until <see cref="Reset"/>.
/// </para>
/// <para>
/// Memory holds the structure or sample being assembled (limited by <see cref="MediaLimits.MaxAllocationBytes"/> and
/// <see cref="MediaLimits.MaxPacketBytes"/>) plus whatever was appended and not yet read. Once the buffers have reached their working size,
/// appending and reading packets allocates nothing. An instance is not safe for concurrent use.
/// </para>
/// </remarks>
public sealed class SegmentParser : IDisposable
{
    private readonly SegmentReader _reader;
    private ExceptionDispatchInfo? _failure;
    private bool _hasPacket;
    private bool _disposed;

    /// <summary>Creates a parser for one byte stream.</summary>
    /// <param name="format"><see cref="MediaFormatId.IsoBmff"/> or <see cref="MediaFormatId.Matroska"/> (which includes WebM).</param>
    /// <param name="limits">Limits on what the input may make the parser allocate; <see cref="MediaLimits.Default"/> when null.</param>
    /// <exception cref="ArgumentException">The format has no segmented byte stream.</exception>
    public SegmentParser(MediaFormatId format, MediaLimits? limits = null)
    {
        limits ??= MediaLimits.Default;
        Defects = new DefectLog(limits);
        if (format == MediaFormatId.IsoBmff)
        {
            _reader = new IsoBmffSegmentReader(limits, Defects);
        }
        else if (format == MediaFormatId.Matroska)
        {
            _reader = new MatroskaSegmentReader(limits, Defects);
        }
        else
        {
            throw new ArgumentException("Only ISO BMFF and Matroska (WebM) byte streams can be pushed in segments.", nameof(format));
        }

        Format = format;
    }

    /// <summary>The format the parser was created for.</summary>
    public MediaFormatId Format { get; }

    /// <summary>The tracks of the latest complete initialization segment; empty before the first one.</summary>
    public IReadOnlyList<MediaTrack> Tracks => _reader.Tracks;

    /// <summary>
    /// The duration the latest initialization segment declares (<c>mehd</c>, or the Segment Information's Duration), else
    /// <see cref="MediaTime.Unknown"/>.
    /// </summary>
    public MediaTime Duration => _reader.Duration;

    /// <summary>Oddities that do not make the input invalid, such as a block or track fragment for an undeclared track.</summary>
    public DefectLog Defects { get; }

    /// <summary>
    /// The packet, after <see cref="Read"/> returned <see cref="SegmentEvent.Packet"/>; otherwise an empty view. Its bytes are valid until the next call to
    /// <see cref="Append"/>, <see cref="Read"/>, <see cref="Reset"/> or <see cref="Dispose"/>. <see cref="PacketInfo.SourceRange"/> counts from the
    /// first byte ever appended.
    /// </summary>
    public PacketView Current => _hasPacket ? new PacketView(_reader.Info, _reader.Data) : default;

    /// <summary>
    /// The Matroska or WebM BlockAdditional (BlockAddID 1) of <see cref="Current"/>, such as the alpha plane of a WebM video frame, as
    /// <see cref="Matroska.MatroskaDemuxer.LastBlockAdditional"/> gives it; empty when there is no packet, the block has none, or the stream is
    /// ISO base media. Valid as long as the packet's bytes are.
    /// </summary>
    public ReadOnlySpan<byte> LastBlockAdditional => _hasPacket ? _reader.BlockAdditional : default;

    /// <summary>
    /// Adds bytes to the end of the stream. They may be split anywhere. The bytes are copied. After <see cref="Read"/> has thrown they are ignored
    /// until <see cref="Reset"/>.
    /// </summary>
    /// <param name="data">The bytes; may be empty.</param>
    /// <exception cref="MediaLimitExceededException">More unread bytes are pending than one buffer can hold.</exception>
    public void Append(ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _hasPacket = false;
        if (_failure is null)
        {
            _reader.Append(data);
        }
    }

    /// <summary>Returns the next event in what has been appended.</summary>
    /// <returns>The event; <see cref="SegmentEvent.NeedData"/> when the appended bytes are used up.</returns>
    /// <exception cref="MediaFormatException">The input is invalid.</exception>
    /// <exception cref="MediaLimitExceededException">The input asks for more than the limits allow.</exception>
    /// <exception cref="UnsupportedMediaException">The input needs a newer EBML version.</exception>
    public SegmentEvent Read()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _hasPacket = false;
        _failure?.Throw();
        try
        {
            SegmentEvent next = _reader.Read();
            _hasPacket = next == SegmentEvent.Packet;
            return next;
        }
        catch (MediaException e)
        {
            _failure = ExceptionDispatchInfo.Capture(e);
            throw;
        }
    }

    /// <summary>
    /// Aborts the segment being parsed: drops every byte appended and not yet returned by <see cref="Read"/>, including a partial initialization
    /// segment, and clears a failure. The last complete initialization segment stays in force, so the next bytes may start a media segment or a
    /// new initialization segment. To keep the whole packets already appended, call <see cref="Read"/> until it needs data first.
    /// </summary>
    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _hasPacket = false;
        _failure = null;
        _reader.Reset();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed = true;
        _hasPacket = false;
        _reader.Release();
    }
}
