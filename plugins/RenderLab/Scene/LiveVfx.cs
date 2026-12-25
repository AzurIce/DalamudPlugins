using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace RenderLab.Scene;

/// <summary>
/// Version-verified, 100% read-only runtime VfxData + ApricotPool reader.
/// Mirrors LiveSky and LiveEnvState's module SHA-256 + code-digest safety gate:
/// - Zero hooks, zero detours, zero memory writes.
/// - All unexposed native reads go through ReadProcessMemory(-1, ...) with pointer,
///   alignment, cycle, and torn-read (_Mysize) guards.
/// - Unsupported client patches safely degrade to "unsupported-client" without ever
///   touching module memory, leaving SDK-typed VfxLayoutInstance + World::VfxObject intact.
/// </summary>
internal static class LiveVfx
{
    // Verified global RVAs on ffxiv_dx11.exe 2026.11.25.0000.0000:
    //   0x2A97740 : std::set<VfxData*>::_Myhead (inserted in VfxData::Ctor 0x140390880, erased in Dtor 0x14040B520)
    //   0x2A97748 : std::set<VfxData*>::_Mysize
    //   0x2A98C98 : ApricotPool* (2048 slots of stride 0x88 starting at base + 0x2000)
    internal const int VfxDataSetHeadRva = 0x2A97740;
    internal const int VfxDataSetSizeRva = 0x2A97748;
    internal const int ApricotPoolBaseRva = 0x2A98C98;

    // Verified VfxData (0x1E0 bytes) offsets:
    internal const int VfxDataSize = 0x1E0;
    internal const int VfxDataMatrixOffset = 0x10;
    internal const int VfxDataCasterObjIdxOffset = 0x58;
    internal const int VfxDataTargetObjIdx0Offset = 0x60;
    internal const int VfxDataTargetCountOffset = 0xE0;
    internal const int VfxDataCasterEntityIdOffset = 0x128;
    internal const int VfxDataTargetEntityId0Offset = 0x130;
    internal const int VfxDataResourceInstanceOffset = 0x1B8;

    // Verified VfxResourceInstance (0xD0 bytes) offsets:
    internal const int VfxResourceInstanceSize = 0xD0;
    internal const int VfxResInstObjectOffset = 0x08;
    internal const int VfxResInstMatrixOffset = 0x20;
    internal const int VfxResInstApricotHandleOffset = 0x60;
    internal const int VfxResInstSpeedOffset = 0x70;
    internal const int VfxResInstScaleOffset = 0x90;
    internal const int VfxResInstColorOffset = 0xA0;
    internal const int VfxResInstFlagsOffset = 0xC4;

    // Verified VfxResourceObject (0x20) & ApricotResourceHandle offsets (also in FFXIVClientStructs 15.0.4.2):
    internal const int VfxResObjHandleOffset = 0x18;
    internal const int ApricotHandleFileNameOffset = 0x48;
    internal const int StdStringSize = 0x20;

    // Verified ApricotPool slot layout (base + 0x2000 + slot * 0x88, max 2048 slots):
    internal const int ApricotPoolSlotsOffset = 0x2000;
    internal const int ApricotSlotStride = 0x88;
    internal const int ApricotMaxSlots = 0x800;
    internal const int ApricotSlotInstancePtrOffset = 0x30;
    internal const int ApricotSlotFlags56Offset = 0x56;
    internal const int ApricotSlotState58Offset = 0x58;
    internal const int ApricotSlotGenerationOffset = 0x60;

    // MSVC std::_Tree_node<VfxData*, void*> layout (0x28 bytes):
    //   +0x00 _Left, +0x08 _Parent, +0x10 _Right, +0x18 _Color, +0x19 _Isnil, +0x20 _Myval
    internal const int TreeNodeSize = 0x28;
    internal const int MaxTreeNodes = 2048;

    private static readonly Lazy<Task<Module>> CheckedModule = new(() => Task.Run(FindVerifiedModule));

    internal readonly record struct Module(
        string Status,
        string? Client = null,
        nint VfxDataSetHead = 0,
        nint VfxDataSetSize = 0,
        nint ApricotPoolBase = 0);

    internal readonly record struct RawVfxSample(
        ulong VfxId,
        ulong NativePtr,
        ulong ApricotHandle,
        string Path,
        Vector3 Position,
        Quaternion Rotation,
        Vector3 Scale,
        Vector4 ColorTint,
        float Speed,
        ulong CasterEntityId,
        ulong TargetEntityId,
        bool IsFadingOut,
        bool IsDead,
        bool HasExplicitTransform);

    internal readonly record struct CaptureStatus(string Status, string? Client, int Count);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern unsafe int ReadProcessMemory(nint process, nint address, byte* buffer, nuint size, out nuint read);

    private static unsafe bool TryRead(nint address, Span<byte> output)
    {
        fixed (byte* buffer = output)
            return ReadProcessMemory(-1, address, buffer, (nuint)output.Length, out var actual) != 0 &&
                actual == (nuint)output.Length;
    }

    private static Module FindVerifiedModule()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            using var module = process.MainModule;
            if (module is null || !module.ModuleName.Equals("ffxiv_dx11.exe", StringComparison.OrdinalIgnoreCase))
                return new("wrong-module");
            using var exe = File.OpenRead(module.FileName);
            return Verify(Convert.ToHexString(SHA256.HashData(exe)), module.BaseAddress, TryRead);
        }
        catch
        {
            return new("verification-error");
        }
    }

    internal static Module Verify(string sha256, nint image, LiveSky.Reader read)
    {
        bool Matches(int rva, int size, string digest)
        {
            Span<byte> bytes = stackalloc byte[size];
            return read(image + rva, bytes) && Convert.ToHexString(SHA256.HashData(bytes)) == digest;
        }

        switch (sha256)
        {
            case "15A24E8E26491B0CD0CB210897B8CC3540B786CF9D982E4102F6681FEFDB3FB4":
                // VfxData::Ctor (0x390880), VfxData::Dtor (0x40B520), VfxData caster/target setters (0x38B540),
                // VfxResourceInstance::Ctor (0x38E290), VfxResourceInstance::SetColor (0x38F940),
                // Apricot::SetTransform (0x379610), ApricotPoolBase fade/trigger cleanup (0x393A72).
                if (!Matches(0x390880, 0x138, "89139E466D03E9F0D69697D695E125CE35377218269D2EDE5075944C0CE47CE3") ||
                    !Matches(0x40B520, 0x0B0, "803FD87E9F284D9B5F813F421C42A8072D10999BD6ABDE960D6AD821D8A7E3E7") ||
                    !Matches(0x38B540, 0x0E0, "81C61DB7ACB05B8B7FC81AD54BAD1D585DABB62548E21AC6A48F20892DAFBE1C") ||
                    !Matches(0x38E290, 0x150, "03545A3DEB80088B001ED09521EEF8101CD1D7A74C1BFA992EBD9B83F63A5929") ||
                    !Matches(0x38F940, 0x045, "C9F09CD60F8E184375FCE6DE4DFEC0FFA87EA6A072F28A659593CE73B4034C19") ||
                    !Matches(0x379610, 0x0B0, "09AF6D02CE7C9334F19C51FE7A865A5EB542B84180D5D430275B90A908A9C193") ||
                    !Matches(0x393A72, 0x060, "D1F9C1CDECAD60939BCB8DAC24EF1F1983F70BCDC8C7B733EF358339D11C575A"))
                    return new("code-mismatch", "2026.11.25");

                return new(
                    "verified",
                    "2026.11.25",
                    image + VfxDataSetHeadRva,
                    image + VfxDataSetSizeRva,
                    image + ApricotPoolBaseRva);
            default:
                return new("unsupported-client");
        }
    }

    public static CaptureStatus Copy(
        List<RawVfxSample> output,
        HashSet<nint> visitedScratch,
        List<nint> stackScratch,
        Dictionary<nint, string> pathCache)
    {
        output.Clear();
        var task = CheckedModule.Value;
        if (!task.IsCompletedSuccessfully)
            return new("verifying", null, 0);
        return Capture(task.Result, TryRead, output, visitedScratch, stackScratch, pathCache);
    }

    internal static CaptureStatus Capture(
        Module module,
        LiveSky.Reader read,
        List<RawVfxSample> output,
        HashSet<nint> visitedScratch,
        List<nint> stackScratch,
        Dictionary<nint, string> pathCache)
    {
        output.Clear();
        if (module.Status != "verified")
            return new(module.Status, module.Client, 0);

        Span<byte> qword = stackalloc byte[8];
        if (!read(module.VfxDataSetHead, qword)) return new("head-read", module.Client, 0);
        nint head = (nint)BinaryPrimitives.ReadInt64LittleEndian(qword);
        if (!read(module.VfxDataSetSize, qword)) return new("size-read", module.Client, 0);
        ulong sizeBefore = BinaryPrimitives.ReadUInt64LittleEndian(qword);

        if (sizeBefore == 0)
            return new("verified", module.Client, 0);
        if (sizeBefore > MaxTreeNodes || !IsValidPointer(head))
            return new("invalid-tree", module.Client, 0);

        nint apricotPool = 0;
        if (module.ApricotPoolBase != 0 && read(module.ApricotPoolBase, qword))
        {
            var candidate = (nint)BinaryPrimitives.ReadInt64LittleEndian(qword);
            if (IsValidPointer(candidate)) apricotPool = candidate;
        }

        Span<byte> headNode = stackalloc byte[TreeNodeSize];
        if (!read(head, headNode)) return new("head-node-read", module.Client, 0);
        if (headNode[0x19] == 0) return new("invalid-head-nil", module.Client, 0);

        nint root = (nint)BinaryPrimitives.ReadInt64LittleEndian(headNode[0x08..0x10]);
        if (!IsValidPointer(root) || root == head)
            return new("verified", module.Client, 0);

        visitedScratch.Clear();
        stackScratch.Clear();
        stackScratch.Add(root);

        Span<byte> nodeBuf = stackalloc byte[TreeNodeSize];
        Span<byte> vfxDataBuf = stackalloc byte[VfxDataSize];
        Span<byte> resInstBuf = stackalloc byte[VfxResourceInstanceSize];
        Span<byte> resObjBuf = stackalloc byte[0x20];
        Span<byte> stdStrBuf = stackalloc byte[StdStringSize];
        Span<byte> slotBuf = stackalloc byte[ApricotSlotStride];
        Span<byte> strBytes = stackalloc byte[VfxStreamProtocol.MaxPathLengthBytes];
        Span<float> mat12 = stackalloc float[12];

        int nodesVisited = 0;
        while (stackScratch.Count > 0)
        {
            nint node = stackScratch[^1];
            stackScratch.RemoveAt(stackScratch.Count - 1);

            if (node == head || !IsValidPointer(node)) continue;
            if (!visitedScratch.Add(node))
            {
                output.Clear();
                return new("tree-cycle", module.Client, 0);
            }
            if (++nodesVisited > MaxTreeNodes)
            {
                output.Clear();
                return new("tree-overflow", module.Client, 0);
            }

            if (!read(node, nodeBuf))
            {
                output.Clear();
                return new("unstable", module.Client, 0);
            }
            if (nodeBuf[0x19] != 0) continue; // _Isnil sentinel

            nint left = (nint)BinaryPrimitives.ReadInt64LittleEndian(nodeBuf[0x00..0x08]);
            nint right = (nint)BinaryPrimitives.ReadInt64LittleEndian(nodeBuf[0x10..0x18]);
            nint vfxPtr = (nint)BinaryPrimitives.ReadInt64LittleEndian(nodeBuf[0x20..0x28]);

            if (right != head && IsValidPointer(right)) stackScratch.Add(right);
            if (left != head && IsValidPointer(left)) stackScratch.Add(left);

            if (!IsValidPointer(vfxPtr)) continue;
            if (TryReadVfxDataEntry(
                    vfxPtr, apricotPool, read,
                    vfxDataBuf, resInstBuf, resObjBuf, stdStrBuf, slotBuf, strBytes, mat12,
                    pathCache, out var sample))
            {
                output.Add(sample);
            }
        }

        // Torn-read check: verify _Myhead and _Mysize did not change during traversal.
        if (!read(module.VfxDataSetHead, qword) || (nint)BinaryPrimitives.ReadInt64LittleEndian(qword) != head ||
            !read(module.VfxDataSetSize, qword) || BinaryPrimitives.ReadUInt64LittleEndian(qword) != sizeBefore)
        {
            output.Clear();
            return new("unstable", module.Client, 0);
        }

        return new("verified", module.Client, output.Count);
    }

    private static bool TryReadVfxDataEntry(
        nint vfxPtr,
        nint apricotPool,
        LiveSky.Reader read,
        Span<byte> vfxDataBuf,
        Span<byte> resInstBuf,
        Span<byte> resObjBuf,
        Span<byte> stdStrBuf,
        Span<byte> slotBuf,
        Span<byte> strBytes,
        Span<float> mat12,
        Dictionary<nint, string> pathCache,
        out RawVfxSample sample)
    {
        sample = default;
        if (!read(vfxPtr, vfxDataBuf)) return false;

        nint resInstPtr = (nint)BinaryPrimitives.ReadInt64LittleEndian(vfxDataBuf.Slice(VfxDataResourceInstanceOffset, 8));
        if (!IsValidPointer(resInstPtr)) return false;
        if (!read(resInstPtr, resInstBuf)) return false;

        nint resObjPtr = (nint)BinaryPrimitives.ReadInt64LittleEndian(resInstBuf.Slice(VfxResInstObjectOffset, 8));
        if (!IsValidPointer(resObjPtr)) return false;
        if (!read(resObjPtr, resObjBuf)) return false;

        nint handlePtr = (nint)BinaryPrimitives.ReadInt64LittleEndian(resObjBuf.Slice(VfxResObjHandleOffset, 8));
        if (!IsValidPointer(handlePtr)) return false;

        string? path = TryReadResourcePath(handlePtr, read, stdStrBuf, strBytes, pathCache);
        if (string.IsNullOrEmpty(path)) return false;

        ulong apricotHandle = BinaryPrimitives.ReadUInt64LittleEndian(resInstBuf.Slice(VfxResInstApricotHandleOffset, 8));
        float speed = BinaryPrimitives.ReadSingleLittleEndian(resInstBuf.Slice(VfxResInstSpeedOffset, 4));
        if (!float.IsFinite(speed) || speed is < 0f or > 64f) speed = 1f;

        var resScale = new Vector3(
            BinaryPrimitives.ReadSingleLittleEndian(resInstBuf.Slice(VfxResInstScaleOffset + 0, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(resInstBuf.Slice(VfxResInstScaleOffset + 4, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(resInstBuf.Slice(VfxResInstScaleOffset + 8, 4)));
        if (!float.IsFinite(resScale.X) || !float.IsFinite(resScale.Y) || !float.IsFinite(resScale.Z) ||
            resScale.X <= 0f || resScale.Y <= 0f || resScale.Z <= 0f)
            resScale = Vector3.One;

        var color = new Vector4(
            BinaryPrimitives.ReadSingleLittleEndian(resInstBuf.Slice(VfxResInstColorOffset + 0, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(resInstBuf.Slice(VfxResInstColorOffset + 4, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(resInstBuf.Slice(VfxResInstColorOffset + 8, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(resInstBuf.Slice(VfxResInstColorOffset + 12, 4)));
        if (!float.IsFinite(color.X) || !float.IsFinite(color.Y) || !float.IsFinite(color.Z) || !float.IsFinite(color.W) ||
            color.X < 0f || color.Y < 0f || color.Z < 0f || color.W < 0f)
            color = Vector4.One;

        bool isFadingOut = false;
        bool isDead = false;
        bool hasExplicitTransform = false;
        Vector3 pos = Vector3.Zero;
        Quaternion rot = Quaternion.Identity;
        Vector3 scale = resScale;

        // Prefer live world 3x4 transform & lifecycle state from ApricotPool slot when valid.
        uint slotIdx = (uint)(apricotHandle >> 32);
        uint slotGen = (uint)apricotHandle;
        if (apricotPool != 0 && slotGen != 0 && slotIdx < ApricotMaxSlots)
        {
            nint slotAddr = apricotPool + ApricotPoolSlotsOffset + (nint)slotIdx * ApricotSlotStride;
            if (read(slotAddr, slotBuf))
            {
                uint liveGen = BinaryPrimitives.ReadUInt32LittleEndian(slotBuf.Slice(ApricotSlotGenerationOffset, 4));
                if (liveGen == slotGen)
                {
                    ushort state58 = BinaryPrimitives.ReadUInt16LittleEndian(slotBuf.Slice(ApricotSlotState58Offset, 2));
                    ushort flags56 = BinaryPrimitives.ReadUInt16LittleEndian(slotBuf.Slice(ApricotSlotFlags56Offset, 2));
                    if (state58 == 3) isDead = true;
                    if (state58 == 4 || (flags56 & 0x2) != 0) isFadingOut = true;

                    for (int i = 0; i < 12; i++)
                        mat12[i] = BinaryPrimitives.ReadSingleLittleEndian(slotBuf.Slice(i * 4, 4));

                    if (TryDecompose3x4(mat12, out var sPos, out var sRot, out var sScale))
                    {
                        pos = sPos;
                        rot = sRot;
                        scale = sScale;
                        hasExplicitTransform = !IsIdentityAtOrigin(sPos, sRot, sScale);
                    }
                }
            }
        }

        if (!hasExplicitTransform)
        {
            // Fallback to VfxResourceInstance 4x4 matrix (+0x20..+0x5F) * scale.
            ReadMatrix4x4To3x4(resInstBuf.Slice(VfxResInstMatrixOffset, 64), mat12);
            if (TryDecompose3x4(mat12, out var rPos, out var rRot, out var rScale))
            {
                pos = rPos;
                rot = rRot;
                scale = new Vector3(rScale.X * resScale.X, rScale.Y * resScale.Y, rScale.Z * resScale.Z);
                hasExplicitTransform = !IsIdentityAtOrigin(rPos, rRot, scale);
            }
        }

        ulong casterId = SanitizeEntityId(BinaryPrimitives.ReadUInt64LittleEndian(vfxDataBuf.Slice(VfxDataCasterEntityIdOffset, 8)));
        ushort targetCount = BinaryPrimitives.ReadUInt16LittleEndian(vfxDataBuf.Slice(VfxDataTargetCountOffset, 2));
        ulong targetId = targetCount is > 0 and <= 16
            ? SanitizeEntityId(BinaryPrimitives.ReadUInt64LittleEndian(vfxDataBuf.Slice(VfxDataTargetEntityId0Offset, 8)))
            : 0UL;

        ulong vfxId = DeriveVfxId((ulong)vfxPtr, apricotHandle, VfxSourceKind.ActorData);
        sample = new RawVfxSample(
            vfxId,
            (ulong)vfxPtr,
            apricotHandle,
            path,
            pos,
            rot,
            scale,
            color,
            speed,
            casterId,
            targetId,
            isFadingOut,
            isDead,
            hasExplicitTransform);
        return true;
    }

    internal static ulong DeriveVfxId(ulong nativePtr, ulong apricotHandle, VfxSourceKind source)
    {
        // Combine Apricot handle (slot + monotonic 32-bit generation) with source tag when active,
        // preventing ABA collisions if a VfxData or VfxObject memory address is recycled.
        // Bit 63..62 encode source domain so WorldStatic and ActorData IDs never collide even if handle is 0.
        ulong tag = ((ulong)source & 0x3UL) << 62;
        if ((uint)apricotHandle != 0)
            return tag | (apricotHandle & 0x3FFF_FFFF_FFFF_FFFFUL);
        // Fallback before Apricot slot is allocated: hash native pointer into lower 62 bits.
        ulong mixed = (nativePtr * 0x9E3779B97F4A7C15UL) ^ (nativePtr >> 17);
        if ((mixed & 0x3FFF_FFFF_FFFF_FFFFUL) == 0) mixed = 1;
        return tag | (mixed & 0x3FFF_FFFF_FFFF_FFFFUL);
    }

    internal static string? TryReadResourcePath(
        nint handlePtr,
        LiveSky.Reader read,
        Span<byte> stdStrBuf,
        Span<byte> strBytes,
        Dictionary<nint, string> cache)
    {
        if (cache.TryGetValue(handlePtr, out var cached))
            return cached;

        if (!read(handlePtr + ApricotHandleFileNameOffset, stdStrBuf))
            return null;

        ulong len = BinaryPrimitives.ReadUInt64LittleEndian(stdStrBuf.Slice(0x10, 8));
        ulong cap = BinaryPrimitives.ReadUInt64LittleEndian(stdStrBuf.Slice(0x18, 8));
        if (len is < 6 or > VfxStreamProtocol.MaxPathLengthBytes || cap < len || cap > 4096)
            return null;

        int byteLen = (int)len;
        ReadOnlySpan<byte> raw;
        if (cap < 16)
        {
            raw = stdStrBuf[..byteLen];
        }
        else
        {
            nint heapPtr = (nint)BinaryPrimitives.ReadInt64LittleEndian(stdStrBuf[0..8]);
            if (!IsValidPointer(heapPtr)) return null;
            var slice = strBytes[..byteLen];
            if (!read(heapPtr, slice)) return null;
            raw = slice;
        }

        // Fast ASCII / valid path check before allocating string (cached afterward -> 0 steady-state GC).
        for (int i = 0; i < raw.Length; i++)
            if (raw[i] is < 0x20 or > 0x7E) return null;

        var path = Encoding.ASCII.GetString(raw);
        if (!path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase))
            return null;

        if (cache.Count >= 4096) cache.Clear();
        cache[handlePtr] = path;
        return path;
    }

    internal static bool TryDecompose3x4(ReadOnlySpan<float> m12, out Vector3 pos, out Quaternion rot, out Vector3 scale)
    {
        pos = Vector3.Zero;
        rot = Quaternion.Identity;
        scale = Vector3.One;
        if (m12.Length < 12) return false;
        for (int i = 0; i < 12; i++)
            if (!float.IsFinite(m12[i])) return false;

        var row0 = new Vector3(m12[0], m12[1], m12[2]);
        var row1 = new Vector3(m12[3], m12[4], m12[5]);
        var row2 = new Vector3(m12[6], m12[7], m12[8]);
        var trans = new Vector3(m12[9], m12[10], m12[11]);

        if (MathF.Abs(trans.X) > 20000f || MathF.Abs(trans.Y) > 20000f || MathF.Abs(trans.Z) > 20000f)
            return false;

        float sx = row0.Length();
        float sy = row1.Length();
        float sz = row2.Length();
        if (sx < 1e-5f || sy < 1e-5f || sz < 1e-5f || sx > 1000f || sy > 1000f || sz > 1000f)
            return false;

        var bx = row0 / sx;
        var by = row1 / sy;
        var bz = row2 / sz;

        // Preserve handedness if determinant of basis is negative.
        if (Vector3.Dot(Vector3.Cross(bx, by), bz) < 0f)
        {
            sz = -sz;
            bz = -bz;
        }

        var rotMat = new Matrix4x4(
            bx.X, bx.Y, bx.Z, 0f,
            by.X, by.Y, by.Z, 0f,
            bz.X, bz.Y, bz.Z, 0f,
            0f, 0f, 0f, 1f);
        var q = Quaternion.CreateFromRotationMatrix(rotMat);
        float qLen = q.Length();
        if (!float.IsFinite(qLen) || qLen < 1e-4f) return false;

        pos = trans;
        rot = Quaternion.Normalize(q);
        scale = new Vector3(MathF.Abs(sx), MathF.Abs(sy), MathF.Abs(sz));
        return true;
    }

    private static void ReadMatrix4x4To3x4(ReadOnlySpan<byte> mat64, Span<float> mat12)
    {
        for (int row = 0; row < 4; row++)
        {
            int rowBase = row * 16;
            mat12[row * 3 + 0] = BinaryPrimitives.ReadSingleLittleEndian(mat64.Slice(rowBase + 0, 4));
            mat12[row * 3 + 1] = BinaryPrimitives.ReadSingleLittleEndian(mat64.Slice(rowBase + 4, 4));
            mat12[row * 3 + 2] = BinaryPrimitives.ReadSingleLittleEndian(mat64.Slice(rowBase + 8, 4));
        }
    }

    private static bool IsIdentityAtOrigin(in Vector3 pos, in Quaternion rot, in Vector3 scale) =>
        pos.LengthSquared() < 1e-6f &&
        MathF.Abs(rot.X) < 1e-4f && MathF.Abs(rot.Y) < 1e-4f && MathF.Abs(rot.Z) < 1e-4f &&
        MathF.Abs(scale.X - 1f) < 1e-4f && MathF.Abs(scale.Y - 1f) < 1e-4f && MathF.Abs(scale.Z - 1f) < 1e-4f;

    private static ulong SanitizeEntityId(ulong raw) =>
        raw is 0 or 0xE0000000UL or ulong.MaxValue ? 0UL : raw;

    private static bool IsValidPointer(nint ptr) =>
        ptr >= 0x10000 && ptr <= 0x7FFF_FFFF_0000 && (ptr & 7) == 0;
}
