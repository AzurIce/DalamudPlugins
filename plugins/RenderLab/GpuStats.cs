using RenderLab.Scene;
using System.Runtime.InteropServices;

namespace RenderLab;

// Shared per-frame timing & marker stamp populated from the ring buffer slot (or legacy broker).
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct GpuStamp(ulong Session, ulong Sequence, long PublishedMs, long RequestUs,
    long Camera, long Epoch, long CaptureUs, long RenderFrame, long MarkerMs, long SubmitUs, long WaitUs);

internal sealed class GpuStats(ulong session)
{
    public readonly ulong Session = session;
    public uint Generation;
    public readonly Samples Request = new(), Submit = new(), Wait = new(), Copy = new(),
        Query = new(), Blit = new(), Return = new(), EndToEnd = new(), PublishToCopy = new();
    public long Copies, Acks, Blits, Unique, CopyUs, AckUs, BlitUs;
    public long LastCameraToPhotonUs = -1;
    public long RingProduced, RingSlotHits, RingDroppedOverwrite, RingDroppedBusy, RingSkippedOlder;
    public ulong LastBlit;
    public GpuStamp Frame;

    public Timing CameraToPhoton => EndToEnd.Read();
    public bool HasCameraToPhoton => Volatile.Read(ref LastCameraToPhotonUs) >= 0;

    public double RingSlotHitRate
    {
        get
        {
            var total = RingSlotHits + RingDroppedOverwrite + RingDroppedBusy;
            return total > 0 ? 100.0 * RingSlotHits / total : 100.0;
        }
    }

    public void UpdateRingTelemetry(in GpuRingSession info)
    {
        Generation = info.Generation;
        RingProduced = info.Produced;
        RingSlotHits = info.SlotHits;
        RingDroppedOverwrite = info.DroppedOverwrite;
        RingDroppedBusy = info.DroppedBusy;
        RingSkippedOlder = info.SkippedOlder;
    }

    public void Received(GpuStamp frame, long start)
    {
        Frame = frame;
        CopyUs = Samples.NowUs;
        Copy.Add(CopyUs - start);
        ++Copies;
        if (frame.Session != Session) return;
        Request.Add(frame.RequestUs);
        Submit.Add(frame.SubmitUs);
        Wait.Add(frame.WaitUs);
        var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - frame.PublishedMs;
        if (age is >= 0 and < 60000) PublishToCopy.Add(age * 1000);
        if (frame.Camera > 0 && frame.CaptureUs > 0)
        {
            var returnUs = CopyUs - frame.CaptureUs;
            if (returnUs is >= 0 and < 60_000_000)
                Return.Add(returnUs);
        }
    }

    public void Confirmed() => Confirmed(Samples.NowUs - CopyUs);

    public void Confirmed(long queryWaitUs)
    {
        AckUs = Samples.NowUs;
        Query.Add(queryWaitUs);
        ++Acks;
    }

    public void Submitted(ulong seq, long start)
    {
        BlitUs = Samples.NowUs;
        Blit.Add(BlitUs - start);
        ++Blits;
        if (LastBlit == seq) return;
        LastBlit = seq;
        ++Unique;
        if (Frame.Camera > 0 && Frame.CaptureUs > 0)
        {
            var e2eUs = BlitUs - Frame.CaptureUs;
            if (e2eUs is >= 0 and < 60_000_000)
            {
                EndToEnd.Add(e2eUs);
                Volatile.Write(ref LastCameraToPhotonUs, e2eUs);
            }
        }
    }
}
