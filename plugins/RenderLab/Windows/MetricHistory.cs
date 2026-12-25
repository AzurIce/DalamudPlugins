namespace RenderLab.Windows;

// All clocks here are monotonic microseconds. Keep missing intervals empty, including
// the first second of each connection, instead of joining unrelated counter values.
internal sealed class MetricHistory(string label)
{
    public const long Window = 30_000_000;
    private readonly record struct Point(long Time, long Count, double Rate);
    private readonly Point[] samples = new Point[124];
    private int head, length, continuous;
    private long session;
    public readonly string Label = label;
    public string Display { get; private set; } = "—";
    public double Peak { get; private set; }
    public double Current => length == 0 ? double.NaN : this[0].Rate;
    public int Count => length;
    public (long Time, double Rate) this[int ago]
    {
        get
        {
            var point = At(ago);
            return (point.Time, point.Rate);
        }
    }

    private Point At(int ago) => samples[(head + samples.Length - 1 - ago) % samples.Length];

    public void Gauge(long now, long value, long connection, bool active)
    {
        var gap = length != 0 && (session != connection || now - At(0).Time > 750_000);
        session = connection;
        Append(now, value, active && !gap && value >= 0 ? value : double.NaN);
    }

    public void Add(long now, long counter, long connection, bool active)
    {
        if (length == 0 || !active || connection != session || At(0).Count > counter ||
            now - At(0).Time > 750_000) continuous = 0;
        session = connection;
        var rate = double.NaN;
        if (active)
        {
            for (int i = 0; i < continuous; i++)
            {
                var previous = At(i);
                var elapsed = now - previous.Time;
                if (elapsed < 1_000_000) continue;
                rate = (counter - previous.Count) * 1_000_000d / elapsed;
                break;
            }
            continuous = Math.Min(continuous + 1, samples.Length);
        }
        Append(now, counter, rate);
    }

    private void Append(long now, long counter, double rate)
    {
        samples[head] = new(now, counter, rate);
        head = (head + 1) % samples.Length;
        length = Math.Min(length + 1, samples.Length);
        while (length > 0 && now - At(length - 1).Time > Window) length--;
        Display = double.IsNaN(rate) ? "—" : rate switch
        {
            >= 1e6 => $"{rate/1e6:F1}M",
            >= 1e4 => $"{rate/1e3:F1}k",
            _ => $"{rate:F1}",
        };
        Peak = 0;
        for (int i = 0; i < length; i++)
            if (At(i).Rate > Peak) Peak = At(i).Rate;
    }
}
