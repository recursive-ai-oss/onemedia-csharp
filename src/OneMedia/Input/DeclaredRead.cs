namespace RecursiveAI.OneMedia.Input;

/// <summary>
/// Reads of a size that a file or a source states, which need not be true: a source's length can come from a web server's header. The
/// buffer is not sized by the statement. Up to <see cref="Step"/> it is read in one request; beyond that it grows only as the bytes arrive.
/// A buffer that is already large enough is read into in one request, so a reader that keeps its buffer pays for the growth once.
/// </summary>
internal static class DeclaredRead
{
    public const int Step = 4 << 20;
    private const int Growth = 8;

    /// <summary>Where the next read ends, with <paramref name="have"/> of <paramref name="total"/> bytes in and room for <paramref name="held"/> already there.</summary>
    public static int Next(int have, int total, int held) =>
        (int)Math.Min(total, Math.Max(held, have == 0 ? Step : (long)have * Growth));

    /// <summary>
    /// Reads <paramref name="count"/> bytes into <paramref name="buffer"/>, replacing it with a larger one (not from a pool) as needed. Returns
    /// how many arrived; fewer than <paramref name="count"/> only where the source ends.
    /// </summary>
    public static int ReadDeclared(this IMediaSource source, long offset, ref byte[] buffer, int count, CancellationToken cancellationToken = default)
    {
        int have = 0;
        while (have < count)
        {
            int end = Next(have, count, buffer.Length);
            if (buffer.Length < end)
            {
                Array.Resize(ref buffer, end);
            }

            have += source.Read(offset + have, buffer.AsSpan(have, end - have), cancellationToken);
            if (have < end)
            {
                break;
            }
        }

        return have;
    }

    /// <summary>Like the other overload, into a new array, which is exactly <paramref name="count"/> long when all of it arrived.</summary>
    public static byte[] ReadDeclared(this IMediaSource source, long offset, long count, out int got, CancellationToken cancellationToken = default)
    {
        byte[] buffer = [];
        got = source.ReadDeclared(offset, ref buffer, checked((int)count), cancellationToken);
        return buffer;
    }

    public static ValueTask<(byte[] Buffer, int Got)> ReadDeclaredAsync(this IAsyncMediaSource source, long offset, byte[] buffer, int count, CancellationToken cancellationToken) =>
        GrowingAsync((have, into) => source.ReadAsync(offset + have, into, cancellationToken), buffer, count);

    /// <summary>The same for any reader: <paramref name="read"/> is told how many bytes are in and where to put the next ones.</summary>
    public static async ValueTask<(byte[] Buffer, int Got)> GrowingAsync(Func<int, Memory<byte>, ValueTask<int>> read, byte[] buffer, int count)
    {
        int have = 0;
        while (have < count)
        {
            int end = Next(have, count, buffer.Length);
            if (buffer.Length < end)
            {
                Array.Resize(ref buffer, end);
            }

            have += await read(have, buffer.AsMemory(have, end - have)).ConfigureAwait(false);
            if (have < end)
            {
                break;
            }
        }

        return (buffer, have);
    }

    public static ValueTask<(byte[] Buffer, int Got)> ReadDeclaredAsync(this IAsyncMediaSource source, long offset, long count, CancellationToken cancellationToken) =>
        source.ReadDeclaredAsync(offset, [], checked((int)count), cancellationToken);
}
