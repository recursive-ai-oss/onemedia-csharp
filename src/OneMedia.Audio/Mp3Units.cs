using RecursiveAI.OneMedia.Codecs.MpegAudio;

namespace RecursiveAI.OneMedia.Audio;

/// <summary>
/// Turns an MP3 track's container packets into what OneAudio's MP3 packet decoder takes: whole MPEG audio frames, without the Xing/Info/VBRI
/// frame that some muxers keep as the first packet. AVI and ASF may cut their chunks anywhere, so there the frames are put together again; other
/// containers' packets go through as they are (a damaged one then stands for one frame of silence and positions stay right).
/// </summary>
internal sealed class Mp3Units(bool reframe)
{
    private byte[] _buffer = new byte[4096];
    private int _carry;            // bytes of an unfinished frame at the start of the buffer
    private MediaTime _carryTime;
    private byte[]? _info;
    private bool _audio;           // a frame of audio has been seen

    /// <summary>The first frame's header.</summary>
    public MpegAudioFrameHeader? First { get; private set; }

    /// <summary>The information frame found among the packets, when there is one.</summary>
    public MpegAudioVbrHeader? Info { get; private set; }

    /// <summary>Whether packets ahead of the first frame header were left out: a file may start inside a frame or with a damaged one.</summary>
    public bool Dropped { get; private set; }

    /// <summary>Forgets an unfinished frame, after a seek.</summary>
    public void Reset() => _carry = 0;

    /// <summary>The whole frames a packet completes; false when it completes none.</summary>
    public bool Take(ref PacketInfo info, ref ReadOnlySpan<byte> data)
    {
        if (reframe && (_carry > 0 || !IsWholeFrames(data)))
        {
            if (!Reframe(ref info, ref data))
            {
                return false;
            }
        }

        if (MpegAudioFrameHeader.TryParse(data, out MpegAudioFrameHeader header))
        {
            First ??= header;
            int length = header.FrameLength > 0 ? Math.Min(header.FrameLength, data.Length) : data.Length;
            bool isInfo = _info is not null && data[..length].SequenceEqual(_info);
            if (!isInfo && !_audio && MpegAudioVbrHeader.TryParse(data[..length], out MpegAudioVbrHeader vbr))
            {
                Info = vbr;
                _info = data[..length].ToArray();
                isInfo = true;
            }

            if (isInfo)
            {
                data = data[length..];
                if (data.IsEmpty)
                {
                    return false;
                }

                // The frames that shared its packet start where it ended.
                info = info with { Pts = Later(Stamp(info), header.SamplesPerFrame, header.SampleRate), Dts = MediaTime.Unknown };
            }
        }

        else if (First is null)
        {
            Dropped = true; // OneAudio's decoder has to be given a frame first
            return false;
        }

        _audio = true;
        return true;
    }

    private static MediaTime Stamp(in PacketInfo info) => info.Dts.IsKnown ? info.Dts : info.Pts;

    private static MediaTime Later(MediaTime time, long units, long rate) =>
        time.IsKnown ? new MediaTime(time.Rescale(rate, MediaRounding.NearestAwayFromZero).Ticks + units, rate) : time;

    private static bool IsWholeFrames(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            if (!MpegAudioFrameHeader.TryParse(data, out MpegAudioFrameHeader h) || h.FrameLength > data.Length)
            {
                return false;
            }

            // A free-format frame does not state its length: it is taken to be the rest of the packet.
            data = data[(h.FrameLength > 0 ? h.FrameLength : data.Length)..];
        }

        return true;
    }

    private bool Reframe(ref PacketInfo info, ref ReadOnlySpan<byte> data)
    {
        int total = _carry + data.Length;
        if (_buffer.Length < total)
        {
            Array.Resize(ref _buffer, Math.Max(total, _buffer.Length * 2));
        }

        data.CopyTo(_buffer.AsSpan(_carry));
        ReadOnlySpan<byte> all = _buffer.AsSpan(0, total);

        // The first frame: a header that another one, or the end of the bytes at hand, follows.
        int start = 0;
        MpegAudioFrameHeader first = default;
        for (; start + 4 <= total; start++)
        {
            if (all[start] == 0xFF && MpegAudioFrameHeader.TryParse(all[start..], out first) && first.FrameLength > 0
                && (start + first.FrameLength + 4 > total || MpegAudioFrameHeader.TryParse(all[(start + first.FrameLength)..], out _)))
            {
                break;
            }
        }

        int end = start;
        while (end + 4 <= total && MpegAudioFrameHeader.TryParse(all[end..], out MpegAudioFrameHeader h) && h.FrameLength > 0 && end + h.FrameLength <= total)
        {
            end += h.FrameLength;
        }

        // Its time: that of the packet it begins in, plus the bytes ahead of it there at the stream's bit rate.
        MediaTime time = start < _carry ? _carryTime : Stamp(info);
        int ahead = start < _carry ? start : start - _carry;
        if (start + 4 <= total && first.BitRate > 0)
        {
            time = Later(time, ahead * 8L * first.SampleRate / first.BitRate, first.SampleRate);
        }

        // What is left starts the next frame; it began in the earlier packet when not one byte of this one was used.
        MediaTime rest = end < _carry ? _carryTime : Stamp(info);
        if (end >= _carry && first.BitRate > 0)
        {
            rest = Later(rest, (end - _carry) * 8L * first.SampleRate / first.BitRate, first.SampleRate);
        }

        _carryTime = rest;
        _carry = total - end;

        // More than any frame is long is not the start of one.
        if (_carry > MaxCarry)
        {
            _carry = 0;
        }

        if (end == start)
        {
            Keep(end);
            return false;
        }

        byte[] unit = _unit.Length >= end - start ? _unit : _unit = new byte[Math.Max(end - start, _unit.Length * 2)];
        all[start..end].CopyTo(unit);
        Keep(end);
        info = info with { Pts = time, Dts = MediaTime.Unknown };
        data = unit.AsSpan(0, end - start);
        return true;
    }

    private const int MaxCarry = 8 * 1024;
    private byte[] _unit = [];

    private void Keep(int from) => _buffer.AsSpan(from, _carry).CopyTo(_buffer);
}
