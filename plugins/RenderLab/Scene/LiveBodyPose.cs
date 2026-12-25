using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using FFXIVClientStructs.Havok.Animation.Rig;

namespace RenderLab.Scene;

/// <summary>Copies an already synchronized body pose on the framework thread.</summary>
internal static class LiveBodyPose
{
    private readonly record struct Transform(Vector3 Position, Quaternion Rotation, Vector3 Scale)
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Transform Read(in hkQsTransformf source) => new(
            new(source.Translation.X, source.Translation.Y, source.Translation.Z),
            new(source.Rotation.X, source.Rotation.Y, source.Rotation.Z, source.Rotation.W),
            new(source.Scale.X, source.Scale.Y, source.Scale.Z));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Transform Compose(Transform child) => new(
            Position + Vector3.Transform(child.Position * Scale, Rotation),
            Rotation * child.Rotation, Scale * child.Scale);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Transform Reanchor(Transform from,Transform to)
        {
            var inverse=Quaternion.Inverse(from.Rotation);
            var rotation=to.Rotation*inverse;
            var relative=Vector3.Transform(Position-from.Position,inverse)/from.Scale;
            return new(to.Position+Vector3.Transform(relative*to.Scale,to.Rotation),rotation*Rotation,Scale/from.Scale*to.Scale);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsValid()
        {
            float qLenSq = Rotation.X * Rotation.X + Rotation.Y * Rotation.Y +
                           Rotation.Z * Rotation.Z + Rotation.W * Rotation.W;
            return float.IsFinite(Position.X) && float.IsFinite(Position.Y) && float.IsFinite(Position.Z) &&
                   float.IsFinite(qLenSq) && qLenSq is > 1e-6f and < 100f &&
                   float.IsFinite(Scale.X) && float.IsFinite(Scale.Y) && float.IsFinite(Scale.Z) &&
                   MathF.Abs(Scale.X) > 1e-6f && MathF.Abs(Scale.Y) > 1e-6f && MathF.Abs(Scale.Z) > 1e-6f;
        }
    }

    /// <summary>
    /// Reusable, zero-GC pose extractor for the compact binary crowd protocol (RLBD).
    /// Owned by SceneSync on the single framework thread.
    /// </summary>
    internal sealed class PoseScratch
    {
        private struct WrinkleBoneBinding
        {
            public nint SkeletonPtr;
            public byte PartialCount;
            public nint RootRigPtr;
            public nint FaceRigPtr;
            public short RightPartialIndex;
            public short RightBoneIndex;
            public nint RightRigPtr;
            public nint RightBonesDataPtr;
            public int RightBoneCount;
            public short LeftPartialIndex;
            public short LeftBoneIndex;
            public nint LeftRigPtr;
            public nint LeftBonesDataPtr;
            public int LeftBoneCount;
        }

        private const int MaxWrinkleCacheEntries = 512;
        private readonly Dictionary<ulong, WrinkleBoneBinding> wrinkleBoneCache = new(128);
        private readonly Transform[] baseRest = new Transform[CrowdBinaryProtocol.MaxBonesPerBody];
        private readonly Transform[] baseLive = new Transform[CrowdBinaryProtocol.MaxBonesPerBody];
        private readonly Transform[] extraRest = new Transform[CrowdBinaryProtocol.MaxBonesPerBody];
        private readonly Transform[] extraLive = new Transform[CrowdBinaryProtocol.MaxBonesPerBody];
        private readonly float[] matrices = new float[CrowdBinaryProtocol.MaxBonesPerBody * 12];
        private readonly byte[] packedBoneNames = new byte[CrowdBinaryProtocol.MaxBonesPerBody * 41];
        private readonly HashSet<ulong> seenBoneHashes = new(CrowdBinaryProtocol.MaxBonesPerBody);

        public ReadOnlySpan<float> MatricesSpan(int boneCount) => matrices.AsSpan(0, boneCount * 12);
        public ReadOnlySpan<byte> PackedBoneNamesSpan(int byteCount) => packedBoneNames.AsSpan(0, byteCount);

        public void ClearWrinkleCache() => wrinkleBoneCache.Clear();
        public void RemoveWrinkleCache(ulong entityId) => wrinkleBoneCache.Remove(entityId);

        /// <summary>
        /// Extracts 7.x facial 6x[R,L] wrinkle weights using 100% typed FFXIVClientStructs
        /// <c>CharacterBase-&gt;Skeleton-&gt;PartialSkeletons[p].GetHavokPose(0)</c> access.
        /// Caches resolved <c>j_f_wrinkle_a_r</c> / <c>j_f_wrinkle_a_l</c> indices per entity/skeleton
        /// so steady-state frames do zero string comparisons and zero heap allocations.
        /// Gracefully returns <c>false</c> with zeroed weights for non-human NPCs or rigs without wrinkle bones.
        /// </summary>
        public unsafe bool ExtractWrinkles(ulong entityId, CharacterBase* character, out FacialWrinkleWeights weights)
        {
            weights = default;
            if (character == null) return false;
            var skeleton = character->Skeleton;
            if (skeleton == null || skeleton->PartialSkeletonCount is < 1 or > 32 || skeleton->PartialSkeletons == null)
                return false;

            int partialCount = skeleton->PartialSkeletonCount;
            nint skeletonPtr = (nint)skeleton;
            var rootPose = skeleton->PartialSkeletons[0].GetHavokPose(0);
            nint rootRigPtr = rootPose != null ? (nint)rootPose->Skeleton : 0;
            var facePose = partialCount > 1 ? skeleton->PartialSkeletons[1].GetHavokPose(0) : null;
            nint faceRigPtr = facePose != null ? (nint)facePose->Skeleton : 0;

            if (!wrinkleBoneCache.TryGetValue(entityId, out var binding) ||
                !IsWrinkleBindingValid(in binding, skeleton, skeletonPtr, partialCount, rootRigPtr, faceRigPtr))
            {
                binding = ResolveWrinkleBinding(skeleton, skeletonPtr, partialCount, rootRigPtr, faceRigPtr);
                if (wrinkleBoneCache.Count >= MaxWrinkleCacheEntries && !wrinkleBoneCache.ContainsKey(entityId))
                    wrinkleBoneCache.Clear();
                wrinkleBoneCache[entityId] = binding;
            }

            if (binding.RightPartialIndex < 0 && binding.LeftPartialIndex < 0)
                return false;

            bool anyRead = false;
            if (binding.RightPartialIndex >= 0 &&
                TryReadWrinkleBoneLocal(skeleton->PartialSkeletons + binding.RightPartialIndex, binding.RightBoneIndex,
                    out var rightTrans, out var rightScale))
            {
                weights.SetSideFromLocal(rightTrans, rightScale, side: 0);
                anyRead = true;
            }
            if (binding.LeftPartialIndex >= 0 &&
                TryReadWrinkleBoneLocal(skeleton->PartialSkeletons + binding.LeftPartialIndex, binding.LeftBoneIndex,
                    out var leftTrans, out var leftScale))
            {
                weights.SetSideFromLocal(leftTrans, leftScale, side: 1);
                anyRead = true;
            }
            return anyRead;
        }

        private static unsafe bool IsWrinkleBindingValid(
            in WrinkleBoneBinding b,
            FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* skeleton,
            nint skeletonPtr,
            int partialCount,
            nint rootRigPtr,
            nint faceRigPtr)
        {
            if (b.SkeletonPtr != skeletonPtr || b.PartialCount != partialCount ||
                b.RootRigPtr != rootRigPtr || b.FaceRigPtr != faceRigPtr)
                return false;

            if (b.RightPartialIndex >= 0)
            {
                if (b.RightPartialIndex >= partialCount) return false;
                var pose = skeleton->PartialSkeletons[b.RightPartialIndex].GetHavokPose(0);
                if (pose == null || (nint)pose->Skeleton != b.RightRigPtr ||
                    (nint)pose->Skeleton->Bones.Data != b.RightBonesDataPtr ||
                    pose->Skeleton->Bones.Length != b.RightBoneCount ||
                    b.RightBoneIndex >= b.RightBoneCount)
                    return false;
            }
            if (b.LeftPartialIndex >= 0)
            {
                if (b.LeftPartialIndex >= partialCount) return false;
                var pose = skeleton->PartialSkeletons[b.LeftPartialIndex].GetHavokPose(0);
                if (pose == null || (nint)pose->Skeleton != b.LeftRigPtr ||
                    (nint)pose->Skeleton->Bones.Data != b.LeftBonesDataPtr ||
                    pose->Skeleton->Bones.Length != b.LeftBoneCount ||
                    b.LeftBoneIndex >= b.LeftBoneCount)
                    return false;
            }
            return true;
        }

        private static unsafe WrinkleBoneBinding ResolveWrinkleBinding(
            FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* skeleton,
            nint skeletonPtr,
            int partialCount,
            nint rootRigPtr,
            nint faceRigPtr)
        {
            var binding = new WrinkleBoneBinding
            {
                SkeletonPtr = skeletonPtr,
                PartialCount = (byte)partialCount,
                RootRigPtr = rootRigPtr,
                FaceRigPtr = faceRigPtr,
                RightPartialIndex = -1,
                RightBoneIndex = -1,
                LeftPartialIndex = -1,
                LeftBoneIndex = -1,
            };

            // Prioritize facial partial skeleton [1] first, then gracefully fall back across [0] and [2..N-1].
            if (partialCount > 1)
                ScanPartialForWrinkleBones(skeleton, 1, ref binding);
            if (binding.RightPartialIndex < 0 || binding.LeftPartialIndex < 0)
                ScanPartialForWrinkleBones(skeleton, 0, ref binding);
            for (int p = 2; p < partialCount && (binding.RightPartialIndex < 0 || binding.LeftPartialIndex < 0); ++p)
                ScanPartialForWrinkleBones(skeleton, p, ref binding);

            return binding;
        }

        private static unsafe void ScanPartialForWrinkleBones(
            FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton* skeleton,
            int partialIndex,
            ref WrinkleBoneBinding binding)
        {
            var pose = skeleton->PartialSkeletons[partialIndex].GetHavokPose(0);
            if (pose == null || pose->Skeleton == null) return;
            var rig = pose->Skeleton;
            int count = rig->Bones.Length;
            if (count is < 1 or > CrowdBinaryProtocol.MaxBonesPerBody || rig->Bones.Data == null) return;

            var bones = rig->Bones;
            for (int i = 0; i < count; ++i)
            {
                byte* rawPtr = (byte*)((nuint)bones[i].Name.StringAndFlag & ~(nuint)1);
                if (rawPtr == null) continue;

                if (binding.RightPartialIndex < 0 && MatchesAsciiNullTerminated(rawPtr, "j_f_wrinkle_a_r"u8))
                {
                    binding.RightPartialIndex = (short)partialIndex;
                    binding.RightBoneIndex = (short)i;
                    binding.RightRigPtr = (nint)rig;
                    binding.RightBonesDataPtr = (nint)bones.Data;
                    binding.RightBoneCount = count;
                    if (binding.LeftPartialIndex >= 0) return;
                }
                else if (binding.LeftPartialIndex < 0 && MatchesAsciiNullTerminated(rawPtr, "j_f_wrinkle_a_l"u8))
                {
                    binding.LeftPartialIndex = (short)partialIndex;
                    binding.LeftBoneIndex = (short)i;
                    binding.LeftRigPtr = (nint)rig;
                    binding.LeftBonesDataPtr = (nint)bones.Data;
                    binding.LeftBoneCount = count;
                    if (binding.RightPartialIndex >= 0) return;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe bool MatchesAsciiNullTerminated(byte* ptr, ReadOnlySpan<byte> expected)
        {
            for (int i = 0; i < expected.Length; i++)
                if (ptr[i] != expected[i]) return false;
            return ptr[expected.Length] == 0;
        }

        private static unsafe bool TryReadWrinkleBoneLocal(
            FFXIVClientStructs.FFXIV.Client.Graphics.Render.PartialSkeleton* partial,
            int boneIndex,
            out Vector3 localTranslation,
            out Vector3 localScale)
        {
            localTranslation = Vector3.One;
            localScale = Vector3.One;

            var pose = partial->GetHavokPose(0);
            if (pose == null || pose->Skeleton == null) return false;
            var rig = pose->Skeleton;
            int count = rig->Bones.Length;
            if (boneIndex < 0 || boneIndex >= count) return false;

            bool hasFlags = pose->BoneFlags.Data != null && boneIndex < pose->BoneFlags.Length;
            bool localDirty = hasFlags
                ? (pose->BoneFlags[boneIndex] & 1u) != 0
                : pose->LocalInSync == 0;

            if (!localDirty && pose->LocalPose.Data != null && boneIndex < pose->LocalPose.Length)
            {
                var local = pose->LocalPose.Data + boneIndex;
                localTranslation = new Vector3(local->Translation.X, local->Translation.Y, local->Translation.Z);
                localScale = new Vector3(local->Scale.X, local->Scale.Y, local->Scale.Z);
                return true;
            }

            // Read-only ModelPose fallback when F_BONE_LOCAL_DIRTY is set (never mutates Havok pose state).
            bool modelReadable = pose->ModelPose.Data != null && boneIndex < pose->ModelPose.Length &&
                (pose->ModelInSync != 0 || (hasFlags && (pose->BoneFlags[boneIndex] & 2u) == 0));
            if (!modelReadable) return false;

            var child = pose->ModelPose.Data + boneIndex;
            var childPos = new Vector3(child->Translation.X, child->Translation.Y, child->Translation.Z);
            var childScale = new Vector3(child->Scale.X, child->Scale.Y, child->Scale.Z);

            short parentIdx = (rig->ParentIndices.Data != null && boneIndex < rig->ParentIndices.Length)
                ? rig->ParentIndices[boneIndex]
                : (short)-1;
            if (parentIdx < 0)
            {
                localTranslation = childPos;
                localScale = childScale;
                return true;
            }
            if (parentIdx >= pose->ModelPose.Length) return false;
            if (pose->ModelInSync == 0 && (!hasFlags || parentIdx >= pose->BoneFlags.Length || (pose->BoneFlags[parentIdx] & 2u) != 0))
                return false;

            var parent = pose->ModelPose.Data + parentIdx;
            return FacialWrinkleWeights.TryComputeLocalFromModel(
                new Vector3(parent->Translation.X, parent->Translation.Y, parent->Translation.Z),
                new Quaternion(parent->Rotation.X, parent->Rotation.Y, parent->Rotation.Z, parent->Rotation.W),
                new Vector3(parent->Scale.X, parent->Scale.Y, parent->Scale.Z),
                childPos,
                childScale,
                out localTranslation,
                out localScale);
        }

        public unsafe bool Extract(
            CharacterBase* character,
            out int boneCount,
            out byte partialSkeletonCount,
            out int boneNamesBytes,
            out ulong boneTableHash) =>
            Extract(character, out boneCount, out partialSkeletonCount, out boneNamesBytes, out boneTableHash, out _);

        public unsafe bool Extract(
            CharacterBase* character,
            out int boneCount,
            out byte partialSkeletonCount,
            out int boneNamesBytes,
            out ulong boneTableHash,
            out bool usedFallback)
        {
            boneCount = 0;
            partialSkeletonCount = 0;
            boneNamesBytes = 0;
            boneTableHash = 0;
            usedFallback = false;

            if (character == null) return false;
            var skeleton = character->Skeleton;
            if (skeleton == null || skeleton->PartialSkeletonCount is < 1 or > 32 || skeleton->PartialSkeletons == null)
                return false;

            partialSkeletonCount = (byte)skeleton->PartialSkeletonCount;
            seenBoneHashes.Clear();

            var pose = skeleton->PartialSkeletons[0].GetHavokPose(0);
            if (!ReadInto(pose, baseRest, baseLive, out int baseCount, out bool baseFallback))
                return false;
            usedFallback = baseFallback;

            const ulong FnvOffset = 14695981039346656037UL;
            ulong tableHash = FnvOffset;

            AppendPose(pose, baseRest, baseLive, baseCount, ref boneCount, ref boneNamesBytes, ref tableHash);

            for (int part = 1; part < skeleton->PartialSkeletonCount; ++part)
            {
                var extra = skeleton->PartialSkeletons + part;
                int parent = extra->ConnectedParentBoneIndex, child = extra->ConnectedBoneIndex;
                if (parent < 0 || parent >= baseCount || child < 0) continue;
                var extraPose = extra->GetHavokPose(0);
                if (!ReadInto(extraPose, extraRest, extraLive, out int extraCount, out bool extraFallback) || child >= extraCount) continue;
                if (extraFallback) usedFallback = true;

                var restAnchor = extraRest[child];
                var liveAnchor = extraLive[child];
                var parentRest = baseRest[parent];
                var parentLive = baseLive[parent];
                for (int i = 0; i < extraCount; ++i)
                {
                    extraRest[i] = extraRest[i].Reanchor(restAnchor, parentRest);
                    extraLive[i] = extraLive[i].Reanchor(liveAnchor, parentLive);
                }
                AppendPose(extraPose, extraRest, extraLive, extraCount, ref boneCount, ref boneNamesBytes, ref tableHash);
            }

            if (boneCount == 0) return false;
            boneTableHash = tableHash == 0 ? 1UL : tableHash;
            return true;
        }

        /// <summary>
        /// Extracts the static bone name table directly from <c>hkaSkeleton-&gt;Bones</c> without
        /// depending on dynamic pose synchronization (<c>ModelInSync</c> / <c>LocalInSync</c> /
        /// <c>LocalPose</c> / <c>ModelPose</c>), ensuring stable bone names and hashes even on frames
        /// without a valid dynamic pose.
        /// </summary>
        public unsafe bool ExtractStaticBoneNames(
            CharacterBase* character,
            out int boneCount,
            out byte partialSkeletonCount,
            out int boneNamesBytes,
            out ulong boneTableHash)
        {
            boneCount = 0;
            partialSkeletonCount = 0;
            boneNamesBytes = 0;
            boneTableHash = 0;

            if (character == null) return false;
            var skeleton = character->Skeleton;
            if (skeleton == null || skeleton->PartialSkeletonCount is < 1 or > 32 || skeleton->PartialSkeletons == null)
                return false;

            partialSkeletonCount = (byte)skeleton->PartialSkeletonCount;
            seenBoneHashes.Clear();

            var basePose = skeleton->PartialSkeletons[0].GetHavokPose(0);
            if (basePose == null || basePose->Skeleton == null) return false;
            var baseRig = basePose->Skeleton;
            int baseCount = baseRig->Bones.Length;
            if (baseCount is < 1 or > CrowdBinaryProtocol.MaxBonesPerBody || baseRig->Bones.Data == null)
                return false;

            const ulong FnvOffset = 14695981039346656037UL;
            ulong tableHash = FnvOffset;

            AppendStaticBoneNames(baseRig, baseCount, ref boneCount, ref boneNamesBytes, ref tableHash);

            for (int part = 1; part < skeleton->PartialSkeletonCount; ++part)
            {
                var extra = skeleton->PartialSkeletons + part;
                int parent = extra->ConnectedParentBoneIndex, child = extra->ConnectedBoneIndex;
                if (parent < 0 || parent >= baseCount || child < 0) continue;
                var extraPose = extra->GetHavokPose(0);
                if (extraPose == null || extraPose->Skeleton == null) continue;
                var extraRig = extraPose->Skeleton;
                int extraCount = extraRig->Bones.Length;
                if (extraCount is < 1 or > CrowdBinaryProtocol.MaxBonesPerBody || extraRig->Bones.Data == null || child >= extraCount)
                    continue;
                AppendStaticBoneNames(extraRig, extraCount, ref boneCount, ref boneNamesBytes, ref tableHash);
            }

            if (boneCount == 0) return false;
            boneTableHash = tableHash == 0 ? 1UL : tableHash;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe bool TryParseBoneName(byte* rawPtr, out int len, out ulong nameHash)
        {
            const ulong FnvOffset = 14695981039346656037UL;
            const ulong FnvPrime = 1099511628211UL;

            len = 0;
            nameHash = FnvOffset;
            if (rawPtr == null) return false;

            while (len < 41)
            {
                byte c = rawPtr[len];
                if (c == 0) break;
                if (!((c >= (byte)'a' && c <= (byte)'z') ||
                      (c >= (byte)'A' && c <= (byte)'Z') ||
                      (c >= (byte)'0' && c <= (byte)'9') ||
                      c == (byte)'_'))
                {
                    return false;
                }
                nameHash ^= c;
                nameHash *= FnvPrime;
                len++;
            }
            return len is >= 1 and <= 40;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe void WritePackedBoneName(byte* rawPtr, int len, ref int nameBytes, ref ulong tableHash)
        {
            const ulong FnvPrime = 1099511628211UL;
            packedBoneNames[nameBytes++] = (byte)len;
            tableHash ^= (byte)len;
            tableHash *= FnvPrime;
            for (int k = 0; k < len; k++)
            {
                byte c = rawPtr[k];
                packedBoneNames[nameBytes++] = c;
                tableHash ^= c;
                tableHash *= FnvPrime;
            }
        }

        private unsafe void AppendStaticBoneNames(
            hkaSkeleton* rig,
            int count,
            ref int boneCount,
            ref int nameBytes,
            ref ulong tableHash)
        {
            var bones = rig->Bones;
            for (int i = 0; i < count && boneCount < CrowdBinaryProtocol.MaxBonesPerBody; ++i)
            {
                byte* rawPtr = (byte*)((nuint)bones[i].Name.StringAndFlag & ~(nuint)1);
                if (!TryParseBoneName(rawPtr, out int len, out ulong nameHash)) continue;
                if (!seenBoneHashes.Add(nameHash)) continue;
                WritePackedBoneName(rawPtr, len, ref nameBytes, ref tableHash);
                boneCount++;
            }
        }

        private unsafe void AppendPose(
            hkaPose* pose,
            Transform[] rest,
            Transform[] live,
            int count,
            ref int boneCount,
            ref int nameBytes,
            ref ulong tableHash)
        {
            var bones = pose->Skeleton->Bones;
            for (int i = 0; i < count && boneCount < CrowdBinaryProtocol.MaxBonesPerBody; ++i)
            {
                // Havok hkStringPtr uses bit 0 as the static/non-owned flag.
                byte* rawPtr = (byte*)((nuint)bones[i].Name.StringAndFlag & ~(nuint)1);
                if (!TryParseBoneName(rawPtr, out int len, out ulong nameHash)) continue;

                var translation = live[i].Position - rest[i].Position;
                var inverse = Quaternion.Inverse(rest[i].Rotation);
                var scale = live[i].Scale / rest[i].Scale;
                var x = Vector3.Transform(Vector3.Transform(Vector3.UnitX, inverse) * scale, live[i].Rotation);
                var y = Vector3.Transform(Vector3.Transform(Vector3.UnitY, inverse) * scale, live[i].Rotation);
                var z = Vector3.Transform(Vector3.Transform(Vector3.UnitZ, inverse) * scale, live[i].Rotation);
                var det = Vector3.Dot(x, Vector3.Cross(y, z));

                if (!float.IsFinite(translation.LengthSquared()) || translation.LengthSquared() > 100f ||
                    !float.IsFinite(det) || MathF.Abs(det) < 1e-6f || x.LengthSquared() > 256f ||
                    y.LengthSquared() > 256f || z.LengthSquared() > 256f)
                    continue;

                if (!seenBoneHashes.Add(nameHash)) continue;

                int dst = boneCount * 12;
                matrices[dst + 0] = translation.X;
                matrices[dst + 1] = translation.Y;
                matrices[dst + 2] = translation.Z;
                matrices[dst + 3] = x.X;
                matrices[dst + 4] = x.Y;
                matrices[dst + 5] = x.Z;
                matrices[dst + 6] = y.X;
                matrices[dst + 7] = y.Y;
                matrices[dst + 8] = y.Z;
                matrices[dst + 9] = z.X;
                matrices[dst + 10] = z.Y;
                matrices[dst + 11] = z.Z;

                WritePackedBoneName(rawPtr, len, ref nameBytes, ref tableHash);
                boneCount++;
            }
        }
    }

    public static unsafe byte[]? Copy(CharacterBase* character)
    {
        var skeleton = character->Skeleton;
        if (skeleton == null || skeleton->PartialSkeletonCount is <1 or >32 || skeleton->PartialSkeletons == null) return null;
        using var payload = new MemoryStream(8192);
        using var writer = new BinaryWriter(payload, Encoding.ASCII, leaveOpen: true);
        var seen=new HashSet<string>(StringComparer.Ordinal);
        var pose = skeleton->PartialSkeletons[0].GetHavokPose(0);
        if (!Read(pose,out var baseRest,out var baseLive)) return null;
        Write(pose,baseRest,baseLive,writer,seen);
        for (int part=1;part<skeleton->PartialSkeletonCount;++part)
        {
            var extra=skeleton->PartialSkeletons+part;
            int parent=extra->ConnectedParentBoneIndex, child=extra->ConnectedBoneIndex;
            if (parent<0 || parent>=baseRest.Length || child<0) continue;
            var extraPose=extra->GetHavokPose(0);
            if (!Read(extraPose,out var rest,out var live) || child>=rest.Length) continue;
            var restAnchor=rest[child];
            var liveAnchor=live[child];
            for (int i=0;i<rest.Length;++i)
            {
                rest[i]=rest[i].Reanchor(restAnchor,baseRest[parent]);
                live[i]=live[i].Reanchor(liveAnchor,baseLive[parent]);
            }
            Write(extraPose,rest,live,writer,seen);
        }
        return payload.Length > 0 ? payload.ToArray() : null;
    }

    private static unsafe bool ReadInto(hkaPose* pose, Transform[] rest, Transform[] live, out int count, out bool usedFallback)
    {
        count = 0;
        usedFallback = false;
        if (pose == null || pose->Skeleton == null) return false;
        var rig = pose->Skeleton;
        count = rig->Bones.Length;
        if (count is < 1 or > CrowdBinaryProtocol.MaxBonesPerBody || rig->Bones.Data == null || rig->ParentIndices.Data == null ||
            rig->ReferencePose.Data == null || count != rig->ParentIndices.Length || count != rig->ReferencePose.Length)
            return false;

        var inModel = pose->ModelInSync != 0 && pose->ModelPose.Data != null && pose->ModelPose.Length == count;
        var inLocal = !inModel && pose->LocalInSync != 0 && pose->LocalPose.Data != null && pose->LocalPose.Length == count;
        if (inModel || inLocal)
        {
            for (var i = 0; i < count; ++i)
            {
                var parent = rig->ParentIndices[i];
                if (parent < -1 || parent >= i) return false;
                var reference = Transform.Read(rig->ReferencePose[i]);
                rest[i] = parent >= 0 ? rest[parent].Compose(reference) : reference;
                var current = Transform.Read(inModel ? pose->ModelPose[i] : pose->LocalPose[i]);
                live[i] = !inModel && parent >= 0 ? live[parent].Compose(current) : current;
            }
            return true;
        }

        // 100% read-only per-bone BoneFlags + LocalPose/ModelPose fallback when both ModelInSync
        // and LocalInSync are 0 (common under RenderManager.Is3DRenderingDisabled).
        // Never calls SyncModelSpace() or mutates Havok pose memory.
        bool hasLocal = pose->LocalPose.Data != null && pose->LocalPose.Length == count;
        bool hasModel = pose->ModelPose.Data != null && pose->ModelPose.Length == count;
        if (!hasLocal && !hasModel) return false;
        bool hasFlags = pose->BoneFlags.Data != null && pose->BoneFlags.Length == count;

        for (var i = 0; i < count; ++i)
        {
            var parent = rig->ParentIndices[i];
            if (parent < -1 || parent >= i) return false;
            var reference = Transform.Read(rig->ReferencePose[i]);
            rest[i] = parent >= 0 ? rest[parent].Compose(reference) : reference;

            Transform local = default;
            bool localValid = false;
            if (hasLocal)
            {
                local = Transform.Read(pose->LocalPose[i]);
                localValid = local.IsValid();
            }

            Transform model = default;
            bool modelValid = false;
            if (hasModel)
            {
                model = Transform.Read(pose->ModelPose[i]);
                modelValid = model.IsValid();
            }

            uint boneFlags = hasFlags ? pose->BoneFlags[i] : 0u;
            switch (SceneVisibilityPolicy.SelectFallbackBoneSource(hasFlags, boneFlags, hasLocal, localValid, hasModel, modelValid))
            {
                case FallbackBoneSource.LocalCompose:
                    live[i] = parent >= 0 ? live[parent].Compose(local) : local;
                    break;
                case FallbackBoneSource.ModelDirect:
                    live[i] = model;
                    break;
                default:
                    return false;
            }
        }

        usedFallback = true;
        return true;
    }

    private static unsafe bool Read(hkaPose* pose, out Transform[] rest, out Transform[] live)
    {
        rest = [];
        live = [];
        if (pose == null || pose->Skeleton == null) return false;
        var count = pose->Skeleton->Bones.Length;
        if (count is < 1 or > CrowdBinaryProtocol.MaxBonesPerBody) return false;
        var tmpRest = new Transform[count];
        var tmpLive = new Transform[count];
        if (!ReadInto(pose, tmpRest, tmpLive, out _, out _)) return false;
        rest = tmpRest;
        live = tmpLive;
        return true;
    }

    private static unsafe void Write(hkaPose* pose,Transform[] rest,Transform[] live,BinaryWriter writer,HashSet<string> seen)
    {
        for (var i=0;i<rest.Length && seen.Count<512;++i)
        {
            var name = pose->Skeleton->Bones[i].Name.String;
            if (name is null || name.Length is < 1 or > 40 ||
                !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) continue;
            var translation = live[i].Position - rest[i].Position;
            var inverse = Quaternion.Inverse(rest[i].Rotation);
            var scale = live[i].Scale / rest[i].Scale;
            Vector3 Column(Vector3 unit) => Vector3.Transform(Vector3.Transform(unit,inverse)*scale,live[i].Rotation);
            var x=Column(Vector3.UnitX); var y=Column(Vector3.UnitY); var z=Column(Vector3.UnitZ);
            var det=Vector3.Dot(x,Vector3.Cross(y,z));
            if (!float.IsFinite(translation.LengthSquared()) || translation.LengthSquared() > 100f ||
                !float.IsFinite(det) || MathF.Abs(det)<1e-6f || x.LengthSquared()>256f ||
                y.LengthSquared()>256f || z.LengthSquared()>256f || !seen.Add(name)) continue;
            writer.Write((byte)name.Length);
            writer.Write(Encoding.ASCII.GetBytes(name));
            // Keep native axes on the wire. BinaryWriter emits little-endian IEEE floats.
            writer.Write(translation.X); writer.Write(translation.Y); writer.Write(translation.Z);
            writer.Write(x.X); writer.Write(x.Y); writer.Write(x.Z);
            writer.Write(y.X); writer.Write(y.Y); writer.Write(y.Z);
            writer.Write(z.X); writer.Write(z.Y); writer.Write(z.Z);
        }
    }
}
