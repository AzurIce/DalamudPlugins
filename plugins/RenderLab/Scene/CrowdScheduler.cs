using System.Numerics;
using System.Runtime.InteropServices;

namespace RenderLab.Scene;

/// <summary>
/// Input descriptor for a candidate crowd entity discovered on the framework thread.
/// </summary>
internal readonly record struct CrowdCandidate(
    ulong EntityId,
    ulong OwnerEntityId,
    CrowdEntityKind Kind,
    Vector3 Position,
    int CandidateIndex,
    bool IsVisible = true,
    bool ForceUpdate = false);

/// <summary>
/// Scheduled entity emitted for the current frame.
/// </summary>
internal readonly record struct CrowdScheduledItem(
    ulong EntityId,
    ulong OwnerEntityId,
    CrowdEntityKind Kind,
    CrowdTier Tier,
    int CandidateIndex,
    float DistanceMeters,
    bool IsNew);

internal readonly record struct CrowdTierCounts(int ActiveTotal, int Near, int Mid, int Far, int EmittedThisFrame);

/// <summary>
/// Pure, zero-GC distance-tiered crowd scheduler state machine for up to 50+ city characters.
/// - LocalPlayer is always selected at Near (60Hz+, never dropped regardless of MaxBodies).
/// - Distance bands with hysteresis prevent tier thrashing:
///     Near: <= 15m enter / > 17m exit -> every frame (60Hz @ 60fps)
///     Mid:  <= 35m enter / > 38m exit -> every 2nd frame staggered (30Hz @ 60fps)
///     Far:  <= 70m enter / > 74m exit -> every 4th frame staggered (15Hz @ 60fps)
/// - Emits explicit RemovedIds whenever a tracked entity leaves range, despawns, or is evicted.
/// </summary>
internal sealed class CrowdScheduler
{
    public const int DefaultMaxBodies = 50;
    public const int MinMaxBodies = 1;
    public const int MaxMaxBodies = 256;

    public const float NearEnterMeters = 15.0f;
    public const float NearExitMeters = 17.0f;
    public const float MidEnterMeters = 35.0f;
    public const float MidExitMeters = 38.0f;
    public const float FarEnterMeters = 70.0f;
    public const float FarExitMeters = 74.0f;

    private const float RetentionScoreFactor = 0.90f;
    private const float InViewScoreFactor = 0.80f;

    private struct TrackedEntry
    {
        public CrowdTier Tier;
        public byte StaggerPhase;
        public ulong LastSeenTick;
    }

    private readonly struct RankedCandidate : IComparable<RankedCandidate>
    {
        public readonly CrowdCandidate Candidate;
        public readonly float Distance;
        public readonly float Score;
        public readonly int PriorityGroup;

        public RankedCandidate(in CrowdCandidate candidate, float distance, float score, int priorityGroup)
        {
            Candidate = candidate;
            Distance = distance;
            Score = score;
            PriorityGroup = priorityGroup;
        }

        public int CompareTo(RankedCandidate other)
        {
            int g = PriorityGroup.CompareTo(other.PriorityGroup);
            if (g != 0) return g;
            int s = Score.CompareTo(other.Score);
            if (s != 0) return s;
            return Candidate.EntityId.CompareTo(other.Candidate.EntityId);
        }
    }

    private int maxBodies = DefaultMaxBodies;
    private readonly Dictionary<ulong, TrackedEntry> tracked = new(MaxMaxBodies);
    private readonly List<RankedCandidate> ranked = new(MaxMaxBodies * 2);
    private readonly List<ulong> staleScratch = new(MaxMaxBodies);
    private ulong scheduleTick;
    private uint midPhaseCounter;
    private uint farPhaseCounter;

    public int MaxBodies
    {
        get => Volatile.Read(ref maxBodies);
        set => Volatile.Write(ref maxBodies, Math.Clamp(value, MinMaxBodies, MaxMaxBodies));
    }

    public int TrackedCount => tracked.Count;
    public CrowdTierCounts LastCounts { get; private set; }

    public void Reset()
    {
        tracked.Clear();
        ranked.Clear();
        staleScratch.Clear();
        scheduleTick = 0;
        midPhaseCounter = 0;
        farPhaseCounter = 0;
        LastCounts = default;
    }

    public CrowdTierCounts Schedule(
        ReadOnlySpan<CrowdCandidate> candidates,
        Vector3 origin,
        Vector3 cameraForward,
        bool hasCameraForward,
        ulong frameIndex,
        List<CrowdScheduledItem> dueItems,
        List<ulong> removedIds)
    {
        dueItems.Clear();
        removedIds.Clear();
        ranked.Clear();
        staleScratch.Clear();

        ulong tick = ++scheduleTick;
        int limit = MaxBodies;

        Vector3 normForward = Vector3.Zero;
        if (hasCameraForward)
        {
            float lenSq = cameraForward.LengthSquared();
            if (float.IsFinite(lenSq) && lenSq > 1e-6f)
                normForward = cameraForward / MathF.Sqrt(lenSq);
            else
                hasCameraForward = false;
        }

        for (int i = 0; i < candidates.Length; i++)
        {
            ref readonly var c = ref candidates[i];
            if (c.EntityId == 0 || !c.IsVisible) continue;
            if (!float.IsFinite(c.Position.X) || !float.IsFinite(c.Position.Y) || !float.IsFinite(c.Position.Z))
                continue;

            bool isLocal = c.Kind == CrowdEntityKind.LocalPlayer;
            float distSq = Vector3.DistanceSquared(origin, c.Position);
            if (!float.IsFinite(distSq)) continue;
            float dist = MathF.Sqrt(distSq);

            bool wasTracked = tracked.ContainsKey(c.EntityId);
            float maxAllowed = wasTracked ? FarExitMeters : FarEnterMeters;
            if (!isLocal && dist > maxAllowed) continue;

            float score = dist;
            if (!isLocal)
            {
                if (hasCameraForward && dist > NearEnterMeters)
                {
                    var dir = (c.Position - origin) / MathF.Max(dist, 1e-4f);
                    if (Vector3.Dot(dir, normForward) > 0.25f)
                        score *= InViewScoreFactor;
                }
                if (wasTracked)
                    score *= RetentionScoreFactor;
                score += KindScoreBias(c.Kind);
            }

            int group = isLocal ? 0 : 1;
            ranked.Add(new RankedCandidate(in c, dist, score, group));
        }

        CollectionsMarshal.AsSpan(ranked).Sort();

        int selectedCount = Math.Min(ranked.Count, limit);
        int nearCount = 0, midCount = 0, farCount = 0;

        for (int i = 0; i < selectedCount; i++)
        {
            var entry = ranked[i];
            var c = entry.Candidate;
            bool isLocal = c.Kind == CrowdEntityKind.LocalPlayer;
            bool isNew = !tracked.TryGetValue(c.EntityId, out var state);

            CrowdTier nextTier = isLocal
                ? CrowdTier.Near
                : ComputeTier(entry.Distance, isNew ? null : state.Tier);

            byte phase;
            if (isNew || state.Tier != nextTier)
            {
                phase = nextTier switch
                {
                    CrowdTier.Near => 0,
                    CrowdTier.Mid => (byte)(midPhaseCounter++ & 1u),
                    CrowdTier.Far => (byte)(farPhaseCounter++ & 3u),
                    _ => 0,
                };
            }
            else
            {
                phase = state.StaggerPhase;
            }

            tracked[c.EntityId] = new TrackedEntry
            {
                Tier = nextTier,
                StaggerPhase = phase,
                LastSeenTick = tick,
            };

            switch (nextTier)
            {
                case CrowdTier.Near: nearCount++; break;
                case CrowdTier.Mid: midCount++; break;
                default: farCount++; break;
            }

            bool isDue = isNew || c.ForceUpdate || nextTier switch
            {
                CrowdTier.Near => true,
                CrowdTier.Mid => ((frameIndex + phase) & 1UL) == 0,
                CrowdTier.Far => ((frameIndex + phase) & 3UL) == 0,
                _ => false,
            };

            if (isDue)
            {
                dueItems.Add(new CrowdScheduledItem(
                    c.EntityId,
                    c.OwnerEntityId,
                    c.Kind,
                    nextTier,
                    c.CandidateIndex,
                    entry.Distance,
                    isNew));
            }
        }

        // Collect all previously tracked entities that disappeared, left FarExitMeters, or were evicted by MaxBodies.
        foreach (var kv in tracked)
        {
            if (kv.Value.LastSeenTick != tick)
                staleScratch.Add(kv.Key);
        }
        if (staleScratch.Count > 0)
        {
            staleScratch.Sort();
            for (int i = 0; i < staleScratch.Count; i++)
            {
                ulong id = staleScratch[i];
                tracked.Remove(id);
                removedIds.Add(id);
            }
        }

        var counts = new CrowdTierCounts(selectedCount, nearCount, midCount, farCount, dueItems.Count);
        LastCounts = counts;
        return counts;
    }

    internal static CrowdTier ComputeTier(float distanceMeters, CrowdTier? previousTier)
    {
        if (!previousTier.HasValue)
        {
            if (distanceMeters <= NearEnterMeters) return CrowdTier.Near;
            if (distanceMeters <= MidEnterMeters) return CrowdTier.Mid;
            return CrowdTier.Far;
        }

        return previousTier.Value switch
        {
            CrowdTier.Near => distanceMeters > NearExitMeters
                ? (distanceMeters > MidExitMeters ? CrowdTier.Far : CrowdTier.Mid)
                : CrowdTier.Near,
            CrowdTier.Mid => distanceMeters <= NearEnterMeters
                ? CrowdTier.Near
                : (distanceMeters > MidExitMeters ? CrowdTier.Far : CrowdTier.Mid),
            CrowdTier.Far => distanceMeters <= NearEnterMeters
                ? CrowdTier.Near
                : (distanceMeters <= MidEnterMeters ? CrowdTier.Mid : CrowdTier.Far),
            _ => CrowdTier.Far,
        };
    }

    private static float KindScoreBias(CrowdEntityKind kind) => kind switch
    {
        CrowdEntityKind.LocalPlayer => -1000f,
        CrowdEntityKind.Player => 0f,
        CrowdEntityKind.EventNpc => 1.0f,
        CrowdEntityKind.BattleNpc => 1.5f,
        CrowdEntityKind.Mount => 2.0f,
        CrowdEntityKind.Retainer => 2.5f,
        CrowdEntityKind.Weapon => 3.0f,
        CrowdEntityKind.Companion => 4.0f,
        CrowdEntityKind.Ornament => 5.0f,
        _ => 6.0f,
    };
}
