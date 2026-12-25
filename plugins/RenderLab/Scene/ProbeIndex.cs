using System.Numerics;

namespace RenderLab.Scene;

// Built once per layout scan. Graphics object addresses are identity tokens only,
// never dereferenced or copied into the serializable snapshot.
internal sealed class ProbeIndex
{
    internal const int MaxActiveSpaces = 256;
    internal const int MaxNearbyProbes = 16;
    internal const float NearbyRadiusMeters = 80f;
    internal const float DistanceQuantizeHysteresisMeters = 0.25f;

    internal static readonly EnvProbe Unavailable = new("unavailable", 0, 0, [], []);

    private readonly record struct SpaceRecord(
        nint Graphics,
        uint SpaceId,
        uint BoundId,
        Vector3 Position,
        bool HasPosition,
        float[]? PositionArray,
        float[]? ScaleArray,
        nint LocationGraphics);

    private readonly record struct Candidate(
        int RecordIndex,
        bool IsCurrent,
        bool InEnvScene,
        float DistanceMeters);

    private readonly Dictionary<nint, uint[]> byGraphics = [];
    private readonly SortedDictionary<uint, uint[]> byId = [];
    private readonly List<SpaceRecord> spaces = [];
    private readonly Dictionary<uint, nint> locationGraphicsById = [];
    private readonly List<Candidate> scratch = new(MaxNearbyProbes + 1);
    private bool invalid;
    private uint[][]? active;
    private int[] weatherIds = [];
    private EnvProbeEntry[]? cachedNearby;

    internal void Add(nint graphics, uint space, uint bound) =>
        Add(graphics, space, bound, new(float.NaN, float.NaN, float.NaN), new(float.NaN, float.NaN, float.NaN), 0);

    internal void Add(nint graphics, uint space, uint bound, Vector3 position, Vector3 scale, nint locationGraphics = 0)
    {
        if (invalid) return;
        uint[] pair = [space, bound];
        // Never present a truncated or ambiguous set as a unique match.
        if (space == 0 || byId.Count >= MaxActiveSpaces || !byId.TryAdd(space, pair) ||
            (graphics != 0 && !byGraphics.TryAdd(graphics, pair)))
        {
            invalid = true;
            cachedNearby = null;
            return;
        }

        bool hasPos = float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z);
        bool hasScale = float.IsFinite(scale.X) && float.IsFinite(scale.Y) && float.IsFinite(scale.Z) &&
                        scale.X > 0f && scale.Y > 0f && scale.Z > 0f;
        spaces.Add(new(
            graphics,
            space,
            bound,
            hasPos ? position : default,
            hasPos,
            hasPos ? [position.X, position.Y, position.Z] : null,
            hasScale ? [scale.X, scale.Y, scale.Z] : null,
            locationGraphics));
        cachedNearby = null;
    }

    internal void AddLocation(nint locationGraphics, uint locationId)
    {
        if (invalid || locationGraphics == 0 || locationId == 0) return;
        locationGraphicsById[locationId] = locationGraphics;
        cachedNearby = null;
    }

    internal EnvProbe Select(nint current, ReadOnlySpan<byte> weather)
    {
        if (invalid || weather.Length is not (0 or 32)) return Unavailable;
        active ??= byId.Values.ToArray();
        var changed = weather.Length != weatherIds.Length;
        for (var i = 0; !changed && i < weather.Length; i++) changed = weather[i] != weatherIds[i];
        if (changed)
        {
            weatherIds = new int[weather.Length];
            for (var i = 0; i < weather.Length; i++) weatherIds[i] = weather[i];
        }
        if (current == 0) return new("none", 0, 0, weatherIds, active);
        return byGraphics.TryGetValue(current, out var pair)
            ? new("current", pair[0], pair[1], weatherIds, active)
            : new("unresolved", 0, 0, weatherIds, active);
    }

    // Ranks nearby active bound EnvSpace volumes for multi-EnvLocation Top-3 blending.
    // Reuses the cached array when membership, ordering, flags, and distances stay within hysteresis.
    internal EnvProbeEntry[]? SelectNearby(nint currentSpace, Vector3 cameraEye, ReadOnlySpan<nint> envSceneLocations)
    {
        if (invalid || spaces.Count == 0 ||
            !float.IsFinite(cameraEye.X) || !float.IsFinite(cameraEye.Y) || !float.IsFinite(cameraEye.Z))
            return null;

        scratch.Clear();
        const float maxDistSq = NearbyRadiusMeters * NearbyRadiusMeters;

        for (int i = 0; i < spaces.Count; i++)
        {
            var rec = spaces[i];
            if (rec.BoundId == 0) continue;

            bool isCurrent = currentSpace != 0 && rec.Graphics == currentSpace;
            float dist;
            if (rec.HasPosition)
            {
                float distSq = Vector3.DistanceSquared(cameraEye, rec.Position);
                if (!float.IsFinite(distSq)) continue;
                if (!isCurrent && distSq > maxDistSq) continue;
                dist = MathF.Sqrt(distSq);
            }
            else
            {
                if (!isCurrent) continue;
                dist = 0f;
            }

            bool inEnvScene = IsLocationActive(rec, envSceneLocations);
            var candidate = new Candidate(i, isCurrent, inEnvScene, dist);
            InsertSorted(candidate);
        }

        if (scratch.Count == 0)
        {
            cachedNearby = null;
            return null;
        }

        if (cachedNearby is { } existing && MatchesCached(existing))
            return existing;

        var result = new EnvProbeEntry[scratch.Count];
        for (int i = 0; i < scratch.Count; i++)
        {
            var c = scratch[i];
            var rec = spaces[c.RecordIndex];
            result[i] = new EnvProbeEntry(
                rec.SpaceId,
                rec.BoundId,
                c.IsCurrent,
                c.InEnvScene,
                MathF.Round(c.DistanceMeters * 100f) * 0.01f,
                rec.PositionArray,
                rec.ScaleArray);
        }

        cachedNearby = result;
        return result;
    }

    private bool IsLocationActive(in SpaceRecord rec, ReadOnlySpan<nint> envSceneLocations)
    {
        if (envSceneLocations.IsEmpty) return false;
        nint locPtr = rec.LocationGraphics;
        if (locPtr == 0) locationGraphicsById.TryGetValue(rec.BoundId, out locPtr);
        if (locPtr == 0) return false;
        for (int i = 0; i < envSceneLocations.Length; i++)
            if (envSceneLocations[i] == locPtr) return true;
        return false;
    }

    private void InsertSorted(in Candidate candidate)
    {
        int pos = scratch.Count;
        while (pos > 0 && CompareCandidate(candidate, scratch[pos - 1]) < 0)
            pos--;
        if (pos >= MaxNearbyProbes) return;
        scratch.Insert(pos, candidate);
        if (scratch.Count > MaxNearbyProbes)
            scratch.RemoveAt(MaxNearbyProbes);
    }

    private int CompareCandidate(in Candidate a, in Candidate b)
    {
        if (a.IsCurrent != b.IsCurrent) return a.IsCurrent ? -1 : 1;
        if (a.InEnvScene != b.InEnvScene) return a.InEnvScene ? -1 : 1;
        int distCmp = a.DistanceMeters.CompareTo(b.DistanceMeters);
        if (distCmp != 0) return distCmp;
        return spaces[a.RecordIndex].SpaceId.CompareTo(spaces[b.RecordIndex].SpaceId);
    }

    private bool MatchesCached(EnvProbeEntry[] existing)
    {
        if (existing.Length != scratch.Count) return false;
        for (int i = 0; i < existing.Length; i++)
        {
            var c = scratch[i];
            var rec = spaces[c.RecordIndex];
            var e = existing[i];
            if (e.spaceId != rec.SpaceId ||
                e.boundId != rec.BoundId ||
                e.isCurrent != c.IsCurrent ||
                e.inEnvScene != c.InEnvScene ||
                MathF.Abs(e.distanceMeters - c.DistanceMeters) > DistanceQuantizeHysteresisMeters)
                return false;
        }
        return true;
    }
}
