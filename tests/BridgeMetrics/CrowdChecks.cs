using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using RenderLab.Scene;

internal static class CrowdChecks
{
    private static void Require(bool ok, string condition)
    {
        if (!ok) throw new InvalidDataException("CrowdChecks failed: " + condition);
    }

    public static async Task Run()
    {
        CheckCommandsAndPorts();
        CheckProtocolRoundTripAndValidation();
        CheckWrinkleGatingAndProtocolRoundTrip();
        CheckAppearanceHashAndBoneNames();
        CheckSchedulerHysteresisCapAndStaggering();
        await CheckCrowdTransportOrderingAndBackpressure();
        RunFiftyBodySixtyHzBenchmark();
        RunFiftyBodyWrinkleBenchmark();
        Console.WriteLine("Crowd binary protocol, wrinkle tail, scheduler, transport, and 50-body benchmarks passed");
    }

    private static void CheckCommandsAndPorts()
    {
        Require(CrowdBinaryProtocol.DefaultPort == 47166, "default crowd port is 47166");
        Require(CrowdBinaryProtocol.ResolveCrowdPort(47162) == 47166, "47162 -> 47166");
        Require(CrowdBinaryProtocol.ResolveCrowdPort(55000) == 55004, "custom port + 4");
        Require(CrowdBinaryProtocol.ResolveCrowdPort(65534) == 0, "edge port 65534 disables crowd cleanly");

        Require(SceneCommand.Parse("crowd 50") == new SceneCommand(SceneAction.Crowd, CrowdMaxBodies: 50), "crowd 50");
        Require(SceneCommand.Parse("crowd 1") == new SceneCommand(SceneAction.Crowd, CrowdMaxBodies: 1), "crowd 1");
        Require(SceneCommand.Parse("crowd 256") == new SceneCommand(SceneAction.Crowd, CrowdMaxBodies: 256), "crowd 256");
        foreach (var bad in new[] { "crowd", "crowd 0", "crowd 257", "crowd -5", "crowd abc", "crowd 50 extra" })
            Require(SceneCommand.Parse(bad) == null, "reject invalid crowd cmd: " + bad);

        Require(SceneCommand.Parse("wrinkles on") == new SceneCommand(SceneAction.Wrinkles, Enabled: true, WrinkleMode: CrowdWrinkleMode.AsymmetricLR), "wrinkles on");
        Require(SceneCommand.Parse("wrinkles lr") == new SceneCommand(SceneAction.Wrinkles, Enabled: true, WrinkleMode: CrowdWrinkleMode.AsymmetricLR), "wrinkles lr");
        Require(SceneCommand.Parse("wrinkles on lr") == new SceneCommand(SceneAction.Wrinkles, Enabled: true, WrinkleMode: CrowdWrinkleMode.AsymmetricLR), "wrinkles on lr");
        Require(SceneCommand.Parse("wrinkles sym") == new SceneCommand(SceneAction.Wrinkles, Enabled: true, WrinkleMode: CrowdWrinkleMode.Symmetric), "wrinkles sym");
        Require(SceneCommand.Parse("wrinkles on sym") == new SceneCommand(SceneAction.Wrinkles, Enabled: true, WrinkleMode: CrowdWrinkleMode.Symmetric), "wrinkles on sym");
        Require(SceneCommand.Parse("wrinkles off") == new SceneCommand(SceneAction.Wrinkles, Enabled: false, WrinkleMode: CrowdWrinkleMode.Disabled), "wrinkles off");
        Require(SceneCommand.Parse("crowd wrinkles on") == new SceneCommand(SceneAction.Wrinkles, Enabled: true, WrinkleMode: CrowdWrinkleMode.AsymmetricLR), "crowd wrinkles on");
        Require(SceneCommand.Parse("crowd wrinkles sym") == new SceneCommand(SceneAction.Wrinkles, Enabled: true, WrinkleMode: CrowdWrinkleMode.Symmetric), "crowd wrinkles sym");
        Require(SceneCommand.Parse("crowd wrinkles off") == new SceneCommand(SceneAction.Wrinkles, Enabled: false, WrinkleMode: CrowdWrinkleMode.Disabled), "crowd wrinkles off");
        foreach (var bad in new[] { "wrinkles", "wrinkles maybe", "wrinkles on extra", "crowd wrinkles", "crowd wrinkles 1" })
            Require(SceneCommand.Parse(bad) == null, "reject invalid wrinkles cmd: " + bad);
    }

    private static void CheckProtocolRoundTripAndValidation()
    {
        var builder = new CrowdBinaryProtocol.FrameBuilder();
        var bonesA = MakeBones(120, 0.1f);
        var bonesB = MakeBones(64, 0.25f);
        ulong[] removals = [0x1000_0001UL, 0x8100_0000_1000_0001UL];

        builder.BeginPoseFrame(42, 1766540000123L, 7, 129,
            CrowdFrameFlags.EpochReset | CrowdFrameFlags.LivePoseActive, 16384);

        var recA = new CrowdBodyRecordHeader
        {
            EntityId = 0x1000_1234UL,
            AppearanceHash = 0xCAFEBABE_12345678UL,
            OwnerEntityId = 0,
            WorldPos = new Vector3(12.5f, 3.25f, -44.75f),
            WorldRot = Quaternion.Normalize(new Quaternion(0.05f, 0.707f, -0.02f, 0.705f)),
            Scale = new Vector3(1.02f, 1.02f, 1.02f),
            Kind = CrowdEntityKind.LocalPlayer,
            Tier = CrowdTier.Near,
            PartialSkeletonCount = 3,
            BodyFlags = CrowdBodyFlags.IsVisible | CrowdBodyFlags.IsWeaponDrawn | CrowdBodyFlags.HasPose | CrowdBodyFlags.PoseFormatAffine,
            BoneCount = 120,
            VisorFlags = CrowdVisorFlags.VisorToggled | CrowdVisorFlags.VieraEarsHidden | CrowdVisorFlags.FacingCamera,
            EmoteId = 55,
            LipsOverride = 3,
            Wetness = 0.625f,
        };
        var recB = new CrowdBodyRecordHeader
        {
            EntityId = 0x2000_5678UL,
            AppearanceHash = 0xDEADBEEF_87654321UL,
            OwnerEntityId = 0x1000_1234UL,
            WorldPos = new Vector3(-8.0f, 3.25f, -40.0f),
            WorldRot = Quaternion.Identity,
            Scale = Vector3.One,
            Kind = CrowdEntityKind.Companion,
            Tier = CrowdTier.Mid,
            PartialSkeletonCount = 1,
            BodyFlags = CrowdBodyFlags.IsVisible | CrowdBodyFlags.HasPose | CrowdBodyFlags.PoseFormatAffine,
            BoneCount = 64,
            VisorFlags = CrowdVisorFlags.CoveredFromRain,
            EmoteId = 0,
            LipsOverride = 0,
            Wetness = 0.0f,
        };

        builder.WriteBody(in recA, bonesA);
        builder.WriteBody(in recB, bonesB);
        builder.WriteRemovals(removals);

        var packet = builder.Finish();
        try
        {
            var span = packet.Buffer.AsSpan(0, packet.Length);
            int expectedPayload = (80 + 120 * 48) + (80 + 64 * 48) + removals.Length * 8;
            Require(packet.Length == CrowdBinaryProtocol.FrameHeaderSize + expectedPayload, "exact pose frame byte length");

            var decodedBodies = new List<DecodedCrowdBody>();
            var decodedRemovals = new List<ulong>();
            var err = CrowdBinaryProtocol.TryDecodePoseFrame(span, out var hdr, decodedBodies, decodedRemovals);
            Require(err == CrowdDecodeError.Ok, "valid pose frame decodes cleanly");
            Require(hdr.Magic == CrowdBinaryProtocol.Magic && hdr.Version == 1, "magic and version");
            Require(hdr.PacketType == CrowdPacketType.PoseFrame, "packet type PoseFrame");
            Require((hdr.Flags & (CrowdFrameFlags.EpochReset | CrowdFrameFlags.HasRemovals | CrowdFrameFlags.LivePoseActive))
                == (CrowdFrameFlags.EpochReset | CrowdFrameFlags.HasRemovals | CrowdFrameFlags.LivePoseActive), "frame flags");
            Require(hdr.FrameSeq == 42 && hdr.TimestampMs == 1766540000123L && hdr.SceneEpoch == 7 && hdr.TerritoryId == 129, "header metadata");
            Require(hdr.BodyCount == 2 && hdr.RemovedCount == 2, "counts");

            Require(decodedBodies.Count == 2, "decoded body count");
            var a = decodedBodies[0];
            Require(a.Header.EntityId == recA.EntityId && a.Header.AppearanceHash == recA.AppearanceHash &&
                a.Header.WorldPos == recA.WorldPos && a.Header.WorldRot == recA.WorldRot && a.Header.Scale == recA.Scale &&
                a.Header.Kind == CrowdEntityKind.LocalPlayer && a.Header.Tier == CrowdTier.Near &&
                a.Header.PartialSkeletonCount == 3 && a.Header.BodyFlags == recA.BodyFlags &&
                a.Header.BoneCount == 120 && a.Header.VisorFlags == recA.VisorFlags &&
                a.Header.EmoteId == 55 && a.Header.LipsOverride == 3 && a.Header.Wetness == 0.625f, "body A header exact match");
            Require(a.GetBones(span).SequenceEqual(bonesA), "body A 120 bone matrices byte-exact");
            Require(decodedBodies[1].Header.OwnerEntityId == recB.OwnerEntityId &&
                decodedBodies[1].Header.Kind == CrowdEntityKind.Companion &&
                decodedBodies[1].GetBones(span).SequenceEqual(bonesB), "body B exact match");
            Require(decodedRemovals.SequenceEqual(removals), "removals exact match");

            // Negative / corruption safety tests
            Require(CrowdBinaryProtocol.TryDecodePoseFrame(span[..39], out _, decodedBodies, decodedRemovals) == CrowdDecodeError.TruncatedHeader, "reject truncated header");
            Require(CrowdBinaryProtocol.TryDecodePoseFrame(span[..^1], out _, decodedBodies, decodedRemovals) == CrowdDecodeError.TruncatedPayload, "reject truncated payload");

            var withExtra = new byte[packet.Length + 4];
            span.CopyTo(withExtra);
            Require(CrowdBinaryProtocol.TryDecodePoseFrame(withExtra, out _, decodedBodies, decodedRemovals) == CrowdDecodeError.TrailingBytes, "reject trailing bytes");

            var badMagic = span.ToArray();
            badMagic[0] = (byte)'X';
            Require(CrowdBinaryProtocol.TryDecodePoseFrame(badMagic, out _, decodedBodies, decodedRemovals) == CrowdDecodeError.BadMagic, "reject bad magic");

            var badVer = span.ToArray();
            BinaryPrimitives.WriteUInt16LittleEndian(badVer.AsSpan(4, 2), 99);
            Require(CrowdBinaryProtocol.TryDecodePoseFrame(badVer, out _, decodedBodies, decodedRemovals) == CrowdDecodeError.UnsupportedVersion, "reject bad version");

            var badType = span.ToArray();
            BinaryPrimitives.WriteUInt16LittleEndian(badType.AsSpan(6, 2), 0x000F);
            Require(CrowdBinaryProtocol.TryDecodePoseFrame(badType, out _, decodedBodies, decodedRemovals) == CrowdDecodeError.UnknownPacketType, "reject unknown packet type");

            var tooBig = span.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(tooBig.AsSpan(36, 4), CrowdBinaryProtocol.MaxPayloadBytes + 1);
            Require(CrowdBinaryProtocol.TryDecodePoseFrame(tooBig, out _, decodedBodies, decodedRemovals) == CrowdDecodeError.PayloadTooLarge, "reject oversized payload");

            var nanBone = span.ToArray();
            BinaryPrimitives.WriteSingleLittleEndian(nanBone.AsSpan(CrowdBinaryProtocol.FrameHeaderSize + CrowdBinaryProtocol.BodyRecordHeaderSize, 4), float.NaN);
            Require(CrowdBinaryProtocol.TryDecodePoseFrame(nanBone, out _, decodedBodies, decodedRemovals) == CrowdDecodeError.NonFiniteFloat, "reject NaN bone matrix");

            var tooManyBones = span.ToArray();
            BinaryPrimitives.WriteUInt16LittleEndian(tooManyBones.AsSpan(CrowdBinaryProtocol.FrameHeaderSize + 68, 2), CrowdBinaryProtocol.MaxBonesPerBody + 1);
            Require(CrowdBinaryProtocol.TryDecodePoseFrame(tooManyBones, out _, decodedBodies, decodedRemovals) == CrowdDecodeError.InvalidBoneCount, "reject >512 bones");
        }
        finally
        {
            packet.Return();
        }
    }

    private static void CheckWrinkleGatingAndProtocolRoundTrip()
    {
        var builderA = new CrowdBinaryProtocol.FrameBuilder();
        var builderB = new CrowdBinaryProtocol.FrameBuilder();
        var bones = MakeBones(4, 0.125f);
        ulong[] removals = [0x1000_0001UL, 0x2000_0002UL];

        var sampleWrinkles = new FacialWrinkleWeights
        {
            R0 = 0.85f, L0 = 0.15f,
            R1 = 0.40f, L1 = 0.60f,
            R2 = -0.25f, L2 = 0.0f,
            R3 = 1.00f, L3 = 0.50f,
            R4 = 0.33f, L4 = 0.77f,
            R5 = 2.25f, L5 = 0.05f,
        };

        var baseRec = new CrowdBodyRecordHeader
        {
            EntityId = 0x1000_AAAAUL,
            AppearanceHash = 0xABCD_1234_5678_9999UL,
            OwnerEntityId = 0,
            WorldPos = new Vector3(1f, 2f, 3f),
            WorldRot = Quaternion.Identity,
            Scale = Vector3.One,
            Kind = CrowdEntityKind.LocalPlayer,
            Tier = CrowdTier.Near,
            PartialSkeletonCount = 2,
            BodyFlags = CrowdBodyFlags.IsVisible | CrowdBodyFlags.HasPose | CrowdBodyFlags.PoseFormatAffine,
            BoneCount = 4,
            VisorFlags = CrowdVisorFlags.None,
            EmoteId = 42,
            LipsOverride = 7,
            Wetness = 0.25f,
        };

        // 1) Default gate OFF: 100% byte-for-byte identical to legacy RLBD v1 (zero trailing bytes)
        builderA.BeginPoseFrame(100, 1766540001000L, 3, 641, CrowdFrameFlags.LivePoseActive, 4096);
        builderA.WriteBody(in baseRec, bones);
        builderA.WriteRemovals(removals);
        var legacyPkt = builderA.Finish();

        var preTaggedRec = baseRec;
        preTaggedRec.BodyFlags |= CrowdBodyFlags.HasWrinkles; // Must be stripped when gate is OFF
        builderB.BeginPoseFrame(100, 1766540001000L, 3, 641,
            CrowdFrameFlags.LivePoseActive | CrowdFrameFlags.HasWrinkleTail | CrowdFrameFlags.WrinkleAsymmetricLR,
            4096, CrowdWrinkleMode.Disabled);
        builderB.WriteBody(in preTaggedRec, bones, in sampleWrinkles, emitWrinkles: true);
        builderB.WriteRemovals(removals);
        var gatedOffPkt = builderB.Finish();

        try
        {
            var spanLegacy = legacyPkt.Buffer.AsSpan(0, legacyPkt.Length);
            var spanOff = gatedOffPkt.Buffer.AsSpan(0, gatedOffPkt.Length);
            Require(spanLegacy.SequenceEqual(spanOff), "gate OFF must be 100% byte-for-byte identical to legacy RLBD v1");

            var decodedBodies = new List<DecodedCrowdBody>();
            var decodedRemovals = new List<ulong>();
            Require(CrowdBinaryProtocol.TryDecodePoseFrame(spanOff, out var hdrOff, decodedBodies, decodedRemovals) == CrowdDecodeError.Ok,
                "decode gate OFF frame");
            Require(!hdrOff.HasWrinkleTail && hdrOff.Reserved == 0 && hdrOff.WrinkleCount == 0 &&
                !decodedBodies[0].HasWrinkles && (decodedBodies[0].Header.BodyFlags & CrowdBodyFlags.HasWrinkles) == 0,
                "gate OFF clears tail flags and Reserved");
        }
        finally
        {
            legacyPkt.Return();
            gatedOffPkt.Return();
        }

        // 2) Gate ON (AsymmetricLR = 24 B/body) with 50 bodies (35 active + 5 zero-reset + 10 non-human/neutral)
        const int TotalBodies = 50;
        var expected = new FacialWrinkleWeights[TotalBodies];
        var emitted = new bool[TotalBodies];
        int expectedWrinkleCount = 0;
        builderA.BeginPoseFrame(101, 1766540001016L, 3, 641, CrowdFrameFlags.LivePoseActive, 64 * 1024, CrowdWrinkleMode.AsymmetricLR);
        for (int i = 0; i < TotalBodies; i++)
        {
            var rec = baseRec;
            rec.EntityId = (ulong)(0x5000 + i);
            rec.Kind = i < 40 ? CrowdEntityKind.Player : CrowdEntityKind.Mount;
            if (i < 35)
            {
                var w = default(FacialWrinkleWeights);
                w.SetSideFromLocal(
                    new Vector3(1f + 0.02f * i, 1f + 0.015f * i, 1f - 0.01f * i),
                    new Vector3(1f + 0.03f * i, 1f + 0.025f * i, 1f + 0.005f * i), side: 0);
                w.SetSideFromLocal(
                    new Vector3(1f + 0.01f * i, 1f + 0.025f * i, 1f + 0.02f * i),
                    new Vector3(1f + 0.005f * i, 1f + 0.01f * i, 1f + 0.04f * i), side: 1);
                expected[i] = w;
                emitted[i] = true;
                expectedWrinkleCount++;
                builderA.WriteBody(in rec, bones, in w, emitWrinkles: true);
            }
            else if (i < 40)
            {
                // Return-to-neutral explicit zero frame
                var zero = default(FacialWrinkleWeights);
                expected[i] = zero;
                emitted[i] = true;
                expectedWrinkleCount++;
                builderA.WriteBody(in rec, bones, in zero, emitWrinkles: true);
            }
            else
            {
                // Non-human / neutral -> 0 bytes overhead
                var zero = default(FacialWrinkleWeights);
                expected[i] = zero;
                emitted[i] = false;
                builderA.WriteBody(in rec, bones, in zero, emitWrinkles: false);
            }
        }
        builderA.WriteRemovals(removals);
        var asymPkt = builderA.Finish();
        try
        {
            var span = asymPkt.Buffer.AsSpan(0, asymPkt.Length);
            int expectedBytes = CrowdBinaryProtocol.FrameHeaderSize +
                TotalBodies * (CrowdBinaryProtocol.BodyRecordHeaderSize + 4 * CrowdBoneMatrix.SizeBytes) +
                removals.Length * 8 +
                expectedWrinkleCount * LiveWrinkles.AsymmetricBytes;
            Require(asymPkt.Length == expectedBytes, $"exact asymmetric wrinkle frame byte length ({asymPkt.Length} vs {expectedBytes})");

            var decodedBodies = new List<DecodedCrowdBody>(TotalBodies);
            var decodedRemovals = new List<ulong>(4);
            Require(CrowdBinaryProtocol.TryDecodePoseFrame(span, out var hdr, decodedBodies, decodedRemovals) == CrowdDecodeError.Ok,
                "decode 50-body asymmetric wrinkle frame");
            Require(hdr.HasWrinkleTail && hdr.WrinkleAsymmetricLR && hdr.Reserved == expectedWrinkleCount &&
                hdr.WrinkleCount == expectedWrinkleCount && decodedBodies.Count == TotalBodies &&
                decodedRemovals.SequenceEqual(removals),
                "asymmetric header flags, wrinkle_count, and removals");

            for (int i = 0; i < TotalBodies; i++)
            {
                var db = decodedBodies[i];
                Require(db.HasWrinkles == emitted[i], $"body {i} HasWrinkles flag");
                bool readOk = db.TryReadWrinkles(span, out var got);
                Require(readOk == emitted[i], $"body {i} TryReadWrinkles");
                if (emitted[i])
                {
                    for (int ch = 0; ch < LiveWrinkles.ChannelCount; ch++)
                    {
                        for (int side = 0; side < 2; side++)
                        {
                            float exp = expected[i].Get(ch, side);
                            float act = got.Get(ch, side);
                            Require(MathF.Abs(act - exp) <= 0.002f, $"body {i} ch={ch} side={side}: expected {exp}, got {act}");
                        }
                    }
                }
            }

            // Corruption tests on wrinkle tail
            var mismatchCount = span.ToArray();
            BinaryPrimitives.WriteUInt16LittleEndian(mismatchCount.AsSpan(34, 2), (ushort)(expectedWrinkleCount - 1));
            Require(CrowdBinaryProtocol.TryDecodePoseFrame(mismatchCount, out _, decodedBodies, decodedRemovals) == CrowdDecodeError.InvalidWrinkleTail,
                "reject mismatched wrinkle_count vs body flags");

            var missingHeaderFlag = span.ToArray();
            ushort clearedFlags = (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(missingHeaderFlag.AsSpan(6, 2)) & ~(ushort)CrowdFrameFlags.HasWrinkleTail);
            BinaryPrimitives.WriteUInt16LittleEndian(missingHeaderFlag.AsSpan(6, 2), clearedFlags);
            Require(CrowdBinaryProtocol.TryDecodePoseFrame(missingHeaderFlag, out _, decodedBodies, decodedRemovals) == CrowdDecodeError.InvalidWrinkleTail,
                "reject HasWrinkles body flag when HasWrinkleTail is 0");

            var truncatedTail = span[..^2].ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(truncatedTail.AsSpan(36, 4), (uint)(truncatedTail.Length - CrowdBinaryProtocol.FrameHeaderSize));
            Require(CrowdBinaryProtocol.TryDecodePoseFrame(truncatedTail, out _, decodedBodies, decodedRemovals) == CrowdDecodeError.TruncatedPayload,
                "reject truncated wrinkle tail");

            var trailingTail = new byte[span.Length + 4];
            span.CopyTo(trailingTail);
            BinaryPrimitives.WriteUInt32LittleEndian(trailingTail.AsSpan(36, 4), (uint)(trailingTail.Length - CrowdBinaryProtocol.FrameHeaderSize));
            Require(CrowdBinaryProtocol.TryDecodePoseFrame(trailingTail, out _, decodedBodies, decodedRemovals) == CrowdDecodeError.TrailingBytes,
                "reject trailing bytes after wrinkle tail");

            var nanTail = span.ToArray();
            BinaryPrimitives.WriteUInt16LittleEndian(nanTail.AsSpan(nanTail.Length - 2, 2), 0x7E00); // fp16 NaN
            Require(CrowdBinaryProtocol.TryDecodePoseFrame(nanTail, out _, decodedBodies, decodedRemovals) == CrowdDecodeError.NonFiniteFloat,
                "reject NaN fp16 in wrinkle tail");

            var infTail = span.ToArray();
            BinaryPrimitives.WriteUInt16LittleEndian(infTail.AsSpan(infTail.Length - 2, 2), 0x7C00); // fp16 +Inf
            Require(CrowdBinaryProtocol.TryDecodePoseFrame(infTail, out _, decodedBodies, decodedRemovals) == CrowdDecodeError.NonFiniteFloat,
                "reject +Inf fp16 in wrinkle tail");
        }
        finally
        {
            asymPkt.Return();
        }

        // 3) Gate ON (Symmetric = 12 B/body) round-trip
        builderA.BeginPoseFrame(102, 1766540001032L, 3, 641, CrowdFrameFlags.LivePoseActive, 4096, CrowdWrinkleMode.Symmetric);
        builderA.WriteBody(in baseRec, bones, in sampleWrinkles, emitWrinkles: true);
        var symPkt = builderA.Finish();
        try
        {
            var span = symPkt.Buffer.AsSpan(0, symPkt.Length);
            var decodedBodies = new List<DecodedCrowdBody>();
            var decodedRemovals = new List<ulong>();
            Require(CrowdBinaryProtocol.TryDecodePoseFrame(span, out var hdr, decodedBodies, decodedRemovals) == CrowdDecodeError.Ok,
                "decode symmetric wrinkle frame");
            Require(hdr.HasWrinkleTail && !hdr.WrinkleAsymmetricLR && hdr.WrinkleCount == 1, "symmetric header flags");
            Require(decodedBodies[0].TryReadWrinkles(span, out var gotSym), "read symmetric wrinkles");
            for (int ch = 0; ch < LiveWrinkles.ChannelCount; ch++)
            {
                float expMean = 0.5f * (sampleWrinkles.Get(ch, 0) + sampleWrinkles.Get(ch, 1));
                Require(MathF.Abs(gotSym.Get(ch, 0) - expMean) <= 0.002f &&
                    gotSym.Get(ch, 0) == gotSym.Get(ch, 1),
                    $"symmetric channel {ch} mirrors L==R==mean");
            }
        }
        finally
        {
            symPkt.Return();
        }

        // 4) Gate ON with zero active wrinkle bodies -> omits tail (0 overhead, legacy-clean)
        builderA.BeginPoseFrame(103, 1766540001048L, 3, 641, CrowdFrameFlags.LivePoseActive, 4096, CrowdWrinkleMode.AsymmetricLR);
        builderA.WriteBody(in baseRec, bones, in sampleWrinkles, emitWrinkles: false);
        var emptyTailPkt = builderA.Finish();
        try
        {
            var span = emptyTailPkt.Buffer.AsSpan(0, emptyTailPkt.Length);
            var decodedBodies = new List<DecodedCrowdBody>();
            var decodedRemovals = new List<ulong>();
            Require(CrowdBinaryProtocol.TryDecodePoseFrame(span, out var hdr, decodedBodies, decodedRemovals) == CrowdDecodeError.Ok,
                "decode gate ON with 0 active wrinkle bodies");
            Require(!hdr.HasWrinkleTail && hdr.Reserved == 0 && !decodedBodies[0].HasWrinkles,
                "0 active wrinkle bodies produces 0-byte tail");
        }
        finally
        {
            emptyTailPkt.Return();
        }
    }

    private static void CheckAppearanceHashAndBoneNames()
    {
        string[] boneNames = ["n_root", "n_hara", "j_kosi", "j_sebo_a", "j_kubi", "j_kao", "j_f_mabup_l", "j_f_mabup_r"];
        var packed = new byte[512];
        int packedLen = CrowdBinaryProtocol.PackBoneNames(boneNames, packed, out ulong boneHash);
        Require(packedLen > 0 && boneHash != 0, "pack bone names");

        var unpacked = new List<string>();
        Require(CrowdBinaryProtocol.TryUnpackBoneNames(packed.AsSpan(0, packedLen), boneNames.Length, unpacked), "unpack bone names");
        Require(unpacked.SequenceEqual(boneNames), "bone names exact round-trip");

        // Reject invalid characters in packed bone names
        var badPacked = packed[..packedLen].ToArray();
        badPacked[2] = (byte)'/';
        Require(!CrowdBinaryProtocol.TryUnpackBoneNames(badPacked, boneNames.Length, unpacked), "reject invalid ASCII bone name");

        var jsonA = Encoding.UTF8.GetBytes("{\"models\":[{\"slot\":0,\"stains\":[10,20]}],\"visor\":{\"toggled\":false}}");
        var jsonB = Encoding.UTF8.GetBytes("{\"models\":[{\"slot\":0,\"stains\":[10,86]}],\"visor\":{\"toggled\":false}}");
        ulong hashA1 = CrowdBinaryProtocol.ComputeAppearanceHash(jsonA, packed.AsSpan(0, packedLen));
        ulong hashA2 = CrowdBinaryProtocol.ComputeAppearanceHash(jsonA, packed.AsSpan(0, packedLen));
        ulong hashB = CrowdBinaryProtocol.ComputeAppearanceHash(jsonB, packed.AsSpan(0, packedLen));
        ulong hashBoneDiff = CrowdBinaryProtocol.ComputeAppearanceHash(jsonA, packed.AsSpan(0, packedLen - 2));
        Require(hashA1 != 0 && hashA1 == hashA2, "appearance hash deterministic");
        Require(hashA1 != hashB, "dual stain change alters appearance_hash");
        Require(hashA1 != hashBoneDiff, "bone palette change alters appearance_hash");

        // AppearanceBatch round-trip
        var builder = new CrowdBinaryProtocol.FrameBuilder();
        builder.BeginAppearanceBatch(41, 1766540000100L, 7, 129, CrowdFrameFlags.None);
        var entry = new CrowdAppearanceEntryHeader
        {
            EntityId = 0x1000_1234UL,
            AppearanceHash = hashA1,
            OwnerEntityId = 0,
            Kind = CrowdEntityKind.LocalPlayer,
            ModelType = 1,
            RaceSexId = 101,
            BoneCount = (ushort)boneNames.Length,
            Reserved = 0,
            BoneNamesBytes = (uint)packedLen,
            AppearanceJsonBytes = (uint)jsonA.Length,
        };
        builder.WriteAppearance(in entry, packed.AsSpan(0, packedLen), jsonA);
        var packet = builder.Finish();
        try
        {
            var entries = new List<DecodedCrowdAppearance>();
            var span = packet.Buffer.AsSpan(0, packet.Length);
            var err = CrowdBinaryProtocol.TryDecodeAppearanceBatch(span, out var hdr, entries);
            Require(err == CrowdDecodeError.Ok && hdr.PacketType == CrowdPacketType.AppearanceBatch && entries.Count == 1, "decode appearance batch");
            var decoded = entries[0];
            Require(decoded.Header.EntityId == entry.EntityId && decoded.Header.AppearanceHash == hashA1 &&
                decoded.Header.RaceSexId == 101 && decoded.Header.BoneCount == boneNames.Length, "appearance header match");
            Require(decoded.GetAppearanceJsonUtf8(span).SequenceEqual(jsonA), "appearance JSON UTF-8 exact match");
            Require(CrowdBinaryProtocol.TryUnpackBoneNames(decoded.GetPackedBoneNames(span), decoded.Header.BoneCount, unpacked) &&
                unpacked.SequenceEqual(boneNames), "appearance bone palette exact match");
        }
        finally
        {
            packet.Return();
        }
    }

    private static void CheckSchedulerHysteresisCapAndStaggering()
    {
        var scheduler = new CrowdScheduler();
        var due = new List<CrowdScheduledItem>(64);
        var removed = new List<ulong>(64);

        // 1) LocalPlayer never dropped even when MaxBodies = 1 and 60 candidates are closer
        scheduler.MaxBodies = 1;
        var crowded = new CrowdCandidate[61];
        for (int i = 0; i < 60; i++)
            crowded[i] = new CrowdCandidate((ulong)(2000 + i), 0, CrowdEntityKind.Player, new Vector3(1f + i * 0.1f, 0, 0), i);
        crowded[60] = new CrowdCandidate(1000UL, 0, CrowdEntityKind.LocalPlayer, new Vector3(120f, 0, 0), 60);
        var c1 = scheduler.Schedule(crowded, Vector3.Zero, Vector3.UnitZ, true, 0, due, removed);
        Require(c1.ActiveTotal == 1 && due.Count == 1 && due[0].EntityId == 1000UL && due[0].Tier == CrowdTier.Near,
            "LocalPlayer never dropped even at MaxBodies=1");

        // 2) Hysteresis anti-jitter across Near/Mid/Far boundaries
        scheduler.Reset();
        scheduler.MaxBodies = 50;
        CrowdScheduledItem StepSingle(float dist, ulong frame)
        {
            ReadOnlySpan<CrowdCandidate> one =
            [
                new CrowdCandidate(1UL, 0, CrowdEntityKind.LocalPlayer, Vector3.Zero, 0),
                new CrowdCandidate(2UL, 0, CrowdEntityKind.EventNpc, new Vector3(dist, 0, 0), 1, ForceUpdate: true),
            ];
            scheduler.Schedule(one, Vector3.Zero, Vector3.UnitX, true, frame, due, removed);
            return due.First(x => x.EntityId == 2UL);
        }

        Require(StepSingle(14.0f, 0).Tier == CrowdTier.Near, "enter Near <= 15m");
        Require(StepSingle(16.5f, 1).Tier == CrowdTier.Near, "stay Near inside 15..17m hysteresis");
        Require(StepSingle(17.5f, 2).Tier == CrowdTier.Mid, "exit Near -> Mid > 17m");
        Require(StepSingle(16.0f, 3).Tier == CrowdTier.Mid, "stay Mid inside 15..17m hysteresis");
        Require(StepSingle(37.0f, 4).Tier == CrowdTier.Mid, "stay Mid inside 35..38m hysteresis");
        Require(StepSingle(38.5f, 5).Tier == CrowdTier.Far, "exit Mid -> Far > 38m");
        Require(StepSingle(36.0f, 6).Tier == CrowdTier.Far, "stay Far inside 35..38m hysteresis");
        Require(StepSingle(72.0f, 7).Tier == CrowdTier.Far, "stay Far inside 70..74m exit hysteresis");

        // Cross 74m exit -> explicitly emitted in removedIds!
        ReadOnlySpan<CrowdCandidate> exited =
        [
            new CrowdCandidate(1UL, 0, CrowdEntityKind.LocalPlayer, Vector3.Zero, 0),
            new CrowdCandidate(2UL, 0, CrowdEntityKind.EventNpc, new Vector3(75.0f, 0, 0), 1),
        ];
        scheduler.Schedule(exited, Vector3.Zero, Vector3.UnitX, true, 8, due, removed);
        Require(removed.Count == 1 && removed[0] == 2UL, "leaving 74m emits explicit removal ID");

        // 3) 80 candidates capped to 50, balanced 60/30/15Hz staggering over 60 frames, and 0 GC in steady state
        scheduler.Reset();
        scheduler.MaxBodies = 50;
        var city = new CrowdCandidate[80];
        city[0] = new CrowdCandidate(1UL, 0, CrowdEntityKind.LocalPlayer, Vector3.Zero, 0);
        // 9 Near (<= 14m), 20 Mid (25m), 20 Far (50m), 30 overflow (> 55m)
        for (int i = 1; i <= 9; i++)
            city[i] = new CrowdCandidate((ulong)(i + 1), 0, i % 2 == 0 ? CrowdEntityKind.Player : CrowdEntityKind.EventNpc, new Vector3(5f + i * 0.8f, 0, 0), i);
        for (int i = 10; i <= 29; i++)
            city[i] = new CrowdCandidate((ulong)(i + 1), 0, i % 3 == 0 ? CrowdEntityKind.BattleNpc : CrowdEntityKind.Player, new Vector3(22f + (i - 10) * 0.4f, 0, 0), i);
        for (int i = 30; i <= 49; i++)
            city[i] = new CrowdCandidate((ulong)(i + 1), 0, i % 4 == 0 ? CrowdEntityKind.Companion : CrowdEntityKind.Mount, new Vector3(45f + (i - 30) * 0.4f, 0, 0), i);
        for (int i = 50; i < 80; i++)
            city[i] = new CrowdCandidate((ulong)(i + 1), 0, CrowdEntityKind.Player, new Vector3(60f + (i - 50) * 0.3f, 0, 0), i);

        // Warmup frame 0 (all 50 new -> emitted immediately)
        var spawnCounts = scheduler.Schedule(city, Vector3.Zero, Vector3.UnitX, true, 0, due, removed);
        Require(spawnCounts.ActiveTotal == 50 && spawnCounts.Near == 10 && spawnCounts.Mid == 20 && spawnCounts.Far == 20,
            $"expected 10/20/20 split, got {spawnCounts}");
        Require(due.Count == 50, "all 50 new bodies emitted immediately on spawn frame");

        var emitCountById = new Dictionary<ulong, int>();
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (ulong f = 1; f <= 60; f++)
        {
            var counts = scheduler.Schedule(city, Vector3.Zero, Vector3.UnitX, true, f, due, removed);
            Require(counts.ActiveTotal == 50, "cap stays 50");
            Require(due.Count == 25, $"expected balanced 10+10+5=25 due/frame, got {due.Count} on frame {f}");
            Require(removed.Count == 0, "no spurious removals");
            for (int i = 0; i < due.Count; i++)
            {
                ulong id = due[i].EntityId;
                emitCountById[id] = emitCountById.TryGetValue(id, out var n) ? n + 1 : 1;
            }
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        // Only Dictionary growth on frame 1 in emitCountById (outside scheduler); verify scheduler itself allocates 0:
        long schedAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (ulong f = 61; f <= 120; f++)
            scheduler.Schedule(city, Vector3.Zero, Vector3.UnitX, true, f, due, removed);
        long schedAllocAfter = GC.GetAllocatedBytesForCurrentThread();
        Require(schedAllocAfter == schedAllocBefore, $"CrowdScheduler steady-state GC must be 0, got {schedAllocAfter - schedAllocBefore} B");

        for (ulong id = 1; id <= 10; id++)
            Require(emitCountById[id] == 60, $"Near id={id} expected 60 emits, got {emitCountById[id]}");
        for (ulong id = 11; id <= 30; id++)
            Require(emitCountById[id] == 30, $"Mid id={id} expected 30 emits, got {emitCountById[id]}");
        for (ulong id = 31; id <= 50; id++)
            Require(emitCountById[id] == 15, $"Far id={id} expected 15 emits, got {emitCountById[id]}");
        _ = allocBefore;
        _ = allocAfter;
    }

    private static async Task CheckCrowdTransportOrderingAndBackpressure()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;

        using var stateListener = new TcpListener(IPAddress.Loopback, 0);
        stateListener.Start();
        int statePort = ((IPEndPoint)stateListener.LocalEndpoint).Port;
        using var layoutListener = new TcpListener(IPAddress.Loopback, statePort + 1);
        layoutListener.Start();
        int crowdPort;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            crowdPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        Exception? failure = null;
        using var transport = new SceneTransport(statePort, e => failure = e, crowdPort);

        // Before crowd client listens: CrowdConnected is false, publishing returns buffer immediately without throwing.
        var earlyBuilder = new CrowdBinaryProtocol.FrameBuilder();
        earlyBuilder.BeginPoseFrame(1, 1000, 1, 129, CrowdFrameFlags.None);
        transport.PublishCrowdPose(earlyBuilder.Finish(), Samples.NowUs);
        Require(!transport.CrowdConnected, "crowd disconnected before peer accepts");

        using var crowdListener = new TcpListener(IPAddress.Loopback, crowdPort);
        crowdListener.Start();

        using var crowdPeer = await crowdListener.AcceptTcpClientAsync(token);
        using var crowdStream = crowdPeer.GetStream();
        while (!transport.CrowdConnected) await Task.Delay(5, token);
        Require(transport.AnyConnected, "AnyConnected true even when only crowd channel connected");

        // Publish AppearanceBatch then PoseFrame -> peer must receive AppearanceBatch strictly first.
        var appJson = Encoding.UTF8.GetBytes("{\"models\":[]}");
        var boneNames = new byte[64];
        int bnLen = CrowdBinaryProtocol.PackBoneNames(["n_root", "j_kosi"], boneNames, out _);
        ulong hash = CrowdBinaryProtocol.ComputeAppearanceHash(appJson, boneNames.AsSpan(0, bnLen));

        var ab = new CrowdBinaryProtocol.FrameBuilder();
        ab.BeginAppearanceBatch(1, 2000, 1, 129, CrowdFrameFlags.None);
        ab.WriteAppearance(new CrowdAppearanceEntryHeader
        {
            EntityId = 99UL,
            AppearanceHash = hash,
            Kind = CrowdEntityKind.Player,
            ModelType = 1,
            RaceSexId = 201,
            BoneCount = 2,
            BoneNamesBytes = (uint)bnLen,
            AppearanceJsonBytes = (uint)appJson.Length,
        }, boneNames.AsSpan(0, bnLen), appJson);

        var pb = new CrowdBinaryProtocol.FrameBuilder();
        pb.BeginPoseFrame(2, 2001, 1, 129, CrowdFrameFlags.LivePoseActive);
        pb.WriteBody(new CrowdBodyRecordHeader
        {
            EntityId = 99UL,
            AppearanceHash = hash,
            WorldPos = new Vector3(1, 2, 3),
            WorldRot = Quaternion.Identity,
            Scale = Vector3.One,
            Kind = CrowdEntityKind.Player,
            Tier = CrowdTier.Near,
            PartialSkeletonCount = 1,
            BodyFlags = CrowdBodyFlags.IsVisible | CrowdBodyFlags.HasPose | CrowdBodyFlags.PoseFormatAffine,
            BoneCount = 2,
            VisorFlags = CrowdVisorFlags.VisorToggled,
        }, MakeBones(2, 0.05f));

        transport.PublishCrowdAppearance(ab.Finish());
        transport.PublishCrowdPose(pb.Finish(), Samples.NowUs);

        var firstPacket = await ReadExactPacket(crowdStream, token);
        var secondPacket = await ReadExactPacket(crowdStream, token);

        var appEntries = new List<DecodedCrowdAppearance>();
        Require(CrowdBinaryProtocol.TryDecodeAppearanceBatch(firstPacket, out var h1, appEntries) == CrowdDecodeError.Ok &&
            h1.FrameSeq == 1 && appEntries.Count == 1 && appEntries[0].Header.AppearanceHash == hash,
            "AppearanceBatch received strictly before PoseFrame");

        var poseBodies = new List<DecodedCrowdBody>();
        var poseRemovals = new List<ulong>();
        Require(CrowdBinaryProtocol.TryDecodePoseFrame(secondPacket, out var h2, poseBodies, poseRemovals) == CrowdDecodeError.Ok &&
            h2.FrameSeq == 2 && poseBodies.Count == 1 && poseBodies[0].Header.VisorFlags == CrowdVisorFlags.VisorToggled,
            "PoseFrame received second with intact visor flags");

        Require(transport.CrowdSnapshot() is { Connected: 1, Lines: 2 } && transport.CrowdSnapshot().Bytes == firstPacket.Length + secondPacket.Length,
            "crowd channel metrics accurate");
        Require(failure == null, "no transport errors");
    }

    private static async Task<byte[]> ReadExactPacket(NetworkStream stream, CancellationToken token)
    {
        var hdrBytes = new byte[CrowdBinaryProtocol.FrameHeaderSize];
        await ReadExact(stream, hdrBytes, token);
        Require(CrowdBinaryProtocol.TryReadFrameHeader(hdrBytes, out var hdr) == CrowdDecodeError.Ok, "valid header over TCP");
        var full = new byte[CrowdBinaryProtocol.FrameHeaderSize + hdr.PayloadBytes];
        Buffer.BlockCopy(hdrBytes, 0, full, 0, hdrBytes.Length);
        if (hdr.PayloadBytes > 0)
            await ReadExact(stream, full.AsMemory(CrowdBinaryProtocol.FrameHeaderSize, (int)hdr.PayloadBytes), token);
        return full;
    }

    private static async Task ReadExact(NetworkStream stream, Memory<byte> dst, CancellationToken token)
    {
        int read = 0;
        while (read < dst.Length)
        {
            int n = await stream.ReadAsync(dst[read..], token);
            if (n <= 0) throw new EndOfStreamException();
            read += n;
        }
    }

    private static void RunFiftyBodySixtyHzBenchmark()
    {
        const int BodyCount = 50;
        const int BonesPerBody = 120;
        const int WarmupFrames = 30;
        const int MeasureFrames = 300; // 5s @ 60Hz

        var scheduler = new CrowdScheduler { MaxBodies = BodyCount };
        var builder = new CrowdBinaryProtocol.FrameBuilder();
        var due = new List<CrowdScheduledItem>(BodyCount);
        var removed = new List<ulong>(BodyCount);

        // Realistic city distribution: 10 Near (60Hz) + 20 Mid (30Hz -> 10/f) + 20 Far (15Hz -> 5/f) = 25 bodies/frame avg.
        var candidates = new CrowdCandidate[BodyCount];
        candidates[0] = new CrowdCandidate(1UL, 0, CrowdEntityKind.LocalPlayer, Vector3.Zero, 0);
        for (int i = 1; i < 10; i++)
            candidates[i] = new CrowdCandidate((ulong)(i + 1), 0, CrowdEntityKind.Player, new Vector3(4f + i, 0, 0), i);
        for (int i = 10; i < 30; i++)
            candidates[i] = new CrowdCandidate((ulong)(i + 1), 0, i % 2 == 0 ? CrowdEntityKind.EventNpc : CrowdEntityKind.BattleNpc, new Vector3(24f, 0, i - 10), i);
        for (int i = 30; i < 50; i++)
            candidates[i] = new CrowdCandidate((ulong)(i + 1), 0, i % 2 == 0 ? CrowdEntityKind.Mount : CrowdEntityKind.Companion, new Vector3(50f, 0, i - 30), i);

        var boneMatrices = new CrowdBoneMatrix[BodyCount][];
        var boneNames = new string[BonesPerBody];
        for (int b = 0; b < BonesPerBody; b++)
            boneNames[b] = $"j_bone_{b:D3}_lr";
        for (int i = 0; i < BodyCount; i++)
            boneMatrices[i] = MakeBones(BonesPerBody, 0.01f * (i + 1));

        // 1) Warmup binary path
        for (ulong f = 0; f < WarmupFrames; f++)
        {
            scheduler.Schedule(candidates, Vector3.Zero, Vector3.UnitX, true, f, due, removed);
            builder.BeginPoseFrame(f + 1, 1766540000000L + (long)(f * 16), 1, 129, CrowdFrameFlags.LivePoseActive, 256 * 1024);
            for (int i = 0; i < due.Count; i++)
            {
                var item = due[i];
                var hdr = MakeBodyHeader(item, BonesPerBody);
                builder.WriteBody(in hdr, boneMatrices[item.CandidateIndex]);
            }
            builder.Finish().Return();
        }

        // 2) Measure 300 frames of 50-body 60Hz staggered RLBD binary encoding
        var frameTimesMs = new double[MeasureFrames];
        long totalBinaryBytes = 0;
        long totalBodiesEmitted = 0;
        long gcBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int f = 0; f < MeasureFrames; f++)
        {
            long t0 = Stopwatch.GetTimestamp();
            scheduler.Schedule(candidates, Vector3.Zero, Vector3.UnitX, true, (ulong)(WarmupFrames + f), due, removed);
            builder.BeginPoseFrame((ulong)(WarmupFrames + f + 1), 1766540000000L + f * 16L, 1, 129, CrowdFrameFlags.LivePoseActive, 256 * 1024);
            for (int i = 0; i < due.Count; i++)
            {
                var item = due[i];
                var hdr = MakeBodyHeader(item, BonesPerBody);
                builder.WriteBody(in hdr, boneMatrices[item.CandidateIndex]);
            }
            var pkt = builder.Finish();
            totalBinaryBytes += pkt.Length;
            totalBodiesEmitted += due.Count;
            pkt.Return();
            frameTimesMs[f] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }
        long gcAfter = GC.GetAllocatedBytesForCurrentThread();
        long binaryGcBytes = gcAfter - gcBefore;

        Array.Sort(frameTimesMs);
        double binaryMeanMs = frameTimesMs.Average();
        double binaryP95Ms = frameTimesMs[(int)(MeasureFrames * 0.95)];
        double binaryMaxMs = frameTimesMs[^1];
        double binaryAvgBytes = (double)totalBinaryBytes / MeasureFrames;
        double binaryGcPerFrame = (double)binaryGcBytes / MeasureFrames;

        // 3) Also measure full 50-body peak frame (all 50 bodies × 120 bones in 1 frame)
        long peakT0 = Stopwatch.GetTimestamp();
        builder.BeginPoseFrame(9999, 1766540009999L, 1, 129, CrowdFrameFlags.LivePoseActive, 512 * 1024);
        for (int i = 0; i < BodyCount; i++)
        {
            var hdr = MakeBodyHeader(new CrowdScheduledItem((ulong)(i + 1), 0, candidates[i].Kind, CrowdTier.Near, i, 5f, false), BonesPerBody);
            builder.WriteBody(in hdr, boneMatrices[i]);
        }
        var peakPkt = builder.Finish();
        int peakBinaryBytes = peakPkt.Length;
        peakPkt.Return();
        double peakBinaryMs = Stopwatch.GetElapsedTime(peakT0).TotalMilliseconds;

        // 4) Measure Legacy Base64 JSON for the same 50 bodies × 120 bones (10 frames averaged to stay fast)
        string realisticAppearanceJson = new string('x', 4200);
        const int LegacySamples = 10;
        long legacyTotalBytes = 0;
        double legacyTotalMs = 0;
        long legacyGcBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int s = 0; s < LegacySamples; s++)
        {
            long t0 = Stopwatch.GetTimestamp();
            var legacyActors = new Actor[BodyCount];
            for (int i = 0; i < BodyCount; i++)
            {
                using var ms = new MemoryStream(8192);
                using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
                var bones = boneMatrices[i];
                for (int b = 0; b < BonesPerBody; b++)
                {
                    var name = boneNames[b];
                    bw.Write((byte)name.Length);
                    bw.Write(Encoding.ASCII.GetBytes(name));
                    ref readonly var m = ref bones[b];
                    bw.Write(m.Tx); bw.Write(m.Ty); bw.Write(m.Tz);
                    bw.Write(m.BxX); bw.Write(m.BxY); bw.Write(m.BxZ);
                    bw.Write(m.ByX); bw.Write(m.ByY); bw.Write(m.ByZ);
                    bw.Write(m.BzX); bw.Write(m.BzY); bw.Write(m.BzZ);
                }
                legacyActors[i] = new Actor(i + 1, [1f, 2f, 3f], 0f, 101, "e0001v01",
                    ms.ToArray(), realisticAppearanceJson, 1f, [0f, 0f, 0f, 1f], "affine");
            }
            var legacyFrame = new Frame(1, s + 1, 129, [0f, 1.5f, 0f], [0f, 1.5f, 10f], 60f, 1.77f, legacyActors);
            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(legacyFrame);
            legacyTotalBytes += jsonBytes.Length;
            legacyTotalMs += Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }
        long legacyGcAfter = GC.GetAllocatedBytesForCurrentThread();
        double legacyMeanMs = legacyTotalMs / LegacySamples;
        double legacyAvgBytes = (double)legacyTotalBytes / LegacySamples;
        double legacyGcPerFrame = (double)(legacyGcAfter - legacyGcBefore) / LegacySamples;

        double sizeReductionPct = (1.0 - binaryAvgBytes / legacyAvgBytes) * 100.0;
        double peakSizeReductionPct = (1.0 - peakBinaryBytes / legacyAvgBytes) * 100.0;

        Console.WriteLine("=== P2-2 50-Body x 120-Bone x 60Hz x 300-Frame Benchmark ===");
        Console.WriteLine($"RLBD Binary (60/30/15Hz avg {totalBodiesEmitted / (double)MeasureFrames:F1} bodies/f): " +
            $"mean={binaryMeanMs:F4} ms, p95={binaryP95Ms:F4} ms, max={binaryMaxMs:F4} ms, " +
            $"payload={binaryAvgBytes / 1024.0:F1} KiB/f ({binaryAvgBytes * 60.0 / (1024.0 * 1024.0):F2} MiB/s), " +
            $"GC={binaryGcBytes} B total ({binaryGcPerFrame:F1} B/f)");
        Console.WriteLine($"RLBD Binary Peak (all 50 bodies x 120 bones in 1 frame): " +
            $"time={peakBinaryMs:F4} ms, payload={peakBinaryBytes / 1024.0:F1} KiB/f");
        Console.WriteLine($"Legacy Base64 JSON (50 bodies x 120 bones + appearance): " +
            $"mean={legacyMeanMs:F3} ms, payload={legacyAvgBytes / 1024.0:F1} KiB/f ({legacyAvgBytes * 60.0 / (1024.0 * 1024.0):F2} MiB/s), " +
            $"GC={legacyGcPerFrame / 1024.0:F1} KiB/f");
        Console.WriteLine($"Reduction: staggered payload -{sizeReductionPct:F1}%, peak payload -{peakSizeReductionPct:F1}%, " +
            $"encode speedup {legacyMeanMs / Math.Max(binaryMeanMs, 1e-6):F1}x");

        Require(binaryMeanMs < 0.5, $"mean binary encode time {binaryMeanMs:F4} ms exceeded 0.5 ms target");
        Require(binaryGcBytes == 0, $"expected 0 GC bytes in 300-frame binary steady state, got {binaryGcBytes}");
        Require(sizeReductionPct > 70.0, $"expected >70% payload reduction vs legacy JSON, got {sizeReductionPct:F1}%");
    }

    private static void RunFiftyBodyWrinkleBenchmark()
    {
        const int BodyCount = 50;
        const int WarmupFrames = 200;
        const int MeasureFrames = 2000;

        var builder = new CrowdBinaryProtocol.FrameBuilder();
        var headers = new CrowdBodyRecordHeader[BodyCount];
        var weights = new FacialWrinkleWeights[BodyCount];
        var emptyBones = Array.Empty<CrowdBoneMatrix>();
        var decodedBodies = new List<DecodedCrowdBody>(BodyCount);
        var decodedRemovals = new List<ulong>(8);

        for (int i = 0; i < BodyCount; i++)
        {
            headers[i] = MakeBodyHeader(
                new CrowdScheduledItem((ulong)(i + 1), 0, CrowdEntityKind.Player, CrowdTier.Near, i, 5f, false),
                boneCount: 0);
            weights[i].SetSideFromLocal(
                new Vector3(1.2f + i * 0.01f, 1.1f, 1.3f),
                new Vector3(1.05f, 1.4f, 1.0f + i * 0.005f), side: 0);
            weights[i].SetSideFromLocal(
                new Vector3(1.1f, 1.25f, 1.0f + i * 0.008f),
                new Vector3(1.2f, 1.15f, 1.35f), side: 1);
        }

        // Warmup both baseline (gate OFF) and wrinkle-enabled (gate ON, AsymmetricLR 24 B/body)
        for (int f = 0; f < WarmupFrames; f++)
        {
            builder.BeginPoseFrame((ulong)(f + 1), 1766540000000L, 1, 641, CrowdFrameFlags.LivePoseActive, 16 * 1024, CrowdWrinkleMode.Disabled);
            for (int i = 0; i < BodyCount; i++)
                builder.WriteBody(in headers[i], emptyBones);
            builder.Finish().Return();

            builder.BeginPoseFrame((ulong)(f + 1), 1766540000000L, 1, 641, CrowdFrameFlags.LivePoseActive, 16 * 1024, CrowdWrinkleMode.AsymmetricLR);
            for (int i = 0; i < BodyCount; i++)
                builder.WriteBody(in headers[i], emptyBones, in weights[i], emitWrinkles: true);
            var pkt = builder.Finish();
            CrowdBinaryProtocol.TryDecodePoseFrame(pkt.Buffer.AsSpan(0, pkt.Length), out _, decodedBodies, decodedRemovals);
            pkt.Return();
        }

        // Measure pure 50-body wrinkle encode (gate ON AsymmetricLR, 50 bodies x 24 B = 1,200 B tail)
        long gcBefore = GC.GetAllocatedBytesForCurrentThread();
        long t0 = Stopwatch.GetTimestamp();
        int tailBytes = 0;
        for (int f = 0; f < MeasureFrames; f++)
        {
            builder.BeginPoseFrame((ulong)(f + 1), 1766540000000L, 1, 641, CrowdFrameFlags.LivePoseActive, 16 * 1024, CrowdWrinkleMode.AsymmetricLR);
            for (int i = 0; i < BodyCount; i++)
                builder.WriteBody(in headers[i], emptyBones, in weights[i], emitWrinkles: true);
            var pkt = builder.Finish();
            tailBytes = pkt.Length;
            pkt.Return();
        }
        double totalUs = Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
        long gcAfter = GC.GetAllocatedBytesForCurrentThread();
        long gcBytes = gcAfter - gcBefore;
        double meanUs = totalUs / MeasureFrames;

        // Also measure 50-body gate OFF baseline for exact delta
        long tBase = Stopwatch.GetTimestamp();
        for (int f = 0; f < MeasureFrames; f++)
        {
            builder.BeginPoseFrame((ulong)(f + 1), 1766540000000L, 1, 641, CrowdFrameFlags.LivePoseActive, 16 * 1024, CrowdWrinkleMode.Disabled);
            for (int i = 0; i < BodyCount; i++)
                builder.WriteBody(in headers[i], emptyBones);
            builder.Finish().Return();
        }
        double baseMeanUs = Stopwatch.GetElapsedTime(tBase).TotalMicroseconds / MeasureFrames;
        double wrinkleOverheadUs = Math.Max(0.0, meanUs - baseMeanUs);

        Console.WriteLine($"=== Wave V4-1 50-Body 6x[R,L] Wrinkle Tail Benchmark ({MeasureFrames} frames) ===");
        Console.WriteLine($"50-body full encode w/ wrinkles: {meanUs:F2} us/f (baseline {baseMeanUs:F2} us/f, wrinkle delta {wrinkleOverheadUs:F2} us/f), " +
            $"packet={tailBytes} B (tail=1200 B), GC={gcBytes} B");

        Require(gcBytes == 0, $"expected 0 GC bytes in 50-body wrinkle encode steady state, got {gcBytes}");
        Require(wrinkleOverheadUs < 10.0, $"50-body wrinkle encode overhead {wrinkleOverheadUs:F2} us exceeded 10 us target");
        Require(meanUs < 10.0, $"50-body header+wrinkle encode {meanUs:F2} us exceeded 10 us target");
    }

    private static CrowdBodyRecordHeader MakeBodyHeader(CrowdScheduledItem item, ushort boneCount) => new()
    {
        EntityId = item.EntityId,
        AppearanceHash = 0x1122334455667788UL ^ item.EntityId,
        OwnerEntityId = item.OwnerEntityId,
        WorldPos = new Vector3(item.DistanceMeters, 0f, 0f),
        WorldRot = Quaternion.Identity,
        Scale = Vector3.One,
        Kind = item.Kind,
        Tier = item.Tier,
        PartialSkeletonCount = 2,
        BodyFlags = CrowdBodyFlags.IsVisible | CrowdBodyFlags.HasPose | CrowdBodyFlags.PoseFormatAffine,
        BoneCount = boneCount,
        VisorFlags = CrowdVisorFlags.None,
    };

    private static CrowdBoneMatrix[] MakeBones(int count, float seed)
    {
        var arr = new CrowdBoneMatrix[count];
        for (int i = 0; i < count; i++)
        {
            arr[i] = new CrowdBoneMatrix
            {
                Tx = seed + i * 0.001f,
                Ty = seed * 0.5f,
                Tz = -seed * 0.25f,
                BxX = 1f, BxY = 0f, BxZ = 0f,
                ByX = 0f, ByY = 1f, ByZ = 0f,
                BzX = 0f, BzY = 0f, BzZ = 1f,
            };
        }
        return arr;
    }
}
