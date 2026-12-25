using System.Net.Sockets;

namespace RenderLab.Scene;

internal sealed class SendState(int port)
{
    private ChannelSample sample = new() { Port = port, Started = Samples.NowUs };
    private readonly Samples captures = new(), sends = new();

    public long Connections => Volatile.Read(ref sample.Connections);

    public bool Connected
    {
        get => Volatile.Read(ref sample.Connected) != 0;
        set
        {
            if (value)
            {
                sample.Connections++;
                sample.Sequence = sample.LastSend = sample.Epoch = 0;
            }
            else sample.InFlight = 0;
            Volatile.Write(ref sample.Connected, value ? 1 : 0);
        }
    }

    public void Failed(Exception e)
    {
        sample.Errors++;
        sample.ErrorCode = (int)((e as SocketException ?? e.InnerException as SocketException)?.SocketErrorCode
            ?? (e is OperationCanceledException ? SocketError.TimedOut : SocketError.ConnectionReset));
    }

    public void Dropped() => sample.Drops++;
    public void Capture(long started)
    {
        sample.LastCapture = Samples.NowUs;
        captures.Add(sample.LastCapture - started);
        sample.Captures++;
    }

    public void Begin() => sample.InFlight = Samples.NowUs;
    public void Sent(int bytes)
    {
        sample.LastSend = Samples.NowUs;
        sends.Add(sample.LastSend - sample.InFlight);
        sample.InFlight = 0;
        sample.Bytes += bytes;
        sample.Lines++;
    }

    public void Commit(long epoch, long sequence) => (sample.Epoch, sample.Sequence) = (epoch, sequence);

    public ChannelSample Snapshot(int depth)
    {
        var result = sample;
        result.Depth = depth;
        result.Capture = captures.Read();
        result.Send = sends.Read();
        return result;
    }
}
