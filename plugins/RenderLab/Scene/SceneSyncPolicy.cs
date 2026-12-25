using System.Numerics;

namespace RenderLab.Scene;

/// <summary>
/// Adaptive 60Hz+ state/camera capture rate controller with change deduplication and
/// low-FPS consumer backpressure (preserves Item 274 anti-backlog guarantee).
/// Pure, allocation-free, unit-testable state machine.
/// </summary>
internal sealed class SceneSyncPolicy
{
    public const int AutoTargetHz = 0;
    public const int DefaultAutoMaxHz = 240;
    public const int MinTargetHz = 10;
    public const int MaxTargetHz = 240;
    public const double DefaultKeepaliveMs = 250.0;

    private int targetHz = AutoTargetHz;
    private long lastSampleUs;
    private long lastPublishUs;
    private Frame? lastPublished;
    private long dedupSkipped;
    private long backpressureSkipped;

    public int TargetHz
    {
        get => Volatile.Read(ref targetHz);
        set => Volatile.Write(ref targetHz, value == AutoTargetHz ? AutoTargetHz : Math.Clamp(value, MinTargetHz, MaxTargetHz));
    }

    public double KeepaliveMs { get; set; } = DefaultKeepaliveMs;
    public long DedupSkipped => Volatile.Read(ref dedupSkipped);
    public long BackpressureSkipped => Volatile.Read(ref backpressureSkipped);

    public double EffectiveMinIntervalMs
    {
        get
        {
            var hz = TargetHz;
            var capHz = hz == AutoTargetHz ? DefaultAutoMaxHz : Math.Clamp(hz, MinTargetHz, MaxTargetHz);
            // 85% phase tolerance avoids skipping alternating frames when frame delta jitters
            // (e.g. Auto 240Hz -> ~3.54 ms captures 60/90/120/144/240Hz without 144->72Hz halving).
            return (1000.0 / capHz) * 0.85;
        }
    }

    public void Reset()
    {
        lastSampleUs = 0;
        lastPublishUs = 0;
        lastPublished = null;
    }

    /// <summary>
    /// Decides whether the framework tick should read and consider publishing game state now.
    /// Applies target rate pacing plus dynamic backpressure when transport or UE consumer lags.
    /// </summary>
    public bool ShouldSample(
        long nowUs,
        in ChannelSample transport,
        bool forceImmediate,
        long ueAppliedSeq = -1,
        long ueTickMeanUs = -1)
    {
        if (forceImmediate || lastSampleUs == 0)
            return true;

        var elapsedMs = (nowUs - lastSampleUs) / 1000.0;
        if (elapsedMs < 0)
            return true;

        var minIntervalMs = EffectiveMinIntervalMs;

        // 1) Transport write backpressure: if a TCP write is stalled in-flight or a newer frame is already
        //    queued in the capacity-1 DropOldest channel, pace down to avoid burning CPU or filling TCP buffers.
        if (transport.InFlight > 0)
        {
            var inFlightMs = Math.Max(0.0, (nowUs - transport.InFlight) / 1000.0);
            if (inFlightMs > 8.0)
                minIntervalMs = Math.Max(minIntervalMs, Math.Clamp(inFlightMs, minIntervalMs, 100.0));
        }

        if (transport.Depth > 0)
        {
            // Keep bounded-1 DropOldest slot fresh without stalling high-refresh capture on a 1-frame overlap.
            var depthPaceMs = transport.InFlight > 0 && (nowUs - transport.InFlight) > 8_000 ? 16.0 : 8.0;
            minIntervalMs = Math.Max(minIntervalMs, depthPaceMs);
        }

        // 2) Consumer lag backpressure (Item 274): if UE's applied sequence trails sent sequence
        //    (e.g., 12 FPS UE receiving from 144 FPS FF14), pace capture to UE's tick cadence so TCP
        //    kernel buffers never accumulate a multi-frame camera backlog.
        //    When UE is healthy (>30 FPS), tolerate transient 1-2 frame jitter without slamming a 33ms floor.
        if (ueAppliedSeq > 0 && transport.Sequence > ueAppliedSeq)
        {
            var lagFrames = transport.Sequence - ueAppliedSeq;
            var ueIsFast = ueTickMeanUs > 0 && ueTickMeanUs < 33_000;
            if (ueIsFast)
            {
                if (lagFrames >= 4)
                {
                    var holdMs = Math.Clamp(ueTickMeanUs / 1000.0 * 1.0, minIntervalMs, 60.0);
                    if (elapsedMs < holdMs)
                    {
                        Interlocked.Increment(ref backpressureSkipped);
                        return false;
                    }
                }
                else if (lagFrames >= 3)
                {
                    var paceMs = Math.Clamp(ueTickMeanUs / 1000.0 * 0.85, minIntervalMs, 50.0);
                    minIntervalMs = Math.Max(minIntervalMs, paceMs);
                }
            }
            else if (lagFrames >= 3)
            {
                // Hard backpressure ceiling (safety floor 150ms prevents deadlock if UE metrics stall).
                var holdMs = ueTickMeanUs > 0 ? Math.Clamp(ueTickMeanUs / 1000.0 * 1.1, 33.0, 150.0) : 100.0;
                if (elapsedMs < holdMs)
                {
                    Interlocked.Increment(ref backpressureSkipped);
                    return false;
                }
            }
            else if (lagFrames >= 2)
            {
                var paceMs = ueTickMeanUs > 0 ? Math.Clamp(ueTickMeanUs / 1000.0 * 0.9, minIntervalMs, 100.0) : Math.Max(minIntervalMs, 33.0);
                minIntervalMs = Math.Max(minIntervalMs, paceMs);
            }
        }
        else if (ueTickMeanUs >= 40_000)
        {
            // UE is steadily below 25 FPS (e.g. 12 FPS = 83ms tick); avoid sending >2x UE tick rate.
            var softPaceMs = Math.Clamp((ueTickMeanUs / 1000.0) * 0.5, minIntervalMs, 50.0);
            minIntervalMs = Math.Max(minIntervalMs, softPaceMs);
        }

        if (elapsedMs < minIntervalMs)
        {
            if (minIntervalMs > EffectiveMinIntervalMs + 0.01)
                Interlocked.Increment(ref backpressureSkipped);
            return false;
        }

        return true;
    }

    public void RecordSampled(long nowUs) => lastSampleUs = nowUs;

    /// <summary>
    /// Deduplicates identical frames while enforcing a periodic keepalive so UE's heartbeat stays green.
    /// </summary>
    public bool ShouldPublish(Frame candidate, long nowUs, bool forceImmediate)
    {
        if (forceImmediate || lastPublished is null || lastPublishUs == 0)
        {
            lastPublished = candidate;
            lastPublishUs = nowUs;
            return true;
        }

        if (HasMeaningfulChange(lastPublished, candidate) ||
            (nowUs - lastPublishUs) >= KeepaliveMs * 1000.0)
        {
            lastPublished = candidate;
            lastPublishUs = nowUs;
            return true;
        }

        Interlocked.Increment(ref dedupSkipped);
        return false;
    }

    internal static bool HasMeaningfulChange(Frame a, Frame b)
    {
        if (a.territoryId != b.territoryId ||
            a.sceneEpoch != b.sceneEpoch ||
            a.weatherId != b.weatherId ||
            !string.Equals(a.skyStatus, b.skyStatus, StringComparison.Ordinal) ||
            !string.Equals(a.layoutResource, b.layoutResource, StringComparison.Ordinal) ||
            !string.Equals(a.keyLightSource, b.keyLightSource, StringComparison.Ordinal))
            return true;

        if (!FloatNear(a.verticalFovDeg, b.verticalFovDeg, 1e-3f) ||
            !FloatNear(a.aspect, b.aspect, 1e-4f) ||
            !NullableFloatNear(a.daySeconds, b.daySeconds, 0.05f) ||
            !NullableFloatNear(a.rain, b.rain, 1e-3f) ||
            !NullableFloatNear(a.environmentTransitionProgress, b.environmentTransitionProgress, 1e-3f))
            return true;

        if (!FloatArrayNear(a.position, b.position, 1e-4f) ||
            !FloatArrayNear(a.lookAt, b.lookAt, 1e-4f) ||
            !FloatArrayNear(a.keyLightDirection, b.keyLightDirection, 4e-3f))
            return true;

        if (!SameProbe(a.envProbe, b.envProbe))
            return true;

        if (!SameProbes(a.envProbes, b.envProbes))
            return true;

        if (!SameWeather(a.weather, b.weather))
            return true;

        if (!SameSky(a.sky, b.sky))
            return true;

        if (!SameActors(a.actors, b.actors))
            return true;

        return false;
    }

    private static bool FloatNear(float x, float y, float eps) => MathF.Abs(x - y) <= eps;

    private static bool NullableFloatNear(float? x, float? y, float eps)
    {
        if (x.HasValue != y.HasValue) return false;
        return !x.HasValue || MathF.Abs(x.Value - y!.Value) <= eps;
    }

    private static bool FloatArrayNear(float[]? a, float[]? b, float eps)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (MathF.Abs(a[i] - b[i]) > eps) return false;
        return true;
    }

    private static bool SameProbe(EnvProbe? a, EnvProbe? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        return a.spaceId == b.spaceId && a.boundId == b.boundId &&
               string.Equals(a.status, b.status, StringComparison.Ordinal);
    }

    private static bool SameProbes(EnvProbeEntry[]? a, EnvProbeEntry[]? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            var x = a[i];
            var y = b[i];
            if (x.spaceId != y.spaceId || x.boundId != y.boundId ||
                x.isCurrent != y.isCurrent || x.inEnvScene != y.inEnvScene ||
                MathF.Abs(x.distanceMeters - y.distanceMeters) > 0.5f)
                return false;
        }
        return true;
    }

    private static bool SameWeather(WeatherState? a, WeatherState? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (a.weatherId != b.weatherId ||
            a.prevWeatherId != b.prevWeatherId ||
            a.nextWeatherId != b.nextWeatherId ||
            a.weatherOverride != b.weatherOverride ||
            a.isCoveredFromRain != b.isCoveredFromRain ||
            !string.Equals(a.status, b.status, StringComparison.Ordinal))
            return false;
        if (!NullableFloatNear(a.transitionProgress, b.transitionProgress, 1e-3f) ||
            !NullableFloatNear(a.rain, b.rain, 1e-3f) ||
            !NullableFloatNear(a.precipIntensity, b.precipIntensity, 1e-3f) ||
            !NullableFloatNear(a.wetness, b.wetness, 1e-3f) ||
            !NullableFloatNear(a.swimmingWetness, b.swimmingWetness, 1e-3f))
            return false;
        return SameWind(a.wind, b.wind);
    }

    private static bool SameWind(WindState? a, WindState? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        return FloatNear(a.speed, b.speed, 1e-2f) &&
               FloatNear(a.primarySpeed, b.primarySpeed, 1e-2f) &&
               FloatNear(a.primaryAngleRad, b.primaryAngleRad, 1e-3f) &&
               FloatNear(a.primaryPitchRad, b.primaryPitchRad, 1e-3f) &&
               NullableFloatNear(a.secondarySpeed, b.secondarySpeed, 1e-2f) &&
               FloatArrayNear(a.direction, b.direction, 1e-3f);
    }

    private static bool SameSky(LiveSky.Sample? a, LiveSky.Sample? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        return a.primary.id == b.primary.id &&
               FloatNear(a.primary.weight, b.primary.weight, 1e-3f) &&
               a.secondary?.id == b.secondary?.id &&
               NullableFloatNear(a.secondary?.weight, b.secondary?.weight, 1e-3f) &&
               FloatNear(a.phase, b.phase, 1e-3f) &&
               FloatNear(a.horizon, b.horizon, 1e-3f) &&
               FloatArrayNear(a.axis, b.axis, 1e-4f);
    }

    private static bool SameActors(Actor[]? a, Actor[]? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            var x = a[i];
            var y = b[i];
            if (x.id != y.id || x.body != y.body ||
                !FloatNear(x.yaw, y.yaw, 1e-4f) ||
                !FloatNear(x.drawScale, y.drawScale, 1e-4f) ||
                !string.Equals(x.head, y.head, StringComparison.Ordinal) ||
                !string.Equals(x.appearance, y.appearance, StringComparison.Ordinal) ||
                !FloatArrayNear(x.position, y.position, 1e-4f) ||
                !FloatArrayNear(x.drawRotation, y.drawRotation, 1e-4f))
                return false;
            if (!ReferenceEquals(x.pose, y.pose))
            {
                if (x.pose is null || y.pose is null || !x.pose.AsSpan().SequenceEqual(y.pose))
                    return false;
            }
        }
        return true;
    }
}
