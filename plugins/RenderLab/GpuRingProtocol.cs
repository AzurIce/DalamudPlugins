using System.Numerics;
using System.Runtime.InteropServices;

namespace RenderLab;

/// <summary>
/// Backend-agnostic 3-slot Ring Buffer control header shared between GPU producer and FF14 consumer.
/// Exact binary mirror of plugins/RenderLab/gpu-bridge/ring_protocol.h at SHM offset 0x700.
/// Contains zero Linux FD or Vulkan-specific fields so Windows native DXGI bridges reuse it verbatim.
/// </summary>
internal static unsafe class GpuRingProtocol
{
    public const int ShmOffset = 0x700;
    public const uint Magic = 0x47524C52u; // "RLRG"
    public const uint Version = 2u;
    public const int MaxSlots = 3;
    public const uint InvalidSlot = 0xFFFFFFFFu;

    public const uint FlagActive = 1u << 0;
    public const uint FlagShuttingDown = 1u << 1;

    public const uint SlotFree = 0u;
    public const uint SlotWriting = 1u;
    public const uint SlotReady = 2u;
    public const uint SlotReading = 3u;

    // 128-byte (2 cache lines, 64B aligned) Seqlock Camera Fast-Path & Phase-Lock block at 0x980..0x9FF.
    public const int CameraFastPathShmOffset = 0x980;
    public const uint CameraFlagValid = 1u << 0;
    public const uint CameraFlagCut = 1u << 1;

    [StructLayout(LayoutKind.Explicit, Size = 128)]
    public struct CameraFastPath
    {
        [FieldOffset(0x00)] public ulong Seqlock;
        [FieldOffset(0x08)] public ulong CameraSeq;
        [FieldOffset(0x10)] public long CaptureMonoUs;
        [FieldOffset(0x18)] public uint TerritoryId;
        [FieldOffset(0x1C)] public uint SceneEpoch;
        [FieldOffset(0x20)] public float PosX;
        [FieldOffset(0x24)] public float PosY;
        [FieldOffset(0x28)] public float PosZ;
        [FieldOffset(0x2C)] public float LookAtX;
        [FieldOffset(0x30)] public float LookAtY;
        [FieldOffset(0x34)] public float LookAtZ;
        [FieldOffset(0x38)] public float UpX;
        [FieldOffset(0x3C)] public float UpY;
        [FieldOffset(0x40)] public float UpZ;
        [FieldOffset(0x44)] public float VfovRad;
        [FieldOffset(0x48)] public float Aspect;
        [FieldOffset(0x4C)] public uint Flags;
        [FieldOffset(0x50)] public long Ff14PresentUs;
        [FieldOffset(0x58)] public long Ff14PeriodUs;
        [FieldOffset(0x60)] public ulong Reserved0;
        [FieldOffset(0x68)] public ulong Reserved1;
        [FieldOffset(0x70)] public ulong Reserved2;
        [FieldOffset(0x78)] public ulong Reserved3;
    }

    [StructLayout(LayoutKind.Explicit, Size = 128)]
    public struct RingSlot
    {
        [FieldOffset(0x00)] public int State;
        [FieldOffset(0x04)] public uint SlotGeneration;
        [FieldOffset(0x08)] public ulong SharedHandle;
        [FieldOffset(0x10)] public ulong FrameSeq;
        [FieldOffset(0x18)] public long SubmitMonoUs;
        [FieldOffset(0x20)] public long ReadyUnixMs;
        [FieldOffset(0x28)] public long SubmitDurationUs;
        [FieldOffset(0x30)] public long FenceWaitUs;
        [FieldOffset(0x38)] public long ProducerTotalUs;
        [FieldOffset(0x40)] public long MarkerCameraSeq;
        [FieldOffset(0x48)] public long MarkerEpoch;
        [FieldOffset(0x50)] public long MarkerCaptureUs;
        [FieldOffset(0x58)] public long MarkerRenderFrame;
        [FieldOffset(0x60)] public long MarkerUnixMs;
    }

    [StructLayout(LayoutKind.Explicit, Size = 0x240)]
    public struct RingHeader
    {
        // Cache line 0 (+0x00..+0x3F)
        [FieldOffset(0x00)] public uint Magic;
        [FieldOffset(0x04)] public uint ProtocolVersion;
        [FieldOffset(0x08)] public uint SlotCount;
        [FieldOffset(0x0C)] public uint Flags;
        [FieldOffset(0x10)] public uint Width;
        [FieldOffset(0x14)] public uint Height;
        [FieldOffset(0x18)] public uint DxgiFormat;
        [FieldOffset(0x1C)] public uint Generation;
        [FieldOffset(0x20)] public ulong SessionId;
        [FieldOffset(0x28)] public long ProducerHeartbeatMs;
        [FieldOffset(0x30)] public long ConsumerHeartbeatMs;
        [FieldOffset(0x38)] public ulong Reserved0;

        // Cache line 1 (+0x40..+0x7F)
        [FieldOffset(0x40)] public ulong LatestReadySeq;
        [FieldOffset(0x48)] public uint LatestReadySlot;
        [FieldOffset(0x4C)] public uint Pad1;
        [FieldOffset(0x50)] public long ProducerProducedCount;
        [FieldOffset(0x58)] public long ProducerDroppedOverwriteCount;
        [FieldOffset(0x60)] public long ProducerDroppedBusyCount;
        [FieldOffset(0x68)] public long ProducerSlotHits;
        [FieldOffset(0x70)] public long ProducerPresentCount;
        [FieldOffset(0x78)] public long ProducerLastFenceWaitUs;

        // Cache line 2 (+0x80..+0xBF)
        [FieldOffset(0x80)] public ulong ConsumerAckSeq;
        [FieldOffset(0x88)] public long ConsumerConsumedCount;
        [FieldOffset(0x90)] public long ConsumerSkippedOlderCount;
        [FieldOffset(0x98)] public long ConsumerLastQueryWaitUs;

        // Slots (+0xC0..+0x23F): 3 * 128 bytes
        [FieldOffset(0xC0)] public RingSlot Slot0;
        [FieldOffset(0x140)] public RingSlot Slot1;
        [FieldOffset(0x1C0)] public RingSlot Slot2;

        public RingSlot* GetSlot(int index) => index switch
        {
            0 => (RingSlot*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref Slot0),
            1 => (RingSlot*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref Slot1),
            2 => (RingSlot*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref Slot2),
            _ => throw new ArgumentOutOfRangeException(nameof(index)),
        };
    }

    public static void Initialize(RingHeader* hdr, uint width, uint height, uint dxgiFormat, uint generation,
        ReadOnlySpan<nint> handles, long nowUnixMs)
    {
        if (handles.Length is < 1 or > MaxSlots)
            throw new ArgumentOutOfRangeException(nameof(handles));
        new Span<byte>(hdr, sizeof(RingHeader)).Clear();
        hdr->Magic = Magic;
        hdr->ProtocolVersion = Version;
        hdr->SlotCount = (uint)handles.Length;
        hdr->Flags = 0;
        hdr->Width = width;
        hdr->Height = height;
        hdr->DxgiFormat = dxgiFormat;
        hdr->Generation = generation;
        hdr->SessionId = 0;
        hdr->ProducerHeartbeatMs = nowUnixMs;
        hdr->LatestReadySlot = InvalidSlot;
        for (int i = 0; i < handles.Length; i++)
        {
            var slot = hdr->GetSlot(i);
            slot->State = (int)SlotFree;
            slot->SlotGeneration = generation;
            slot->SharedHandle = (ulong)handles[i];
        }
        Interlocked.MemoryBarrier();
    }

    public static void Activate(RingHeader* hdr, ulong sessionId, long nowUnixMs)
    {
        Volatile.Write(ref hdr->ProducerHeartbeatMs, nowUnixMs);
        Volatile.Write(ref hdr->Flags, FlagActive);
        Interlocked.MemoryBarrier();
        Volatile.Write(ref hdr->SessionId, sessionId);
    }

    public static void Deactivate(RingHeader* hdr)
    {
        Volatile.Write(ref hdr->Flags, FlagShuttingDown);
        Interlocked.MemoryBarrier();
        Volatile.Write(ref hdr->SessionId, 0);
    }

    public static int TryProducerAcquire(RingHeader* hdr, ref uint cursor, out bool wasOverwrite)
    {
        wasOverwrite = false;
        var n = (int)Volatile.Read(ref hdr->SlotCount);
        if (n is < 1 or > MaxSlots) return -1;
        var start = (int)(cursor % (uint)n);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            for (int i = 0; i < n; i++)
            {
                var idx = (start + i) % n;
                var slot = hdr->GetSlot(idx);
                if (Interlocked.CompareExchange(ref slot->State, (int)SlotWriting, (int)SlotFree) == (int)SlotFree)
                {
                    cursor = (uint)((idx + 1) % n);
                    wasOverwrite = false;
                    Interlocked.Increment(ref hdr->ProducerSlotHits);
                    return idx;
                }
            }

            int best = -1;
            ulong oldestSeq = ulong.MaxValue;
            for (int idx = 0; idx < n; idx++)
            {
                var slot = hdr->GetSlot(idx);
                if (Volatile.Read(ref slot->State) == (int)SlotReady)
                {
                    var seq = Volatile.Read(ref slot->FrameSeq);
                    if (best < 0 || seq < oldestSeq)
                    {
                        best = idx;
                        oldestSeq = seq;
                    }
                }
            }
            if (best < 0) break;

            var victim = hdr->GetSlot(best);
            if (Interlocked.CompareExchange(ref victim->State, (int)SlotWriting, (int)SlotReady) == (int)SlotReady)
            {
                cursor = (uint)((best + 1) % n);
                wasOverwrite = true;
                Interlocked.Increment(ref hdr->ProducerDroppedOverwriteCount);
                return best;
            }
        }

        Interlocked.Increment(ref hdr->ProducerDroppedBusyCount);
        return -1;
    }

    public static void ProducerPublish(RingHeader* hdr, int slotIndex, uint expectedGeneration, ulong frameSeq,
        long readyUnixMs, long submitDurationUs, long fenceWaitUs, long producerTotalUs,
        long camera = 0, long epoch = 0, long captureUs = 0, long renderFrame = 0, long markerMs = 0)
    {
        if (slotIndex is < 0 or >= MaxSlots) return;
        var slot = hdr->GetSlot(slotIndex);
        if (Volatile.Read(ref hdr->Generation) != expectedGeneration || Volatile.Read(ref hdr->SessionId) == 0)
        {
            Interlocked.CompareExchange(ref slot->State, (int)SlotFree, (int)SlotWriting);
            return;
        }

        slot->SlotGeneration = expectedGeneration;
        slot->FrameSeq = frameSeq;
        slot->ReadyUnixMs = readyUnixMs;
        slot->SubmitDurationUs = submitDurationUs;
        slot->FenceWaitUs = fenceWaitUs;
        slot->ProducerTotalUs = producerTotalUs;
        slot->MarkerCameraSeq = camera;
        slot->MarkerEpoch = epoch;
        slot->MarkerCaptureUs = captureUs;
        slot->MarkerRenderFrame = renderFrame;
        slot->MarkerUnixMs = markerMs;
        Interlocked.MemoryBarrier();

        if (Interlocked.CompareExchange(ref slot->State, (int)SlotReady, (int)SlotWriting) == (int)SlotWriting)
        {
            Volatile.Write(ref hdr->LatestReadySlot, (uint)slotIndex);
            Interlocked.MemoryBarrier();
            Volatile.Write(ref hdr->LatestReadySeq, frameSeq);
            Interlocked.Increment(ref hdr->ProducerProducedCount);
            Volatile.Write(ref hdr->ProducerLastFenceWaitUs, fenceWaitUs);
            Volatile.Write(ref hdr->ProducerHeartbeatMs, readyUnixMs);
        }
    }

    public static GpuStamp ReadSlotStamp(RingHeader* hdr, ulong session, int slotIndex)
    {
        var slot = hdr->GetSlot(slotIndex);
        return new GpuStamp(
            session,
            Volatile.Read(ref slot->FrameSeq),
            Volatile.Read(ref slot->ReadyUnixMs),
            Volatile.Read(ref slot->ProducerTotalUs),
            Volatile.Read(ref slot->MarkerCameraSeq),
            Volatile.Read(ref slot->MarkerEpoch),
            Volatile.Read(ref slot->MarkerCaptureUs),
            Volatile.Read(ref slot->MarkerRenderFrame),
            Volatile.Read(ref slot->MarkerUnixMs),
            Volatile.Read(ref slot->SubmitDurationUs),
            Volatile.Read(ref slot->FenceWaitUs));
    }

    public static bool TryConsumerClaimLatest(RingHeader* hdr, ulong expectedSession, uint expectedGeneration,
        ulong minSeqExclusive, out int slotIndex, out ulong frameSeq, out GpuStamp stamp)
    {
        slotIndex = -1;
        frameSeq = 0;
        stamp = default;

        if (Volatile.Read(ref hdr->SessionId) != expectedSession ||
            Volatile.Read(ref hdr->Generation) != expectedGeneration)
            return false;

        var n = (int)Volatile.Read(ref hdr->SlotCount);
        if (n is < 1 or > MaxSlots) return false;

        var latest = Volatile.Read(ref hdr->LatestReadySeq);
        if (latest <= minSeqExclusive) return false;

        for (int attempt = 0; attempt < 4; attempt++)
        {
            int best = -1;
            ulong bestSeq = minSeqExclusive;
            for (int i = 0; i < n; i++)
            {
                var slot = hdr->GetSlot(i);
                if (Volatile.Read(ref slot->State) != (int)SlotReady) continue;
                var sgen = Volatile.Read(ref slot->SlotGeneration);
                var seq = Volatile.Read(ref slot->FrameSeq);
                if (sgen == expectedGeneration && seq > bestSeq)
                {
                    best = i;
                    bestSeq = seq;
                }
            }
            if (best < 0) return false;

            var chosen = hdr->GetSlot(best);
            if (Interlocked.CompareExchange(ref chosen->State, (int)SlotReading, (int)SlotReady) != (int)SlotReady)
                continue;

            var verifiedGen = Volatile.Read(ref chosen->SlotGeneration);
            var verifiedSeq = Volatile.Read(ref chosen->FrameSeq);
            if (verifiedGen != expectedGeneration || verifiedSeq <= minSeqExclusive)
            {
                Interlocked.CompareExchange(ref chosen->State, (int)SlotFree, (int)SlotReading);
                continue;
            }

            // ABA-safe reclaim of strictly older READY slots so producer immediately recovers FREE capacity.
            for (int i = 0; i < n; i++)
            {
                if (i == best) continue;
                var other = hdr->GetSlot(i);
                if (Volatile.Read(ref other->State) != (int)SlotReady) continue;
                if (Interlocked.CompareExchange(ref other->State, (int)SlotReading, (int)SlotReady) == (int)SlotReady)
                {
                    var oseq = Volatile.Read(ref other->FrameSeq);
                    var ogen = Volatile.Read(ref other->SlotGeneration);
                    if (ogen != expectedGeneration || oseq < verifiedSeq)
                    {
                        Interlocked.CompareExchange(ref other->State, (int)SlotFree, (int)SlotReading);
                        Interlocked.Increment(ref hdr->ConsumerSkippedOlderCount);
                    }
                    else
                    {
                        Interlocked.CompareExchange(ref other->State, (int)SlotReady, (int)SlotReading);
                    }
                }
            }

            slotIndex = best;
            frameSeq = verifiedSeq;
            stamp = ReadSlotStamp(hdr, expectedSession, best);
            return true;
        }

        return false;
    }

    public static bool TryConsumerRelease(RingHeader* hdr, ulong expectedSession, uint expectedGeneration,
        int slotIndex, ulong frameSeq, long queryWaitUs, long nowUnixMs)
    {
        if (slotIndex is < 0 or >= MaxSlots) return false;
        var slot = hdr->GetSlot(slotIndex);
        if (Interlocked.CompareExchange(ref slot->State, (int)SlotFree, (int)SlotReading) != (int)SlotReading)
            return false;

        if (Volatile.Read(ref hdr->SessionId) == expectedSession &&
            Volatile.Read(ref hdr->Generation) == expectedGeneration)
        {
            while (true)
            {
                var prev = Volatile.Read(ref hdr->ConsumerAckSeq);
                if (frameSeq <= prev) break;
                if (Interlocked.CompareExchange(ref hdr->ConsumerAckSeq, frameSeq, prev) == prev)
                    break;
            }
            Interlocked.Increment(ref hdr->ConsumerConsumedCount);
            if (queryWaitUs >= 0)
                Volatile.Write(ref hdr->ConsumerLastQueryWaitUs, queryWaitUs);
            Volatile.Write(ref hdr->ConsumerHeartbeatMs, nowUnixMs);
        }
        return true;
    }

    /// <summary>
    /// Lock-free Seqlock writer for camera fields (+0x08..+0x4F). Never touches +0x50/+0x58
    /// so the FF14 render thread can update present/period timestamps concurrently without locking.
    /// </summary>
    public static void WriteCameraFastPath(
        CameraFastPath* dst,
        ulong cameraSeq,
        long captureMonoUs,
        uint territoryId,
        uint sceneEpoch,
        bool valid,
        bool cameraCut,
        Vector3 pos,
        Vector3 lookAt,
        Vector3 up,
        float vfovRad,
        float aspect)
    {
        var seq = Volatile.Read(ref dst->Seqlock);
        if ((seq & 1UL) != 0UL) seq++; // Self-heal if previous process crashed mid-write.
        Volatile.Write(ref dst->Seqlock, seq + 1UL);
        Interlocked.MemoryBarrier();

        dst->CameraSeq = cameraSeq;
        dst->CaptureMonoUs = captureMonoUs;
        dst->TerritoryId = territoryId;
        dst->SceneEpoch = sceneEpoch;
        if (valid)
        {
            dst->PosX = pos.X;
            dst->PosY = pos.Y;
            dst->PosZ = pos.Z;
            dst->LookAtX = lookAt.X;
            dst->LookAtY = lookAt.Y;
            dst->LookAtZ = lookAt.Z;
            dst->UpX = up.X;
            dst->UpY = up.Y;
            dst->UpZ = up.Z;
            dst->VfovRad = vfovRad;
            dst->Aspect = aspect;
        }
        dst->Flags = (valid ? CameraFlagValid : 0u) | (valid && cameraCut ? CameraFlagCut : 0u);

        Interlocked.MemoryBarrier();
        Volatile.Write(ref dst->Seqlock, seq + 2UL);
    }

    /// <summary>
    /// Atomic render-thread update for FF14 Blit/Present timestamp and EMA frame period.
    /// </summary>
    public static void WritePresentTiming(CameraFastPath* dst, long presentMonoUs, long periodUs)
    {
        if (periodUs > 0)
            Volatile.Write(ref dst->Ff14PeriodUs, periodUs);
        Interlocked.MemoryBarrier();
        Volatile.Write(ref dst->Ff14PresentUs, presentMonoUs);
    }

    /// <summary>
    /// Lock-free Seqlock reader mirroring rl_camera_fastpath_try_read() in ring_protocol.h.
    /// </summary>
    public static bool TryReadCameraFastPath(CameraFastPath* src, out CameraFastPathSnapshot snapshot)
    {
        snapshot = default;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            var seq0 = Volatile.Read(ref src->Seqlock);
            if (seq0 == 0UL || (seq0 & 1UL) != 0UL) continue;
            Interlocked.MemoryBarrier();

            var camSeq = src->CameraSeq;
            var captureUs = src->CaptureMonoUs;
            var territory = src->TerritoryId;
            var epoch = src->SceneEpoch;
            var pos = new Vector3(src->PosX, src->PosY, src->PosZ);
            var look = new Vector3(src->LookAtX, src->LookAtY, src->LookAtZ);
            var up = new Vector3(src->UpX, src->UpY, src->UpZ);
            var vfov = src->VfovRad;
            var aspect = src->Aspect;
            var flags = src->Flags;

            Interlocked.MemoryBarrier();
            var seq1 = Volatile.Read(ref src->Seqlock);
            if (seq0 == seq1)
            {
                var presentUs = Volatile.Read(ref src->Ff14PresentUs);
                var periodUs = Volatile.Read(ref src->Ff14PeriodUs);
                snapshot = new CameraFastPathSnapshot(
                    seq0, camSeq, captureUs, territory, epoch, pos, look, up, vfov, aspect, flags,
                    presentUs, periodUs);
                return true;
            }
        }
        return false;
    }
}

internal readonly record struct CameraFastPathSnapshot(
    ulong Seqlock,
    ulong CameraSeq,
    long CaptureMonoUs,
    uint TerritoryId,
    uint SceneEpoch,
    Vector3 Position,
    Vector3 LookAt,
    Vector3 Up,
    float VfovRad,
    float Aspect,
    uint Flags,
    long Ff14PresentUs,
    long Ff14PeriodUs)
{
    public bool IsValid => (Flags & GpuRingProtocol.CameraFlagValid) != 0;
    public bool IsCameraCut => (Flags & GpuRingProtocol.CameraFlagCut) != 0;
}

internal readonly record struct GpuRingSession(
    ulong Session,
    uint Generation,
    int SlotCount,
    uint Width,
    uint Height,
    uint DxgiFormat,
    nint Handle0,
    nint Handle1,
    nint Handle2,
    ulong LatestReadySeq,
    uint LatestReadySlot,
    ulong ConsumerAckSeq,
    long HeartbeatAgeMs,
    long Produced,
    long DroppedOverwrite,
    long DroppedBusy,
    long SlotHits,
    long PresentCount,
    long Consumed,
    long SkippedOlder,
    long LastFenceWaitUs,
    long LastQueryWaitUs)
{
    public nint GetHandle(int index) => index switch
    {
        0 => Handle0,
        1 => Handle1,
        2 => Handle2,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };
}
