using System.Numerics;

namespace RenderLab.Scene;

/// <summary>
/// Input sample for a single runtime AVFX observed on the framework thread.
/// </summary>
internal readonly record struct VfxSample(
    ulong VfxId,
    string Path,
    VfxSourceKind SourceKind,
    Vector3 Position,
    Quaternion Rotation,
    Vector3 Scale,
    Vector4 ColorTint,
    float Speed,
    ulong CasterEntityId,
    ulong TargetEntityId,
    bool IsVisible,
    bool IsFadingOut,
    bool IsDead,
    bool UsesCasterFallbackPos = false);

internal readonly record struct VfxTrackerStats(
    int ActiveCount,
    int SpawnedThisFrame,
    int UpdatedThisFrame,
    int FadingThisFrame,
    int RemovedThisFrame,
    int PathDefsThisFrame,
    int CulledByCap);

/// <summary>
/// Pure, zero-GC, game-independent runtime VFX lifecycle state machine.
/// - Deduplicates concurrent observations of the same VfxId within a frame.
/// - Enforces MaxActiveVfx (default 256) via distance-priority culling with retention
///   hysteresis and local-player caster/target boost.
/// - Emits Spawn / Update / FadeOut / Remove transitions and deduplicated PathDefs
///   into a VfxStreamProtocol.FrameBuilder.
/// - Automatically expires stale orphan handles after OrphanTimeoutSec when an
///   observation source is temporarily unavailable (e.g. torn read), and replays a
///   full baseline snapshot on reconnect or epoch reset.
/// </summary>
internal sealed class LiveVfxTracker
{
    public const int DefaultMaxActive = 256;
    public const int MinMaxActive = 16;
    public const int MaxMaxActive = 512;

    public const float EnterRangeMeters = 80.0f;
    public const float ExitRangeMeters = 85.0f;
    public const double DefaultOrphanTimeoutSec = 0.75;
    public const double DefaultHeartbeatSec = 0.25;

    private const float RetentionScoreFactor = 0.90f;
    private const float LocalPlayerBoostFactor = 0.50f;
    private const float PosEpsSq = 0.005f * 0.005f;
    private const float RotDotEps = 0.9999f;
    private const float ScaleEps = 0.005f;
    private const float ColorEps = 0.005f;
    private const float SpeedEps = 0.005f;

    private struct TrackedEntry
    {
        public ulong VfxId;
        public uint PathId;
        public string Path;
        public VfxSourceKind SourceKind;
        public Vector3 Position;
        public Quaternion Rotation;
        public Vector3 Scale;
        public Vector4 ColorTint;
        public float Speed;
        public ulong CasterEntityId;
        public ulong TargetEntityId;
        public VfxInstanceFlags Flags;
        public double SpawnTimeSec;
        public double LastSeenSec;
        public double LastSentSec;
        public ulong LastObservedTick;
        public bool IsFadingOut;
    }

    private readonly struct RankedCandidate : IComparable<RankedCandidate>
    {
        public readonly int SampleIndex;
        public readonly ulong VfxId;
        public readonly float Score;

        public RankedCandidate(int sampleIndex, ulong vfxId, float score)
        {
            SampleIndex = sampleIndex;
            VfxId = vfxId;
            Score = score;
        }

        public int CompareTo(RankedCandidate other)
        {
            int c = Score.CompareTo(other.Score);
            return c != 0 ? c : VfxId.CompareTo(other.VfxId);
        }
    }

    private int maxActive = DefaultMaxActive;
    private double orphanTimeoutSec = DefaultOrphanTimeoutSec;
    private double heartbeatSec = DefaultHeartbeatSec;

    private readonly Dictionary<ulong, TrackedEntry> active = new(MaxMaxActive);
    private readonly Dictionary<string, uint> pathToId = new(256, StringComparer.Ordinal);
    private readonly HashSet<uint> sentPathIds = new(256);
    private readonly Dictionary<ulong, int> frameDedup = new(MaxMaxActive * 2);
    private readonly List<RankedCandidate> ranked = new(MaxMaxActive * 2);
    private readonly List<ulong> removeScratch = new(MaxMaxActive);
    private readonly List<VfxEventRecord> eventScratch = new(MaxMaxActive * 2);
    private readonly List<(uint PathId, string Path)> pathDefScratch = new(128);
    private readonly HashSet<uint> queuedPathIds = new(128);

    private uint nextPathId;
    private ulong stepTick;
    private bool pendingFullSnapshot = true;
    private bool pendingEpochReset = true;

    public int MaxActive
    {
        get => Volatile.Read(ref maxActive);
        set => Volatile.Write(ref maxActive, Math.Clamp(value, MinMaxActive, MaxMaxActive));
    }

    public double OrphanTimeoutSec
    {
        get => orphanTimeoutSec;
        set => orphanTimeoutSec = Math.Clamp(value, 0.05, 30.0);
    }

    public double HeartbeatSec
    {
        get => heartbeatSec;
        set => heartbeatSec = Math.Clamp(value, 0.01, 10.0);
    }

    public int ActiveCount => active.Count;
    public VfxTrackerStats LastStats { get; private set; }

    /// <summary>
    /// Clears all tracked VFX and path dictionary state (on territory change or stop).
    /// </summary>
    public void ResetEpoch()
    {
        active.Clear();
        pathToId.Clear();
        sentPathIds.Clear();
        frameDedup.Clear();
        ranked.Clear();
        removeScratch.Clear();
        eventScratch.Clear();
        pathDefScratch.Clear();
        queuedPathIds.Clear();
        nextPathId = 0;
        stepTick = 0;
        pendingFullSnapshot = true;
        pendingEpochReset = true;
        LastStats = default;
    }

    /// <summary>
    /// Preserves active VFX state and timestamps while forcing a full PathDef + Spawn baseline
    /// on the next frame (on TCP reconnect or channel backpressure drop).
    /// </summary>
    public void RequestFullSnapshot()
    {
        sentPathIds.Clear();
        pendingFullSnapshot = true;
    }

    public bool Step(
        ReadOnlySpan<VfxSample> observed,
        Vector3 origin,
        ulong localPlayerEntityId,
        double nowSec,
        uint sceneEpoch,
        ushort territoryId,
        long timestampMs,
        VfxStreamProtocol.FrameBuilder builder,
        bool worldSourceAuthoritative = true,
        bool actorSourceAuthoritative = true)
    {
        frameDedup.Clear();
        ranked.Clear();
        removeScratch.Clear();
        eventScratch.Clear();
        pathDefScratch.Clear();
        queuedPathIds.Clear();

        ulong tick = ++stepTick;
        int limit = MaxActive;
        bool fullSnapshot = pendingFullSnapshot;
        bool epochReset = pendingEpochReset;

        // 1. Deduplicate observations by VfxId within this frame.
        //    Prefer entries with explicit caster/target or ActorData metadata over generic WorldStatic.
        for (int i = 0; i < observed.Length; i++)
        {
            ref readonly var s = ref observed[i];
            if (s.VfxId == 0 || s.IsDead || !s.IsVisible) continue;
            if (string.IsNullOrEmpty(s.Path) || s.Path.Length > VfxStreamProtocol.MaxPathLengthBytes) continue;
            if (!IsValidTransform(in s)) continue;

            if (frameDedup.TryGetValue(s.VfxId, out int existingIdx))
            {
                ref readonly var prev = ref observed[existingIdx];
                if (SampleQuality(in s) > SampleQuality(in prev))
                    frameDedup[s.VfxId] = i;
            }
            else
            {
                frameDedup[s.VfxId] = i;
            }
        }

        // 2. Filter by range (with hysteresis) and rank by distance priority.
        foreach (var kv in frameDedup)
        {
            int idx = kv.Value;
            ref readonly var s = ref observed[idx];
            bool isLocalRelated = localPlayerEntityId != 0 &&
                (s.CasterEntityId == localPlayerEntityId || s.TargetEntityId == localPlayerEntityId);

            float distSq = Vector3.DistanceSquared(origin, s.Position);
            if (!float.IsFinite(distSq)) continue;
            float dist = MathF.Sqrt(distSq);

            bool wasTracked = active.ContainsKey(s.VfxId);
            float maxDist = wasTracked ? ExitRangeMeters : EnterRangeMeters;
            if (!isLocalRelated && dist > maxDist) continue;

            float score = dist;
            if (isLocalRelated) score *= LocalPlayerBoostFactor;
            if (wasTracked) score *= RetentionScoreFactor;
            if (s.IsFadingOut) score += 2.0f; // Slightly deprioritize already fading effects when congested.

            ranked.Add(new RankedCandidate(idx, s.VfxId, score));
        }

        ranked.Sort();

        int admitCount = Math.Min(ranked.Count, limit);
        int culledByCap = Math.Max(0, ranked.Count - admitCount);

        int spawnedCount = 0;
        int updatedCount = 0;
        int fadingCount = 0;

        // 3. Admit top-N candidates and compute Spawn / Update / FadeOut transitions.
        for (int i = 0; i < admitCount; i++)
        {
            ref readonly var s = ref observed[ranked[i].SampleIndex];
            uint pathId = GetOrAssignPathId(s.Path);
            var flags = BuildFlags(in s);
            var rot = NormalizeOrIdentity(s.Rotation);
            var scale = SanitizeScale(s.Scale);
            var tint = SanitizeColor(s.ColorTint);
            float speed = float.IsFinite(s.Speed) && s.Speed is >= 0f and <= 64f ? s.Speed : 1f;

            if (!active.TryGetValue(s.VfxId, out var entry))
            {
                entry = new TrackedEntry
                {
                    VfxId = s.VfxId,
                    PathId = pathId,
                    Path = s.Path,
                    SourceKind = s.SourceKind,
                    Position = s.Position,
                    Rotation = rot,
                    Scale = scale,
                    ColorTint = tint,
                    Speed = speed,
                    CasterEntityId = s.CasterEntityId,
                    TargetEntityId = s.TargetEntityId,
                    Flags = flags,
                    SpawnTimeSec = nowSec,
                    LastSeenSec = nowSec,
                    LastSentSec = nowSec,
                    LastObservedTick = tick,
                    IsFadingOut = s.IsFadingOut,
                };
                active[s.VfxId] = entry;

                QueuePathDefIfNeeded(pathId, s.Path);
                eventScratch.Add(MakeEvent(in entry, VfxEventKind.Spawn, 0f));
                spawnedCount++;
            }
            else
            {
                bool wasFading = entry.IsFadingOut;
                bool changed = fullSnapshot ||
                    entry.PathId != pathId ||
                    entry.CasterEntityId != s.CasterEntityId ||
                    entry.TargetEntityId != s.TargetEntityId ||
                    entry.Flags != flags ||
                    Vector3.DistanceSquared(entry.Position, s.Position) > PosEpsSq ||
                    MathF.Abs(Quaternion.Dot(entry.Rotation, rot)) < RotDotEps ||
                    MathF.Abs(entry.Scale.X - scale.X) > ScaleEps ||
                    MathF.Abs(entry.Scale.Y - scale.Y) > ScaleEps ||
                    MathF.Abs(entry.Scale.Z - scale.Z) > ScaleEps ||
                    MathF.Abs(entry.ColorTint.X - tint.X) > ColorEps ||
                    MathF.Abs(entry.ColorTint.Y - tint.Y) > ColorEps ||
                    MathF.Abs(entry.ColorTint.Z - tint.Z) > ColorEps ||
                    MathF.Abs(entry.ColorTint.W - tint.W) > ColorEps ||
                    MathF.Abs(entry.Speed - speed) > SpeedEps;

                entry.PathId = pathId;
                entry.Path = s.Path;
                entry.SourceKind = s.SourceKind;
                entry.Position = s.Position;
                entry.Rotation = rot;
                entry.Scale = scale;
                entry.ColorTint = tint;
                entry.Speed = speed;
                entry.CasterEntityId = s.CasterEntityId;
                entry.TargetEntityId = s.TargetEntityId;
                entry.Flags = flags;
                entry.LastSeenSec = nowSec;
                entry.LastObservedTick = tick;
                entry.IsFadingOut = s.IsFadingOut;

                float elapsed = (float)Math.Max(0.0, nowSec - entry.SpawnTimeSec);
                if (fullSnapshot)
                {
                    entry.LastSentSec = nowSec;
                    QueuePathDefIfNeeded(pathId, s.Path);
                    eventScratch.Add(MakeEvent(in entry, VfxEventKind.Spawn, elapsed));
                    spawnedCount++;
                }
                else if (!wasFading && s.IsFadingOut)
                {
                    entry.LastSentSec = nowSec;
                    QueuePathDefIfNeeded(pathId, s.Path);
                    eventScratch.Add(MakeEvent(in entry, VfxEventKind.FadeOut, elapsed));
                    fadingCount++;
                }
                else if (changed || (nowSec - entry.LastSentSec) >= heartbeatSec)
                {
                    entry.LastSentSec = nowSec;
                    QueuePathDefIfNeeded(pathId, s.Path);
                    eventScratch.Add(MakeEvent(in entry, VfxEventKind.Update, elapsed));
                    updatedCount++;
                }

                active[s.VfxId] = entry;
            }
        }

        // 4. Identify disappeared, cap-evicted, or orphan-expired entries.
        foreach (var kv in active)
        {
            var entry = kv.Value;
            if (entry.LastObservedTick == tick) continue;

            bool sourceAuthoritative = entry.SourceKind switch
            {
                VfxSourceKind.WorldStatic => worldSourceAuthoritative,
                VfxSourceKind.ActorData => actorSourceAuthoritative,
                _ => worldSourceAuthoritative && actorSourceAuthoritative,
            };

            // If this source was authoritative this frame, absence means despawned or evicted.
            // If the source had a temporary torn-read skip, hold until OrphanTimeoutSec expires.
            if (sourceAuthoritative || (nowSec - entry.LastSeenSec) >= orphanTimeoutSec)
            {
                removeScratch.Add(kv.Key);
            }
            else if (fullSnapshot)
            {
                // Keep still-grace-held entry visible in full snapshot replay.
                float elapsed = (float)Math.Max(0.0, nowSec - entry.SpawnTimeSec);
                QueuePathDefIfNeeded(entry.PathId, entry.Path);
                eventScratch.Add(MakeEvent(in entry, VfxEventKind.Spawn, elapsed));
                spawnedCount++;
            }
        }

        int removedCount = removeScratch.Count;
        for (int i = 0; i < removedCount; i++)
        {
            ulong deadId = removeScratch[i];
            if (active.Remove(deadId, out var gone))
            {
                float elapsed = (float)Math.Max(0.0, nowSec - gone.SpawnTimeSec);
                eventScratch.Add(new VfxEventRecord
                {
                    VfxId = deadId,
                    CasterEntityId = gone.CasterEntityId,
                    TargetEntityId = gone.TargetEntityId,
                    PathId = gone.PathId,
                    EventKind = VfxEventKind.Remove,
                    SourceKind = gone.SourceKind,
                    Flags = VfxInstanceFlags.None,
                    WorldPos = gone.Position,
                    WorldRot = gone.Rotation,
                    Scale = gone.Scale,
                    ColorTint = gone.ColorTint,
                    Speed = gone.Speed,
                    ElapsedSec = elapsed,
                });
            }
        }

        LastStats = new VfxTrackerStats(
            active.Count,
            spawnedCount,
            updatedCount,
            fadingCount,
            removedCount,
            pathDefScratch.Count,
            culledByCap);

        bool shouldEmit = fullSnapshot || epochReset || pathDefScratch.Count > 0 || eventScratch.Count > 0;
        if (!shouldEmit) return false;

        var frameFlags = VfxFrameFlags.None;
        if (fullSnapshot) frameFlags |= VfxFrameFlags.FullSnapshot;
        if (epochReset) frameFlags |= VfxFrameFlags.EpochReset;

        int estBytes = VfxStreamProtocol.FrameHeaderSize +
            pathDefScratch.Count * 80 +
            eventScratch.Count * VfxStreamProtocol.EventRecordSize;
        builder.BeginFrame(0, timestampMs, sceneEpoch, territoryId, frameFlags, (ushort)active.Count, estBytes);

        for (int i = 0; i < pathDefScratch.Count; i++)
        {
            var (pid, pstr) = pathDefScratch[i];
            if (builder.WritePathDef(pid, pstr))
                sentPathIds.Add(pid);
        }

        for (int i = 0; i < eventScratch.Count; i++)
        {
            var ev = eventScratch[i];
            builder.WriteEvent(in ev);
        }

        pendingFullSnapshot = false;
        pendingEpochReset = false;
        return true;
    }

    private uint GetOrAssignPathId(string path)
    {
        if (pathToId.TryGetValue(path, out var id)) return id;
        id = ++nextPathId;
        pathToId[path] = id;
        return id;
    }

    private void QueuePathDefIfNeeded(uint pathId, string path)
    {
        if (sentPathIds.Contains(pathId) || !queuedPathIds.Add(pathId)) return;
        pathDefScratch.Add((pathId, path));
    }

    private static VfxEventRecord MakeEvent(in TrackedEntry e, VfxEventKind kind, float elapsedSec) =>
        new()
        {
            VfxId = e.VfxId,
            CasterEntityId = e.CasterEntityId,
            TargetEntityId = e.TargetEntityId,
            PathId = e.PathId,
            EventKind = kind,
            SourceKind = e.SourceKind,
            Flags = e.Flags,
            WorldPos = e.Position,
            WorldRot = e.Rotation,
            Scale = e.Scale,
            ColorTint = e.ColorTint,
            Speed = e.Speed,
            ElapsedSec = elapsedSec,
        };

    private static VfxInstanceFlags BuildFlags(in VfxSample s)
    {
        var flags = VfxInstanceFlags.None;
        if (s.IsVisible) flags |= VfxInstanceFlags.IsVisible;
        if (s.IsFadingOut) flags |= VfxInstanceFlags.IsFadingOut;
        if (s.CasterEntityId != 0) flags |= VfxInstanceFlags.HasCaster;
        if (s.TargetEntityId != 0) flags |= VfxInstanceFlags.HasTarget;
        if (MathF.Abs(s.ColorTint.X - 1f) > 1e-4f || MathF.Abs(s.ColorTint.Y - 1f) > 1e-4f ||
            MathF.Abs(s.ColorTint.Z - 1f) > 1e-4f || MathF.Abs(s.ColorTint.W - 1f) > 1e-4f)
            flags |= VfxInstanceFlags.HasColorTint;
        if (s.UsesCasterFallbackPos) flags |= VfxInstanceFlags.UsesCasterFallbackPos;
        return flags;
    }

    private static int SampleQuality(in VfxSample s)
    {
        int q = s.SourceKind == VfxSourceKind.ActorData ? 4 : 1;
        if (s.CasterEntityId != 0) q += 2;
        if (s.TargetEntityId != 0) q += 1;
        if (!s.UsesCasterFallbackPos) q += 2;
        return q;
    }

    private static bool IsValidTransform(in VfxSample s) =>
        float.IsFinite(s.Position.X) && float.IsFinite(s.Position.Y) && float.IsFinite(s.Position.Z) &&
        MathF.Abs(s.Position.X) <= 20000f && MathF.Abs(s.Position.Y) <= 20000f && MathF.Abs(s.Position.Z) <= 20000f;

    private static Quaternion NormalizeOrIdentity(Quaternion q)
    {
        float lenSq = q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W;
        if (!float.IsFinite(lenSq) || lenSq < 1e-6f) return Quaternion.Identity;
        return Quaternion.Normalize(q);
    }

    private static Vector3 SanitizeScale(Vector3 s) =>
        new(
            float.IsFinite(s.X) && s.X is >= 0.001f and <= 1000f ? s.X : 1f,
            float.IsFinite(s.Y) && s.Y is >= 0.001f and <= 1000f ? s.Y : 1f,
            float.IsFinite(s.Z) && s.Z is >= 0.001f and <= 1000f ? s.Z : 1f);

    private static Vector4 SanitizeColor(Vector4 c) =>
        new(
            float.IsFinite(c.X) && c.X >= 0f ? Math.Min(c.X, 100f) : 1f,
            float.IsFinite(c.Y) && c.Y >= 0f ? Math.Min(c.Y, 100f) : 1f,
            float.IsFinite(c.Z) && c.Z >= 0f ? Math.Min(c.Z, 100f) : 1f,
            float.IsFinite(c.W) && c.W >= 0f ? Math.Clamp(c.W, 0f, 10f) : 1f);
}
