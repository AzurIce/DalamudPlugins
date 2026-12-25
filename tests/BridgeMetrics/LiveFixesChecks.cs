using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using RenderLab.Scene;

internal static class LiveFixesChecks
{
    private static void Require(bool ok, string condition)
    {
        if (!ok) throw new InvalidDataException("LiveFixesChecks failed: " + condition);
    }

    public static async Task Run()
    {
        CheckSkip3DVisibilityPolicy();
        CheckLayoutHashCollisionElimination();
        CheckPoseFallbackPolicyAndAppearanceStability();
        CheckMovingBgPartTrackerAndSteadyBackoff();
        CheckDoorTimelineWakeAndVisibilityLoss();
        CheckDistanceTieringAndPrioritySlots();
        CheckOutdoorOrphanScanBudget();
        CheckLocalLightNoiseTolerance();
        await CheckTransportPublishLayoutDelta();
        Console.WriteLine("Live-fixes & Item 594/650 checks (skip3D bit 0x01, Timeline wake, fast visibility removal, compact pierAnim, distance tiering, outdoor scan budget, local light noise tolerance) passed");
    }

    private static void CheckSkip3DVisibilityPolicy()
    {
        // Vanilla (!skip3D): strictly requires (Flags & 0x09) == 0x09
        Require(SceneVisibilityPolicy.IsDrawObjectVisible(true, 0x09, true, true, 0u, isLocalPlayer: true, isAttachmentHidden: false, skip3D: false),
            "!skip3D 0x09 visible");
        Require(!SceneVisibilityPolicy.IsDrawObjectVisible(true, 0x01, true, true, 0u, isLocalPlayer: true, isAttachmentHidden: false, skip3D: false),
            "!skip3D missing 0x08 hidden");
        Require(!SceneVisibilityPolicy.IsDrawObjectVisible(true, 0x08, true, true, 0u, isLocalPlayer: false, isAttachmentHidden: false, skip3D: false),
            "!skip3D missing 0x01 hidden");
        Require(!SceneVisibilityPolicy.IsDrawObjectVisible(false, 0x09, true, true, 0u, isLocalPlayer: true, isAttachmentHidden: false, skip3D: false),
            "null draw object always hidden");

        // skip3D=true: never hides LocalPlayer/NPC/weapons solely due to missing 0x08
        Require(SceneVisibilityPolicy.IsDrawObjectVisible(true, 0x01, true, false, 0u, isLocalPlayer: true, isAttachmentHidden: false, skip3D: true),
            "skip3D LocalPlayer visible with Flags=0x01");
        Require(SceneVisibilityPolicy.IsDrawObjectVisible(true, 0x00, true, false, 0u, isLocalPlayer: true, isAttachmentHidden: false, skip3D: true),
            "skip3D LocalPlayer visible with Flags=0x00 when not logically hidden");
        Require(!SceneVisibilityPolicy.IsDrawObjectVisible(true, 0x01, true, true, SceneVisibilityPolicy.GameObjectRenderFlagModelHidden, isLocalPlayer: true, isAttachmentHidden: false, skip3D: true),
            "skip3D LocalPlayer hidden in first-person (VisibilityFlags.Model=0x02)");
        Require(SceneVisibilityPolicy.IsDrawObjectVisible(true, 0x01, true, false, 0x800u, isLocalPlayer: true, isAttachmentHidden: false, skip3D: true),
            "skip3D LocalPlayer visible when only Nameplate flag (0x800) is set");

        // Non-local characters/NPCs/retainers under skip3D
        Require(SceneVisibilityPolicy.IsDrawObjectVisible(true, 0x01, true, true, 0u, isLocalPlayer: false, isAttachmentHidden: false, skip3D: true),
            "skip3D NPC visible with Flags=0x01 + readyToDraw");
        Require(SceneVisibilityPolicy.IsDrawObjectVisible(true, 0x00, true, true, 0u, isLocalPlayer: false, isAttachmentHidden: false, skip3D: true),
            "skip3D NPC visible with Flags=0x00 + readyToDraw");
        Require(SceneVisibilityPolicy.IsDrawObjectVisible(true, 0x01, true, false, 0u, isLocalPlayer: false, isAttachmentHidden: false, skip3D: true),
            "skip3D NPC visible with logical bit 0x01");
        Require(!SceneVisibilityPolicy.IsDrawObjectVisible(true, 0x00, true, false, 0u, isLocalPlayer: false, isAttachmentHidden: false, skip3D: true),
            "skip3D NPC hidden when neither readyToDraw nor logical bit 0x01");
        Require(!SceneVisibilityPolicy.IsDrawObjectVisible(true, 0x09, true, true, SceneVisibilityPolicy.GameObjectRenderFlagModelHidden, isLocalPlayer: false, isAttachmentHidden: false, skip3D: true),
            "skip3D NPC hidden when VisibilityFlags.Model is set");

        // Weapon attachments (no NativeObject) under skip3D
        Require(SceneVisibilityPolicy.IsDrawObjectVisible(true, 0x01, false, false, 0u, isLocalPlayer: false, isAttachmentHidden: false, skip3D: true),
            "skip3D weapon visible without 0x08");
        Require(SceneVisibilityPolicy.IsDrawObjectVisible(true, 0x00, false, false, 0u, isLocalPlayer: false, isAttachmentHidden: false, skip3D: true),
            "skip3D weapon visible when !weapon.IsHidden");
        Require(!SceneVisibilityPolicy.IsDrawObjectVisible(true, 0x09, false, false, 0u, isLocalPlayer: false, isAttachmentHidden: true, skip3D: true),
            "skip3D hidden weapon stays hidden");

        // BgParts visibility (always requires hasGraphicsObject && isLayoutActive && bit 0x01; never drops on missing 0x08)
        Require(!SceneVisibilityPolicy.IsBgPartVisible(hasGraphicsObject: false, isLayoutActive: true, graphicsFlags: 0x09, skip3D: true),
            "BgPart without GraphicsObject hidden");
        Require(SceneVisibilityPolicy.IsBgPartVisible(hasGraphicsObject: true, isLayoutActive: true, graphicsFlags: 0x01, skip3D: true),
            "skip3D BgPart with (0x01=1, 0x08=0) furniture RETAINED");
        Require(SceneVisibilityPolicy.IsBgPartVisible(hasGraphicsObject: true, isLayoutActive: true, graphicsFlags: 0x09, skip3D: true),
            "skip3D BgPart with (0x01=1, 0x08=1) RETAINED");
        Require(!SceneVisibilityPolicy.IsBgPartVisible(hasGraphicsObject: true, isLayoutActive: true, graphicsFlags: 0x00, skip3D: true),
            "skip3D active BgPart with logical bit 0x01=0 (closed door leaf hidden by Timeline) MUST be hidden");
        Require(!SceneVisibilityPolicy.IsBgPartVisible(hasGraphicsObject: true, isLayoutActive: true, graphicsFlags: 0x08, skip3D: true),
            "skip3D active BgPart with (0x01=0, 0x08=1) MUST be hidden");
        Require(!SceneVisibilityPolicy.IsBgPartVisible(hasGraphicsObject: true, isLayoutActive: false, graphicsFlags: 0x09, skip3D: true),
            "skip3D inactive BgPart hidden even if flags=0x09");
        Require(!SceneVisibilityPolicy.IsBgPartVisible(hasGraphicsObject: true, isLayoutActive: false, graphicsFlags: 0x00, skip3D: true),
            "skip3D inactive & logically hidden BgPart hidden");
        Require(SceneVisibilityPolicy.IsBgPartVisible(hasGraphicsObject: true, isLayoutActive: true, graphicsFlags: 0x01, skip3D: false),
            "!skip3D BgPart with 0x08 frustum-culled NOT deleted (UE handles frustum culling)");
        Require(!SceneVisibilityPolicy.IsBgPartVisible(hasGraphicsObject: true, isLayoutActive: true, graphicsFlags: 0x00, skip3D: false),
            "!skip3D BgPart with logical bit 0x01 cleared is hidden");
        Require(!SceneVisibilityPolicy.IsBgPartVisible(hasGraphicsObject: true, isLayoutActive: false, graphicsFlags: 0x01, skip3D: false),
            "!skip3D inactive BgPart is hidden");

        // Orphan scene-graph BgObjects must strictly check bit 0x01
        Require(SceneVisibilityPolicy.IsOrphanBgObjectVisible(true, 0x01), "orphan BgObject with 0x01=1, 0x08=0 visible");
        Require(SceneVisibilityPolicy.IsOrphanBgObjectVisible(true, 0x09), "orphan BgObject with 0x09 visible");
        Require(!SceneVisibilityPolicy.IsOrphanBgObjectVisible(true, 0x00), "orphan BgObject with 0x01=0 hidden");
        Require(!SceneVisibilityPolicy.IsOrphanBgObjectVisible(true, 0x08), "orphan BgObject with 0x08 only (0x01=0) hidden");
        Require(!SceneVisibilityPolicy.IsOrphanBgObjectVisible(false, 0x09), "null orphan BgObject hidden");

        // Housing/EventObj mannequins with CharacterBase draw objects
        Require(SceneVisibilityPolicy.ResolveFallbackCrowdKind(isHousingOrEventObj: true, isCharacterBaseDrawObject: true) == CrowdEntityKind.EventNpc,
            "Housing/EventObj CharacterBase routes to Crowd EventNpc");
        Require(SceneVisibilityPolicy.ResolveFallbackCrowdKind(isHousingOrEventObj: true, isCharacterBaseDrawObject: false) == CrowdEntityKind.Unknown,
            "Non-CharacterBase housing object stays out of Crowd");
    }

    private static void CheckLayoutHashCollisionElimination()
    {
        ulong layer = LayoutIdentityHash.ForLayoutRoot(isGlobal: false, layoutKey: 1249, layerKey: 10);
        ulong a = LayoutIdentityHash.ExtendInstance(LayoutIdentityHash.ExtendLayerMapKey(layer, 1), 1, 0, 0, 0);
        ulong b = LayoutIdentityHash.ExtendInstance(LayoutIdentityHash.ExtendLayerMapKey(layer, 2), 1, 0, 0, 0);
        Require(a != b, "mapKey differentiates identical zero InstanceKey furniture");

        ulong s0 = LayoutIdentityHash.ExtendInstance(layer, 1, 42, subId: 0, indexInPool: 0);
        ulong s1 = LayoutIdentityHash.ExtendInstance(layer, 1, 42, subId: 1, indexInPool: 0);
        ulong p1 = LayoutIdentityHash.ExtendInstance(layer, 1, 42, subId: 0, indexInPool: 1);
        Require(s0 != s1 && s0 != p1 && s1 != p1, "SubId and IndexInPool differentiate duplicate furniture");

        ulong byType = LayoutIdentityHash.ForInstancesByTypeRoot(false, 1249, 6, 99);
        ulong housing = LayoutIdentityHash.ForHousingObjectRoot(99);
        ulong orphan = LayoutIdentityHash.ForOrphanBgObject((nint)0x1234_5678);
        Require(byType != housing && byType != orphan && housing != orphan, "distinct root namespaces");

        // Simulate 64 duplicate instances with identical layout hash -> DisambiguateCollision produces 64 unique stable IDs
        var unique = new HashSet<ulong>();
        ulong baseHash = s0;
        for (int i = 0; i < 64; i++)
        {
            nint ptr = (nint)(0x7FF0_0000_0000L + i * 0x120L);
            ulong h1 = LayoutIdentityHash.DisambiguateCollision(baseHash, ptr);
            ulong h2 = LayoutIdentityHash.DisambiguateCollision(baseHash, ptr);
            Require(h1 == h2, "collision disambiguation is frame-stable for same pointer");
            Require(unique.Add(h1), "collision disambiguation produces unique hash per instance pointer");
        }
    }

    private static void CheckPoseFallbackPolicyAndAppearanceStability()
    {
        // Per-bone read-only fallback policy
        Require(SceneVisibilityPolicy.SelectFallbackBoneSource(true, 0u, true, true, true, true) == FallbackBoneSource.LocalCompose,
            "clean local flag chooses LocalCompose");
        Require(SceneVisibilityPolicy.SelectFallbackBoneSource(true, 1u, true, true, true, true) == FallbackBoneSource.ModelDirect,
            "local-dirty + model-clean flag chooses ModelDirect");
        Require(SceneVisibilityPolicy.SelectFallbackBoneSource(true, 3u, true, true, true, true) == FallbackBoneSource.LocalCompose,
            "both dirty falls back to finite LocalPose");
        Require(SceneVisibilityPolicy.SelectFallbackBoneSource(true, 3u, true, false, true, true) == FallbackBoneSource.ModelDirect,
            "both dirty + invalid local falls back to valid ModelPose");
        Require(SceneVisibilityPolicy.SelectFallbackBoneSource(true, 3u, true, false, true, false) == FallbackBoneSource.None,
            "both invalid returns None");
        Require(SceneVisibilityPolicy.SelectFallbackBoneSource(false, 0u, true, true, false, false) == FallbackBoneSource.LocalCompose,
            "no BoneFlags array falls back to LocalPose");

        // AppearanceHash zero-thrashing when !hasPose on same DrawPtr with unchanged JSON
        var jsonA = Encoding.UTF8.GetBytes("{\"race\":1401,\"chest\":501}");
        var jsonB = Encoding.UTF8.GetBytes("{\"race\":1401,\"chest\":777}");
        byte[] packedBones = [6, (byte)'n', (byte)'_', (byte)'r', (byte)'o', (byte)'o', (byte)'t'];
        const ulong validBoneTableHash = 0x1122334455667788UL;

        ulong hashWithPose = SceneVisibilityPolicy.ResolveStableAppearanceHash(
            hasPose: true,
            sameDrawPtr: false,
            hasCached: false,
            cachedAppearanceHash: 0,
            cachedBoneTableHash: 0,
            cachedJsonUtf8: null,
            newJsonUtf8: jsonA,
            packedBoneNames: packedBones,
            newBoneTableHash: validBoneTableHash,
            out ulong resolvedTable1);
        Require(hashWithPose != 0 && resolvedTable1 == validBoneTableHash, "initial posed appearance hash");

        // Simulate skip=True frame where pose temporarily drops and packedBoneNames is empty:
        ulong hashWithoutPose = SceneVisibilityPolicy.ResolveStableAppearanceHash(
            hasPose: false,
            sameDrawPtr: true,
            hasCached: true,
            cachedAppearanceHash: hashWithPose,
            cachedBoneTableHash: validBoneTableHash,
            cachedJsonUtf8: jsonA,
            newJsonUtf8: Encoding.UTF8.GetBytes("{\"race\":1401,\"chest\":501}"),
            packedBoneNames: ReadOnlySpan<byte>.Empty,
            newBoneTableHash: 0UL,
            out ulong resolvedTable2);
        Require(hashWithoutPose == hashWithPose && resolvedTable2 == validBoneTableHash,
            "reuses cached AppearanceHash & BoneTableHash when !hasPose on same DrawPtr with unchanged JSON");

        // Equipment change MUST produce a new hash even if !hasPose
        ulong hashChangedEquip = SceneVisibilityPolicy.ResolveStableAppearanceHash(
            hasPose: false,
            sameDrawPtr: true,
            hasCached: true,
            cachedAppearanceHash: hashWithPose,
            cachedBoneTableHash: validBoneTableHash,
            cachedJsonUtf8: jsonA,
            newJsonUtf8: jsonB,
            packedBoneNames: ReadOnlySpan<byte>.Empty,
            newBoneTableHash: 0UL,
            out _);
        Require(hashChangedEquip != hashWithPose && hashChangedEquip != 0,
            "equipment change still updates AppearanceHash");
    }

    private static void CheckMovingBgPartTrackerAndSteadyBackoff()
    {
        static float[] MakeMat(float x, float y = 0f, float z = 0f) =>
            [1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, x, y, z];

        const int totalItems = 460;
        const int movingCount = 18; // Mirrors real indoor house (17-19 moving fish/clock/furniture)
        var tracker = new MovingBgPartTracker();
        var deltaOut = new List<PierItem>(32);

        PierSnapshot BuildSnapshot(double phase, int count, out Dictionary<int, BgPartScanDescriptor> descs, out HashSet<nint> validPtrs, bool hintOnId1 = false)
        {
            var items = new PierItem[count];
            descs = new Dictionary<int, BgPartScanDescriptor>(count);
            validPtrs = new HashSet<nint>(count);
            for (int i = 0; i < count; i++)
            {
                int id = i + 1;
                float x = i < movingCount ? (float)(phase * (i + 1)) : i * 2.0f;
                string key = i < 12 ? $"bgcommon/hou/indoor/general/fsh_mi_m0013{(char)('a' + (i % 4))}.mdl" : $"bgcommon/hou/indoor/general/fun_b0_m{id:D4}.mdl";
                items[i] = new PierItem(id, key, MakeMat(x, 1.5f, -2.0f), water: false);
                nint ptr = (nint)(0x1000_0000 + id * 0x100);
                nint gfx = (nint)(0x2000_0000 + id * 0x100);
                validPtrs.Add(ptr);
                descs[id] = new BgPartScanDescriptor
                {
                    LayoutId = id,
                    IdentityHash = (ulong)id * 1009UL,
                    LayoutKey = 1249UL,
                    InstancePtr = ptr,
                    GraphicsObjectPtr = gfx,
                    ModelKey = key,
                    HasAnimationHint = hintOnId1 && id == 1,
                };
            }
            return new PierSnapshot(1249, 1, "bg/ffxiv/hou_xx/ind/h1i1", items, []);
        }

        // Scan 0: Initial baseline -> full publish; id=1 proactively seeded via animation hint
        double t = 10.0;
        var snap0 = BuildSnapshot(0.0, totalItems, out var descs0, out var ptrs0, hintOnId1: true);
        Require(tracker.ReconcileFullScan(null, snap0, descs0, ptrs0, t, deltaOut) == FullScanReconcileResult.PublishFullAndResetBackoff,
            "initial baseline publishes full");
        Require(tracker.Count == 1 && tracker.ContainsLayoutId(1), "proactive animation hint registers animated BgPart on initial scan");

        // Scan 1 (t+0.5s): all 18 moving BgParts moved -> newly discovered 17 enter tracker, publishes full once
        t += 0.5;
        var snap1 = BuildSnapshot(0.5, totalItems, out var descs1, out var ptrs1, hintOnId1: true);
        Require(tracker.ReconcileFullScan(snap0, snap1, descs1, ptrs1, t, deltaOut) == FullScanReconcileResult.PublishFullAndResetBackoff,
            "newly discovered movers publish full once");
        Require(tracker.Count == movingCount, $"all {movingCount} moving BgParts registered");

        // Fast-lane 60 Hz cadence check (ueTickMeanUs = 12ms -> 15ms interval; ueTickMeanUs = 35ms -> 30ms adaptive interval)
        Require(tracker.ShouldRefresh(t, ueTickMeanUs: 12_000), "first fast-lane refresh due immediately");
        tracker.RecordRefresh(t, 0);
        Require(!tracker.ShouldRefresh(t + 0.010, ueTickMeanUs: 12_000), "10ms < 15ms throttled at 60Hz");
        Require(tracker.ShouldRefresh(t + 0.016, ueTickMeanUs: 12_000), "16ms >= 15ms fires at ~60Hz");
        Require(!tracker.ShouldRefresh(t + 0.020, ueTickMeanUs: 35_000), "20ms < 30ms throttled to ~33Hz when UE slow");
        Require(tracker.ShouldRefresh(t + 0.031, ueTickMeanUs: 35_000), "31ms >= 30ms fires at ~33Hz when UE slow");

        // Run 30 fast-lane 60 Hz frames (~0.5s): ONLY the 18 moving BgParts produce deltas
        int totalFastUpdates = 0;
        for (int frame = 1; frame <= 30; frame++)
        {
            t += 1.0 / 60.0;
            Require(tracker.ShouldRefresh(t, ueTickMeanUs: 12_000), "60Hz fast-lane fires every frame");
            int pushed = 0;
            for (int idx = tracker.Count - 1; idx >= 0; idx--)
            {
                var e = tracker.GetEntry(idx);
                var nextMat = MakeMat((float)((0.5 + frame * 0.01) * e.LayoutId), 1.5f, -2.0f);
                if (tracker.ApplyFastSample(idx, nextMat, t, out var updated) && updated != null)
                {
                    Require(updated.id == e.LayoutId && updated.key == e.ModelKey, "fast sample preserves id and cached key");
                    pushed++;
                }
            }
            tracker.RecordRefresh(t, pushed);
            Require(pushed == movingCount, "each 60Hz tick pushes exactly the 18 moving items");
            totalFastUpdates += pushed;
        }
        Require(totalFastUpdates == 30 * movingCount && tracker.TotalDeltaPushes == 30, "30 fast-lane pushes recorded");

        // Scan 2 & Scan 3: full scans while the 18 moving items continue moving -> StaticStable -> steady backoff reaches 2500ms!
        int stablePierScans = 0;
        t += 0.5;
        var snap2 = BuildSnapshot(1.25, totalItems, out var descs2, out var ptrs2, hintOnId1: true);
        var res2 = tracker.ReconcileFullScan(snap1, snap2, descs2, ptrs2, t, deltaOut);
        Require(res2 == FullScanReconcileResult.StaticStable, "scan 2 with only known movers is StaticStable");
        stablePierScans++;
        Require(LayoutIdentityHash.PierScanIntervalMs(stablePierScans) == 500.0, "1 stable scan still 500ms");

        t += 0.5;
        var snap3 = BuildSnapshot(1.75, totalItems, out var descs3, out var ptrs3, hintOnId1: true);
        var res3 = tracker.ReconcileFullScan(snap2, snap3, descs3, ptrs3, t, deltaOut);
        Require(res3 == FullScanReconcileResult.StaticStable, "scan 3 with only known movers is StaticStable");
        stablePierScans++;
        Require(LayoutIdentityHash.PierScanIntervalMs(stablePierScans) == 2500.0,
            "full ReadPier cleanly backs off to 2,500ms steady state while moving BgParts run at 60Hz!");

        // Inactivity eviction after 3.0s stationary
        t += 3.05;
        for (int idx = tracker.Count - 1; idx >= 0; idx--)
        {
            var e = tracker.GetEntry(idx);
            Require(!tracker.ApplyFastSample(idx, e.LastMatrix, t, out _), "stationary sample emits no delta");
        }
        Require(tracker.Count == 0, "stationary entries auto-evicted after 3s");

        // Idle hint (id=1) is NOT re-seeded while still stationary
        var snap3Same = BuildSnapshot(1.75, totalItems, out var descs3Same, out var ptrs3Same, hintOnId1: true);
        Require(tracker.ReconcileFullScan(snap3, snap3Same, descs3Same, ptrs3Same, t + 0.5, deltaOut) == FullScanReconcileResult.StaticStable,
            "idle scene stays StaticStable");
        Require(tracker.Count == 0, "evicted idle animation hint is not re-seeded until it moves again");

        // Cap enforcement: ambient (non-priority) capped at MaxAmbientTrackedCount (96),
        // reserving PriorityReservedSlots (32) so total cap reaches MaxTrackedCount (128).
        var capTracker = new MovingBgPartTracker();
        var capSnap0 = BuildSnapshot(0.0, 200, out var capDescs0, out var capPtrs0);
        // Mark first 32 items as priority Timeline members and next 168 as ambient swaying props.
        for (int i = 1; i <= 32; i++)
            capDescs0[i] = capDescs0[i] with { IsTimelineGroupMember = true, HasAnimationHint = true };
        var capItems1 = new PierItem[200];
        for (int i = 0; i < 200; i++)
            capItems1[i] = capSnap0.instances[i] with { matrix = MakeMat(100f + i, 1.5f, -2.0f) };
        var capSnap1 = capSnap0 with { instances = capItems1 };
        capTracker.ReconcileFullScan(null, capSnap0, capDescs0, capPtrs0, 1.0, deltaOut);
        capTracker.ReconcileFullScan(capSnap0, capSnap1, capDescs0, capPtrs0, 1.5, deltaOut);
        Require(capTracker.Count == MovingBgPartTracker.MaxTrackedCount, "tracker enforces 128-item cap with 32 priority + 96 ambient");

        // Dangling pointer protection on layout topology change (removal) and Clear()
        nint removedPtr = (nint)(0x1000_0000 + 200 * 0x100);
        Require(capTracker.IsValidInstancePtr(removedPtr), "pointer valid before removal");
        var shrunkSnap = BuildSnapshot(2.0, 199, out var shrunkDescs, out var shrunkPtrs);
        Require(capTracker.ReconcileFullScan(capSnap1, shrunkSnap, shrunkDescs, shrunkPtrs, 2.0, deltaOut) == FullScanReconcileResult.PublishFullAndResetBackoff,
            "layout removal resets backoff and publishes full");
        Require(capTracker.Count == 0 && !capTracker.IsValidInstancePtr(removedPtr),
            "layout removal immediately clears activeMovingBgParts and invalidates removed pointer (0 dangling)");

        capTracker.Clear();
        Require(capTracker.Count == 0 && !capTracker.IsValidInstancePtr((nint)0x1000_0100),
            "territory/epoch Clear invalidates all tracked pointers");
    }

    private static void CheckDoorTimelineWakeAndVisibilityLoss()
    {
        static float[] MakeMat(float x, float y = 0f, float z = 0f) =>
            [1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, x, y, z];

        var tracker = new MovingBgPartTracker();
        var deltaOut = new List<PierItem>(8);
        var removedOut = new List<int>(8);
        const int doorLeafId = 77;
        nint groupPtr = (nint)0x4000_0000;
        nint leafPtr = (nint)0x4000_0100;
        nint leafGfx = (nint)0x4000_0200;
        const string doorModel = "bgcommon/hou/craft/bil/02/0012/bgparts/dor_t4_m0012.mdl";

        var doorItem = new PierItem(doorLeafId, doorModel, MakeMat(5f, 0f, 3f), water: false);
        var snap = new PierSnapshot(641, 1, "bg/ffxiv/est_e1/hou/e1h1", [doorItem], []);
        var descs = new Dictionary<int, BgPartScanDescriptor>
        {
            [doorLeafId] = new BgPartScanDescriptor
            {
                LayoutId = doorLeafId,
                IdentityHash = 7777UL,
                LayoutKey = 641UL,
                InstancePtr = leafPtr,
                GraphicsObjectPtr = leafGfx,
                ModelKey = doorModel,
                HasAnimationHint = true,
                IsTimelineGroupMember = true,
                SharedGroupPtr = groupPtr,
            }
        };
        var validPtrs = new HashSet<nint> { leafPtr };
        var watchedGroup = new WatchedTimelineGroup
        {
            GroupPtr = groupPtr,
            LayoutKey = 641UL,
            Position = new System.Numerics.Vector3(5f, 0f, 3f),
            LastPlayingTimelineIndex = 0,
            LastTimelinePlaying = false,
        };
        watchedGroup.Children.Add(new WatchedGroupChild
        {
            LayoutId = doorLeafId,
            IdentityHash = 7777UL,
            LayoutKey = 641UL,
            InstancePtr = leafPtr,
            GraphicsObjectPtr = leafGfx,
            ModelKey = doorModel,
            LastVisible = true,
            LastMatrix = MakeMat(5f, 0f, 3f),
        });

        double t = 100.0;
        tracker.SetWatchedGroups([watchedGroup]);
        tracker.ReconcileFullScan(null, snap, descs, validPtrs, new System.Numerics.Vector3(0f, 0f, 0f), hasReferencePos: true, t, deltaOut);
        Require(tracker.Count == 1 && tracker.ContainsLayoutId(doorLeafId), "door initially tracked");

        // Door sits stationary for > 3.0s -> evicted into idle state (NOT permanently blacklisted)
        t += 3.5;
        Require(!tracker.ApplyFastSample(0, MakeMat(5f, 0f, 3f), t, new System.Numerics.Vector3(0f, 0f, 0f), hasReferencePos: true, out _),
            "stationary door emits no delta");
        Require(tracker.Count == 0 && tracker.IsIdleEvicted(doorLeafId), "stationary >3s door evicted to idle");
        Require(!tracker.ShouldRefresh(t), "idle tracker has 0 active polling entries");

        // Player opens door -> PlayingTimelineIndex jumps 0 -> 1 -> MUST unban & wake on Frame 1!
        t += 0.016;
        bool woke = tracker.EvaluateWatchedGroupTimeline(0, playingTimelineIndex: 1, isTimelinePlaying: true, t);
        Require(woke, "PlayingTimelineIndex 0 -> 1 triggers immediate wake");
        Require(!tracker.IsIdleEvicted(doorLeafId), "door unbanned from idle eviction on frame 1");
        Require(tracker.Count == 1 && tracker.ContainsLayoutId(doorLeafId), "door immediately restored to 60Hz fast-lane");
        Require(tracker.ShouldRefresh(t), "ShouldRefresh is immediately true on wake frame");

        // Frame 1 sample detects door rotation/slide immediately
        var openedMat = MakeMat(5.25f, 0f, 3f);
        Require(tracker.ApplyFastSample(0, openedMat, t, new System.Numerics.Vector3(0f, 0f, 0f), hasReferencePos: true, out var movedItem) &&
                movedItem != null && movedItem.id == doorLeafId,
            "woken door emits frame-1 transform update");

        // Visibility flips true -> false on tracked door leaf -> immediate removed output (no 2.5s wait)
        removedOut.Clear();
        tracker.HandleVisibilityLost(0, removedOut);
        Require(removedOut.Count == 1 && removedOut[0] == doorLeafId, "visibility true -> false immediately outputs removed ID");
        Require(tracker.Count == 0 && !watchedGroup.Children[0].LastVisible, "hidden door leaf removed from active tracker and synced in watched group");
    }

    private static void CheckDistanceTieringAndPrioritySlots()
    {
        static float[] MakeMat(float x, float y = 0f, float z = 0f) =>
            [1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, x, y, z];

        var tracker = new MovingBgPartTracker();
        var deltaOut = new List<PierItem>(64);
        var playerPos = new System.Numerics.Vector3(0f, 0f, 0f);

        // Verify TransformEpsilon = 5e-4f filters tiny jitter (< 5e-4f) while catching >= 1e-3f motion
        Require(MovingBgPartTracker.TransformEpsilon == 5e-4f, "TransformEpsilon relaxed to 5e-4f");
        Require(!MovingBgPartTracker.MatrixChanged(MakeMat(10f), MakeMat(10.0003f)), "0.3mm jitter filtered by 5e-4f epsilon");
        Require(MovingBgPartTracker.MatrixChanged(MakeMat(10f), MakeMat(10.001f)), "1mm motion passes 5e-4f epsilon");

        // Construct Shirogane-like stress scenario:
        // - 110 ambient swaying lanterns at 40..75m (Mid tier, non-priority)
        // - 40 far swaying flags at 85..140m (> 80m Far tier, must be excluded from fast-lane)
        // - 10 near < 25m interactive doors (Timeline members, priority)
        // - 10 near 10..20m ambient fountains (Near tier < 35m)
        const int total = 170;
        var items0 = new PierItem[total];
        var items1 = new PierItem[total];
        var descs = new Dictionary<int, BgPartScanDescriptor>(total);
        var validPtrs = new HashSet<nint>(total);

        for (int i = 0; i < total; i++)
        {
            int id = i + 1;
            float dist;
            bool isDoor = false;
            if (i < 110) dist = 40f + (i % 35);        // 40..74m ambient Mid
            else if (i < 150) dist = 85f + (i - 110);  // 85..124m ambient Far (>80m)
            else if (i < 160) { dist = 8f + (i - 150); isDoor = true; } // 8..17m priority doors (<25m)
            else dist = 12f + (i - 160);               // 12..21m near ambient (<35m)

            string key = isDoor
                ? $"bgcommon/hou/craft/bil/02/0012/bgparts/dor_t4_m{id:D4}.mdl"
                : $"bgcommon/hou/outdoor/general/gar_b0_m{id:D4}.mdl";
            items0[i] = new PierItem(id, key, MakeMat(dist, 0f, 0f), water: false);
            items1[i] = new PierItem(id, key, MakeMat(dist + 0.05f, 0f, 0f), water: false);
            nint ptr = (nint)(0x3000_0000 + id * 0x100);
            nint gfx = (nint)(0x3100_0000 + id * 0x100);
            validPtrs.Add(ptr);
            descs[id] = new BgPartScanDescriptor
            {
                LayoutId = id,
                IdentityHash = (ulong)id * 31337UL,
                LayoutKey = 641UL,
                InstancePtr = ptr,
                GraphicsObjectPtr = gfx,
                ModelKey = key,
                HasAnimationHint = isDoor,
                IsTimelineGroupMember = isDoor,
            };
        }

        var snap0 = new PierSnapshot(641, 1, "bg/ffxiv/est_e1/hou/e1h1", items0, []);
        var snap1 = new PierSnapshot(641, 1, "bg/ffxiv/est_e1/hou/e1h1", items1, []);

        tracker.ReconcileFullScan(null, snap0, descs, validPtrs, playerPos, hasReferencePos: true, 10.0, deltaOut);
        tracker.ReconcileFullScan(snap0, snap1, descs, validPtrs, playerPos, hasReferencePos: true, 10.5, deltaOut);

        // 1. ALL 40 far (>80m) swaying flags MUST be excluded from fast-lane!
        for (int id = 111; id <= 150; id++)
            Require(!tracker.ContainsLayoutId(id), $">80m swaying item id={id} excluded from fast-lane");

        // 2. ALL 10 near (<25m) doors MUST be present and NEVER crowded out by 110+ ambient props!
        for (int id = 151; id <= 160; id++)
            Require(tracker.ContainsLayoutId(id), $"<25m priority door id={id} guaranteed fast-lane slot");

        // 3. Ambient props capped at MaxAmbientTrackedCount (96), reserving 32 slots for <25m doors!
        int ambientCount = 0;
        int priorityCount = 0;
        for (int idx = 0; idx < tracker.Count; idx++)
        {
            var e = tracker.GetEntry(idx);
            if (e.IsPriority) priorityCount++;
            else ambientCount++;
        }
        Require(priorityCount == 10 && ambientCount == MovingBgPartTracker.MaxAmbientTrackedCount,
            $"priority={priorityCount} (expected 10) ambient={ambientCount} (expected {MovingBgPartTracker.MaxAmbientTrackedCount})");

        // 4. Mid-tier (35-80m) is throttled to 10Hz (100ms) while Near (<35m) runs every 16ms!
        int midIdx = -1, nearIdx = -1;
        for (int idx = 0; idx < tracker.Count; idx++)
        {
            var e = tracker.GetEntry(idx);
            var tier = MovingBgPartTracker.ClassifyDistance(MovingBgPartTracker.ExtractPosition(e.LastMatrix), playerPos, true);
            if (tier == BgPartDistanceTier.Mid && midIdx < 0) midIdx = idx;
            if (tier == BgPartDistanceTier.Near && nearIdx < 0) nearIdx = idx;
        }
        Require(midIdx >= 0 && nearIdx >= 0, "both Near and Mid tier entries present");
        double t = 11.0;
        Require(tracker.IsDueForFastSample(midIdx, playerPos, true, t, out bool evictMid) && !evictMid, "Mid due on first sample");
        var midEntry = tracker.GetEntry(midIdx);
        tracker.ApplyFastSample(midIdx, MakeMat(midEntry.LastMatrix[9] + 0.02f), t, playerPos, true, out _);
        Require(!tracker.IsDueForFastSample(midIdx, playerPos, true, t + 0.016, out _), "Mid throttled at +16ms (10Hz)");
        Require(!tracker.IsDueForFastSample(midIdx, playerPos, true, t + 0.050, out _), "Mid throttled at +50ms (10Hz)");
        Require(tracker.IsDueForFastSample(midIdx, playerPos, true, t + 0.105, out _), "Mid due at +105ms (10Hz)");

        var nearEntry = tracker.GetEntry(nearIdx);
        tracker.ApplyFastSample(nearIdx, MakeMat(nearEntry.LastMatrix[9] + 0.02f), t, playerPos, true, out _);
        Require(tracker.IsDueForFastSample(nearIdx, playerPos, true, t + 0.016, out _), "Near fires at +16ms (60Hz)");

        // 5. Moving a tracked item > 80m away triggers immediate eviction
        Require(tracker.IsDueForFastSample(midIdx, new System.Numerics.Vector3(-200f, 0f, 0f), true, t + 0.2, out bool evictFar) == false && evictFar,
            "entry drifting > 80m flagged for fast-lane eviction");

        // 6. Far (>80m) movers in full scan do NOT prevent StaticStable 2.5s backoff
        var items2 = new PierItem[total];
        for (int i = 0; i < total; i++)
        {
            // Only move >80m items (ids 111..150)
            float shift = (i >= 110 && i < 150) ? 0.25f : 0f;
            items2[i] = items1[i] with { matrix = MakeMat(items1[i].matrix[9] + shift, 0f, 0f) };
        }
        var snap2 = snap1 with { instances = items2 };
        var res = tracker.ReconcileFullScan(snap1, snap2, descs, validPtrs, playerPos, hasReferencePos: true, 11.5, deltaOut);
        Require(res == FullScanReconcileResult.StaticStable && deltaOut.Count == 40,
            ">80m swaying items update via steady scan without breaking 2.5s StaticStable backoff");
    }

    private static void CheckOutdoorOrphanScanBudget()
    {
        // Indoor housing always scans orphans immediately
        Require(LayoutIdentityHash.ShouldScanOrphanBgObjects(isIndoorHousing: true, isInitialScan: true, sweepInProgress: false, nowSec: 1.0, nextOutdoorSweepSec: 99.0),
            "indoor housing runs orphan scan on initial scan");
        // Outdoor non-housing skips initial scan to avoid 95ms hitch
        Require(!LayoutIdentityHash.ShouldScanOrphanBgObjects(isIndoorHousing: false, isInitialScan: true, sweepInProgress: false, nowSec: 1.0, nextOutdoorSweepSec: 0.0),
            "outdoor non-housing skips orphan scan on initial load");
        // Subsequent outdoor scans run progressive slices when in progress or after 5s cooldown
        Require(LayoutIdentityHash.ShouldScanOrphanBgObjects(isIndoorHousing: false, isInitialScan: false, sweepInProgress: true, nowSec: 2.0, nextOutdoorSweepSec: 10.0),
            "outdoor in-progress slice continues");
        Require(!LayoutIdentityHash.ShouldScanOrphanBgObjects(isIndoorHousing: false, isInitialScan: false, sweepInProgress: false, nowSec: 2.0, nextOutdoorSweepSec: 6.0),
            "outdoor sweep throttled during 5s cooldown");
        Require(LayoutIdentityHash.ShouldScanOrphanBgObjects(isIndoorHousing: false, isInitialScan: false, sweepInProgress: false, nowSec: 6.5, nextOutdoorSweepSec: 6.0),
            "outdoor sweep resumes after 5s cooldown");
    }

    private static void CheckLocalLightNoiseTolerance()
    {
        static float[] Mat(float x, float y, float z) => [1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, x, y, z];

        var lantern = new PierItem(
            id: 501,
            key: null,
            matrix: Mat(12f, 2.5f, -8f),
            water: false,
            rgb: [4.0f, 2.0f, 0.5f],
            rangeMeters: 10.0f,
            spotDegrees: null,
            nativeLightAlpha: 1.0f,
            renderLightIntensity: 2.0f);

        // 0.5% jitter on intensity, alpha, HDR rgb, and range must be suppressed (no pierDelta storm)
        var jittered = lantern with
        {
            nativeLightAlpha = 1.005f,
            renderLightIntensity = 2.010f,
            rgb = [4.02f, 2.01f, 0.502f],
            rangeMeters = 10.05f,
        };
        Require(MovingBgPartTracker.SameNonTransformFields(lantern, jittered), "0.5% lantern jitter suppressed in SameNonTransformFields");
        Require(SceneTransport.SameItem(lantern, jittered), "0.5% lantern jitter suppressed in SceneTransport.SameItem");

        // Real changes: on/off toggle, >=5% intensity/alpha change, color shift must immediately trigger update
        var turnedOffNull = lantern with { renderLightIntensity = null };
        var turnedOffZero = lantern with { renderLightIntensity = 0f };
        var dimTurnedOn = turnedOffZero with { renderLightIntensity = 0.002f };
        var brighter5Pct = lantern with { renderLightIntensity = 2.10f };
        var alpha5Pct = lantern with { nativeLightAlpha = 1.05f };
        var colorChanged = lantern with { rgb = [0.5f, 2.0f, 4.0f] };
        Require(!MovingBgPartTracker.SameNonTransformFields(lantern, turnedOffNull) && !SceneTransport.SameItem(lantern, turnedOffNull),
            "light off (null) triggers update");
        Require(!MovingBgPartTracker.SameNonTransformFields(lantern, turnedOffZero) && !SceneTransport.SameItem(lantern, turnedOffZero),
            "light off (0) triggers update");
        Require(!MovingBgPartTracker.SameNonTransformFields(turnedOffZero, dimTurnedOn) && !SceneTransport.SameItem(turnedOffZero, dimTurnedOn),
            "dim light on (0 -> 0.002) triggers update despite 0.005 absolute floor");
        Require(!MovingBgPartTracker.SameNonTransformFields(lantern, brighter5Pct) && !SceneTransport.SameItem(lantern, brighter5Pct),
            ">=5% intensity change triggers update");
        Require(!MovingBgPartTracker.SameNonTransformFields(lantern, alpha5Pct) && !SceneTransport.SameItem(lantern, alpha5Pct),
            ">=5% nativeLightAlpha change triggers update");
        Require(!MovingBgPartTracker.SameNonTransformFields(lantern, colorChanged) && !SceneTransport.SameItem(lantern, colorChanged),
            "light color change triggers update");

        // Stationary Shirogane-like scene with 124 jittering lanterns must reach StaticStable and back off to 2.5s
        var tracker = new MovingBgPartTracker();
        var deltaOut = new List<PierItem>(16);
        var emptyDescs = new Dictionary<int, BgPartScanDescriptor>();
        var emptyPtrs = new HashSet<nint>();

        PierSnapshot MakeLanternField(float scale)
        {
            var items = new PierItem[124];
            for (int i = 0; i < items.Length; i++)
            {
                items[i] = new PierItem(
                    id: 1000 + i,
                    key: null,
                    matrix: Mat(i * 1.5f, 2f, -3f),
                    water: false,
                    rgb: [4.0f * scale, 2.0f * scale, 0.5f * scale],
                    rangeMeters: 10.0f,
                    spotDegrees: null,
                    nativeLightAlpha: 1.0f * scale,
                    renderLightIntensity: 2.0f * scale);
            }
            return new PierSnapshot(641, 1, "bg/ffxiv/est_e1/hou/e1h1", items, []);
        }

        var snap0 = MakeLanternField(1.000f);
        Require(tracker.ReconcileFullScan(null, snap0, emptyDescs, emptyPtrs, 1.0, deltaOut) == FullScanReconcileResult.PublishFullAndResetBackoff,
            "initial lantern field publishes full");

        int stableScans = 0;
        var snap1 = MakeLanternField(1.005f);
        Require(tracker.ReconcileFullScan(snap0, snap1, emptyDescs, emptyPtrs, 1.5, deltaOut) == FullScanReconcileResult.StaticStable,
            "0.5% lantern jitter stays StaticStable on scan 1");
        stableScans++;

        var snap2 = MakeLanternField(0.996f);
        Require(tracker.ReconcileFullScan(snap1, snap2, emptyDescs, emptyPtrs, 2.0, deltaOut) == FullScanReconcileResult.StaticStable,
            "-0.4% lantern jitter stays StaticStable on scan 2");
        stableScans++;
        Require(LayoutIdentityHash.PierScanIntervalMs(stableScans) == 2500.0,
            "stationary lantern jitter backs off cleanly from 500ms to 2500ms");

        // Slow monotonic ramp (+0.4% per scan -> 1.004 -> 1.008 -> 1.012) must NOT silently drift past 1% vs published baseline!
        var ramp1 = MakeLanternField(1.004f);
        Require(tracker.ReconcileFullScan(snap2, ramp1, emptyDescs, emptyPtrs, 4.5, deltaOut) == FullScanReconcileResult.StaticStable,
            "+0.4% ramp still within 1% of published baseline 1.000");
        var ramp2 = MakeLanternField(1.008f);
        Require(tracker.ReconcileFullScan(ramp1, ramp2, emptyDescs, emptyPtrs, 7.0, deltaOut) == FullScanReconcileResult.StaticStable,
            "+0.8% ramp still within 1% of published baseline 1.000");
        var ramp3 = MakeLanternField(1.012f);
        Require(tracker.ReconcileFullScan(ramp2, ramp3, emptyDescs, emptyPtrs, 9.5, deltaOut) == FullScanReconcileResult.PublishFullAndResetBackoff,
            "+1.2% cumulative ramp exceeds 1% of published baseline 1.000 and publishes");

        // Genuine >=5% change or turn-off immediately resets backoff and publishes full
        var snapBright = MakeLanternField(1.055f);
        Require(tracker.ReconcileFullScan(ramp3, snapBright, emptyDescs, emptyPtrs, 10.0, deltaOut) == FullScanReconcileResult.PublishFullAndResetBackoff,
            ">=5% lantern brightness jump publishes immediately");
    }

    private static async Task CheckTransportPublishLayoutDelta()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var state = new TcpListener(IPAddress.Loopback, 0);
        state.Start();
        int port = ((IPEndPoint)state.LocalEndpoint).Port;
        using var layout = new TcpListener(IPAddress.Loopback, port + 1);
        layout.Start();

        Exception? failure = null;
        using var transport = new SceneTransport(port, e => failure = e, crowdPort: 0, vfxPort: 0);
        using var statePeer = await state.AcceptTcpClientAsync(token);

        var line = LineLight.Create(1, default, System.Numerics.Quaternion.Identity, 4f, System.Numerics.Vector3.One, 1f, 8f)!;
        var staticChair = new PierItem(1, "bgcommon/hou/indoor/general/fun_b0_m0001.mdl", [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0], false);
        var movingFish0 = new PierItem(2, "bgcommon/hou/indoor/general/fsh_mi_m0013a.mdl", [1, 0, 0, 0, 1, 0, 0, 0, 1, 1, 1, 1], false);
        var movingFish1 = movingFish0 with { matrix = [1, 0, 0, 0, 1, 0, 0, 0, 1, 1.5f, 1, 1] };
        var movingFish2 = movingFish0 with { matrix = [1, 0, 0, 0, 1, 0, 0, 0, 1, 2.25f, 1, 1] };
        var phantomItem = new PierItem(999, "bgcommon/hou/indoor/general/fun_b0_m9999.mdl", [1, 0, 0, 0, 1, 0, 0, 0, 1, 9, 9, 9], false);

        transport.PublishLayout(new PierSnapshot(1249, 5, "bg/ffxiv/hou_xx/ind/h1i1", [staticChair, movingFish0], [line]));

        using (var first = await layout.AcceptTcpClientAsync(token))
        using (var reader = new StreamReader(first.GetStream()))
        {
            var begin = await ReadJson(reader, token);
            var chunk = await ReadJson(reader, token);
            var commit = await ReadJson(reader, token);
            Require(begin.GetProperty("type").GetString() == "pierBegin" &&
                    chunk.GetProperty("type").GetString() == "pierChunk" &&
                    commit.GetProperty("type").GetString() == "pierCommit", "initial baseline");

            long commitRev = commit.GetProperty("revision").GetInt64();

            // 1. Pure transform update MUST serialize as compact pierAnim (no key, no lineLights, revision = commitRev + 1)
            //    matching UE DynamicPier.cpp:409-477 & XivBridge.cpp:1986-1994 byte-for-byte!
            transport.PublishLayoutDelta(1249, 5, [movingFish1, phantomItem]);
            var anim1 = await ReadJson(reader, token);
            Require(anim1.GetProperty("type").GetString() == "pierAnim" &&
                    anim1.GetProperty("version").GetInt32() == 1 &&
                    anim1.GetProperty("territoryId").GetUInt32() == 1249u &&
                    anim1.GetProperty("sceneEpoch").GetInt64() == 5L &&
                    anim1.GetProperty("revision").GetInt64() == commitRev + 1 &&
                    !anim1.TryGetProperty("base", out _) &&
                    !anim1.TryGetProperty("lineLights", out _) &&
                    !anim1.TryGetProperty("vfxItems", out _) &&
                    !anim1.TryGetProperty("removedVfx", out _) &&
                    !anim1.TryGetProperty("removed", out _) &&
                    anim1.GetProperty("instances").GetArrayLength() == 1 &&
                    anim1.GetProperty("instances")[0].GetProperty("id").GetInt32() == 2 &&
                    !anim1.GetProperty("instances")[0].TryGetProperty("key", out _) &&
                    !anim1.GetProperty("instances")[0].TryGetProperty("water", out _) &&
                    anim1.GetProperty("instances")[0].GetProperty("matrix").GetArrayLength() == 12 &&
                    MathF.Abs(anim1.GetProperty("instances")[0].GetProperty("matrix")[9].GetSingle() - 1.5f) < 1e-5f,
                "pure transform fast-lane emits compact pierAnim matching DynamicPier::Receive (no key/lineLights, ignores phantom)");

            // 2. Second pure transform update ALSO uses revision = commitRev + 1 (because UE pierAnim does NOT advance Revision!)
            transport.PublishLayoutDelta(1249, 5, [movingFish2]);
            var anim2 = await ReadJson(reader, token);
            Require(anim2.GetProperty("type").GetString() == "pierAnim" &&
                    anim2.GetProperty("revision").GetInt64() == commitRev + 1 &&
                    MathF.Abs(anim2.GetProperty("instances")[0].GetProperty("matrix")[9].GetSingle() - 2.25f) < 1e-5f,
                "repeated pierAnim keeps revision synced with UE Revision (wireRevision + 1) and updates matrix");

            // 3. Fast-lane visibility flip (removed + appeared) emits lightweight pierDelta whose base == commitRev!
            var openedDoor = new PierItem(3, "bgcommon/hou/craft/bil/02/0012/bgparts/dor_t4_m0012.mdl", [1, 0, 0, 0, 1, 0, 0, 0, 1, 4, 0, 2], false);
            transport.PublishLayoutFastDelta(1249, 5, moved: null, appeared: [openedDoor], removed: [1]);
            var visDelta = await ReadJson(reader, token);
            Require(visDelta.GetProperty("type").GetString() == "pierDelta" &&
                    visDelta.GetProperty("base").GetInt64() == commitRev &&
                    visDelta.GetProperty("revision").GetInt64() == commitRev + 1 &&
                    !visDelta.TryGetProperty("lineLights", out _) &&
                    !visDelta.TryGetProperty("vfxItems", out _) &&
                    !visDelta.TryGetProperty("removedVfx", out _) &&
                    visDelta.GetProperty("removed").GetArrayLength() == 1 &&
                    visDelta.GetProperty("removed")[0].GetInt32() == 1 &&
                    visDelta.GetProperty("instances").GetArrayLength() == 1 &&
                    visDelta.GetProperty("instances")[0].GetProperty("id").GetInt32() == 3,
                "fast-lane visibility flip sends lightweight pierDelta with base == UE Revision");

            // 4. Subsequent pierAnim after pierDelta advances its revision to commitRev + 2 (> new UE Revision commitRev + 1)
            var movingFish3 = movingFish0 with { matrix = [1, 0, 0, 0, 1, 0, 0, 0, 1, 2.75f, 1, 1] };
            transport.PublishLayoutDelta(1249, 5, [movingFish3]);
            var anim3 = await ReadJson(reader, token);
            Require(anim3.GetProperty("type").GetString() == "pierAnim" &&
                    anim3.GetProperty("revision").GetInt64() == commitRev + 2 &&
                    MathF.Abs(anim3.GetProperty("instances")[0].GetProperty("matrix")[9].GetSingle() - 2.75f) < 1e-5f,
                "pierAnim after pierDelta sends revision = newWireRevision + 1");

            // 5. Measure wire payload reduction: 64 moving items in pierAnim vs legacy pierDelta (with keys + lineLights)
            var legacyItems = new PierItem[64];
            var animItems = new PierAnimItem[64];
            var sampleLines = Enumerable.Range(1, 16).Select(idx =>
                LineLight.Create(idx, new System.Numerics.Vector3(idx, 2f, -idx), System.Numerics.Quaternion.Identity, 6f, System.Numerics.Vector3.One, 1.5f, 12f)!).ToArray();
            for (int k = 0; k < 64; k++)
            {
                float[] m = [1, 0, 0, 0, 1, 0, 0, 0, 1, 10.125f + k, 2.5f, -4.25f];
                legacyItems[k] = new PierItem(k + 1, "bgcommon/hou/outdoor/general/gar_b0_m0123.mdl", m, false);
                animItems[k] = new PierAnimItem(k + 1, m);
            }
            var legacyBytes = SceneTransport.Serialize(new
            {
                type = "pierDelta", version = 1, territoryId = 641u, sceneEpoch = 1L, revision = 2L, @base = 1L,
                lineLights = sampleLines, instances = legacyItems, removed = Array.Empty<int>(),
                vfxItems = Array.Empty<VfxLayoutItem>(), removedVfx = Array.Empty<int>(),
            }).Length;
            var animBytes = SceneTransport.Serialize(SceneTransport.CreatePierAnimMessage(641u, 1L, 2L, animItems)).Length;
            double reductionPct = (1.0 - (double)animBytes / legacyBytes) * 100.0;
            Require(animBytes * 2 < legacyBytes, $"pierAnim ({animBytes} B) must be < 50% of legacy pierDelta ({legacyBytes} B); got {reductionPct:F1}% reduction");
            Console.WriteLine($"pierAnim payload check: {animBytes} B vs legacy pierDelta {legacyBytes} B ({reductionPct:F1}% smaller per 64-item packet)");
        }

        // Reconnect: fresh baseline MUST contain movingFish3 (2.75f) + openedDoor (id=3) and NOT removed staticChair (id=1)
        using (var second = await layout.AcceptTcpClientAsync(token))
        using (var reader = new StreamReader(second.GetStream()))
        {
            var begin = await ReadJson(reader, token);
            var chunk = await ReadJson(reader, token);
            var commit = await ReadJson(reader, token);
            Require(begin.GetProperty("type").GetString() == "pierBegin" &&
                    commit.GetProperty("type").GetString() == "pierCommit", "reconnect baseline");
            var insts = chunk.GetProperty("instances");
            Require(insts.GetArrayLength() == 2 &&
                    insts[0].GetProperty("id").GetInt32() == 2 &&
                    MathF.Abs(insts[0].GetProperty("matrix")[9].GetSingle() - 2.75f) < 1e-5f &&
                    insts[1].GetProperty("id").GetInt32() == 3,
                "reconnect baseline reflects latest pierAnim transforms AND fast-lane appeared/removed visibility changes");

            // Unload scene closes layout socket cleanly
            transport.PublishLayout(new PierSnapshot(0, 6, null, [], []));
            Require(await reader.ReadLineAsync(token) == null, "unload closes layout stream");
        }

        transport.Dispose();
        Require(failure == null, "zero transport errors");
    }

    private static async Task<JsonElement> ReadJson(StreamReader reader, CancellationToken token) =>
        JsonSerializer.Deserialize<JsonElement>((await reader.ReadLineAsync(token))!);
}
