using System.Diagnostics;

namespace RenderLab.Scene;

internal struct ChannelSample
{
    public long Port, Connected, Connections, Errors, ErrorCode, Bytes, Lines, Epoch, Sequence,
        Captures, LastCapture, LastSend, Depth, Drops, InFlight, Started;
    public Timing Capture, Send;
}

internal record struct Timing(long MeanUs, long P95Us)
{
    public override string ToString() => MeanUs < 0 ? "N/A" : $"{MeanUs / 1000d:F2}/{P95Us / 1000d:F2}";
}

// Single writer, opportunistic snapshot. Sorting only occurs at dashboard refresh.
internal sealed class Samples
{
    private readonly long[] values = new long[128];
    private int cursor, count;
    public static long NowUs => (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);

    public void Add(long us)
    {
        if (us < 0) return;
        values[cursor] = us;
        cursor = (cursor + 1) % values.Length;
        Volatile.Write(ref count, Math.Min(count + 1, values.Length));
    }

    public Timing Read()
    {
        var n = Volatile.Read(ref count);
        if (n == 0) return new(-1, -1);
        Span<long> sorted = stackalloc long[n];
        values.AsSpan(0, n).CopyTo(sorted);
        sorted.Sort();
        long sum = 0;
        foreach (var value in sorted) sum += value;
        return new(sum / n, sorted[(95 * n - 1) / 100]);
    }
}
