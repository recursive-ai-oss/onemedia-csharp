namespace RecursiveAI.OneMedia;

// No recording runs or starts past about 136 years (2^32 seconds, which still covers wall-clock timestamps). Larger figures come only from
// damaged or crafted fields; the readers bound them here so that the arithmetic on times further on cannot overflow.
internal static class TimeBounds
{
    private const long MaxSeconds = 1L << 32;

    public const long MaxNanoseconds = MaxSeconds * 1_000_000_000;

    public static long Limit(long timescale) => timescale >= 1L << 30 ? 1L << 62 : MaxSeconds * timescale;

    public static bool Allows(long ticks, long timescale) => ticks >= -Limit(timescale) && ticks <= Limit(timescale);

    public static long Clamp(long ticks, long timescale) => Math.Clamp(ticks, -Limit(timescale), Limit(timescale));
}
