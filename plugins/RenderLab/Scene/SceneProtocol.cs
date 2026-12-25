using System.Numerics;
using System.Text.Json.Serialization;

namespace RenderLab.Scene;

internal sealed record Frame(int version, long seq, uint territoryId,
        float[]? position = null, float[]? lookAt = null, float verticalFovDeg = 0, float aspect = 0, Actor[]? actors = null,
        float? daySeconds = null, int? weatherId = null, float? rain = null, long sentUnixMs = 0, long sceneEpoch = 0,
        float[]? keyLightDirection = null, string? keyLightSource = null,
        LiveSky.Sample? sky = null, string? layoutResource = null, long captureUs = 0,
        string? skyStatus = null, string? skyClient = null, float? environmentTransitionProgress = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        EnvProbe? envProbe = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        EnvProbeEntry[]? envProbes = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        WeatherState? weather = null)
{
    internal bool CanReuse(uint territory, long epoch, long connection, long capturedConnection, long nowUs) =>
        territory != 0 && territoryId == territory && sceneEpoch == epoch && connection == capturedConnection &&
        nowUs - captureUs is >= 0 and < 200_000;
}

internal sealed record Actor(int id, float[] position, float yaw, int body, string? head, byte[]? pose,string? appearance,float drawScale,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        float[]? drawRotation,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? poseFormat);

internal sealed record PierItem(int id, string? key, float[] matrix, bool water, float? lumens = null, float[]? rgb = null,
        float? rangeMeters = null, float? spotDegrees = null, float? nativeLightAlpha = null,
        float? renderLightIntensity = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        int? stainId = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        float[]? tintRgb = null);

/// <summary>Compact transform-only entry for UE's zero-log <c>pierAnim</c> channel.</summary>
internal sealed record PierAnimItem(int id, float[] matrix);

// Line lights have their own key space. An older receiver would treat an ordinary
// PierItem without a spot angle as a point source.
internal sealed record LineLight(int id, float[] position, float[] axis, float lengthMeters,
    float[] rgb, float renderLightIntensity, float rangeMeters)
{
    internal const int Limit = 128;

    internal static LineLight? Create(int id, Vector3 center, Quaternion rotation, float scaleX,
        Vector3 color, float intensity, float range)
    {
        var length = MathF.Abs(scaleX);
        if (id <= 0 || !(length is > 0 and <= 10000) || !(range is > 0 and <= 10000) ||
            !(intensity is > 0 and <= 100000) || !(rotation.Length() is >= .99f and <= 1.01f) ||
            !(MathF.Abs(center.X) <= 10000 && MathF.Abs(center.Y) <= 10000 && MathF.Abs(center.Z) <= 10000) ||
            !float.IsFinite(color.X) || !float.IsFinite(color.Y) || !float.IsFinite(color.Z) ||
            color.X < 0 || color.Y < 0 || color.Z < 0 || color == Vector3.Zero)
            return null;

        var direction = Vector3.Transform(Vector3.UnitX, Quaternion.Normalize(rotation));
        return new(id, [center.X, center.Y, center.Z], [direction.X, direction.Y, direction.Z],
            length, [color.X, color.Y, color.Z], intensity, range);
    }

    internal bool SameSample(LineLight other) =>
        id == other.id && lengthMeters == other.lengthMeters && rangeMeters == other.rangeMeters &&
        renderLightIntensity == other.renderLightIntensity && position.AsSpan().SequenceEqual(other.position) &&
        axis.AsSpan().SequenceEqual(other.axis) && rgb.AsSpan().SequenceEqual(other.rgb);
}

internal sealed record VfxLayoutItem(
    int id,
    string path,
    float[] position,
    float[] rotation,
    float[] scale,
    float[] color,
    bool visible,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    float? fadeNearStart = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    float? fadeNearEnd = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    float? fadeFarStart = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    float? fadeFarEnd = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    float? softParticleFadeRange = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? triggerIndex = null)
{
    internal const int Limit = 512;

    internal static VfxLayoutItem? Create(
        int id,
        string? path,
        Vector3 position,
        Quaternion rotation,
        Vector3 scale,
        Vector4 color,
        bool visible,
        float fadeNearStart = 0f,
        float fadeNearEnd = 0f,
        float fadeFarStart = 0f,
        float fadeFarEnd = 0f,
        float softParticleFadeRange = 0f,
        int triggerIndex = 0)
    {
        if (id <= 0 || string.IsNullOrEmpty(path) || path.Length > VfxStreamProtocol.MaxPathLengthBytes ||
            !path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase))
            return null;
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z) ||
            MathF.Abs(position.X) > 20000f || MathF.Abs(position.Y) > 20000f || MathF.Abs(position.Z) > 20000f)
            return null;
        float qLen = rotation.Length();
        if (!float.IsFinite(qLen) || qLen is < 0.98f or > 1.02f)
            return null;
        if (!float.IsFinite(scale.X) || !float.IsFinite(scale.Y) || !float.IsFinite(scale.Z) ||
            scale.X is <= 0f or > 1000f || scale.Y is <= 0f or > 1000f || scale.Z is <= 0f or > 1000f)
            return null;
        if (!float.IsFinite(color.X) || !float.IsFinite(color.Y) || !float.IsFinite(color.Z) || !float.IsFinite(color.W) ||
            color.X < 0f || color.Y < 0f || color.Z < 0f || color.W < 0f ||
            color.X > 100f || color.Y > 100f || color.Z > 100f || color.W > 10f)
            return null;

        var normRot = Quaternion.Normalize(rotation);
        static float? OptRange(float v) => float.IsFinite(v) && v is > 0f and <= 20000f ? v : null;

        return new VfxLayoutItem(
            id,
            path,
            [position.X, position.Y, position.Z],
            [normRot.X, normRot.Y, normRot.Z, normRot.W],
            [scale.X, scale.Y, scale.Z],
            [color.X, color.Y, color.Z, color.W],
            visible,
            OptRange(fadeNearStart),
            OptRange(fadeNearEnd),
            OptRange(fadeFarStart),
            OptRange(fadeFarEnd),
            OptRange(softParticleFadeRange),
            triggerIndex != 0 ? triggerIndex : null);
    }

    internal bool SameSample(VfxLayoutItem other) =>
        id == other.id &&
        visible == other.visible &&
        triggerIndex == other.triggerIndex &&
        fadeNearStart == other.fadeNearStart &&
        fadeNearEnd == other.fadeNearEnd &&
        fadeFarStart == other.fadeFarStart &&
        fadeFarEnd == other.fadeFarEnd &&
        softParticleFadeRange == other.softParticleFadeRange &&
        string.Equals(path, other.path, StringComparison.Ordinal) &&
        StainColor.SameTint(position, other.position) &&
        StainColor.SameTint(rotation, other.rotation) &&
        StainColor.SameTint(scale, other.scale) &&
        StainColor.SameTint(color, other.color);
}

internal sealed record PierSnapshot(uint territoryId, long sceneEpoch, string? terrainRoot,
    PierItem[] instances, LineLight[] lineLights, VfxLayoutItem[]? vfxItems = null)
{
    internal VfxLayoutItem[] VfxList => vfxItems ?? [];

    internal bool SameLines(PierSnapshot other)
    {
        if (lineLights.Length != other.lineLights.Length) return false;
        for (int i = 0; i < lineLights.Length; i++)
            if (!lineLights[i].SameSample(other.lineLights[i])) return false;
        return true;
    }

    internal bool SameVfx(PierSnapshot other)
    {
        var a = VfxList;
        var b = other.VfxList;
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (!a[i].SameSample(b[i])) return false;
        return true;
    }
}

// Only IDs leave the framework thread. Use int[] because JSON encodes byte[] as base64.
internal sealed record EnvProbe(string status, uint spaceId, uint boundId, int[] weatherIds, uint[][] active);

// Nearby active EnvSpace -> EnvLocation entry ranked for multi-EnvLocation Top-3 blending.
internal sealed record EnvProbeEntry(
    uint spaceId,
    uint boundId,
    bool isCurrent,
    bool inEnvScene,
    float distanceMeters,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    float[]? position = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    float[]? scale = null);

// Real-time wind state from EnvState Track 6 (angle/pitch/speed and combined world vector).
internal sealed record WindState(
    float[] direction,
    float speed,
    float primaryAngleRad,
    float primaryPitchRad,
    float primarySpeed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    float? secondaryAngleRad = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    float? secondaryPitchRad = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    float? secondarySpeed = null);

// Real-time weather, transition, wetness, and wind state.
internal sealed record WeatherState(
    string status,
    int weatherId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? prevWeatherId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? nextWeatherId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? weatherOverride = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    float? transitionProgress = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    float? transitionTime = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    float? currentTransitionTime = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    float? fadeTimeLeft = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    float? fadeLength = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    float? rain = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    float? precipIntensity = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    float? wetness = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    float? swimmingWetness = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? isCoveredFromRain = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    WindState? wind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? client = null);

// Pure bgcolorchange / housing stain conversion matching BgObject.TrySetStainColor and SharedGroup.ReapplyStain.
internal static class StainColor
{
    internal const byte MaxObjectStainIndex = 200;
    internal const byte UnsetStainIndex = 0xFF;

    // Matches SharedGroupLayoutInstance::ReapplyStain (0x1406fd915):
    // uses ChosenStainIndex when nonzero, otherwise falls back to DefaultStainIndex.
    internal static int? ResolveEffectiveStainId(byte chosenStainIndex, byte defaultStainIndex)
    {
        byte effective = chosenStainIndex != 0 ? chosenStainIndex : defaultStainIndex;
        return effective is > 0 and <= MaxObjectStainIndex ? effective : null;
    }

    // Matches BgObject.TrySetStainColor: (sRGB / 255)^2 for RGB, A == 0 means undyed.
    internal static float[]? FromSrgbByte(byte r, byte g, byte b, byte a)
    {
        if (a == 0) return null;
        float sr = r / 255f;
        float sg = g / 255f;
        float sb = b / 255f;
        return [sr * sr, sg * sg, sb * sb];
    }

    // Unpacks Lumina Stain.Color (0x00RRGGBB) to linear RGB matching BgObjectStainBuffer.
    internal static float[] FromLuminaColor(uint color)
    {
        byte r = (byte)((color >> 16) & 0xFF);
        byte g = (byte)((color >> 8) & 0xFF);
        byte b = (byte)(color & 0xFF);
        return FromSrgbByte(r, g, b, 255)!;
    }

    // Reads BgObjectStainBuffer color when actively stained (SrgbByteColor.A > 0).
    // Prefers verified LinearFloatColor from native memory and falls back to squared sRGB bytes.
    internal static float[]? TryReadLinearTint(byte srgbR, byte srgbG, byte srgbB, byte srgbA,
        float linR, float linG, float linB, float linW)
    {
        if (srgbA == 0) return null;
        if (float.IsFinite(linR) && float.IsFinite(linG) && float.IsFinite(linB) && float.IsFinite(linW) &&
            linW > 0f && linR is >= 0f and <= 1.001f && linG is >= 0f and <= 1.001f && linB is >= 0f and <= 1.001f)
            return [Math.Clamp(linR, 0f, 1f), Math.Clamp(linG, 0f, 1f), Math.Clamp(linB, 0f, 1f)];
        return FromSrgbByte(srgbR, srgbG, srgbB, srgbA);
    }

    internal static bool SameTint(float[]? a, float[]? b, float eps = 1e-5f)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (MathF.Abs(a[i] - b[i]) > eps) return false;
        return true;
    }
}
