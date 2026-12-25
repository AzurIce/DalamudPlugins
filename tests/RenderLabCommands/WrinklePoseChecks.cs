using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Container.Array;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using FFXIVClientStructs.Havok.Common.Base.Math.Quaternion;
using FFXIVClientStructs.Havok.Common.Base.Math.Vector;
using FFXIVClientStructs.Havok.Common.Base.Types;
using RenderLab.Scene;

internal static unsafe class WrinklePoseChecks
{
    public static void Run()
    {
        CheckFacialPriorityLocalAndModelFallbackAndZeroGc();
        CheckFallbackPartialAndMissingBones();
        CheckReadOnlyPoseFallbackAndStaticBoneNames();
        Console.WriteLine("Typed FFXIVClientStructs wrinkle & read-only pose fallback extraction checks passed.");
    }

    private static void CheckFacialPriorityLocalAndModelFallbackAndZeroGc()
    {
        var allocs = new List<nint>();
        T* AllocZero<T>(int count = 1) where T : unmanaged
        {
            var ptr = (T*)NativeMemory.AllocZeroed((nuint)(sizeof(T) * count));
            allocs.Add((nint)ptr);
            return ptr;
        }
        byte* AllocAscii(string s)
        {
            var bytes = Encoding.ASCII.GetBytes(s);
            var ptr = (byte*)NativeMemory.AllocZeroed((nuint)(bytes.Length + 1));
            allocs.Add((nint)ptr);
            Marshal.Copy(bytes, 0, (nint)ptr, bytes.Length);
            return ptr;
        }

        try
        {
            // Build CharacterBase -> Skeleton with 2 PartialSkeletons: [0] body, [1] face
            var cb = AllocZero<CharacterBase>();
            var skel = AllocZero<Skeleton>();
            var partials = AllocZero<PartialSkeleton>(2);
            cb->Skeleton = skel;
            skel->PartialSkeletonCount = 2;
            skel->PartialSkeletons = partials;

            // Partial 0 (body): 1 bone "n_root" (no wrinkle bones)
            var bodyPose = BuildPose(AllocZero<hkaPose>(), AllocZero<hkaSkeleton>(),
                [AllocAscii("n_root")], [-1],
                AllocZero<hkaBone>(1), AllocZero<short>(1),
                AllocZero<hkQsTransformf>(1), AllocZero<hkQsTransformf>(1), AllocZero<uint>(1));
            partials[0].HavokPoses[0] = (ulong)bodyPose;

            // Partial 1 (face): 3 bones: 0="j_kao" (parent -1), 1="j_f_wrinkle_a_r" (parent 0), 2="j_f_wrinkle_a_l" (parent 0)
            var faceLocal = AllocZero<hkQsTransformf>(3);
            var faceModel = AllocZero<hkQsTransformf>(3);
            var faceFlags = AllocZero<uint>(3);
            var facePose = BuildPose(AllocZero<hkaPose>(), AllocZero<hkaSkeleton>(),
                [AllocAscii("j_kao"), AllocAscii("j_f_wrinkle_a_r"), AllocAscii("j_f_wrinkle_a_l")],
                [-1, 0, 0],
                AllocZero<hkaBone>(3), AllocZero<short>(3),
                faceLocal, faceModel, faceFlags);
            // Set hkStringPtr bit 0 (static flag) on bone 1 to verify masking ~(nuint)1 works!
            facePose->Skeleton->Bones.Data[1].Name.StringAndFlag =
                (byte*)((nuint)facePose->Skeleton->Bones.Data[1].Name.StringAndFlag | 1u);
            partials[1].HavokPoses[0] = (ulong)facePose;

            // Right bone (idx 1): LocalPose clean (BoneFlags[1] = 0) -> direct LocalPose read
            faceLocal[1] = MakeQs(new Vector3(1.40f, 1.25f, 0.80f), Quaternion.Identity, new Vector3(1.60f, 1.15f, 1.90f));
            faceFlags[1] = 0u;

            // Left bone (idx 2): F_BONE_LOCAL_DIRTY (bit 0 = 1), ModelPose valid -> read-only ModelPose inverse fallback
            var parentPos = new Vector3(0.0f, 1.60f, 0.05f);
            var parentRot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f);
            var parentScale = Vector3.One;
            var expectedLeftLocalT = new Vector3(1.10f, 1.75f, 1.30f);
            var expectedLeftLocalS = new Vector3(1.20f, 1.50f, 1.05f);
            faceModel[0] = MakeQs(parentPos, parentRot, parentScale);
            faceModel[2] = MakeQs(parentPos + Vector3.Transform(expectedLeftLocalT, parentRot), parentRot, parentScale * expectedLeftLocalS);
            // Put sentinel garbage in faceLocal[2] so we prove LocalPose was NOT used or mutated!
            faceLocal[2] = MakeQs(new Vector3(99f, 99f, 99f), Quaternion.Identity, new Vector3(99f, 99f, 99f));
            faceFlags[2] = 1u; // F_BONE_LOCAL_DIRTY
            facePose->ModelInSync = 1;

            var scratch = new LiveBodyPose.PoseScratch();
            const ulong entityId = 0x1000_7777UL;
            Program.Check(scratch.ExtractWrinkles(entityId, cb, out var w));

            // Verify right side (LocalPose direct)
            Program.Check(MathF.Abs(w.R0 - 0.40f) < 1e-5f);
            Program.Check(MathF.Abs(w.R1 - 0.25f) < 1e-5f);
            Program.Check(MathF.Abs(w.R2 - (-0.20f)) < 1e-5f);
            Program.Check(MathF.Abs(w.R3 - 0.60f) < 1e-5f);
            Program.Check(MathF.Abs(w.R4 - 0.15f) < 1e-5f);
            Program.Check(MathF.Abs(w.R5 - 0.90f) < 1e-5f);

            // Verify left side (ModelPose read-only fallback) & zero mutation of Havok memory
            Program.Check(MathF.Abs(w.L0 - 0.10f) < 1e-5f);
            Program.Check(MathF.Abs(w.L1 - 0.75f) < 1e-5f);
            Program.Check(MathF.Abs(w.L2 - 0.30f) < 1e-5f);
            Program.Check(MathF.Abs(w.L3 - 0.20f) < 1e-5f);
            Program.Check(MathF.Abs(w.L4 - 0.50f) < 1e-5f);
            Program.Check(MathF.Abs(w.L5 - 0.05f) < 1e-5f);
            Program.Check(faceFlags[2] == 1u && faceLocal[2].Translation.X == 99f);

            // Verify cache hit does ZERO string lookups (corrupting bone name string after cache warm still succeeds!)
            // and allocates 0 B GC across 5000 steady-state extractions!
            var savedNamePtr = facePose->Skeleton->Bones.Data[1].Name.StringAndFlag;
            facePose->Skeleton->Bones.Data[1].Name.StringAndFlag = null;
            for (int i = 0; i < 100; i++)
                Program.Check(scratch.ExtractWrinkles(entityId, cb, out w));
            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 5000; i++)
                Program.Check(scratch.ExtractWrinkles(entityId, cb, out w));
            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Program.Check(gcAfter == gcBefore);
            Program.Check(MathF.Abs(w.R0 - 0.40f) < 1e-5f);
            facePose->Skeleton->Bones.Data[1].Name.StringAndFlag = savedNamePtr;
        }
        finally
        {
            foreach (var p in allocs) NativeMemory.Free((void*)p);
        }
    }

    private static void CheckFallbackPartialAndMissingBones()
    {
        var allocs = new List<nint>();
        T* AllocZero<T>(int count = 1) where T : unmanaged
        {
            var ptr = (T*)NativeMemory.AllocZeroed((nuint)(sizeof(T) * count));
            allocs.Add((nint)ptr);
            return ptr;
        }
        byte* AllocAscii(string s)
        {
            var bytes = Encoding.ASCII.GetBytes(s);
            var ptr = (byte*)NativeMemory.AllocZeroed((nuint)(bytes.Length + 1));
            allocs.Add((nint)ptr);
            Marshal.Copy(bytes, 0, (nint)ptr, bytes.Length);
            return ptr;
        }

        try
        {
            var scratch = new LiveBodyPose.PoseScratch();

            // 1) Null CharacterBase / null Skeleton -> false + zeroed weights
            Program.Check(!scratch.ExtractWrinkles(1UL, null, out var empty) && !empty.HasAnyActivity());
            var monster = AllocZero<CharacterBase>();
            Program.Check(!scratch.ExtractWrinkles(2UL, monster, out empty) && !empty.HasAnyActivity());

            // 2) Monster / non-human with 1 partial skeleton and no wrinkle bones -> false + zeroed weights
            var skel = AllocZero<Skeleton>();
            var partial = AllocZero<PartialSkeleton>(1);
            monster->Skeleton = skel;
            skel->PartialSkeletonCount = 1;
            skel->PartialSkeletons = partial;
            var local = AllocZero<hkQsTransformf>(2);
            var model = AllocZero<hkQsTransformf>(2);
            var flags = AllocZero<uint>(2);
            var monsterPose = BuildPose(AllocZero<hkaPose>(), AllocZero<hkaSkeleton>(),
                [AllocAscii("n_root"), AllocAscii("j_kosi")], [-1, 0],
                AllocZero<hkaBone>(2), AllocZero<short>(2), local, model, flags);
            partial[0].HavokPoses[0] = (ulong)monsterPose;
            Program.Check(!scratch.ExtractWrinkles(2UL, monster, out empty) && !empty.HasAnyActivity());

            // 3) Single-partial rig where wrinkle bone lives on PartialSkeletons[0] -> graceful fallback finds it!
            local[1] = MakeQs(new Vector3(1.5f, 1.0f, 1.0f), Quaternion.Identity, Vector3.One);
            monsterPose->Skeleton->Bones.Data[1].Name.StringAndFlag = AllocAscii("j_f_wrinkle_a_r");
            scratch.RemoveWrinkleCache(2UL);
            Program.Check(scratch.ExtractWrinkles(2UL, monster, out var found));
            Program.Check(MathF.Abs(found.R0 - 0.5f) < 1e-5f && found.L0 == 0f);
        }
        finally
        {
            foreach (var p in allocs) NativeMemory.Free((void*)p);
        }
    }

    private static void CheckReadOnlyPoseFallbackAndStaticBoneNames()
    {
        var allocs = new List<nint>();
        T* AllocZero<T>(int count = 1) where T : unmanaged
        {
            var ptr = (T*)NativeMemory.AllocZeroed((nuint)(sizeof(T) * count));
            allocs.Add((nint)ptr);
            return ptr;
        }
        byte* AllocAscii(string s)
        {
            var bytes = Encoding.ASCII.GetBytes(s);
            var ptr = (byte*)NativeMemory.AllocZeroed((nuint)(bytes.Length + 1));
            allocs.Add((nint)ptr);
            Marshal.Copy(bytes, 0, (nint)ptr, bytes.Length);
            return ptr;
        }

        try
        {
            var cb = AllocZero<CharacterBase>();
            var skel = AllocZero<Skeleton>();
            var partial = AllocZero<PartialSkeleton>(1);
            cb->Skeleton = skel;
            skel->PartialSkeletonCount = 1;
            skel->PartialSkeletons = partial;

            var refPose = AllocZero<hkQsTransformf>(3);
            var local = AllocZero<hkQsTransformf>(3);
            var model = AllocZero<hkQsTransformf>(3);
            var flags = AllocZero<uint>(3);
            var pose = BuildPose(AllocZero<hkaPose>(), AllocZero<hkaSkeleton>(),
                [AllocAscii("n_root"), AllocAscii("j_kosi"), AllocAscii("j_sebo_a")],
                [-1, 0, 1],
                AllocZero<hkaBone>(3), AllocZero<short>(3),
                local, model, flags);
            pose->Skeleton->ReferencePose = new hkArray<hkQsTransformf> { Data = refPose, Length = 3, CapacityAndFlags = 3 };
            partial[0].HavokPoses[0] = (ulong)pose;

            // Rest pose: root=(0,0,0), kosi=(0,1,0), sebo_a=(0,0.5,0) => model rest=(0,0,0), (0,1,0), (0,1.5,0)
            refPose[0] = MakeQs(Vector3.Zero, Quaternion.Identity, Vector3.One);
            refPose[1] = MakeQs(new Vector3(0f, 1.0f, 0f), Quaternion.Identity, Vector3.One);
            refPose[2] = MakeQs(new Vector3(0f, 0.5f, 0f), Quaternion.Identity, Vector3.One);

            // Simulate skip=True: ModelInSync == 0 && LocalInSync == 0!
            pose->ModelInSync = 0;
            pose->LocalInSync = 0;

            // Bone 0 & 1: local clean (BoneFlags=0) -> composed from LocalPose:
            //   live[0]=(0.2, 0, 0), live[1]=(0.2, 1.25, 0)
            local[0] = MakeQs(new Vector3(0.2f, 0.0f, 0.0f), Quaternion.Identity, Vector3.One);
            local[1] = MakeQs(new Vector3(0.0f, 1.25f, 0.0f), Quaternion.Identity, Vector3.One);
            flags[0] = 0u;
            flags[1] = 0u;

            // Bone 2: F_BONE_LOCAL_DIRTY (BoneFlags=1), ModelPose valid -> read directly from ModelPose!
            // Put NaN sentinel in local[2] so we verify ModelPose is used & never mutated.
            local[2] = MakeQs(new Vector3(float.NaN, 0f, 0f), Quaternion.Identity, Vector3.One);
            model[2] = MakeQs(new Vector3(0.2f, 1.85f, 0.1f), Quaternion.Identity, Vector3.One);
            flags[2] = 1u;

            var scratch = new LiveBodyPose.PoseScratch();
            Program.Check(scratch.Extract(cb, out int boneCount, out byte partials, out int nameBytes, out ulong tableHash, out bool usedFallback));
            Program.Check(usedFallback && boneCount == 3 && partials == 1 && nameBytes > 0 && tableHash != 0);
            var mats = scratch.MatricesSpan(boneCount);
            // bone 0 translation delta = (0.2, 0, 0)
            Program.Check(MathF.Abs(mats[0] - 0.2f) < 1e-5f && MathF.Abs(mats[1]) < 1e-5f);
            // bone 1 translation delta = (0.2, 1.25, 0) - (0, 1.0, 0) = (0.2, 0.25, 0)
            Program.Check(MathF.Abs(mats[12] - 0.2f) < 1e-5f && MathF.Abs(mats[13] - 0.25f) < 1e-5f);
            // bone 2 translation delta = (0.2, 1.85, 0.1) - (0, 1.5, 0) = (0.2, 0.35, 0.1)
            Program.Check(MathF.Abs(mats[24] - 0.2f) < 1e-5f && MathF.Abs(mats[25] - 0.35f) < 1e-5f && MathF.Abs(mats[26] - 0.1f) < 1e-5f);
            // Strictly read-only: Havok flags/memory untouched!
            Program.Check(pose->ModelInSync == 0 && pose->LocalInSync == 0 && flags[2] == 1u && float.IsNaN(local[2].Translation.X));

            var expectedPackedNames = scratch.PackedBoneNamesSpan(nameBytes).ToArray();

            // Case 2: Both dirty flags set (0x3), valid finite LocalPose -> falls back to LocalPose composition
            local[2] = MakeQs(new Vector3(0.0f, 0.6f, 0.0f), Quaternion.Identity, Vector3.One);
            flags[0] = flags[1] = flags[2] = 3u;
            Program.Check(scratch.Extract(cb, out boneCount, out _, out _, out ulong tableHash2, out usedFallback));
            Program.Check(usedFallback && boneCount == 3 && tableHash2 == tableHash);
            // live[2] = (0.2, 1.25 + 0.6, 0) = (0.2, 1.85, 0) => delta = (0.2, 0.35, 0)
            mats = scratch.MatricesSpan(boneCount);
            Program.Check(MathF.Abs(mats[25] - 0.35f) < 1e-5f);

            // Case 3: LocalPose all-zero/NaN, ModelPose valid -> falls back to ModelPose
            local[0] = default; local[1] = default; local[2] = MakeQs(new Vector3(float.NaN, 0f, 0f), Quaternion.Identity, Vector3.One);
            model[0] = MakeQs(new Vector3(0.1f, 0f, 0f), Quaternion.Identity, Vector3.One);
            model[1] = MakeQs(new Vector3(0.1f, 1.1f, 0f), Quaternion.Identity, Vector3.One);
            model[2] = MakeQs(new Vector3(0.1f, 1.7f, 0f), Quaternion.Identity, Vector3.One);
            Program.Check(scratch.Extract(cb, out boneCount, out _, out _, out ulong tableHash3, out usedFallback));
            Program.Check(usedFallback && boneCount == 3 && tableHash3 == tableHash);

            // Case 4: Both LocalPose & ModelPose invalid -> Extract returns false,
            // BUT ExtractStaticBoneNames still yields exact byte-identical bone names & tableHash!
            model[0] = default; model[1] = default; model[2] = default;
            Program.Check(!scratch.Extract(cb, out _, out _, out _, out _, out _));
            Program.Check(scratch.ExtractStaticBoneNames(cb, out int staticCount, out byte staticPartials, out int staticNameBytes, out ulong staticTableHash));
            Program.Check(staticCount == 3 && staticPartials == 1 && staticTableHash == tableHash &&
                          scratch.PackedBoneNamesSpan(staticNameBytes).SequenceEqual(expectedPackedNames));
        }
        finally
        {
            foreach (var p in allocs) NativeMemory.Free((void*)p);
        }
    }

    private static hkaPose* BuildPose(
        hkaPose* pose,
        hkaSkeleton* rig,
        byte*[] names,
        short[] parents,
        hkaBone* bonesBuf,
        short* parentsBuf,
        hkQsTransformf* localBuf,
        hkQsTransformf* modelBuf,
        uint* flagsBuf)
    {
        int n = names.Length;
        for (int i = 0; i < n; i++)
        {
            bonesBuf[i].Name.StringAndFlag = names[i];
            parentsBuf[i] = parents[i];
        }
        rig->Bones = new hkArray<hkaBone> { Data = bonesBuf, Length = n, CapacityAndFlags = n };
        rig->ParentIndices = new hkArray<short> { Data = parentsBuf, Length = n, CapacityAndFlags = n };
        pose->Skeleton = rig;
        pose->LocalPose = new hkArray<hkQsTransformf> { Data = localBuf, Length = n, CapacityAndFlags = n };
        pose->ModelPose = new hkArray<hkQsTransformf> { Data = modelBuf, Length = n, CapacityAndFlags = n };
        pose->BoneFlags = new hkArray<uint> { Data = flagsBuf, Length = n, CapacityAndFlags = n };
        pose->LocalInSync = 1;
        pose->ModelInSync = 1;
        return pose;
    }

    private static hkQsTransformf MakeQs(Vector3 t, Quaternion r, Vector3 s) => new()
    {
        Translation = new hkVector4f { X = t.X, Y = t.Y, Z = t.Z, W = 0f },
        Rotation = new hkQuaternionf { X = r.X, Y = r.Y, Z = r.Z, W = r.W },
        Scale = new hkVector4f { X = s.X, Y = s.Y, Z = s.Z, W = 0f },
    };
}
