using OneAudio;

namespace RecursiveAI.OneMedia.Audio;

/// <summary>
/// A decoder of a raw audio stream that may go on in another format: it gives out what the inner decoder makes of the packets before the
/// change, and the call after that fails as OneAudio's own MP3 reader does.
/// </summary>
internal sealed class StreamChangeDecoder(IAudioDecoder inner, MediaTrackPacketSource source) : IAudioDecoder
{
    public AudioFormat Format => inner.Format;

    public long LengthFrames => inner.LengthFrames;

    public long PositionFrames => inner.PositionFrames;

    public bool CanSeek => inner.CanSeek;

    public bool HasNativeIntegers => inner.HasNativeIntegers;

    /// <summary>The decoder that does the decoding.</summary>
    public IAudioDecoder Inner => inner;

    public int Read(Span<float> destination) => Checked(inner.Read(destination), destination.Length);

    public int ReadInteger(Span<int> destination) => Checked(inner.ReadInteger(destination), destination.Length);

    public void Seek(long frame) => inner.Seek(frame);

    public void Dispose() => inner.Dispose();

    // Nothing read although there was room for a frame: the end. An MP3 decoder also stops at the length its information frame states, with
    // packets left: they are passed over, undecoded, to learn whether another format follows.
    private int Checked(int frames, int room)
    {
        if (frames == 0 && room >= inner.Format.Channels)
        {
            while (source.TryReadPacket(out _))
            {
            }

            source.ThrowIfStreamChanged();
        }

        return frames;
    }
}
