using System.Numerics;

namespace RenderLab.Scene;

internal enum FullScanReconcileResult : byte
{
    /// <summary>Initial baseline or topology/non-transform mutation; publish full snapshot and reset steady backoff.</summary>
    PublishFullAndResetBackoff = 0,

    /// <summary>
    /// Static layout topology and non-transform fields are unchanged; any transform differences
    /// came exclusively from tracked moving BgParts or distant (> 80m) steady-scan movers.
    /// Safe to advance steady-state backoff to 2.5s.
    /// </summary>
    StaticStable = 1,
}

internal enum BgPartDistanceTier : byte
{
    /// <summary>&lt; 35m: 30–60 Hz fast-lane.</summary>
    Near = 0,

    /// <summary>35–80m: 10 Hz throttled fast-lane.</summary>
    Mid = 1,

    /// <summary>&gt; 80m: excluded from fast-lane; handled by 2.5s steady full scan.</summary>
    Far = 2,
}

internal readonly struct BgPartScanDescriptor
{
    public int LayoutId { get; init; }
    public ulong IdentityHash { get; init; }
    public ulong LayoutKey { get; init; }
    public nint InstancePtr { get; init; }
    public nint GraphicsObjectPtr { get; init; }
    public string ModelKey { get; init; }
    public int? StainId { get; init; }
    public float[]? TintRgb { get; init; }
    public bool HasAnimationHint { get; init; }
    public bool IsTimelineGroupMember { get; init; }
    public nint SharedGroupPtr { get; init; }
}

internal struct TrackedMovingBgPart
{
    public int LayoutId;
    public ulong IdentityHash;
    public ulong LayoutKey;
    public nint InstancePtr;
    public nint GraphicsObjectPtr;
    public nint SharedGroupPtr;
    public string ModelKey;
    public int? StainId;
    public float[]? TintRgb;
    public float[] LastMatrix;
    public double LastMovedSec;
    public double LastSampledSec;
    public bool IsPriority;
}

internal sealed class WatchedGroupChild
{
    public int LayoutId { get; set; }
    public ulong IdentityHash { get; set; }
    public ulong LayoutKey { get; set; }
    public nint InstancePtr { get; set; }
    public nint GraphicsObjectPtr { get; set; }
    public string ModelKey { get; set; } = "";
    public int? StainId { get; set; }
    public float[]? TintRgb { get; set; }
    public bool LastVisible { get; set; }
    public float[] LastMatrix { get; set; } = [];
}

internal sealed class WatchedTimelineGroup
{
    public nint GroupPtr;
    public ulong LayoutKey;
    public Vector3 Position;
    public byte LastPlayingTimelineIndex;
    public bool LastTimelinePlaying;
    public readonly List<WatchedGroupChild> Children = new(8);
}

/// <summary>
/// Dual-rate static/dynamic BgPart tracker with distance-tiered scheduling, priority slot
/// reservation for &lt; 25m interactive/Timeline groups, and an O(k) near-range SharedGroup
/// Timeline sentinel that instantaneously wakes stationary doors on frame 1 without permanent
/// blacklisting.
/// </summary>
internal sealed class MovingBgPartTracker
{
    public const int MaxTrackedCount = 128;
    public const int PriorityReservedSlots = 32;
    public const int MaxAmbientTrackedCount = MaxTrackedCount - PriorityReservedSlots; // 96
    public const float PriorityDistanceMeters = 25.0f;
    public const float NearDistanceMeters = 35.0f;
    public const float MaxFastLaneDistanceMeters = 80.0f;
    public const double MidTierIntervalSeconds = 0.10; // 10 Hz for 35–80m
    public const double InactivityEvictSeconds = 3.0;
    public const float TransformEpsilon = 5e-4f;

    private const float PriorityDistanceSq = PriorityDistanceMeters * PriorityDistanceMeters;
    private const float NearDistanceSq = NearDistanceMeters * NearDistanceMeters;
    private const float MaxFastLaneDistanceSq = MaxFastLaneDistanceMeters * MaxFastLaneDistanceMeters;

    private readonly List<TrackedMovingBgPart> entries = new(32);
    private readonly Dictionary<int, int> indexByLayoutId = new(32);
    private readonly HashSet<nint> validInstancePtrs = new(512);
    private readonly HashSet<int> idleEvictedIds = new(64);
    private readonly List<WatchedTimelineGroup> watchedGroups = new(64);
    private readonly HashSet<nint> validGroupPtrs = new(64);
    private readonly List<(BgPartScanDescriptor Desc, float[] Matrix, bool IsPriority, float DistSq)> candidateSortScratch = new(128);
    private double lastRefreshSec = double.NegativeInfinity;

    public int Count => entries.Count;
    public int WatchedGroupCount => watchedGroups.Count;
    public bool HasWatchedGroups => watchedGroups.Count > 0;
    public long TotalDeltaPushes { get; private set; }
    public int LastDeltaCount { get; private set; }

    public void Clear()
    {
        entries.Clear();
        indexByLayoutId.Clear();
        validInstancePtrs.Clear();
        idleEvictedIds.Clear();
        watchedGroups.Clear();
        validGroupPtrs.Clear();
        candidateSortScratch.Clear();
        lastRefreshSec = double.NegativeInfinity;
        LastDeltaCount = 0;
    }

    public bool IsValidInstancePtr(nint instancePtr) =>
        instancePtr != 0 && validInstancePtrs.Contains(instancePtr);

    public bool IsValidGroupPtr(nint groupPtr) =>
        groupPtr != 0 && validGroupPtrs.Contains(groupPtr);

    public bool ContainsLayoutId(int layoutId) => indexByLayoutId.ContainsKey(layoutId);

    public bool IsIdleEvicted(int layoutId) => idleEvictedIds.Contains(layoutId);

    public WatchedTimelineGroup GetWatchedGroup(int index) => watchedGroups[index];

    public void RemoveWatchedGroupAt(int index)
    {
        nint removedPtr = watchedGroups[index].GroupPtr;
        int last = watchedGroups.Count - 1;
        if (index != last)
            watchedGroups[index] = watchedGroups[last];
        watchedGroups.RemoveAt(last);
        validGroupPtrs.Remove(removedPtr);
    }

    public void SetWatchedGroups(IReadOnlyList<WatchedTimelineGroup> groups)
    {
        watchedGroups.Clear();
        validGroupPtrs.Clear();
        for (int i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            if (g.GroupPtr == 0 || g.Children.Count == 0) continue;
            watchedGroups.Add(g);
            validGroupPtrs.Add(g.GroupPtr);
            for (int c = 0; c < g.Children.Count; c++)
            {
                if (g.Children[c].InstancePtr != 0)
                    validInstancePtrs.Add(g.Children[c].InstancePtr);
            }
        }
    }

    public bool ShouldRefresh(double nowSec, long ueTickMeanUs = -1)
    {
        if (entries.Count == 0) return false;
        if (double.IsNegativeInfinity(lastRefreshSec)) return true;
        double intervalSec = LayoutIdentityHash.MovingBgPartRefreshIntervalMs(ueTickMeanUs) * 0.001;
        return (nowSec - lastRefreshSec) >= intervalSec;
    }

    public void ForceImmediateRefresh() => lastRefreshSec = double.NegativeInfinity;

    public void RecordRefresh(double nowSec, int pushedCount)
    {
        lastRefreshSec = nowSec;
        LastDeltaCount = pushedCount;
        if (pushedCount > 0) TotalDeltaPushes++;
    }

    public TrackedMovingBgPart GetEntry(int index) => entries[index];

    public void RemoveAt(int index)
    {
        int removedId = entries[index].LayoutId;
        int last = entries.Count - 1;
        if (index != last)
        {
            var moved = entries[last];
            entries[index] = moved;
            indexByLayoutId[moved.LayoutId] = index;
        }
        entries.RemoveAt(last);
        indexByLayoutId.Remove(removedId);
    }

    public static Vector3 ExtractPosition(ReadOnlySpan<float> matrix12) =>
        matrix12.Length >= 12 ? new Vector3(matrix12[9], matrix12[10], matrix12[11]) : Vector3.Zero;

    public static float DistanceSquared(ReadOnlySpan<float> matrix12, Vector3 referencePos, bool hasReferencePos) =>
        hasReferencePos ? Vector3.DistanceSquared(ExtractPosition(matrix12), referencePos) : 0f;

    public static BgPartDistanceTier ClassifyDistance(Vector3 itemPos, Vector3 referencePos, bool hasReferencePos)
    {
        if (!hasReferencePos) return BgPartDistanceTier.Near;
        float distSq = Vector3.DistanceSquared(itemPos, referencePos);
        if (distSq > MaxFastLaneDistanceSq) return BgPartDistanceTier.Far;
        if (distSq >= NearDistanceSq) return BgPartDistanceTier.Mid;
        return BgPartDistanceTier.Near;
    }

    public static bool IsWithinPriorityRange(Vector3 pos, Vector3 referencePos, bool hasReferencePos) =>
        !hasReferencePos || Vector3.DistanceSquared(pos, referencePos) <= PriorityDistanceSq;

    public static bool IsPriorityCandidate(in BgPartScanDescriptor desc, ReadOnlySpan<float> matrix12, Vector3 referencePos, bool hasReferencePos) =>
        (desc.IsTimelineGroupMember || desc.HasAnimationHint) &&
        IsWithinPriorityRange(ExtractPosition(matrix12), referencePos, hasReferencePos);

    public static bool MatrixChanged(ReadOnlySpan<float> a, ReadOnlySpan<float> b, float eps = TransformEpsilon)
    {
        if (a.Length != b.Length) return true;
        for (int i = 0; i < a.Length; i++)
        {
            if (MathF.Abs(a[i] - b[i]) > eps) return true;
        }
        return false;
    }

    public const float LightRelativeTolerance = 0.01f;
    public const float LightAbsoluteFloor = 0.005f;

    internal static bool SameLightScalar(float? a, float? b)
    {
        if (a.HasValue != b.HasValue) return false;
        if (!a.HasValue) return true;
        float x = a.Value;
        float y = b!.Value;
        if (x == y) return true;
        if (!float.IsFinite(x) || !float.IsFinite(y)) return false;
        if ((x > 0f) != (y > 0f)) return false;
        return MathF.Abs(x - y) <= MathF.Max(LightAbsoluteFloor, MathF.Max(MathF.Abs(x), MathF.Abs(y)) * LightRelativeTolerance);
    }

    internal static bool SameLightRgb(float[]? a, float[]? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            float x = a[i];
            float y = b[i];
            if (x == y) continue;
            if (!float.IsFinite(x) || !float.IsFinite(y)) return false;
            if ((x > 0f) != (y > 0f)) return false;
            if (MathF.Abs(x - y) > MathF.Max(LightAbsoluteFloor, MathF.Max(MathF.Abs(x), MathF.Abs(y)) * LightRelativeTolerance))
                return false;
        }
        return true;
    }

    public static bool SameNonTransformFields(PierItem a, PierItem b) =>
        a.id == b.id &&
        a.key == b.key &&
        a.water == b.water &&
        SameLightScalar(a.nativeLightAlpha, b.nativeLightAlpha) &&
        SameLightScalar(a.rangeMeters, b.rangeMeters) &&
        SameLightScalar(a.spotDegrees, b.spotDegrees) &&
        SameLightScalar(a.renderLightIntensity, b.renderLightIntensity) &&
        a.stainId == b.stainId &&
        SameLightRgb(a.rgb, b.rgb) &&
        StainColor.SameTint(a.tintRgb, b.tintRgb);

    /// <summary>
    /// Checks whether entry <paramref name="index"/> should be sampled on this fast-lane tick
    /// according to its distance tier (&lt; 35m: 30–60 Hz; 35–80m: 10 Hz; &gt; 80m: evict).
    /// </summary>
    public bool IsDueForFastSample(
        int index,
        Vector3 referencePos,
        bool hasReferencePos,
        double nowSec,
        out bool evictBecauseFar)
    {
        var entry = entries[index];
        var tier = ClassifyDistance(ExtractPosition(entry.LastMatrix), referencePos, hasReferencePos);
        if (tier == BgPartDistanceTier.Far)
        {
            evictBecauseFar = true;
            return false;
        }
        evictBecauseFar = false;
        if (tier == BgPartDistanceTier.Mid && !double.IsNegativeInfinity(entry.LastSampledSec))
            return (nowSec - entry.LastSampledSec) >= MidTierIntervalSeconds;
        return true;
    }

    /// <summary>
    /// Handles an immediate fast-lane visibility transition from visible -&gt; hidden on entry
    /// <paramref name="index"/>: emits <paramref name="removedOut"/> immediately and removes the
    /// entry from active polling (also syncing any matching watched group child state).
    /// </summary>
    public void HandleVisibilityLost(int index, List<int> removedOut)
    {
        int id = entries[index].LayoutId;
        nint groupPtr = entries[index].SharedGroupPtr;
        removedOut.Add(id);
        RemoveAt(index);
        if (groupPtr != 0)
        {
            for (int g = 0; g < watchedGroups.Count; g++)
            {
                if (watchedGroups[g].GroupPtr != groupPtr) continue;
                var children = watchedGroups[g].Children;
                for (int c = 0; c < children.Count; c++)
                {
                    if (children[c].LayoutId == id)
                    {
                        children[c].LastVisible = false;
                        break;
                    }
                }
                break;
            }
        }
    }

    /// <summary>
    /// Evaluates a watched near-range SharedGroup's timeline state transition.
    /// Returns true when <c>PlayingTimelineIndex</c> or <c>IsTimelinePlaying</c> changes
    /// (e.g. 0 -&gt; non-zero when a door begins opening), immediately unbanning and waking
    /// all visible children of that group into the 60 Hz fast-lane on frame 1.
    /// </summary>
    public bool EvaluateWatchedGroupTimeline(
        int groupIndex,
        byte playingTimelineIndex,
        bool isTimelinePlaying,
        double nowSec,
        Func<WatchedGroupChild, float[]?>? sampleCurrentMatrix = null)
    {
        var group = watchedGroups[groupIndex];
        bool changed = group.LastPlayingTimelineIndex != playingTimelineIndex ||
                       group.LastTimelinePlaying != isTimelinePlaying;
        group.LastPlayingTimelineIndex = playingTimelineIndex;
        group.LastTimelinePlaying = isTimelinePlaying;

        if (!changed && playingTimelineIndex == 0 && !isTimelinePlaying)
            return false;

        if (changed)
        {
            WakeWatchedGroup(group, nowSec, sampleCurrentMatrix);
            return true;
        }

        // While a timeline is actively playing, ensure none of its visible children got dropped.
        int woken = 0;
        for (int i = 0; i < group.Children.Count; i++)
        {
            var child = group.Children[i];
            if (!child.LastVisible) continue;
            if (!indexByLayoutId.ContainsKey(child.LayoutId))
            {
                if (WakeChild(group.GroupPtr, child, nowSec, sampleCurrentMatrix))
                    woken++;
            }
        }
        if (woken > 0)
            ForceImmediateRefresh();
        return woken > 0;
    }

    /// <summary>
    /// Unbans and wakes all currently-visible children of <paramref name="group"/> into the
    /// priority 60 Hz fast-lane immediately on frame 1.
    /// </summary>
    public int WakeWatchedGroup(
        WatchedTimelineGroup group,
        double nowSec,
        Func<WatchedGroupChild, float[]?>? sampleCurrentMatrix = null)
    {
        int woken = 0;
        for (int i = 0; i < group.Children.Count; i++)
        {
            var child = group.Children[i];
            idleEvictedIds.Remove(child.LayoutId);
            if (!child.LastVisible) continue;
            if (WakeChild(group.GroupPtr, child, nowSec, sampleCurrentMatrix))
                woken++;
        }
        if (woken > 0)
            ForceImmediateRefresh();
        return woken;
    }

    /// <summary>
    /// Wakes a single child (e.g. after visibility flipped false -&gt; true) into the priority
    /// fast-lane without waiting for a full scan.
    /// </summary>
    public bool WakeChild(
        nint groupPtr,
        WatchedGroupChild child,
        double nowSec,
        Func<WatchedGroupChild, float[]?>? sampleCurrentMatrix = null)
    {
        idleEvictedIds.Remove(child.LayoutId);
        if (child.InstancePtr != 0)
            validInstancePtrs.Add(child.InstancePtr);

        if (indexByLayoutId.TryGetValue(child.LayoutId, out int existingIdx))
        {
            var existing = entries[existingIdx];
            existing.LastMovedSec = nowSec;
            existing.LastSampledSec = double.NegativeInfinity;
            existing.IsPriority = true;
            existing.SharedGroupPtr = groupPtr;
            entries[existingIdx] = existing;
            return true;
        }

        float[]? mat = sampleCurrentMatrix?.Invoke(child);
        if (mat is not { Length: 12 })
            mat = child.LastMatrix;
        if (mat is not { Length: 12 })
            return false;

        var desc = new BgPartScanDescriptor
        {
            LayoutId = child.LayoutId,
            IdentityHash = child.IdentityHash,
            LayoutKey = child.LayoutKey,
            InstancePtr = child.InstancePtr,
            GraphicsObjectPtr = child.GraphicsObjectPtr,
            ModelKey = child.ModelKey,
            StainId = child.StainId,
            TintRgb = child.TintRgb,
            HasAnimationHint = true,
            IsTimelineGroupMember = true,
            SharedGroupPtr = groupPtr,
        };
        return TryRegister(in desc, mat, nowSec, isPriority: true, Vector3.Zero, hasReferencePos: false);
    }

    /// <summary>
    /// Applies a fast-lane transform sample for <paramref name="index"/>.
    /// Returns true with a newly built <paramref name="updatedItem"/> if the transform changed
    /// beyond <see cref="TransformEpsilon"/>; automatically evicts entries that drift &gt; 80m
    /// or remain stationary for <see cref="InactivityEvictSeconds"/> (into a wakeable idle state,
    /// never permanently blacklisted).
    /// Note: callers iterating with removal should loop backwards from <c>Count - 1</c> down to <c>0</c>.
    /// </summary>
    public bool ApplyFastSample(int index, ReadOnlySpan<float> matrix12, double nowSec, out PierItem? updatedItem) =>
        ApplyFastSample(index, matrix12, nowSec, Vector3.Zero, hasReferencePos: false, out updatedItem);

    public bool ApplyFastSample(
        int index,
        ReadOnlySpan<float> matrix12,
        double nowSec,
        Vector3 referencePos,
        bool hasReferencePos,
        out PierItem? updatedItem)
    {
        updatedItem = null;
        var entry = entries[index];
        if (matrix12.Length != 12) return false;

        if (ClassifyDistance(ExtractPosition(matrix12), referencePos, hasReferencePos) == BgPartDistanceTier.Far)
        {
            RemoveAt(index);
            return false;
        }

        entry.LastSampledSec = nowSec;
        if (MatrixChanged(entry.LastMatrix, matrix12, TransformEpsilon))
        {
            matrix12.CopyTo(entry.LastMatrix);
            entry.LastMovedSec = nowSec;
            entries[index] = entry;

            var wireMatrix = new float[12];
            matrix12.CopyTo(wireMatrix);
            updatedItem = new PierItem(
                entry.LayoutId,
                entry.ModelKey,
                wireMatrix,
                water: false,
                stainId: entry.StainId,
                tintRgb: entry.TintRgb);
            return true;
        }

        entries[index] = entry;
        if (nowSec - entry.LastMovedSec >= InactivityEvictSeconds)
        {
            idleEvictedIds.Add(entry.LayoutId);
            RemoveAt(index);
        }

        return false;
    }

    public FullScanReconcileResult ReconcileFullScan(
        PierSnapshot? previous,
        PierSnapshot next,
        IReadOnlyDictionary<int, BgPartScanDescriptor> currentBgParts,
        IReadOnlySet<nint> currentValidInstancePtrs,
        double nowSec,
        List<PierItem> syncDeltaOut) =>
        ReconcileFullScan(previous, next, currentBgParts, currentValidInstancePtrs, Vector3.Zero, hasReferencePos: false, nowSec, syncDeltaOut);

    /// <summary>
    /// Reconciles a full <c>ReadPier</c> snapshot against the previous snapshot and refreshes
    /// valid native instance pointers. Any layout add/remove/unload immediately clears all tracked
    /// pointers to guarantee zero dangling dereferences. Applies distance tiering (&gt; 80m stays on
    /// 2.5s steady scan) and reserves 32 slots for &lt; 25m interactive/Timeline groups.
    /// </summary>
    public FullScanReconcileResult ReconcileFullScan(
        PierSnapshot? previous,
        PierSnapshot next,
        IReadOnlyDictionary<int, BgPartScanDescriptor> currentBgParts,
        IReadOnlySet<nint> currentValidInstancePtrs,
        Vector3 referencePos,
        bool hasReferencePos,
        double nowSec,
        List<PierItem> syncDeltaOut)
    {
        syncDeltaOut.Clear();

        validInstancePtrs.Clear();
        foreach (var ptr in currentValidInstancePtrs)
            validInstancePtrs.Add(ptr);

        if (previous is null)
        {
            entries.Clear();
            indexByLayoutId.Clear();
            idleEvictedIds.Clear();
            SeedAnimatedHints(next, currentBgParts, referencePos, hasReferencePos, nowSec);
            return FullScanReconcileResult.PublishFullAndResetBackoff;
        }

        bool topologyChanged = previous.instances.Length != next.instances.Length;
        if (!topologyChanged)
        {
            for (int i = 0; i < previous.instances.Length; i++)
            {
                if (previous.instances[i].id != next.instances[i].id)
                {
                    topologyChanged = true;
                    break;
                }
            }
        }

        // Layout add/remove/unload -> immediately clear tracked pointers and rebuild cleanly.
        if (topologyChanged)
        {
            entries.Clear();
            indexByLayoutId.Clear();
            idleEvictedIds.Clear();
            SeedAnimatedHints(next, currentBgParts, referencePos, hasReferencePos, nowSec);
            return FullScanReconcileResult.PublishFullAndResetBackoff;
        }

        bool nonTransformChanged = !previous.SameLines(next) || !previous.SameVfx(next);
        bool hasUntrackedChange = false;
        candidateSortScratch.Clear();

        for (int i = 0; i < next.instances.Length; i++)
        {
            var prevItem = previous.instances[i];
            var nextItem = next.instances[i];

            if (!SameNonTransformFields(prevItem, nextItem))
            {
                nonTransformChanged = true;
                if (indexByLayoutId.TryGetValue(nextItem.id, out int trackedIdx) &&
                    currentBgParts.TryGetValue(nextItem.id, out var metaDesc))
                {
                    var e = entries[trackedIdx];
                    e.InstancePtr = metaDesc.InstancePtr;
                    e.GraphicsObjectPtr = metaDesc.GraphicsObjectPtr;
                    e.SharedGroupPtr = metaDesc.SharedGroupPtr;
                    e.ModelKey = metaDesc.ModelKey;
                    e.StainId = metaDesc.StainId;
                    e.TintRgb = metaDesc.TintRgb;
                    nextItem.matrix.AsSpan().CopyTo(e.LastMatrix);
                    entries[trackedIdx] = e;
                }
                continue;
            }

            if (!MatrixChanged(prevItem.matrix, nextItem.matrix, TransformEpsilon))
                continue;

            if (currentBgParts.TryGetValue(nextItem.id, out var desc) && desc.InstancePtr != 0)
            {
                var tier = ClassifyDistance(ExtractPosition(nextItem.matrix), referencePos, hasReferencePos);
                if (tier == BgPartDistanceTier.Far)
                {
                    // > 80m mover: keep out of fast-lane, push transform on the steady 2.5s scan without breaking backoff.
                    if (indexByLayoutId.TryGetValue(nextItem.id, out int farIdx))
                        RemoveAt(farIdx);
                    syncDeltaOut.Add(nextItem);
                    continue;
                }

                if (indexByLayoutId.TryGetValue(nextItem.id, out int trackedIdx))
                {
                    var e = entries[trackedIdx];
                    bool ptrStable = e.InstancePtr == desc.InstancePtr && e.GraphicsObjectPtr == desc.GraphicsObjectPtr;
                    e.InstancePtr = desc.InstancePtr;
                    e.GraphicsObjectPtr = desc.GraphicsObjectPtr;
                    e.SharedGroupPtr = desc.SharedGroupPtr;
                    e.ModelKey = desc.ModelKey;
                    e.StainId = desc.StainId;
                    e.TintRgb = desc.TintRgb;
                    e.IsPriority = IsPriorityCandidate(in desc, nextItem.matrix, referencePos, hasReferencePos);
                    if (MatrixChanged(e.LastMatrix, nextItem.matrix, TransformEpsilon))
                    {
                        nextItem.matrix.AsSpan().CopyTo(e.LastMatrix);
                        syncDeltaOut.Add(nextItem);
                    }
                    e.LastMovedSec = nowSec;
                    entries[trackedIdx] = e;
                    if (!ptrStable) hasUntrackedChange = true;
                }
                else
                {
                    // Newly discovered moving BgPart within <= 80m -> queue for priority/distance-ordered registration.
                    idleEvictedIds.Remove(desc.LayoutId);
                    bool isPriority = IsPriorityCandidate(in desc, nextItem.matrix, referencePos, hasReferencePos);
                    float distSq = DistanceSquared(nextItem.matrix, referencePos, hasReferencePos);
                    candidateSortScratch.Add((desc, nextItem.matrix, isPriority, distSq));
                    hasUntrackedChange = true;
                }
            }
            else
            {
                // Moving light or orphan without tracked BgPart pointer -> publish full scan.
                hasUntrackedChange = true;
            }
        }

        if (candidateSortScratch.Count > 0)
        {
            candidateSortScratch.Sort(CompareCandidates);
            for (int i = 0; i < candidateSortScratch.Count; i++)
            {
                var c = candidateSortScratch[i];
                TryRegister(in c.Desc, c.Matrix, nowSec, c.IsPriority, referencePos, hasReferencePos);
            }
        }

        // Proactively register animated BgParts (priority/distance-ordered, skipping > 80m).
        SeedAnimatedHints(next, currentBgParts, referencePos, hasReferencePos, nowSec);

        // Validate every tracked pointer against the latest full scan & evict far or stale entries.
        for (int i = entries.Count - 1; i >= 0; i--)
        {
            var e = entries[i];
            bool tooFar = ClassifyDistance(ExtractPosition(e.LastMatrix), referencePos, hasReferencePos) == BgPartDistanceTier.Far;
            bool stale = (nowSec - e.LastMovedSec) >= InactivityEvictSeconds;
            if (tooFar ||
                !validInstancePtrs.Contains(e.InstancePtr) ||
                !currentBgParts.TryGetValue(e.LayoutId, out var desc) ||
                desc.InstancePtr != e.InstancePtr ||
                desc.GraphicsObjectPtr != e.GraphicsObjectPtr ||
                stale)
            {
                if (stale && !tooFar) idleEvictedIds.Add(e.LayoutId);
                RemoveAt(i);
            }
            else
            {
                e.StainId = desc.StainId;
                e.TintRgb = desc.TintRgb;
                e.SharedGroupPtr = desc.SharedGroupPtr;
                e.IsPriority = IsPriorityCandidate(in desc, e.LastMatrix, referencePos, hasReferencePos);
                entries[i] = e;
            }
        }

        if (nonTransformChanged || hasUntrackedChange)
        {
            syncDeltaOut.Clear();
            return FullScanReconcileResult.PublishFullAndResetBackoff;
        }

        // Preserve the last published item for entries whose sub-threshold noise was suppressed,
        // so slow monotonic dawn/dusk light ramps cannot silently drift past tolerance without syncing.
        for (int i = 0; i < next.instances.Length; i++)
        {
            var prevItem = previous.instances[i];
            var nextItem = next.instances[i];
            if (!ReferenceEquals(prevItem, nextItem) && !MatrixChanged(prevItem.matrix, nextItem.matrix, TransformEpsilon))
                next.instances[i] = prevItem;
        }

        return FullScanReconcileResult.StaticStable;
    }

    private static int CompareCandidates(
        (BgPartScanDescriptor Desc, float[] Matrix, bool IsPriority, float DistSq) a,
        (BgPartScanDescriptor Desc, float[] Matrix, bool IsPriority, float DistSq) b)
    {
        if (a.IsPriority != b.IsPriority) return a.IsPriority ? -1 : 1;
        int cmp = a.DistSq.CompareTo(b.DistSq);
        return cmp != 0 ? cmp : a.Desc.LayoutId.CompareTo(b.Desc.LayoutId);
    }

    private void SeedAnimatedHints(
        PierSnapshot snapshot,
        IReadOnlyDictionary<int, BgPartScanDescriptor> currentBgParts,
        Vector3 referencePos,
        bool hasReferencePos,
        double nowSec)
    {
        candidateSortScratch.Clear();
        for (int i = 0; i < snapshot.instances.Length; i++)
        {
            var item = snapshot.instances[i];
            if (indexByLayoutId.ContainsKey(item.id) || idleEvictedIds.Contains(item.id)) continue;
            if (!currentBgParts.TryGetValue(item.id, out var desc) || !desc.HasAnimationHint || desc.InstancePtr == 0)
                continue;
            if (ClassifyDistance(ExtractPosition(item.matrix), referencePos, hasReferencePos) == BgPartDistanceTier.Far)
                continue;
            bool isPriority = IsPriorityCandidate(in desc, item.matrix, referencePos, hasReferencePos);
            float distSq = DistanceSquared(item.matrix, referencePos, hasReferencePos);
            candidateSortScratch.Add((desc, item.matrix, isPriority, distSq));
        }

        if (candidateSortScratch.Count == 0) return;
        candidateSortScratch.Sort(CompareCandidates);
        for (int i = 0; i < candidateSortScratch.Count; i++)
        {
            var c = candidateSortScratch[i];
            TryRegister(in c.Desc, c.Matrix, nowSec, c.IsPriority, referencePos, hasReferencePos);
        }
    }

    private int CountAmbientEntries()
    {
        int count = 0;
        for (int i = 0; i < entries.Count; i++)
            if (!entries[i].IsPriority) count++;
        return count;
    }

    private int FindFarthestAmbientIndex(Vector3 referencePos, bool hasReferencePos, out float maxDistSq)
    {
        int farthestIdx = -1;
        maxDistSq = -1f;
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].IsPriority) continue;
            float d = DistanceSquared(entries[i].LastMatrix, referencePos, hasReferencePos);
            if (farthestIdx < 0 || d > maxDistSq)
            {
                farthestIdx = i;
                maxDistSq = d;
            }
        }
        return farthestIdx;
    }

    private bool TryRegister(
        in BgPartScanDescriptor desc,
        float[] matrix,
        double nowSec,
        bool isPriority,
        Vector3 referencePos,
        bool hasReferencePos)
    {
        if (indexByLayoutId.ContainsKey(desc.LayoutId) || matrix.Length != 12)
            return false;

        if (hasReferencePos && ClassifyDistance(ExtractPosition(matrix), referencePos, hasReferencePos) == BgPartDistanceTier.Far)
            return false;

        if (isPriority)
        {
            if (entries.Count >= MaxTrackedCount)
            {
                int victim = FindFarthestAmbientIndex(referencePos, hasReferencePos, out _);
                if (victim < 0) return false;
                RemoveAt(victim);
            }
        }
        else
        {
            int ambientCount = CountAmbientEntries();
            if (ambientCount >= MaxAmbientTrackedCount || entries.Count >= MaxTrackedCount)
            {
                if (!hasReferencePos) return false;
                float newDistSq = DistanceSquared(matrix, referencePos, hasReferencePos);
                int victim = FindFarthestAmbientIndex(referencePos, hasReferencePos, out float victimDistSq);
                if (victim < 0 || newDistSq >= victimDistSq)
                    return false;
                RemoveAt(victim);
            }
        }

        var copy = new float[12];
        matrix.AsSpan().CopyTo(copy);
        int idx = entries.Count;
        entries.Add(new TrackedMovingBgPart
        {
            LayoutId = desc.LayoutId,
            IdentityHash = desc.IdentityHash,
            LayoutKey = desc.LayoutKey,
            InstancePtr = desc.InstancePtr,
            GraphicsObjectPtr = desc.GraphicsObjectPtr,
            SharedGroupPtr = desc.SharedGroupPtr,
            ModelKey = desc.ModelKey,
            StainId = desc.StainId,
            TintRgb = desc.TintRgb,
            LastMatrix = copy,
            LastMovedSec = nowSec,
            LastSampledSec = double.NegativeInfinity,
            IsPriority = isPriority,
        });
        indexByLayoutId[desc.LayoutId] = idx;
        return true;
    }
}
