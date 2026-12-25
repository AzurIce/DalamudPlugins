using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace RenderLab.Scene;

internal enum CrowdEntityKind : byte
{
    Unknown = 0,
    LocalPlayer = 1,
    Player = 2,
    BattleNpc = 3,
    EventNpc = 4,
    Mount = 5,
    Companion = 6,
    Weapon = 7,
    Ornament = 8,
    Retainer = 9,
}

internal enum CrowdTier : byte
{
    Near = 0,
    Mid = 1,
    Far = 2,
}

internal enum CrowdPacketType : ushort
{
    PoseFrame = 1,
    AppearanceBatch = 2,
}

[Flags]
internal enum CrowdFrameFlags : ushort
{
    None = 0,
    PacketTypeMask = 0x000F,
    PoseFrame = 0x0001,
    AppearanceBatch = 0x0002,
    EpochReset = 0x0010,
    HasRemovals = 0x0020,
    LivePoseActive = 0x0040,
    HasWrinkleTail = 0x0080,
    WrinkleAsymmetricLR = 0x0100,
}

[Flags]
internal enum CrowdBodyFlags : byte
{
    None = 0,
    IsVisible = 1 << 0,
    IsInCombat = 1 << 1,
    IsWeaponDrawn = 1 << 2,
    IsOffhandDrawn = 1 << 3,
    IsMounted = 1 << 4,
    HasPose = 1 << 5,
    PoseFormatAffine = 1 << 6,
    HasWrinkles = 1 << 7,
}

internal enum CrowdWrinkleMode : byte
{
    Disabled = 0,
    AsymmetricLR = 1,
    Symmetric = 2,
}

internal readonly record struct CrowdStreamOptions(CrowdWrinkleMode WrinkleMode = CrowdWrinkleMode.Disabled)
{
    public bool WrinklesEnabled => WrinkleMode != CrowdWrinkleMode.Disabled;
}

[Flags]
internal enum CrowdVisorFlags : ushort
{
    None = 0,
    VisorToggled = 1 << 0,
    VisorChanging = 1 << 1,
    HatHidden = 1 << 2,
    WeaponHidden = 1 << 3,
    VieraEarsHidden = 1 << 4,
    VieraEarsChanging = 1 << 5,
    HasUmbrella = 1 << 6,
    ReaperEyes = 1 << 7,
    Stealth = 1 << 8,
    CoveredFromRain = 1 << 9,
    FacingCamera = 1 << 10,
}

/// <summary>
/// Compact 3x4 affine bone delta matrix (48 bytes, 12 little-endian float32):
/// Translation (livePos - restPos) + Basis columns (X, Y, Z) in FFXIV native model space.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct CrowdBoneMatrix
{
    public float Tx, Ty, Tz;
    public float BxX, BxY, BxZ;
    public float ByX, ByY, ByZ;
    public float BzX, BzY, BzZ;

    public const int SizeBytes = 48;
}

/// <summary>
/// Fixed 40-byte naturally aligned frame header for both PoseFrame and AppearanceBatch packets.
/// </summary>
internal readonly record struct CrowdFrameHeader(
    uint Magic,
    ushort Version,
    CrowdFrameFlags Flags,
    ulong FrameSeq,
    long TimestampMs,
    uint SceneEpoch,
    ushort TerritoryId,
    ushort BodyCount,
    ushort RemovedCount,
    ushort Reserved,
    uint PayloadBytes)
{
    public CrowdPacketType PacketType => (CrowdPacketType)((ushort)Flags & (ushort)CrowdFrameFlags.PacketTypeMask);
    public bool HasWrinkleTail => (Flags & CrowdFrameFlags.HasWrinkleTail) != 0;
    public bool WrinkleAsymmetricLR => (Flags & (CrowdFrameFlags.HasWrinkleTail | CrowdFrameFlags.WrinkleAsymmetricLR)) ==
        (CrowdFrameFlags.HasWrinkleTail | CrowdFrameFlags.WrinkleAsymmetricLR);
    public ushort WrinkleCount => HasWrinkleTail ? Reserved : (ushort)0;
}

/// <summary>
/// Fixed 80-byte naturally aligned per-body header inside a PoseFrame payload.
/// Immediately followed by BoneCount * 48 bytes of CrowdBoneMatrix data.
/// </summary>
internal struct CrowdBodyRecordHeader
{
    public ulong EntityId;
    public ulong AppearanceHash;
    public ulong OwnerEntityId;
    public Vector3 WorldPos;
    public Quaternion WorldRot;
    public Vector3 Scale;
    public CrowdEntityKind Kind;
    public CrowdTier Tier;
    public byte PartialSkeletonCount;
    public CrowdBodyFlags BodyFlags;
    public ushort BoneCount;
    public CrowdVisorFlags VisorFlags;
    public ushort EmoteId;
    public ushort LipsOverride;
    public float Wetness;
}

/// <summary>
/// Fixed 40-byte header for each appearance entry inside an AppearanceBatch payload.
/// Followed by BoneNamesBytes of packed [uint8 len][ascii] bone names, then AppearanceJsonBytes of UTF-8 JSON.
/// </summary>
internal struct CrowdAppearanceEntryHeader
{
    public ulong EntityId;
    public ulong AppearanceHash;
    public ulong OwnerEntityId;
    public CrowdEntityKind Kind;
    public byte ModelType;
    public ushort RaceSexId;
    public ushort BoneCount;
    public ushort Reserved;
    public uint BoneNamesBytes;
    public uint AppearanceJsonBytes;
}

internal readonly struct DecodedCrowdBody
{
    public readonly CrowdBodyRecordHeader Header;
    public readonly int BonesByteOffset;
    public readonly int WrinkleByteOffset;
    public readonly bool WrinkleIsAsymmetric;

    public DecodedCrowdBody(in CrowdBodyRecordHeader header, int bonesByteOffset, int wrinkleByteOffset = -1, bool wrinkleIsAsymmetric = false)
    {
        Header = header;
        BonesByteOffset = bonesByteOffset;
        WrinkleByteOffset = wrinkleByteOffset;
        WrinkleIsAsymmetric = wrinkleIsAsymmetric;
    }

    public bool HasWrinkles => WrinkleByteOffset >= 0;

    public ReadOnlySpan<CrowdBoneMatrix> GetBones(ReadOnlySpan<byte> frame)
    {
        if (Header.BoneCount == 0) return ReadOnlySpan<CrowdBoneMatrix>.Empty;
        var slice = frame.Slice(BonesByteOffset, Header.BoneCount * CrowdBoneMatrix.SizeBytes);
        return MemoryMarshal.Cast<byte, CrowdBoneMatrix>(slice);
    }

    public bool TryReadWrinkles(ReadOnlySpan<byte> frame, out FacialWrinkleWeights weights, bool validateFinite = true)
    {
        if (WrinkleByteOffset < 0)
        {
            weights = default;
            return false;
        }
        return WrinkleIsAsymmetric
            ? FacialWrinkleWeights.TryReadAsymmetricFp16(frame.Slice(WrinkleByteOffset), out weights, validateFinite)
            : FacialWrinkleWeights.TryReadSymmetricFp16(frame.Slice(WrinkleByteOffset), out weights, validateFinite);
    }
}

internal readonly struct DecodedCrowdAppearance
{
    public readonly CrowdAppearanceEntryHeader Header;
    public readonly int BoneNamesByteOffset;
    public readonly int AppearanceJsonByteOffset;

    public DecodedCrowdAppearance(in CrowdAppearanceEntryHeader header, int boneNamesByteOffset, int appearanceJsonByteOffset)
    {
        Header = header;
        BoneNamesByteOffset = boneNamesByteOffset;
        AppearanceJsonByteOffset = appearanceJsonByteOffset;
    }

    public ReadOnlySpan<byte> GetPackedBoneNames(ReadOnlySpan<byte> frame) =>
        frame.Slice(BoneNamesByteOffset, (int)Header.BoneNamesBytes);

    public ReadOnlySpan<byte> GetAppearanceJsonUtf8(ReadOnlySpan<byte> frame) =>
        frame.Slice(AppearanceJsonByteOffset, (int)Header.AppearanceJsonBytes);
}

internal enum CrowdDecodeError
{
    Ok = 0,
    TruncatedHeader,
    BadMagic,
    UnsupportedVersion,
    UnknownPacketType,
    PayloadTooLarge,
    TruncatedPayload,
    InvalidBodyCount,
    InvalidBoneCount,
    NonFiniteFloat,
    TrailingBytes,
    InvalidAppearanceEntry,
    InvalidWrinkleTail,
}

/// <summary>
/// Pooled binary packet wrapper for zero-GC handoff from framework thread to TCP sender.
/// </summary>
internal readonly struct PooledCrowdPacket
{
    public readonly byte[] Buffer;
    public readonly int Length;
    public readonly long SceneEpoch;
    public readonly long Sequence;
    public readonly bool IsAppearance;

    public PooledCrowdPacket(byte[] buffer, int length, long sceneEpoch, long sequence, bool isAppearance)
    {
        Buffer = buffer;
        Length = length;
        SceneEpoch = sceneEpoch;
        Sequence = sequence;
        IsAppearance = isAppearance;
    }

    public void Return()
    {
        if (Buffer != null)
            ArrayPool<byte>.Shared.Return(Buffer);
    }
}

/// <summary>
/// Compact Little-Endian binary protocol ("RLBD" v1) for 50-body crowd pose and appearance sync.
/// All encoding paths write into caller-supplied or ArrayPool buffers with zero steady-state allocations.
/// </summary>
internal static class CrowdBinaryProtocol
{
    // ASCII "RLBD" in Little-Endian: 'R'=0x52, 'L'=0x4C, 'B'=0x42, 'D'=0x44
    public const uint Magic = 0x44424C52u;
    public const ushort ProtocolVersion = 1;
    public const int DefaultPortOffset = 4; // 47162 + 4 = 47166
    public const int DefaultPort = 47166;

    public const int FrameHeaderSize = 40;
    public const int BodyRecordHeaderSize = 80;
    public const int AppearanceEntryHeaderSize = 40;
    public const int MaxBonesPerBody = 512;
    public const int MaxBodiesPerFrame = 256;
    public const int MaxRemovalsPerFrame = 512;
    public const uint MaxPayloadBytes = 4 * 1024 * 1024; // 4 MiB hard cap

    public static int ResolveCrowdPort(int basePort) =>
        basePort is > 0 and <= 65535 - DefaultPortOffset ? basePort + DefaultPortOffset : 0;

    /// <summary>
    /// Deterministic 64-bit FNV-1a hash over UTF-8 appearance JSON and packed bone name table.
    /// Never returns 0 when valid (maps 0 -> 1 so 0 is reserved for absent appearance).
    /// </summary>
    public static ulong ComputeAppearanceHash(ReadOnlySpan<byte> appearanceJsonUtf8, ReadOnlySpan<byte> packedBoneNames)
    {
        const ulong OffsetBasis = 14695981039346656037UL;
        const ulong Prime = 1099511628211UL;
        ulong hash = OffsetBasis;
        for (int i = 0; i < appearanceJsonUtf8.Length; i++)
        {
            hash ^= appearanceJsonUtf8[i];
            hash *= Prime;
        }
        hash ^= 0xFF;
        hash *= Prime;
        for (int i = 0; i < packedBoneNames.Length; i++)
        {
            hash ^= packedBoneNames[i];
            hash *= Prime;
        }
        return hash == 0 ? 1UL : hash;
    }

    public static ulong ComputeBytesHash(ReadOnlySpan<byte> data)
    {
        const ulong OffsetBasis = 14695981039346656037UL;
        const ulong Prime = 1099511628211UL;
        ulong hash = OffsetBasis;
        for (int i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= Prime;
        }
        return hash;
    }

    /// <summary>
    /// Packs ASCII bone names into [uint8 len][ascii...] wire format and computes a hash.
    /// </summary>
    public static int PackBoneNames(ReadOnlySpan<string> boneNames, Span<byte> destination, out ulong tableHash)
    {
        int offset = 0;
        for (int i = 0; i < boneNames.Length; i++)
        {
            var name = boneNames[i];
            if (string.IsNullOrEmpty(name) || name.Length > 40)
                throw new ArgumentException($"Invalid bone name length: {name?.Length ?? 0}");
            destination[offset++] = (byte)name.Length;
            int written = Encoding.ASCII.GetBytes(name.AsSpan(), destination[offset..]);
            offset += written;
        }
        tableHash = ComputeBytesHash(destination[..offset]);
        return offset;
    }

    /// <summary>
    /// Unpacks [uint8 len][ascii...] bone names into a destination list. Returns false if malformed.
    /// </summary>
    public static bool TryUnpackBoneNames(ReadOnlySpan<byte> packed, int expectedCount, List<string> output)
    {
        output.Clear();
        int offset = 0;
        for (int i = 0; i < expectedCount; i++)
        {
            if (offset >= packed.Length) return false;
            int len = packed[offset++];
            if (len is < 1 or > 40 || packed.Length - offset < len) return false;
            var slice = packed.Slice(offset, len);
            for (int j = 0; j < len; j++)
            {
                byte c = slice[j];
                if (!((c >= (byte)'a' && c <= (byte)'z') ||
                      (c >= (byte)'A' && c <= (byte)'Z') ||
                      (c >= (byte)'0' && c <= (byte)'9') ||
                      c == (byte)'_'))
                    return false;
            }
            output.Add(Encoding.ASCII.GetString(slice));
            offset += len;
        }
        return offset == packed.Length;
    }

    /// <summary>
    /// Reusable, zero-GC streaming encoder for building PoseFrame and AppearanceBatch packets
    /// directly into an ArrayPool&lt;byte&gt; buffer.
    /// </summary>
    internal sealed class FrameBuilder
    {
        private readonly ushort[] wrinkleScratch = new ushort[MaxBodiesPerFrame * LiveWrinkles.WeightCount];
        private byte[]? buffer;
        private int cursor;
        private ushort bodyCount;
        private ushort removedCount;
        private ushort wrinkleCount;
        private CrowdWrinkleMode wrinkleMode;
        private CrowdFrameFlags flags;
        private ulong frameSeq;
        private long timestampMs;
        private uint sceneEpoch;
        private ushort territoryId;
        private bool active;

        public int CurrentLength => cursor;
        public int BodyCount => bodyCount;
        public int RemovedCount => removedCount;
        public int WrinkleCount => wrinkleCount;

        public void BeginPoseFrame(
            ulong seq,
            long tsMs,
            uint epoch,
            ushort territory,
            CrowdFrameFlags extraFlags,
            int initialCapacity = 64 * 1024,
            CrowdWrinkleMode wrinkleMode = CrowdWrinkleMode.Disabled)
        {
            const CrowdFrameFlags managedMask = CrowdFrameFlags.PacketTypeMask |
                CrowdFrameFlags.HasWrinkleTail | CrowdFrameFlags.WrinkleAsymmetricLR;
            Begin(CrowdFrameFlags.PoseFrame | (extraFlags & ~managedMask),
                seq, tsMs, epoch, territory, initialCapacity, wrinkleMode);
        }

        public void BeginAppearanceBatch(
            ulong seq,
            long tsMs,
            uint epoch,
            ushort territory,
            CrowdFrameFlags extraFlags,
            int initialCapacity = 32 * 1024)
        {
            const CrowdFrameFlags managedMask = CrowdFrameFlags.PacketTypeMask |
                CrowdFrameFlags.HasWrinkleTail | CrowdFrameFlags.WrinkleAsymmetricLR;
            Begin(CrowdFrameFlags.AppearanceBatch | (extraFlags & ~managedMask),
                seq, tsMs, epoch, territory, initialCapacity, CrowdWrinkleMode.Disabled);
        }

        private void Begin(
            CrowdFrameFlags f,
            ulong seq,
            long tsMs,
            uint epoch,
            ushort territory,
            int initialCapacity,
            CrowdWrinkleMode mode)
        {
            Discard();
            int cap = Math.Max(FrameHeaderSize + 1024, initialCapacity);
            buffer = ArrayPool<byte>.Shared.Rent(cap);
            cursor = FrameHeaderSize;
            bodyCount = 0;
            removedCount = 0;
            wrinkleCount = 0;
            wrinkleMode = mode;
            flags = f;
            frameSeq = seq;
            timestampMs = tsMs;
            sceneEpoch = epoch;
            territoryId = territory;
            active = true;
        }

        public void WriteBody(in CrowdBodyRecordHeader body, ReadOnlySpan<float> boneFloats)
        {
            if ((body.BodyFlags & CrowdBodyFlags.HasWrinkles) != 0)
            {
                var clean = body;
                clean.BodyFlags &= ~CrowdBodyFlags.HasWrinkles;
                WriteBodyInternal(in clean, boneFloats);
                return;
            }
            WriteBodyInternal(in body, boneFloats);
        }

        public void WriteBody(
            in CrowdBodyRecordHeader body,
            ReadOnlySpan<float> boneFloats,
            in FacialWrinkleWeights wrinkles,
            bool emitWrinkles)
        {
            if (!active) throw new InvalidOperationException("FrameBuilder not active.");
            if (wrinkleMode == CrowdWrinkleMode.Disabled || !emitWrinkles)
            {
                WriteBody(in body, boneFloats);
                return;
            }

            if (bodyCount >= MaxBodiesPerFrame)
                throw new InvalidOperationException("Exceeded MaxBodiesPerFrame.");

            var tagged = body;
            tagged.BodyFlags |= CrowdBodyFlags.HasWrinkles;
            WriteBodyInternal(in tagged, boneFloats);

            if (wrinkleMode == CrowdWrinkleMode.AsymmetricLR)
                wrinkles.WriteAsymmetricFp16Bits(wrinkleScratch.AsSpan(wrinkleCount * LiveWrinkles.WeightCount, LiveWrinkles.WeightCount));
            else
                wrinkles.WriteSymmetricFp16Bits(wrinkleScratch.AsSpan(wrinkleCount * LiveWrinkles.ChannelCount, LiveWrinkles.ChannelCount));
            wrinkleCount++;
        }

        public void WriteBody(in CrowdBodyRecordHeader body, ReadOnlySpan<CrowdBoneMatrix> bones)
        {
            WriteBody(in body, MemoryMarshal.Cast<CrowdBoneMatrix, float>(bones));
        }

        public void WriteBody(
            in CrowdBodyRecordHeader body,
            ReadOnlySpan<CrowdBoneMatrix> bones,
            in FacialWrinkleWeights wrinkles,
            bool emitWrinkles)
        {
            WriteBody(in body, MemoryMarshal.Cast<CrowdBoneMatrix, float>(bones), in wrinkles, emitWrinkles);
        }

        private void WriteBodyInternal(in CrowdBodyRecordHeader body, ReadOnlySpan<float> boneFloats)
        {
            if (!active) throw new InvalidOperationException("FrameBuilder not active.");
            int boneBytes = body.BoneCount * CrowdBoneMatrix.SizeBytes;
            if (boneFloats.Length < body.BoneCount * 12)
                throw new ArgumentException("Insufficient bone float count.");
            if (body.BoneCount > MaxBonesPerBody)
                throw new ArgumentOutOfRangeException(nameof(body.BoneCount));
            if (bodyCount >= MaxBodiesPerFrame)
                throw new InvalidOperationException("Exceeded MaxBodiesPerFrame.");

            EnsureCapacity(BodyRecordHeaderSize + boneBytes);
            var span = buffer!.AsSpan(cursor);

            WriteBodyHeader(span, in body);
            cursor += BodyRecordHeaderSize;

            if (boneBytes > 0)
            {
                var srcBytes = MemoryMarshal.AsBytes(boneFloats[..(body.BoneCount * 12)]);
                if (BitConverter.IsLittleEndian)
                {
                    srcBytes.CopyTo(buffer!.AsSpan(cursor, boneBytes));
                }
                else
                {
                    var dst = buffer!.AsSpan(cursor, boneBytes);
                    for (int i = 0; i < body.BoneCount * 12; i++)
                        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(i * 4, 4), boneFloats[i]);
                }
                cursor += boneBytes;
            }
            bodyCount++;
        }

        public void WriteRemovals(ReadOnlySpan<ulong> removedEntityIds)
        {
            if (!active) throw new InvalidOperationException("FrameBuilder not active.");
            if (removedEntityIds.Length == 0) return;
            int count = Math.Min(removedEntityIds.Length, MaxRemovalsPerFrame - removedCount);
            if (count <= 0) return;
            EnsureCapacity(count * 8);
            var span = buffer!.AsSpan(cursor);
            for (int i = 0; i < count; i++)
                BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(i * 8, 8), removedEntityIds[i]);
            cursor += count * 8;
            removedCount += (ushort)count;
            flags |= CrowdFrameFlags.HasRemovals;
        }

        public void WriteAppearance(
            in CrowdAppearanceEntryHeader entry,
            ReadOnlySpan<byte> packedBoneNames,
            ReadOnlySpan<byte> appearanceJsonUtf8)
        {
            if (!active) throw new InvalidOperationException("FrameBuilder not active.");
            if (bodyCount >= MaxBodiesPerFrame)
                throw new InvalidOperationException("Exceeded MaxBodiesPerFrame.");
            int totalEntry = AppearanceEntryHeaderSize + packedBoneNames.Length + appearanceJsonUtf8.Length;
            EnsureCapacity(totalEntry);
            var span = buffer!.AsSpan(cursor);

            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(0, 8), entry.EntityId);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(8, 8), entry.AppearanceHash);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(16, 8), entry.OwnerEntityId);
            span[24] = (byte)entry.Kind;
            span[25] = entry.ModelType;
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(26, 2), entry.RaceSexId);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(28, 2), entry.BoneCount);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(30, 2), entry.Reserved);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(32, 4), (uint)packedBoneNames.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(36, 4), (uint)appearanceJsonUtf8.Length);
            cursor += AppearanceEntryHeaderSize;

            if (!packedBoneNames.IsEmpty)
            {
                packedBoneNames.CopyTo(buffer!.AsSpan(cursor));
                cursor += packedBoneNames.Length;
            }
            if (!appearanceJsonUtf8.IsEmpty)
            {
                appearanceJsonUtf8.CopyTo(buffer!.AsSpan(cursor));
                cursor += appearanceJsonUtf8.Length;
            }
            bodyCount++;
        }

        public void SetSequence(ulong seq) => frameSeq = seq;

        /// <summary>
        /// Finalizes the 40-byte frame header and transfers ownership of the pooled buffer.
        /// Caller MUST call PooledCrowdPacket.Return() when finished.
        /// </summary>
        public PooledCrowdPacket Finish()
        {
            if (!active || buffer == null) throw new InvalidOperationException("FrameBuilder not active.");

            ushort reserved = 0;
            if (wrinkleMode != CrowdWrinkleMode.Disabled && wrinkleCount > 0)
            {
                bool asymmetric = wrinkleMode == CrowdWrinkleMode.AsymmetricLR;
                int countU16 = wrinkleCount * (asymmetric ? LiveWrinkles.WeightCount : LiveWrinkles.ChannelCount);
                int tailBytes = countU16 * sizeof(ushort);
                EnsureCapacity(tailBytes);
                if (BitConverter.IsLittleEndian)
                {
                    MemoryMarshal.AsBytes(wrinkleScratch.AsSpan(0, countU16)).CopyTo(buffer.AsSpan(cursor, tailBytes));
                }
                else
                {
                    var dst = buffer.AsSpan(cursor, tailBytes);
                    for (int i = 0; i < countU16; i++)
                        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(i * 2, 2), wrinkleScratch[i]);
                }
                cursor += tailBytes;
                flags |= CrowdFrameFlags.HasWrinkleTail;
                if (asymmetric)
                    flags |= CrowdFrameFlags.WrinkleAsymmetricLR;
                reserved = wrinkleCount;
            }

            uint payloadBytes = (uint)(cursor - FrameHeaderSize);
            if (payloadBytes > MaxPayloadBytes)
            {
                Discard();
                throw new InvalidOperationException($"Crowd frame payload {payloadBytes} exceeds MaxPayloadBytes {MaxPayloadBytes}.");
            }
            WriteFrameHeader(buffer.AsSpan(0, FrameHeaderSize), new CrowdFrameHeader(
                Magic,
                ProtocolVersion,
                flags,
                frameSeq,
                timestampMs,
                sceneEpoch,
                territoryId,
                bodyCount,
                removedCount,
                reserved,
                payloadBytes));

            var isAppearance = ((ushort)flags & (ushort)CrowdFrameFlags.PacketTypeMask) == (ushort)CrowdPacketType.AppearanceBatch;
            var packet = new PooledCrowdPacket(buffer, cursor, sceneEpoch, (long)frameSeq, isAppearance);
            buffer = null;
            cursor = 0;
            wrinkleCount = 0;
            wrinkleMode = CrowdWrinkleMode.Disabled;
            active = false;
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
            bodyCount = 0;
            removedCount = 0;
            wrinkleCount = 0;
            wrinkleMode = CrowdWrinkleMode.Disabled;
            active = false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EnsureCapacity(int additionalBytes)
        {
            int needed = cursor + additionalBytes;
            if (buffer!.Length >= needed) return;
            int nextCap = Math.Max(needed, buffer.Length * 2);
            var bigger = ArrayPool<byte>.Shared.Rent(nextCap);
            Buffer.BlockCopy(buffer, 0, bigger, 0, cursor);
            ArrayPool<byte>.Shared.Return(buffer);
            buffer = bigger;
        }
    }

    public static void WriteFrameHeader(Span<byte> dst, in CrowdFrameHeader h)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0, 4), h.Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(4, 2), h.Version);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(6, 2), (ushort)h.Flags);
        BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(8, 8), h.FrameSeq);
        BinaryPrimitives.WriteInt64LittleEndian(dst.Slice(16, 8), h.TimestampMs);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(24, 4), h.SceneEpoch);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(28, 2), h.TerritoryId);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(30, 2), h.BodyCount);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(32, 2), h.RemovedCount);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(34, 2), h.Reserved);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(36, 4), h.PayloadBytes);
    }

    public static CrowdDecodeError TryReadFrameHeader(ReadOnlySpan<byte> src, out CrowdFrameHeader header)
    {
        header = default;
        if (src.Length < FrameHeaderSize) return CrowdDecodeError.TruncatedHeader;
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(0, 4));
        if (magic != Magic) return CrowdDecodeError.BadMagic;
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(4, 2));
        if (version != ProtocolVersion) return CrowdDecodeError.UnsupportedVersion;
        var flags = (CrowdFrameFlags)BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(6, 2));
        var pktType = (CrowdPacketType)((ushort)flags & (ushort)CrowdFrameFlags.PacketTypeMask);
        if (pktType is not (CrowdPacketType.PoseFrame or CrowdPacketType.AppearanceBatch))
            return CrowdDecodeError.UnknownPacketType;
        ulong seq = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(8, 8));
        long ts = BinaryPrimitives.ReadInt64LittleEndian(src.Slice(16, 8));
        uint epoch = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(24, 4));
        ushort territory = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(28, 2));
        ushort bodies = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(30, 2));
        ushort removed = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(32, 2));
        ushort reserved = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(34, 2));
        uint payloadBytes = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(36, 4));
        if (payloadBytes > MaxPayloadBytes) return CrowdDecodeError.PayloadTooLarge;
        if (bodies > MaxBodiesPerFrame || removed > MaxRemovalsPerFrame) return CrowdDecodeError.InvalidBodyCount;

        header = new CrowdFrameHeader(magic, version, flags, seq, ts, epoch, territory, bodies, removed, reserved, payloadBytes);
        return CrowdDecodeError.Ok;
    }

    public static CrowdDecodeError TryDecodePoseFrame(
        ReadOnlySpan<byte> frame,
        out CrowdFrameHeader header,
        List<DecodedCrowdBody> bodies,
        List<ulong> removedIds,
        bool validateFiniteFloats = true)
    {
        bodies.Clear();
        removedIds.Clear();
        var err = TryReadFrameHeader(frame, out header);
        if (err != CrowdDecodeError.Ok) return err;
        if (header.PacketType != CrowdPacketType.PoseFrame) return CrowdDecodeError.UnknownPacketType;

        int expectedTotal = FrameHeaderSize + (int)header.PayloadBytes;
        if (frame.Length < expectedTotal) return CrowdDecodeError.TruncatedPayload;
        if (frame.Length > expectedTotal) return CrowdDecodeError.TrailingBytes;

        int offset = FrameHeaderSize;
        int flaggedWrinkleBodies = 0;
        for (int i = 0; i < header.BodyCount; i++)
        {
            if (expectedTotal - offset < BodyRecordHeaderSize) return CrowdDecodeError.TruncatedPayload;
            var rec = ReadBodyHeader(frame.Slice(offset, BodyRecordHeaderSize));
            offset += BodyRecordHeaderSize;

            if (rec.BoneCount > MaxBonesPerBody) return CrowdDecodeError.InvalidBoneCount;
            if (validateFiniteFloats && !IsBodyHeaderFinite(in rec)) return CrowdDecodeError.NonFiniteFloat;
            if ((rec.BodyFlags & CrowdBodyFlags.HasWrinkles) != 0) flaggedWrinkleBodies++;

            int boneBytes = rec.BoneCount * CrowdBoneMatrix.SizeBytes;
            if (expectedTotal - offset < boneBytes) return CrowdDecodeError.TruncatedPayload;

            if (validateFiniteFloats && boneBytes > 0)
            {
                var floats = MemoryMarshal.Cast<byte, float>(frame.Slice(offset, boneBytes));
                for (int f = 0; f < floats.Length; f++)
                    if (!float.IsFinite(floats[f])) return CrowdDecodeError.NonFiniteFloat;
            }

            bodies.Add(new DecodedCrowdBody(in rec, offset));
            offset += boneBytes;
        }

        int removedBytes = header.RemovedCount * 8;
        if (expectedTotal - offset < removedBytes) return CrowdDecodeError.TruncatedPayload;
        for (int i = 0; i < header.RemovedCount; i++)
        {
            removedIds.Add(BinaryPrimitives.ReadUInt64LittleEndian(frame.Slice(offset, 8)));
            offset += 8;
        }

        if (!header.HasWrinkleTail)
        {
            if (flaggedWrinkleBodies != 0) return CrowdDecodeError.InvalidWrinkleTail;
            return offset == expectedTotal ? CrowdDecodeError.Ok : CrowdDecodeError.TrailingBytes;
        }

        int wrinkleCount = header.Reserved;
        if (wrinkleCount > header.BodyCount || wrinkleCount != flaggedWrinkleBodies)
            return CrowdDecodeError.InvalidWrinkleTail;

        bool asymmetric = header.WrinkleAsymmetricLR;
        int entryU16 = asymmetric ? LiveWrinkles.WeightCount : LiveWrinkles.ChannelCount;
        int entryBytes = entryU16 * sizeof(ushort);
        int wrinkleBytes = wrinkleCount * entryBytes;
        if (expectedTotal - offset < wrinkleBytes) return CrowdDecodeError.TruncatedPayload;
        if (expectedTotal - offset > wrinkleBytes) return CrowdDecodeError.TrailingBytes;

        for (int i = 0; i < bodies.Count; i++)
        {
            var body = bodies[i];
            if ((body.Header.BodyFlags & CrowdBodyFlags.HasWrinkles) == 0) continue;
            if (validateFiniteFloats)
            {
                for (int k = 0; k < entryU16; k++)
                {
                    ushort bits = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(offset + k * 2, 2));
                    if (!Half.IsFinite(BitConverter.UInt16BitsToHalf(bits)))
                        return CrowdDecodeError.NonFiniteFloat;
                }
            }
            bodies[i] = new DecodedCrowdBody(in body.Header, body.BonesByteOffset, offset, asymmetric);
            offset += entryBytes;
        }

        return offset == expectedTotal ? CrowdDecodeError.Ok : CrowdDecodeError.TrailingBytes;
    }

    public static CrowdDecodeError TryDecodeAppearanceBatch(
        ReadOnlySpan<byte> frame,
        out CrowdFrameHeader header,
        List<DecodedCrowdAppearance> entries)
    {
        entries.Clear();
        var err = TryReadFrameHeader(frame, out header);
        if (err != CrowdDecodeError.Ok) return err;
        if (header.PacketType != CrowdPacketType.AppearanceBatch) return CrowdDecodeError.UnknownPacketType;
        if (header.RemovedCount != 0) return CrowdDecodeError.InvalidAppearanceEntry;

        int expectedTotal = FrameHeaderSize + (int)header.PayloadBytes;
        if (frame.Length < expectedTotal) return CrowdDecodeError.TruncatedPayload;
        if (frame.Length > expectedTotal) return CrowdDecodeError.TrailingBytes;

        int offset = FrameHeaderSize;
        for (int i = 0; i < header.BodyCount; i++)
        {
            if (expectedTotal - offset < AppearanceEntryHeaderSize) return CrowdDecodeError.TruncatedPayload;
            var s = frame.Slice(offset, AppearanceEntryHeaderSize);
            var entry = new CrowdAppearanceEntryHeader
            {
                EntityId = BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(0, 8)),
                AppearanceHash = BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(8, 8)),
                OwnerEntityId = BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(16, 8)),
                Kind = (CrowdEntityKind)s[24],
                ModelType = s[25],
                RaceSexId = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(26, 2)),
                BoneCount = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(28, 2)),
                Reserved = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(30, 2)),
                BoneNamesBytes = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(32, 4)),
                AppearanceJsonBytes = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(36, 4)),
            };
            offset += AppearanceEntryHeaderSize;

            if (entry.BoneCount > MaxBonesPerBody) return CrowdDecodeError.InvalidBoneCount;
            long remaining = expectedTotal - offset;
            long entryBytes = (long)entry.BoneNamesBytes + entry.AppearanceJsonBytes;
            if (entryBytes > remaining) return CrowdDecodeError.TruncatedPayload;

            int boneNamesOffset = offset;
            offset += (int)entry.BoneNamesBytes;
            int jsonOffset = offset;
            offset += (int)entry.AppearanceJsonBytes;

            entries.Add(new DecodedCrowdAppearance(in entry, boneNamesOffset, jsonOffset));
        }

        return offset == expectedTotal ? CrowdDecodeError.Ok : CrowdDecodeError.TrailingBytes;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteBodyHeader(Span<byte> dst, in CrowdBodyRecordHeader b)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(0, 8), b.EntityId);
        BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(8, 8), b.AppearanceHash);
        BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(16, 8), b.OwnerEntityId);
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(24, 4), b.WorldPos.X);
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(28, 4), b.WorldPos.Y);
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(32, 4), b.WorldPos.Z);
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(36, 4), b.WorldRot.X);
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(40, 4), b.WorldRot.Y);
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(44, 4), b.WorldRot.Z);
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(48, 4), b.WorldRot.W);
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(52, 4), b.Scale.X);
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(56, 4), b.Scale.Y);
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(60, 4), b.Scale.Z);
        dst[64] = (byte)b.Kind;
        dst[65] = (byte)b.Tier;
        dst[66] = b.PartialSkeletonCount;
        dst[67] = (byte)b.BodyFlags;
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(68, 2), b.BoneCount);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(70, 2), (ushort)b.VisorFlags);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(72, 2), b.EmoteId);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(74, 2), b.LipsOverride);
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(76, 4), b.Wetness);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static CrowdBodyRecordHeader ReadBodyHeader(ReadOnlySpan<byte> src) => new()
    {
        EntityId = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(0, 8)),
        AppearanceHash = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(8, 8)),
        OwnerEntityId = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(16, 8)),
        WorldPos = new Vector3(
            BinaryPrimitives.ReadSingleLittleEndian(src.Slice(24, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(src.Slice(28, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(src.Slice(32, 4))),
        WorldRot = new Quaternion(
            BinaryPrimitives.ReadSingleLittleEndian(src.Slice(36, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(src.Slice(40, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(src.Slice(44, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(src.Slice(48, 4))),
        Scale = new Vector3(
            BinaryPrimitives.ReadSingleLittleEndian(src.Slice(52, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(src.Slice(56, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(src.Slice(60, 4))),
        Kind = (CrowdEntityKind)src[64],
        Tier = (CrowdTier)src[65],
        PartialSkeletonCount = src[66],
        BodyFlags = (CrowdBodyFlags)src[67],
        BoneCount = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(68, 2)),
        VisorFlags = (CrowdVisorFlags)BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(70, 2)),
        EmoteId = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(72, 2)),
        LipsOverride = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(74, 2)),
        Wetness = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(76, 4)),
    };

    private static bool IsBodyHeaderFinite(in CrowdBodyRecordHeader b) =>
        float.IsFinite(b.WorldPos.X) && float.IsFinite(b.WorldPos.Y) && float.IsFinite(b.WorldPos.Z) &&
        float.IsFinite(b.WorldRot.X) && float.IsFinite(b.WorldRot.Y) && float.IsFinite(b.WorldRot.Z) && float.IsFinite(b.WorldRot.W) &&
        float.IsFinite(b.Scale.X) && float.IsFinite(b.Scale.Y) && float.IsFinite(b.Scale.Z) &&
        float.IsFinite(b.Wetness);
}
