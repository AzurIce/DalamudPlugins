using RenderLab.Scene;
using System.Diagnostics;
using static RenderLab.D3D11Interop;

namespace RenderLab;

/// <summary>
/// Render-thread pipelined 3-slot Ring Buffer GPU consumer.
/// Keeps one private GPU-local texture so repeated 144Hz UI blits, EnvironmentCapture,
/// and pause/disconnect last-frame retention never hold ring slots or race the producer.
/// Per-slot D3D11_QUERY_EVENT queries guarantee each shared texture is released back to FREE
/// strictly after DXVK finishes reading it, without stalling the next frame's submission.
/// </summary>
internal sealed unsafe class GpuFrameBridge : IDisposable
{
    private const int MaxSlots = GpuRingProtocol.MaxSlots;

    public GpuStats Stats { get; private set; } = new(0);

    private readonly nint[] shared = new nint[MaxSlots];
    private readonly nint[] queries = new nint[MaxSlots];
    private readonly ulong[] inFlightSeq = new ulong[MaxSlots];
    private readonly long[] inFlightStartUs = new long[MaxSlots];
    private nint local;

    private bool ringMode;
    private int slotCount;
    private int inFlightCount;
    private ulong session, lastClaimed, cached;
    private uint generation, width, height, format;
    private long lastCopy, published;

    internal nint LocalTexture => local;
    public bool IsOpen => session != 0;
    public uint Generation => generation;
    public bool Matches(uint w, uint h, uint fmt) => width == w && height == h && format == fmt;
    public bool IsFresh => Sequence != 0 &&
        Stopwatch.GetElapsedTime(Volatile.Read(ref lastCopy)).TotalSeconds < 2 &&
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Volatile.Read(ref published) is >= -1000 and < 2000;
    public ulong Sequence => Volatile.Read(ref cached);

    private static void Check(int result, string operation)
    {
        if (result < 0) throw new InvalidOperationException($"{operation} 0x{result:X8}");
    }

    private void OpenRing(SharedFrameBridge bridge, nint device, nint context, in GpuRingSession info, uint w, uint h, uint fmt)
    {
        Dispose(bridge, context);
        var dev = *(nint**)device;
        var iid = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
        var open = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)dev[28];
        var createTex = (delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, nint, nint*, int>)dev[5];
        var createQuery = (delegate* unmanaged[Stdcall]<nint, ulong*, nint*, int>)dev[24];

        Texture2DDesc desc = default;
        try
        {
            for (int i = 0; i < info.SlotCount; i++)
            {
                nint tex = 0;
                Check(open(device, info.GetHandle(i), &iid, &tex), $"OpenSharedResource[{i}]");
                shared[i] = tex;
                GetTexture2DDesc(tex, out var d);
                if (w == 0 || h == 0 || d.Width != w || d.Height != h || d.Format != fmt ||
                    fmt != DxgiFormatR8G8B8A8Unorm || d.SampleDesc.Count != 1 || d.ArraySize != 1 || d.MipLevels != 1)
                    throw new InvalidOperationException("GPU 共享纹理与 BackBuffer 不匹配");
                desc = d;

                ulong queryDesc = 0; // D3D11_QUERY_EVENT, MiscFlags = 0
                nint q = 0;
                Check(createQuery(device, &queryDesc, &q), $"CreateQuery[{i}]");
                queries[i] = q;
            }

            desc.BindFlags = desc.MiscFlags = desc.CpuAccessFlags = desc.Usage = 0;
            nint priv = 0;
            Check(createTex(device, &desc, 0, &priv), "CreateTexture2D");
            local = priv;
        }
        catch
        {
            Dispose();
            throw;
        }

        ringMode = true;
        slotCount = info.SlotCount;
        inFlightCount = 0;
        lastClaimed = 0;
        cached = 0;
        (width, height, format, session, generation) = (w, h, fmt, info.Session, info.Generation);
        Stats = new(info.Session) { Generation = info.Generation };
    }

    private void OpenLegacy(nint device, nint handle, uint w, uint h, uint fmt, ulong id)
    {
        Dispose();
        var dev = *(nint**)device;
        var iid = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
        var open = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)dev[28];
        nint result = 0;
        Check(open(device, handle, &iid, &result), "OpenSharedResource");
        shared[0] = result;
        GetTexture2DDesc(shared[0], out var desc);
        if (w == 0 || h == 0 || desc.Width != w || desc.Height != h || desc.Format != fmt ||
            fmt != DxgiFormatR8G8B8A8Unorm || desc.SampleDesc.Count != 1 || desc.ArraySize != 1 || desc.MipLevels != 1)
            throw new InvalidOperationException("GPU 共享纹理与 BackBuffer 不匹配");
        desc.BindFlags = desc.MiscFlags = desc.CpuAccessFlags = desc.Usage = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, nint, nint*, int>)dev[5];
        Check(create(device, &desc, 0, &result), "CreateTexture2D");
        local = result;
        ulong queryDesc = 0;
        var createQuery = (delegate* unmanaged[Stdcall]<nint, ulong*, nint*, int>)dev[24];
        Check(createQuery(device, &queryDesc, &result), "CreateQuery");
        queries[0] = result;
        ringMode = false;
        slotCount = 1;
        inFlightCount = 0;
        (width, height, format, session, generation) = (w, h, fmt, id, 0);
        Stats = new(id);
    }

    public void Poll(SharedFrameBridge bridge, nint device, nint context, uint w, uint h, uint fmt)
    {
        if (device == 0 || context == 0 || w == 0 || h == 0) return;

        // Primary path: 3-slot lock-free Ring Buffer v2.
        if (bridge.TryGetGpuRingSession(out var info))
        {
            PollRing(bridge, device, context, w, h, fmt, info);
            return;
        }

        // Legacy fallback: single-slot 0x200 path.
        if (!bridge.TryGetGpuFrame(out var id, out var handle, out var seq, out var ack, out var stamp, out _))
        {
            if (session != 0) Dispose(bridge, context);
            return;
        }
        PollLegacy(bridge, device, context, w, h, fmt, id, handle, seq, ack, stamp);
    }

    private void PollRing(SharedFrameBridge bridge, nint device, nint context, uint w, uint h, uint fmt, in GpuRingSession info)
    {
        if (info.Width != w || info.Height != h || info.DxgiFormat != fmt)
        {
            if (session != 0) Dispose(bridge, context);
            return;
        }

        if (!ringMode || session != info.Session || generation != info.Generation ||
            slotCount != info.SlotCount || width != w || height != h || format != fmt)
        {
            OpenRing(bridge, device, context, info, w, h, fmt);
        }

        Stats.UpdateRingTelemetry(info);

        var ctx = *(nint**)context;
        var getData = (delegate* unmanaged[Stdcall]<nint, nint, void*, uint, uint, int>)ctx[29];
        var end = (delegate* unmanaged[Stdcall]<nint, nint, void>)ctx[28];

        // 1) Retire ALL completed in-flight READING slots immediately, returning them to FREE.
        for (int i = 0; i < slotCount; i++)
        {
            var seq = inFlightSeq[i];
            if (seq == 0) continue;
            var hr = getData(context, queries[i], null, 0, 1); // D3D11_ASYNC_GETDATA_DONOTFLUSH
            Check(hr, "GetData");
            if (hr != 0) continue; // S_FALSE: still copying on GPU

            var queryWaitUs = Math.Max(0, Samples.NowUs - inFlightStartUs[i]);
            bridge.ReleaseGpuRingSlot(session, generation, i, seq, queryWaitUs);
            Stats.Confirmed(queryWaitUs);
            inFlightSeq[i] = 0;
            inFlightStartUs[i] = 0;
            inFlightCount--;
        }

        // 2) Immediately claim and pipeline the newest READY frame in the SAME Poll() call.
        //    Cap concurrent READING slots at (slotCount - 1) so the producer always has >=1 slot free.
        var maxInFlight = Math.Max(1, slotCount - 1);
        if (inFlightCount >= maxInFlight || info.LatestReadySeq <= lastClaimed)
            return;

        if (!bridge.TryClaimGpuRingSlot(session, generation, lastClaimed, out var slotIdx, out var frameSeq, out var stamp))
            return;

        var startUs = Samples.NowUs;
        CopySubresourceRegion(context, local, 0, 0, shared[slotIdx], width, height);
        end(context, queries[slotIdx]);

        inFlightSeq[slotIdx] = frameSeq;
        inFlightStartUs[slotIdx] = Samples.NowUs;
        inFlightCount++;
        lastClaimed = frameSeq;

        Stats.Received(stamp, startUs);
        // Safe to expose immediately on the same ImmediateContext: D3D11 executes Copy(local, shared)
        // strictly before any subsequent Blit(backBuffer, local) or EnvironmentCapture read on context.
        Volatile.Write(ref published, stamp.PublishedMs);
        Volatile.Write(ref cached, frameSeq);
        Volatile.Write(ref lastCopy, Stopwatch.GetTimestamp());
    }

    private void PollLegacy(SharedFrameBridge bridge, nint device, nint context, uint w, uint h, uint fmt,
        ulong id, nint handle, ulong seq, ulong ack, GpuStamp stamp)
    {
        if (ringMode || session != id) OpenLegacy(device, handle, w, h, fmt, id);
        if (width != w || height != h || format != fmt) { Dispose(); return; }

        var ctx = *(nint**)context;
        if (inFlightSeq[0] != 0)
        {
            var getData = (delegate* unmanaged[Stdcall]<nint, nint, void*, uint, uint, int>)ctx[29];
            var hr = getData(context, queries[0], null, 0, 1); // DONOTFLUSH
            Check(hr, "GetData");
            if (hr != 0) return;
            var pending = inFlightSeq[0];
            if (bridge.AcknowledgeGpuFrame(session, pending))
            {
                Stats.Confirmed(Math.Max(0, Samples.NowUs - inFlightStartUs[0]));
                Volatile.Write(ref published, Stats.Frame.PublishedMs);
                Volatile.Write(ref cached, pending);
                Volatile.Write(ref lastCopy, Stopwatch.GetTimestamp());
            }
            inFlightSeq[0] = 0;
            inFlightCount = 0;
            return;
        }
        if (seq == 0 || seq == ack) return;
        if (Stats.Session != id) Stats = new(id);
        var start = Samples.NowUs;
        CopySubresourceRegion(context, local, 0, 0, shared[0], width, height);
        var end = (delegate* unmanaged[Stdcall]<nint, nint, void>)ctx[28];
        end(context, queries[0]);
        inFlightSeq[0] = seq;
        inFlightStartUs[0] = Samples.NowUs;
        inFlightCount = 1;
        Stats.Received(stamp, start);
    }

    public bool Blit(nint context, nint backBuffer, Texture2DDesc desc)
    {
        if (local == 0 || cached == 0 || desc.Width != width || desc.Height != height ||
            desc.Format != format || desc.SampleDesc.Count != 1) return false;
        var start = Samples.NowUs;
        CopySubresourceRegion(context, backBuffer, 0, 0, local, width, height);
        Stats.Submitted(cached, start);
        return true;
    }

    public void Dispose(SharedFrameBridge? bridge, nint context)
    {
        if (ringMode && inFlightCount > 0 && bridge != null)
        {
            if (context != 0)
            {
                // Flush once and briefly drain any in-flight copies so releasing READING -> FREE
                // cannot race an active DXVK copy during pause/resize.
                var ctx = *(nint**)context;
                var flush = (delegate* unmanaged[Stdcall]<nint, void>)ctx[111];
                var getData = (delegate* unmanaged[Stdcall]<nint, nint, void*, uint, uint, int>)ctx[29];
                flush(context);
                var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 200; // 5 ms ceiling
                for (int i = 0; i < slotCount; i++)
                {
                    if (inFlightSeq[i] == 0 || queries[i] == 0) continue;
                    while (Stopwatch.GetTimestamp() < deadline)
                    {
                        if (getData(context, queries[i], null, 0, 1) == 0) break;
                        Thread.SpinWait(64);
                    }
                }
            }
            for (int i = 0; i < slotCount; i++)
            {
                if (inFlightSeq[i] != 0)
                    bridge.ReleaseGpuRingSlot(session, generation, i, inFlightSeq[i], -1);
            }
        }
        Dispose();
    }

    public void Dispose()
    {
        Volatile.Write(ref lastCopy, 0);
        for (int i = 0; i < MaxSlots; i++)
        {
            Release(queries[i]);
            Release(shared[i]);
            queries[i] = 0;
            shared[i] = 0;
            inFlightSeq[i] = 0;
            inFlightStartUs[i] = 0;
        }
        Release(local);
        local = 0;
        ringMode = false;
        slotCount = 0;
        inFlightCount = 0;
        session = lastClaimed = cached = 0;
        generation = width = height = format = 0;
    }
}
