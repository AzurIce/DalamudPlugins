using System.Runtime.CompilerServices;

namespace RenderLab.Scene;

/// <summary>
/// Allocation-free 64-bit FNV-1a hierarchical layout identity hashing and steady-state
/// scan/stagger scheduling helpers for FF14 main-thread SceneSync offload.
/// </summary>
internal static class LayoutIdentityHash
{
    public const ulong FnvOffsetBasis = 14695981039346656037UL;
    public const ulong FnvPrime = 1099511628211UL;

    public const double FastPierScanIntervalMs = 500.0;
    public const double SteadyPierScanIntervalMs = 2500.0;
    public const int SteadyScanThreshold = 2;

    /// <summary>Target ~60 Hz fast-lane refresh for active moving BgParts (15 ms avoids 60 Hz frame-beat halving).</summary>
    public const double MovingBgPartFastIntervalMs = 15.0;
    /// <summary>Adaptive ~33 Hz fast-lane refresh when UE frame time exceeds 25 ms.</summary>
    public const double MovingBgPartSlowIntervalMs = 30.0;
    public const long MovingBgPartSlowUeTickUs = 25_000;

    public const double VfxCaptureMinIntervalMs = 1000.0 / 30.0;
    public const double CrowdAppearanceIntervalMs = 1000.0;
    public const int CrowdStaggerBuckets = 32;

    /// <summary>Unified SceneWorld traversal and outdoor orphan BgObject sharding budgets.</summary>
    public const int MaxSceneWorldNodes = 16384;
    public const int OutdoorOrphanNodeSlice = 2048;
    public const int OutdoorOrphanMaxItemsPerSlice = 64;
    public const double OutdoorOrphanTimeBudgetMs = 2.0;
    public const double OutdoorOrphanSweepCooldownSeconds = 5.0;

    /// <summary>
    /// Decides whether the current <c>ReadPier</c> scan should run orphan <c>BgObject</c> extraction.
    /// Indoor housing runs unrestricted; outdoor non-housing maps skip the initial load scan (avoiding
    /// 95 ms main-thread hitches) and run budgeted progressive slices throttled by a 5s cooldown.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ShouldScanOrphanBgObjects(
        bool isIndoorHousing,
        bool isInitialScan,
        bool sweepInProgress,
        double nowSec,
        double nextOutdoorSweepSec)
    {
        if (isIndoorHousing) return true;
        if (isInitialScan) return false;
        return sweepInProgress || nowSec >= nextOutdoorSweepSec;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong MixByte(ulong hash, byte value) => (hash ^ value) * FnvPrime;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong MixUInt32(ulong hash, uint value)
    {
        hash = (hash ^ (byte)value) * FnvPrime;
        hash = (hash ^ (byte)(value >> 8)) * FnvPrime;
        hash = (hash ^ (byte)(value >> 16)) * FnvPrime;
        hash = (hash ^ (byte)(value >> 24)) * FnvPrime;
        return hash;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong MixUInt64(ulong hash, ulong value)
    {
        hash = MixUInt32(hash, (uint)value);
        return MixUInt32(hash, (uint)(value >> 32));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ForLayoutRoot(bool isGlobal, ulong layoutKey, ulong layerKey)
    {
        ulong h = MixByte(FnvOffsetBasis, isGlobal ? (byte)'G' : (byte)'L');
        h = MixUInt64(h, layoutKey);
        h = MixByte(h, (byte)'/');
        return MixUInt64(h, layerKey);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ExtendLayerMapKey(ulong layerHash, uint mapKey)
    {
        ulong h = MixByte(layerHash, (byte)'#');
        return MixUInt32(h, mapKey);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ForInstancesByTypeRoot(bool isGlobal, ulong layoutKey, uint instanceType, ulong mapKey)
    {
        ulong h = MixByte(FnvOffsetBasis, isGlobal ? (byte)'g' : (byte)'T');
        h = MixUInt64(h, layoutKey);
        h = MixByte(h, (byte)'/');
        h = MixUInt32(h, instanceType);
        h = MixByte(h, (byte)'#');
        return MixUInt64(h, mapKey);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ForHousingObjectRoot(ulong objectKey)
    {
        ulong h = MixByte(FnvOffsetBasis, (byte)'H');
        return MixUInt64(h, objectKey);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ForOrphanBgObject(nint bgObjectPtr)
    {
        ulong h = MixByte(FnvOffsetBasis, (byte)'W');
        return MixUInt64(h, unchecked((ulong)(long)bgObjectPtr));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ExtendInstance(ulong parentHash, uint instanceType, uint instanceKey)
    {
        ulong h = MixByte(parentHash, (byte)'/');
        h = MixUInt32(h, instanceType);
        h = MixByte(h, (byte)':');
        return MixUInt32(h, instanceKey);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ExtendInstance(ulong parentHash, uint instanceType, uint instanceKey, uint subId, int indexInPool)
    {
        ulong h = ExtendInstance(parentHash, instanceType, instanceKey);
        h = MixByte(h, (byte)'@');
        h = MixUInt32(h, subId);
        h = MixByte(h, (byte)'$');
        return MixUInt32(h, unchecked((uint)indexInPool));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ExtendChild(ulong groupHash, int childOrdinal)
    {
        ulong h = MixByte(groupHash, (byte)'[');
        h = MixUInt32(h, unchecked((uint)childOrdinal));
        return MixByte(h, (byte)']');
    }

    /// <summary>
    /// Deterministic, frame-stable collision disambiguator mixing the native instance pointer
    /// (both low and high 32-bit halves) and an optional collision salt so identical layout keys
    /// are never silently dropped by <c>TryAdd</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong DisambiguateCollision(ulong identityHash, nint instancePtr, int attempt = 0)
    {
        ulong h = MixByte(identityHash, (byte)'!');
        h = MixUInt64(h, unchecked((ulong)(long)instancePtr));
        if (attempt != 0)
        {
            h = MixByte(h, (byte)'+');
            h = MixUInt32(h, unchecked((uint)attempt));
        }
        return h;
    }

    /// <summary>
    /// Returns 500 ms during active loading/mutations and backs off to 2,500 ms
    /// after 2 consecutive unchanged scans.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double PierScanIntervalMs(int consecutiveUnchangedScans) =>
        consecutiveUnchangedScans >= SteadyScanThreshold ? SteadyPierScanIntervalMs : FastPierScanIntervalMs;

    /// <summary>
    /// Adaptive 30–60 Hz refresh cadence for active moving BgParts.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double MovingBgPartRefreshIntervalMs(long ueTickMeanUs) =>
        ueTickMeanUs > MovingBgPartSlowUeTickUs ? MovingBgPartSlowIntervalMs : MovingBgPartFastIntervalMs;

    /// <summary>
    /// Staggers initial appearance refresh across 32 buckets (1,000..1,968.75 ms) so
    /// 50 players entering simultaneously never synchronize on the same frame, then
    /// refreshes periodically every 1,000 ms while preserving the staggered phase.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double CrowdAppearanceRefreshMs(ulong entityId, bool isFirstCycle) =>
        isFirstCycle
            ? CrowdAppearanceIntervalMs + (entityId % CrowdStaggerBuckets) * (CrowdAppearanceIntervalMs / CrowdStaggerBuckets)
            : CrowdAppearanceIntervalMs;
}
