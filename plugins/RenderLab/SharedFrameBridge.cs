using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.InteropServices;

namespace RenderLab;

/// <summary>
/// Lock-free triple-buffered shared memory bridge between FF14 (Dalamud / Wine or Windows)
/// and an external native renderer (e.g. Linux native wgpu via /dev/shm).
/// </summary>
internal sealed unsafe class SharedFrameBridge : IDisposable
{
    public const uint GameMagic = 0x424C5258;     // "XRLB"
    public const uint RendererMagic = 0x55504757; // "WGPU"
    public const uint ProtocolVersion = 1;

    public const int HeaderBytes = 4096;
    public const int SlotCount = 3;
    public const int SlotBytes = 34 * 1024 * 1024; // Fits up to 3840x2160x4 (33,177,600 B)
    public const long TotalBytes = HeaderBytes + (long)SlotCount * SlotBytes;

    public const uint GameFlagExternalActive = 1u << 0;
    public const uint GameFlagCameraValid = 1u << 1;

    [StructLayout(LayoutKind.Explicit, Size = 552)]
    public struct Header
    {
        // --- Game -> Renderer (0x000..0x0FF) ---
        [FieldOffset(0x00)] public uint Magic;
        [FieldOffset(0x04)] public uint Version;
        [FieldOffset(0x08)] public uint TargetWidth;
        [FieldOffset(0x0C)] public uint TargetHeight;
        [FieldOffset(0x10)] public uint TargetDxgiFormat;
        [FieldOffset(0x14)] public uint GameFlags;
        [FieldOffset(0x18)] public ulong GameFrameSeq;
        [FieldOffset(0x20)] public long GameHeartbeatUnixMs;

        [FieldOffset(0x28)] public float CamPosX;
        [FieldOffset(0x2C)] public float CamPosY;
        [FieldOffset(0x30)] public float CamPosZ;
        [FieldOffset(0x34)] public float CamLookX;
        [FieldOffset(0x38)] public float CamLookY;
        [FieldOffset(0x3C)] public float CamLookZ;
        [FieldOffset(0x40)] public float CamUpX;
        [FieldOffset(0x44)] public float CamUpY;
        [FieldOffset(0x48)] public float CamUpZ;
        [FieldOffset(0x4C)] public float VerticalFovRad;
        [FieldOffset(0x50)] public float AspectRatio;
        [FieldOffset(0x54)] public float NearPlane;
        [FieldOffset(0x58)] public float FarPlane;
        [FieldOffset(0x5C)] public float PlayerPosX;
        [FieldOffset(0x60)] public float PlayerPosY;
        [FieldOffset(0x64)] public float PlayerPosZ;
        [FieldOffset(0x68)] public uint TerritoryType;

        // --- Renderer -> Game (0x100..0x1FF) ---
        [FieldOffset(0x100)] public uint RendererMagic;
        [FieldOffset(0x104)] public uint RendererVersion;
        [FieldOffset(0x108)] public uint ActiveSlot;
        [FieldOffset(0x10C)] public uint FrameWidth;
        [FieldOffset(0x110)] public uint FrameHeight;
        [FieldOffset(0x114)] public uint FrameStrideBytes;
        [FieldOffset(0x118)] public uint FrameDxgiFormat;
        [FieldOffset(0x11C)] public uint RendererFlags;
        [FieldOffset(0x120)] public ulong RendererFrameSeq;
        [FieldOffset(0x128)] public long RendererHeartbeatUnixMs;
        [FieldOffset(0x130)] public ulong EchoGameFrameSeq;

        // GPU transport uses only these control words. Pixel slots remain untouched.
        [FieldOffset(0x200)] public ulong GpuSession;
        [FieldOffset(0x208)] public ulong GpuHandle;
        [FieldOffset(0x210)] public ulong GpuSeq;
        [FieldOffset(0x218)] public ulong GpuAck;
        [FieldOffset(0x220)] public long GpuHeartbeat;
    }

    public readonly struct ExternalFrameView
    {
        public readonly byte* Pixels;
        public readonly uint Width;
        public readonly uint Height;
        public readonly uint StrideBytes;
        public readonly uint DxgiFormat;
        public readonly ulong FrameSeq;
        public readonly long HeartbeatUnixMs;
        public readonly ulong EchoGameFrameSeq;

        public ExternalFrameView(
            byte* pixels,
            uint width,
            uint height,
            uint strideBytes,
            uint dxgiFormat,
            ulong frameSeq,
            long heartbeatUnixMs,
            ulong echoGameFrameSeq)
        {
            Pixels = pixels;
            Width = width;
            Height = height;
            StrideBytes = strideBytes;
            DxgiFormat = dxgiFormat;
            FrameSeq = frameSeq;
            HeartbeatUnixMs = heartbeatUnixMs;
            EchoGameFrameSeq = echoGameFrameSeq;
        }
    }

    private readonly object lifecycleLock = new();
    private MemoryMappedFile? mappedFile;
    private MemoryMappedViewAccessor? accessor;
    private byte* basePtr;
    private int activeReaders;

    public string CurrentPath { get; private set; } = DefaultPath();
    public string? LastError { get; private set; }
    public bool IsMapped => basePtr != null;

    public static string DefaultPath()
    {
        // Under Wine on Linux, Z:\dev\shm maps directly to host /dev/shm (tmpfs).
        if (Directory.Exists(@"Z:\dev\shm"))
            return @"Z:\dev\shm\ffxiv_renderlab.shm";
        return Path.Combine(Path.GetTempPath(), "ffxiv_renderlab.shm");
    }

    public bool Open(string path)
    {
        lock (lifecycleLock)
        {
            CloseLocked();
            CurrentPath = path.Trim();
            LastError = null;
            try
            {
                var dir = Path.GetDirectoryName(CurrentPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                var fs = new FileStream(CurrentPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
                if (fs.Length < TotalBytes)
                    fs.SetLength(TotalBytes);

                var mmf = MemoryMappedFile.CreateFromFile(
                    fs,
                    mapName: null,
                    capacity: TotalBytes,
                    access: MemoryMappedFileAccess.ReadWrite,
                    inheritability: HandleInheritability.None,
                    leaveOpen: false);

                var acc = mmf.CreateViewAccessor(0, TotalBytes, MemoryMappedFileAccess.ReadWrite);
                byte* ptr = null;
                acc.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
                if (ptr == null)
                {
                    acc.Dispose();
                    mmf.Dispose();
                    LastError = "AcquirePointer returned null.";
                    return false;
                }

                mappedFile = mmf;
                accessor = acc;
                basePtr = ptr;

                var hdr = (Header*)ptr;
                hdr->Magic = GameMagic;
                hdr->Version = ProtocolVersion;
                Interlocked.MemoryBarrier();
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                CloseLocked();
                return false;
            }
        }
    }

    public void WriteGameState(
        uint targetWidth,
        uint targetHeight,
        uint targetDxgiFormat,
        bool externalActive,
        ulong frameSeq,
        bool cameraValid,
        Vector3 camPos,
        Vector3 camLook,
        Vector3 camUp,
        float verticalFovRad,
        float aspectRatio,
        float nearPlane,
        float farPlane,
        Vector3 playerPos,
        uint territoryType)
    {
        if (!TryEnterReader(out var ptr)) return;
        try
        {
            var hdr = (Header*)ptr;
            hdr->Magic = GameMagic;
            hdr->Version = ProtocolVersion;
            hdr->TargetWidth = targetWidth;
            hdr->TargetHeight = targetHeight;
            hdr->TargetDxgiFormat = targetDxgiFormat;
            hdr->GameFlags = (externalActive ? GameFlagExternalActive : 0u)
                | (cameraValid ? GameFlagCameraValid : 0u);

            if (cameraValid)
            {
                hdr->CamPosX = camPos.X;
                hdr->CamPosY = camPos.Y;
                hdr->CamPosZ = camPos.Z;
                hdr->CamLookX = camLook.X;
                hdr->CamLookY = camLook.Y;
                hdr->CamLookZ = camLook.Z;
                hdr->CamUpX = camUp.X;
                hdr->CamUpY = camUp.Y;
                hdr->CamUpZ = camUp.Z;
                hdr->VerticalFovRad = verticalFovRad;
                hdr->AspectRatio = aspectRatio;
                hdr->NearPlane = nearPlane;
                hdr->FarPlane = farPlane;
            }

            hdr->PlayerPosX = playerPos.X;
            hdr->PlayerPosY = playerPos.Y;
            hdr->PlayerPosZ = playerPos.Z;
            hdr->TerritoryType = territoryType;
            hdr->GameHeartbeatUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            Interlocked.MemoryBarrier();
            Volatile.Write(ref hdr->GameFrameSeq, frameSeq);
        }
        finally
        {
            ExitReader();
        }
    }

    public void WriteCameraFastPath(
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
        if (!TryEnterReader(out var ptr)) return;
        try
        {
            var cam = (GpuRingProtocol.CameraFastPath*)(ptr + GpuRingProtocol.CameraFastPathShmOffset);
            GpuRingProtocol.WriteCameraFastPath(
                cam, cameraSeq, captureMonoUs, territoryId, sceneEpoch,
                valid, cameraCut, pos, lookAt, up, vfovRad, aspect);
        }
        finally
        {
            ExitReader();
        }
    }

    public void WritePresentTiming(long presentMonoUs, long periodUs)
    {
        if (!TryEnterReader(out var ptr)) return;
        try
        {
            var cam = (GpuRingProtocol.CameraFastPath*)(ptr + GpuRingProtocol.CameraFastPathShmOffset);
            GpuRingProtocol.WritePresentTiming(cam, presentMonoUs, periodUs);
        }
        finally
        {
            ExitReader();
        }
    }

    public bool TryReadCameraFastPath(out CameraFastPathSnapshot snapshot)
    {
        snapshot = default;
        if (!TryEnterReader(out var ptr)) return false;
        try
        {
            var cam = (GpuRingProtocol.CameraFastPath*)(ptr + GpuRingProtocol.CameraFastPathShmOffset);
            return GpuRingProtocol.TryReadCameraFastPath(cam, out snapshot);
        }
        finally
        {
            ExitReader();
        }
    }

    // UE game and render threads each publish an independent sequence-locked block.
    public bool ReadProfile(Span<long> ue, Span<long> marker, out long transitions)
    {
        transitions = 0;
        if (!TryEnterReader(out var ptr)) return false;
        try
        {
            static bool ReadBlock(long* src, Span<long> dst)
            {
                var stamp = Volatile.Read(ref *src);
                if (stamp == 0 || (stamp & 1) != 0) return false;
                new ReadOnlySpan<long>(src, dst.Length).CopyTo(dst);
                Thread.MemoryBarrier();
                return stamp == Volatile.Read(ref *src);
            }
            if (!ReadBlock((long*)(ptr + 0x300), marker)) marker.Clear();
            transitions = Volatile.Read(ref *(long*)(ptr + 0x650));
            return ReadBlock((long*)(ptr + 0x400), ue) && ue[44] == 1;
        }
        finally { ExitReader(); }
    }

    public bool TryGetGpuRingSession(out GpuRingSession info)
    {
        info = default;
        if (!TryEnterReader(out var ptr)) return false;
        try
        {
            var ring = (GpuRingProtocol.RingHeader*)(ptr + GpuRingProtocol.ShmOffset);
            if (Volatile.Read(ref ring->Magic) != GpuRingProtocol.Magic ||
                Volatile.Read(ref ring->ProtocolVersion) != GpuRingProtocol.Version)
                return false;

            var session = Volatile.Read(ref ring->SessionId);
            if (session == 0) return false;
            var flags = Volatile.Read(ref ring->Flags);
            if ((flags & GpuRingProtocol.FlagActive) == 0 ||
                (flags & GpuRingProtocol.FlagShuttingDown) != 0)
                return false;

            var slotCount = (int)Volatile.Read(ref ring->SlotCount);
            if (slotCount is < 1 or > GpuRingProtocol.MaxSlots) return false;

            var generation = Volatile.Read(ref ring->Generation);
            if (generation == 0) return false;

            var width = Volatile.Read(ref ring->Width);
            var height = Volatile.Read(ref ring->Height);
            var format = Volatile.Read(ref ring->DxgiFormat);
            var h0 = (nint)Volatile.Read(ref ring->Slot0.SharedHandle);
            var h1 = slotCount > 1 ? (nint)Volatile.Read(ref ring->Slot1.SharedHandle) : 0;
            var h2 = slotCount > 2 ? (nint)Volatile.Read(ref ring->Slot2.SharedHandle) : 0;
            if (h0 <= 0 || (slotCount > 1 && h1 <= 0) || (slotCount > 2 && h2 <= 0))
                return false;

            var latestSeq = Volatile.Read(ref ring->LatestReadySeq);
            var latestSlot = Volatile.Read(ref ring->LatestReadySlot);
            var ackSeq = Volatile.Read(ref ring->ConsumerAckSeq);
            var hbAge = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Volatile.Read(ref ring->ProducerHeartbeatMs);
            if (hbAge is < -1000 or >= 2000) return false;

            Thread.MemoryBarrier();
            if (session != Volatile.Read(ref ring->SessionId) ||
                generation != Volatile.Read(ref ring->Generation))
                return false;

            info = new GpuRingSession(
                session,
                generation,
                slotCount,
                width,
                height,
                format,
                h0,
                h1,
                h2,
                latestSeq,
                latestSlot,
                ackSeq,
                hbAge,
                Volatile.Read(ref ring->ProducerProducedCount),
                Volatile.Read(ref ring->ProducerDroppedOverwriteCount),
                Volatile.Read(ref ring->ProducerDroppedBusyCount),
                Volatile.Read(ref ring->ProducerSlotHits),
                Volatile.Read(ref ring->ProducerPresentCount),
                Volatile.Read(ref ring->ConsumerConsumedCount),
                Volatile.Read(ref ring->ConsumerSkippedOlderCount),
                Volatile.Read(ref ring->ProducerLastFenceWaitUs),
                Volatile.Read(ref ring->ConsumerLastQueryWaitUs));
            return true;
        }
        finally { ExitReader(); }
    }

    public bool TryClaimGpuRingSlot(ulong session, uint generation, ulong minSeqExclusive,
        out int slotIndex, out ulong frameSeq, out GpuStamp stamp)
    {
        slotIndex = -1;
        frameSeq = 0;
        stamp = default;
        if (!TryEnterReader(out var ptr)) return false;
        try
        {
            var ring = (GpuRingProtocol.RingHeader*)(ptr + GpuRingProtocol.ShmOffset);
            return GpuRingProtocol.TryConsumerClaimLatest(ring, session, generation, minSeqExclusive,
                out slotIndex, out frameSeq, out stamp);
        }
        finally { ExitReader(); }
    }

    public bool ReleaseGpuRingSlot(ulong session, uint generation, int slotIndex, ulong frameSeq, long queryWaitUs)
    {
        if (!TryEnterReader(out var ptr)) return false;
        try
        {
            var ring = (GpuRingProtocol.RingHeader*)(ptr + GpuRingProtocol.ShmOffset);
            return GpuRingProtocol.TryConsumerRelease(ring, session, generation, slotIndex, frameSeq,
                queryWaitUs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        finally { ExitReader(); }
    }

    public bool TryGetGpuFrame(out ulong session, out nint handle, out ulong seq, out ulong ack, out GpuStamp stamp, out long age)
    {
        stamp = default;
        age = -1;
        session = seq = ack = 0;
        handle = 0;
        if (!TryEnterReader(out var ptr)) return false;
        try
        {
            // Prefer 3-slot Ring Buffer v2 header when present and active.
            var ring = (GpuRingProtocol.RingHeader*)(ptr + GpuRingProtocol.ShmOffset);
            if (Volatile.Read(ref ring->Magic) == GpuRingProtocol.Magic &&
                Volatile.Read(ref ring->ProtocolVersion) == GpuRingProtocol.Version)
            {
                var rSession = Volatile.Read(ref ring->SessionId);
                var rFlags = Volatile.Read(ref ring->Flags);
                if (rSession != 0 &&
                    (rFlags & GpuRingProtocol.FlagActive) != 0 &&
                    (rFlags & GpuRingProtocol.FlagShuttingDown) == 0)
                {
                    var rSlots = (int)Volatile.Read(ref ring->SlotCount);
                    var rHandle = (nint)Volatile.Read(ref ring->Slot0.SharedHandle);
                    var rSeq = Volatile.Read(ref ring->LatestReadySeq);
                    var rSlot = Volatile.Read(ref ring->LatestReadySlot);
                    var rAck = Volatile.Read(ref ring->ConsumerAckSeq);
                    var rAge = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Volatile.Read(ref ring->ProducerHeartbeatMs);
                    if (rSlots is >= 1 and <= GpuRingProtocol.MaxSlots && rHandle > 0 && rAge is >= -1000 and < 2000)
                    {
                        if (rSeq > 0 && rSlot < (uint)rSlots)
                            stamp = GpuRingProtocol.ReadSlotStamp(ring, rSession, (int)rSlot);
                        Thread.MemoryBarrier();
                        if (rSession == Volatile.Read(ref ring->SessionId))
                        {
                            session = rSession;
                            handle = rHandle;
                            seq = rSeq;
                            ack = rAck;
                            age = rAge;
                            return true;
                        }
                    }
                    age = rAge;
                    return false;
                }
            }

            // Legacy single-slot fallback (0x200).
            var hdr = (Header*)ptr;
            session = Volatile.Read(ref hdr->GpuSession);
            if (session == 0) return false;
            handle = (nint)Volatile.Read(ref hdr->GpuHandle);
            seq = Volatile.Read(ref hdr->GpuSeq);
            ack = Volatile.Read(ref hdr->GpuAck);
            stamp = *(GpuStamp*)(ptr + 0x228);
            Thread.MemoryBarrier();
            if (stamp.Session != session || stamp.Sequence != seq || seq != Volatile.Read(ref hdr->GpuSeq))
                stamp = default;
            age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Volatile.Read(ref hdr->GpuHeartbeat);
            return age is >= -1000 and < 2000 && handle > 0 && session == Volatile.Read(ref hdr->GpuSession);
        }
        finally { ExitReader(); }
    }

    public bool AcknowledgeGpuFrame(ulong session, ulong seq)
    {
        if (!TryEnterReader(out var ptr)) return false;
        try
        {
            var hdr = (Header*)ptr;
            if (session == Volatile.Read(ref hdr->GpuSession) && seq == Volatile.Read(ref hdr->GpuSeq))
            {
                Volatile.Write(ref hdr->GpuAck, seq);
                return true;
            }
            return false;
        }
        finally { ExitReader(); }
    }

    public bool TryAcquireLatestFrame(out ExternalFrameView view, out bool rendererConnected)
    {
        view = default;
        rendererConnected = false;
        if (!TryEnterReader(out var ptr)) return false;

        var hdr = (Header*)ptr;
        var seq = Volatile.Read(ref hdr->RendererFrameSeq);
        Interlocked.MemoryBarrier();

        var magic = Volatile.Read(ref hdr->RendererMagic);
        var ver = Volatile.Read(ref hdr->RendererVersion);
        var heartbeat = Volatile.Read(ref hdr->RendererHeartbeatUnixMs);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (magic != RendererMagic || ver != ProtocolVersion || seq == 0)
        {
            ExitReader();
            return false;
        }

        rendererConnected = Math.Abs(now - heartbeat) <= 1500;

        var slot = Volatile.Read(ref hdr->ActiveSlot);
        var width = Volatile.Read(ref hdr->FrameWidth);
        var height = Volatile.Read(ref hdr->FrameHeight);
        var stride = Volatile.Read(ref hdr->FrameStrideBytes);
        var format = Volatile.Read(ref hdr->FrameDxgiFormat);
        var echo = Volatile.Read(ref hdr->EchoGameFrameSeq);

        if (slot >= SlotCount || width == 0 || height == 0 || stride < width * 4)
        {
            ExitReader();
            return false;
        }

        var requiredBytes = (long)height * stride;
        if (requiredBytes <= 0 || requiredBytes > SlotBytes)
        {
            ExitReader();
            return false;
        }

        var slotPtr = ptr + HeaderBytes + (nuint)slot * SlotBytes;
        view = new ExternalFrameView(slotPtr, width, height, stride, format, seq, heartbeat, echo);
        // Caller MUST call ReleaseFrameView() after reading pixels!
        return true;
    }

    public void ReleaseFrameView() => ExitReader();

    public void ReadDiagnostics(
        out bool rendererAlive,
        out ulong rendererSeq,
        out uint rendererWidth,
        out uint rendererHeight,
        out uint rendererFormat,
        out ulong echoGameSeq,
        out long heartbeatAgeMs)
    {
        rendererAlive = false;
        rendererSeq = 0;
        rendererWidth = 0;
        rendererHeight = 0;
        rendererFormat = 0;
        echoGameSeq = 0;
        heartbeatAgeMs = -1;

        if (!TryEnterReader(out var ptr)) return;
        try
        {
            var hdr = (Header*)ptr;
            if (Volatile.Read(ref hdr->RendererMagic) != RendererMagic) return;
            rendererSeq = Volatile.Read(ref hdr->RendererFrameSeq);
            Interlocked.MemoryBarrier();
            rendererWidth = Volatile.Read(ref hdr->FrameWidth);
            rendererHeight = Volatile.Read(ref hdr->FrameHeight);
            rendererFormat = Volatile.Read(ref hdr->FrameDxgiFormat);
            echoGameSeq = Volatile.Read(ref hdr->EchoGameFrameSeq);
            var hb = Volatile.Read(ref hdr->RendererHeartbeatUnixMs);
            if (hb > 0)
            {
                heartbeatAgeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - hb;
                rendererAlive = heartbeatAgeMs <= 1500;
            }
        }
        finally
        {
            ExitReader();
        }
    }

    private bool TryEnterReader(out byte* ptr)
    {
        Interlocked.Increment(ref activeReaders);
        ptr = basePtr;
        if (ptr != null) return true;
        Interlocked.Decrement(ref activeReaders);
        return false;
    }

    private void ExitReader() => Interlocked.Decrement(ref activeReaders);

    private void CloseLocked()
    {
        basePtr = null;
        Interlocked.MemoryBarrier();
        var sw = new SpinWait();
        while (Volatile.Read(ref activeReaders) > 0)
            sw.SpinOnce();

        if (accessor is not null)
        {
            accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            accessor.Dispose();
            accessor = null;
        }

        mappedFile?.Dispose();
        mappedFile = null;
    }

    public void Dispose()
    {
        lock (lifecycleLock)
            CloseLocked();
    }
}
