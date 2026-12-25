using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;

namespace RenderLab.Scene;

internal enum VfxEventKind : byte
{
    Spawn = 1,
    Update = 2,
    FadeOut = 3,
    Remove = 4,
}

internal enum VfxSourceKind : byte
{
    Unknown = 0,
    WorldStatic = 1,
    ActorData = 2,
    Layout = 3,
}

[Flags]
internal enum VfxFrameFlags : ushort
{
    None = 0,
    FullSnapshot = 1 << 0,
    EpochReset = 1 << 1,
    HasPathDefs = 1 << 2,
    HasEvents = 1 << 3,
}

[Flags]
internal enum VfxInstanceFlags : ushort
{
    None = 0,
    IsVisible = 1 << 0,
    IsFadingOut = 1 << 1,
    HasCaster = 1 << 2,
    HasTarget = 1 << 3,
    HasColorTint = 1 << 4,
    UsesCasterFallbackPos = 1 << 5,
}

/// <summary>
/// Fixed 40-byte naturally aligned header for every RLVX v1 binary frame.
/// </summary>
internal readonly record struct VfxFrameHeader(
    uint Magic,
    ushort Version,
    VfxFrameFlags Flags,
    ulong FrameSeq,
    long TimestampMs,
    uint SceneEpoch,
    ushort TerritoryId,
    ushort PathDefCount,
    ushort EventCount,
    ushort ActiveCount,
    uint PayloadBytes);

/// <summary>
/// Fixed 96-byte naturally aligned event record inside an RLVX v1 frame payload.
/// </summary>
internal struct VfxEventRecord
{
    public ulong VfxId;
    public ulong CasterEntityId;
    public ulong TargetEntityId;
    public uint PathId;
    public VfxEventKind EventKind;
    public VfxSourceKind SourceKind;
    public VfxInstanceFlags Flags;
    public Vector3 WorldPos;
    public Quaternion WorldRot;
    public Vector3 Scale;
    public Vector4 ColorTint;
    public float Speed;
    public float ElapsedSec;
}

internal readonly struct DecodedVfxPathDef
{
    public readonly uint PathId;
    public readonly int Utf8ByteOffset;
    public readonly ushort Utf8ByteLength;

    public DecodedVfxPathDef(uint pathId, int utf8ByteOffset, ushort utf8ByteLength)
    {
        PathId = pathId;
        Utf8ByteOffset = utf8ByteOffset;
        Utf8ByteLength = utf8ByteLength;
    }

    public ReadOnlySpan<byte> GetPathUtf8(ReadOnlySpan<byte> frame) =>
        frame.Slice(Utf8ByteOffset, Utf8ByteLength);

    public string GetPathString(ReadOnlySpan<byte> frame) =>
        Encoding.UTF8.GetString(GetPathUtf8(frame));
}

internal enum VfxDecodeError
{
    Ok = 0,
    TruncatedHeader,
    BadMagic,
    UnsupportedVersion,
    UnknownFlags,
    PayloadTooLarge,
    TruncatedPayload,
    InvalidPathDefCount,
    InvalidEventCount,
    InvalidPathDef,
    InvalidEventKind,
    InvalidEventRecord,
    NonFiniteFloat,
    TrailingBytes,
}

/// <summary>
/// Pooled binary packet wrapper for zero-GC handoff from framework thread to TCP sender.
/// </summary>
internal readonly struct PooledVfxPacket
{
    public readonly byte[] Buffer;
    public readonly int Length;
    public readonly long SceneEpoch;
    public readonly long Sequence;
    public readonly bool IsFullSnapshot;

    public PooledVfxPacket(byte[] buffer, int length, long sceneEpoch, long sequence, bool isFullSnapshot)
    {
        Buffer = buffer;
        Length = length;
        SceneEpoch = sceneEpoch;
        Sequence = sequence;
        IsFullSnapshot = isFullSnapshot;
    }

    public void Return()
    {
        if (Buffer != null)
            ArrayPool<byte>.Shared.Return(Buffer);
    }
}

/// <summary>
/// Compact Little-Endian binary protocol ("RLVX" v1) for real-time AVFX lifecycle sync.
/// Wire layout:
///   [40-byte VfxFrameHeader]
///   [PathDef 0 .. PathDefCount-1]   (8-byte header + UTF-8 bytes + 0..7 zero pad to 8B)
///   [VfxEventRecord 0 .. EventCount-1] (fixed 96-byte records, 8-byte aligned)
/// All encoding paths reuse ArrayPool buffers with zero steady-state managed allocations.
/// </summary>
internal static class VfxStreamProtocol
{
    // ASCII "RLVX" in Little-Endian: 'R'=0x52, 'L'=0x4C, 'V'=0x56, 'X'=0x58
    public const uint Magic = 0x58564C52u;
    public const ushort ProtocolVersion = 1;
    public const int DefaultPortOffset = 5; // 47162 + 5 = 47167
    public const int DefaultPort = 47167;

    public const int FrameHeaderSize = 40;
    public const int PathDefHeaderSize = 8;
    public const int EventRecordSize = 96;

    public const int MaxPayloadBytes = 2 * 1024 * 1024;
    public const int MaxPathDefsPerFrame = 512;
    public const int MaxEventsPerFrame = 1024;
    public const int MaxPathLengthBytes = 256;

    private const ushort ValidFrameFlagsMask =
        (ushort)(VfxFrameFlags.FullSnapshot | VfxFrameFlags.EpochReset | VfxFrameFlags.HasPathDefs | VfxFrameFlags.HasEvents);

    public static int ResolveVfxPort(int basePort) =>
        basePort is >= 1 and <= (65535 - DefaultPortOffset) ? basePort + DefaultPortOffset : 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Align8(int value) => (value + 7) & ~7;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFinite(float v) => float.IsFinite(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFinite(in Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFinite(in Vector4 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) && float.IsFinite(v.W);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFinite(in Quaternion q) =>
        float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W);

    public static void WriteFrameHeader(Span<byte> dst, in VfxFrameHeader h)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst[0..4], h.Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[4..6], h.Version);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[6..8], (ushort)h.Flags);
        BinaryPrimitives.WriteUInt64LittleEndian(dst[8..16], h.FrameSeq);
        BinaryPrimitives.WriteInt64LittleEndian(dst[16..24], h.TimestampMs);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[24..28], h.SceneEpoch);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[28..30], h.TerritoryId);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[30..32], h.PathDefCount);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[32..34], h.EventCount);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[34..36], h.ActiveCount);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[36..40], h.PayloadBytes);
    }

    public static VfxDecodeError TryReadFrameHeader(ReadOnlySpan<byte> src, out VfxFrameHeader header)
    {
        header = default;
        if (src.Length < FrameHeaderSize) return VfxDecodeError.TruncatedHeader;

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(src[0..4]);
        if (magic != Magic) return VfxDecodeError.BadMagic;

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(src[4..6]);
        if (version != ProtocolVersion) return VfxDecodeError.UnsupportedVersion;

        ushort rawFlags = BinaryPrimitives.ReadUInt16LittleEndian(src[6..8]);
        if ((rawFlags & ~ValidFrameFlagsMask) != 0) return VfxDecodeError.UnknownFlags;

        ulong seq = BinaryPrimitives.ReadUInt64LittleEndian(src[8..16]);
        long ts = BinaryPrimitives.ReadInt64LittleEndian(src[16..24]);
        uint epoch = BinaryPrimitives.ReadUInt32LittleEndian(src[24..28]);
        ushort territory = BinaryPrimitives.ReadUInt16LittleEndian(src[28..30]);
        ushort pathDefCount = BinaryPrimitives.ReadUInt16LittleEndian(src[30..32]);
        ushort eventCount = BinaryPrimitives.ReadUInt16LittleEndian(src[32..34]);
        ushort activeCount = BinaryPrimitives.ReadUInt16LittleEndian(src[34..36]);
        uint payloadBytes = BinaryPrimitives.ReadUInt32LittleEndian(src[36..40]);

        if (payloadBytes > MaxPayloadBytes) return VfxDecodeError.PayloadTooLarge;
        if (pathDefCount > MaxPathDefsPerFrame) return VfxDecodeError.InvalidPathDefCount;
        if (eventCount > MaxEventsPerFrame) return VfxDecodeError.InvalidEventCount;

        header = new VfxFrameHeader(
            magic, version, (VfxFrameFlags)rawFlags, seq, ts, epoch, territory,
            pathDefCount, eventCount, activeCount, payloadBytes);
        return VfxDecodeError.Ok;
    }

    public static void WriteEventRecord(Span<byte> dst, in VfxEventRecord r)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(dst[0..8], r.VfxId);
        BinaryPrimitives.WriteUInt64LittleEndian(dst[8..16], r.CasterEntityId);
        BinaryPrimitives.WriteUInt64LittleEndian(dst[16..24], r.TargetEntityId);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[24..28], r.PathId);
        dst[28] = (byte)r.EventKind;
        dst[29] = (byte)r.SourceKind;
        BinaryPrimitives.WriteUInt16LittleEndian(dst[30..32], (ushort)r.Flags);

        BinaryPrimitives.WriteSingleLittleEndian(dst[32..36], r.WorldPos.X);
        BinaryPrimitives.WriteSingleLittleEndian(dst[36..40], r.WorldPos.Y);
        BinaryPrimitives.WriteSingleLittleEndian(dst[40..44], r.WorldPos.Z);

        BinaryPrimitives.WriteSingleLittleEndian(dst[44..48], r.WorldRot.X);
        BinaryPrimitives.WriteSingleLittleEndian(dst[48..52], r.WorldRot.Y);
        BinaryPrimitives.WriteSingleLittleEndian(dst[52..56], r.WorldRot.Z);
        BinaryPrimitives.WriteSingleLittleEndian(dst[56..60], r.WorldRot.W);

        BinaryPrimitives.WriteSingleLittleEndian(dst[60..64], r.Scale.X);
        BinaryPrimitives.WriteSingleLittleEndian(dst[64..68], r.Scale.Y);
        BinaryPrimitives.WriteSingleLittleEndian(dst[68..72], r.Scale.Z);

        BinaryPrimitives.WriteSingleLittleEndian(dst[72..76], r.ColorTint.X);
        BinaryPrimitives.WriteSingleLittleEndian(dst[76..80], r.ColorTint.Y);
        BinaryPrimitives.WriteSingleLittleEndian(dst[80..84], r.ColorTint.Z);
        BinaryPrimitives.WriteSingleLittleEndian(dst[84..88], r.ColorTint.W);

        BinaryPrimitives.WriteSingleLittleEndian(dst[88..92], r.Speed);
        BinaryPrimitives.WriteSingleLittleEndian(dst[92..96], r.ElapsedSec);
    }

    public static VfxDecodeError TryReadEventRecord(ReadOnlySpan<byte> src, out VfxEventRecord record)
    {
        record = default;
        if (src.Length < EventRecordSize) return VfxDecodeError.TruncatedPayload;

        ulong vfxId = BinaryPrimitives.ReadUInt64LittleEndian(src[0..8]);
        ulong caster = BinaryPrimitives.ReadUInt64LittleEndian(src[8..16]);
        ulong target = BinaryPrimitives.ReadUInt64LittleEndian(src[16..24]);
        uint pathId = BinaryPrimitives.ReadUInt32LittleEndian(src[24..28]);
        byte rawKind = src[28];
        byte rawSource = src[29];
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(src[30..32]);

        if (rawKind is < (byte)VfxEventKind.Spawn or > (byte)VfxEventKind.Remove)
            return VfxDecodeError.InvalidEventKind;
        var kind = (VfxEventKind)rawKind;
        if (vfxId == 0) return VfxDecodeError.InvalidEventRecord;
        if (kind != VfxEventKind.Remove && pathId == 0) return VfxDecodeError.InvalidEventRecord;

        var pos = new Vector3(
            BinaryPrimitives.ReadSingleLittleEndian(src[32..36]),
            BinaryPrimitives.ReadSingleLittleEndian(src[36..40]),
            BinaryPrimitives.ReadSingleLittleEndian(src[40..44]));
        var rot = new Quaternion(
            BinaryPrimitives.ReadSingleLittleEndian(src[44..48]),
            BinaryPrimitives.ReadSingleLittleEndian(src[48..52]),
            BinaryPrimitives.ReadSingleLittleEndian(src[52..56]),
            BinaryPrimitives.ReadSingleLittleEndian(src[56..60]));
        var scale = new Vector3(
            BinaryPrimitives.ReadSingleLittleEndian(src[60..64]),
            BinaryPrimitives.ReadSingleLittleEndian(src[64..68]),
            BinaryPrimitives.ReadSingleLittleEndian(src[68..72]));
        var tint = new Vector4(
            BinaryPrimitives.ReadSingleLittleEndian(src[72..76]),
            BinaryPrimitives.ReadSingleLittleEndian(src[76..80]),
            BinaryPrimitives.ReadSingleLittleEndian(src[80..84]),
            BinaryPrimitives.ReadSingleLittleEndian(src[84..88]));
        float speed = BinaryPrimitives.ReadSingleLittleEndian(src[88..92]);
        float elapsed = BinaryPrimitives.ReadSingleLittleEndian(src[92..96]);

        if (!IsFinite(in pos) || !IsFinite(in rot) || !IsFinite(in scale) ||
            !IsFinite(in tint) || !IsFinite(speed) || !IsFinite(elapsed))
            return VfxDecodeError.NonFiniteFloat;

        record = new VfxEventRecord
        {
            VfxId = vfxId,
            CasterEntityId = caster,
            TargetEntityId = target,
            PathId = pathId,
            EventKind = kind,
            SourceKind = (VfxSourceKind)rawSource,
            Flags = (VfxInstanceFlags)flags,
            WorldPos = pos,
            WorldRot = rot,
            Scale = scale,
            ColorTint = tint,
            Speed = speed,
            ElapsedSec = elapsed,
        };
        return VfxDecodeError.Ok;
    }

    public static VfxDecodeError TryDecodeFrame(
        ReadOnlySpan<byte> frame,
        out VfxFrameHeader header,
        List<DecodedVfxPathDef> pathDefs,
        List<VfxEventRecord> events)
    {
        pathDefs.Clear();
        events.Clear();

        var err = TryReadFrameHeader(frame, out header);
        if (err != VfxDecodeError.Ok) return err;

        long totalExpected = FrameHeaderSize + (long)header.PayloadBytes;
        if (frame.Length < totalExpected) return VfxDecodeError.TruncatedPayload;
        if (frame.Length > totalExpected) return VfxDecodeError.TrailingBytes;

        int cursor = FrameHeaderSize;
        int end = (int)totalExpected;

        for (int i = 0; i < header.PathDefCount; i++)
        {
            if (end - cursor < PathDefHeaderSize) return VfxDecodeError.TruncatedPayload;
            uint pathId = BinaryPrimitives.ReadUInt32LittleEndian(frame.Slice(cursor, 4));
            ushort utf8Len = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(cursor + 4, 2));
            ushort reserved = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(cursor + 6, 2));
            if (pathId == 0 || utf8Len == 0 || utf8Len > MaxPathLengthBytes || reserved != 0)
                return VfxDecodeError.InvalidPathDef;

            int entryBytes = PathDefHeaderSize + Align8(utf8Len);
            if (end - cursor < entryBytes) return VfxDecodeError.TruncatedPayload;

            int strOffset = cursor + PathDefHeaderSize;
            var strBytes = frame.Slice(strOffset, utf8Len);
            for (int k = 0; k < strBytes.Length; k++)
                if (strBytes[k] < 0x20) return VfxDecodeError.InvalidPathDef;

            pathDefs.Add(new DecodedVfxPathDef(pathId, strOffset, utf8Len));
            cursor += entryBytes;
        }

        long eventsBytes = (long)header.EventCount * EventRecordSize;
        if (end - cursor < eventsBytes) return VfxDecodeError.TruncatedPayload;
        if (end - cursor > eventsBytes) return VfxDecodeError.TrailingBytes;

        for (int i = 0; i < header.EventCount; i++)
        {
            err = TryReadEventRecord(frame.Slice(cursor, EventRecordSize), out var rec);
            if (err != VfxDecodeError.Ok) return err;
            events.Add(rec);
            cursor += EventRecordSize;
        }

        return cursor == end ? VfxDecodeError.Ok : VfxDecodeError.TrailingBytes;
    }

    /// <summary>
    /// Reusable pooled binary encoder for RLVX v1 frames.
    /// All PathDefs must be written before EventRecords to maintain strict wire order with zero double buffering.
    /// </summary>
    internal sealed class FrameBuilder
    {
        private byte[]? buffer;
        private int cursor;
        private ulong frameSeq;
        private long timestampMs;
        private uint sceneEpoch;
        private ushort territoryId;
        private VfxFrameFlags flags;
        private ushort pathDefCount;
        private ushort eventCount;
        private ushort activeCount;

        public ushort PathDefCount => pathDefCount;
        public ushort EventCount => eventCount;
        public bool HasContent => pathDefCount > 0 || eventCount > 0 ||
            (flags & (VfxFrameFlags.FullSnapshot | VfxFrameFlags.EpochReset)) != 0;

        public void BeginFrame(
            ulong seq,
            long tsMs,
            uint epoch,
            ushort territory,
            VfxFrameFlags baseFlags,
            ushort activeVfxCount = 0,
            int initialCapacity = 8192)
        {
            Discard();
            buffer = ArrayPool<byte>.Shared.Rent(Math.Max(initialCapacity, FrameHeaderSize + 1024));
            cursor = FrameHeaderSize;
            frameSeq = seq;
            timestampMs = tsMs;
            sceneEpoch = epoch;
            territoryId = territory;
            flags = baseFlags & ~(VfxFrameFlags.HasPathDefs | VfxFrameFlags.HasEvents);
            pathDefCount = 0;
            eventCount = 0;
            activeCount = activeVfxCount;
        }

        public void SetSequence(ulong seq) => frameSeq = seq;
        public void SetActiveCount(ushort count) => activeCount = count;

        public bool WritePathDef(uint pathId, string path)
        {
            if (buffer == null || eventCount > 0)
                throw new InvalidOperationException("WritePathDef must be called after BeginFrame and before WriteEvent.");
            if (pathId == 0 || string.IsNullOrEmpty(path) || pathDefCount >= MaxPathDefsPerFrame)
                return false;

            int maxUtf8 = Encoding.UTF8.GetMaxByteCount(path.Length);
            if (maxUtf8 > MaxPathLengthBytes * 3) return false;

            Span<byte> utf8Scratch = stackalloc byte[MaxPathLengthBytes];
            int utf8Len;
            if (Encoding.UTF8.GetByteCount(path) > MaxPathLengthBytes) return false;
            utf8Len = Encoding.UTF8.GetBytes(path.AsSpan(), utf8Scratch);
            if (utf8Len <= 0 || utf8Len > MaxPathLengthBytes) return false;

            int alignedLen = Align8(utf8Len);
            int entrySize = PathDefHeaderSize + alignedLen;
            if ((cursor - FrameHeaderSize) + entrySize > MaxPayloadBytes) return false;

            EnsureCapacity(cursor + entrySize);
            var dst = buffer.AsSpan(cursor, entrySize);
            BinaryPrimitives.WriteUInt32LittleEndian(dst[0..4], pathId);
            BinaryPrimitives.WriteUInt16LittleEndian(dst[4..6], (ushort)utf8Len);
            BinaryPrimitives.WriteUInt16LittleEndian(dst[6..8], 0);
            utf8Scratch[..utf8Len].CopyTo(dst.Slice(PathDefHeaderSize, utf8Len));
            if (alignedLen > utf8Len)
                dst.Slice(PathDefHeaderSize + utf8Len, alignedLen - utf8Len).Clear();

            cursor += entrySize;
            pathDefCount++;
            flags |= VfxFrameFlags.HasPathDefs;
            return true;
        }

        public bool WriteEvent(in VfxEventRecord record)
        {
            if (buffer == null)
                throw new InvalidOperationException("BeginFrame must be called before WriteEvent.");
            if (eventCount >= MaxEventsPerFrame) return false;
            if ((cursor - FrameHeaderSize) + EventRecordSize > MaxPayloadBytes) return false;

            EnsureCapacity(cursor + EventRecordSize);
            WriteEventRecord(buffer.AsSpan(cursor, EventRecordSize), in record);
            cursor += EventRecordSize;
            eventCount++;
            flags |= VfxFrameFlags.HasEvents;
            return true;
        }

        public PooledVfxPacket Finish()
        {
            if (buffer == null)
                throw new InvalidOperationException("No active RLVX frame.");

            uint payloadBytes = (uint)(cursor - FrameHeaderSize);
            var header = new VfxFrameHeader(
                Magic, ProtocolVersion, flags, frameSeq, timestampMs,
                sceneEpoch, territoryId, pathDefCount, eventCount, activeCount, payloadBytes);
            WriteFrameHeader(buffer.AsSpan(0, FrameHeaderSize), in header);

            var packet = new PooledVfxPacket(
                buffer, cursor, sceneEpoch, (long)frameSeq,
                (flags & VfxFrameFlags.FullSnapshot) != 0);
            buffer = null;
            cursor = 0;
            pathDefCount = 0;
            eventCount = 0;
            return packet;
        }

        public void Discard()
        {
            if (buffer != null)
            {
                ArrayPool<byte>.Shared.Return(buffer);
                buffer = null;
            }
            cursor = 0;
            pathDefCount = 0;
            eventCount = 0;
        }

        private void EnsureCapacity(int required)
        {
            if (buffer!.Length >= required) return;
            int nextSize = buffer.Length * 2;
            while (nextSize < required) nextSize *= 2;
            var grown = ArrayPool<byte>.Shared.Rent(nextSize);
            Buffer.BlockCopy(buffer, 0, grown, 0, cursor);
            ArrayPool<byte>.Shared.Return(buffer);
            buffer = grown;
        }
    }
}
