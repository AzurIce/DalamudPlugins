namespace RenderLab.Scene;

internal enum FallbackBoneSource : byte
{
    None = 0,
    LocalCompose = 1,
    ModelDirect = 2,
}

/// <summary>
/// Pure visibility, appearance-hash stability, and read-only pose fallback policies
/// separating FF14 logical state from 3D render-pass flags that stop updating under
/// <c>Render.Manager.Is3DRenderingDisabled</c>.
/// </summary>
internal static class SceneVisibilityPolicy
{
    public const byte DrawObjectLogicalVisibleBit = 0x01;
    public const byte DrawObjectRenderVisibleBit = 0x08;
    public const byte DrawObjectIsVisibleMask = DrawObjectLogicalVisibleBit | DrawObjectRenderVisibleBit; // 0x09

    /// <summary>Matches <c>FFXIVClientStructs.FFXIV.Client.Game.Object.VisibilityFlags.Model</c>.</summary>
    public const uint GameObjectRenderFlagModelHidden = 0x02;

    /// <summary>
    /// Evaluates whether a DrawObject should be considered visible.
    /// When <paramref name="skip3D"/> is false, preserves exact vanilla <c>DrawObject.IsVisible</c>
    /// semantics (<c>(drawFlags &amp; 0x09) == 0x09</c>).
    /// When <paramref name="skip3D"/> is true, does NOT depend on bit <c>0x08</c> (which is driven
    /// by FF14's 3D render pipeline) and instead relies on logical visibility.
    /// </summary>
    public static bool IsDrawObjectVisible(
        bool hasDrawObject,
        byte drawFlags,
        bool hasNativeObject,
        bool nativeReadyToDraw,
        uint nativeRenderFlags,
        bool isLocalPlayer,
        bool isAttachmentHidden,
        bool skip3D)
    {
        if (!hasDrawObject || isAttachmentHidden)
            return false;

        if (!skip3D)
            return (drawFlags & DrawObjectIsVisibleMask) == DrawObjectIsVisibleMask;

        if (hasNativeObject)
        {
            if ((nativeRenderFlags & GameObjectRenderFlagModelHidden) != 0)
                return false;

            if (isLocalPlayer)
                return true;

            return nativeReadyToDraw || (drawFlags & DrawObjectLogicalVisibleBit) != 0;
        }

        // Pure DrawObject attachments without a NativeObject (e.g. weapons):
        // hasDrawObject && !isAttachmentHidden is already satisfied; never drop on missing 0x08.
        return true;
    }

    /// <summary>
    /// Evaluates whether a <c>BgPartsLayoutInstance</c> should remain in the synced layout scene.
    /// Bit <c>0x01</c> is FF14's logical visibility bit (toggled by game logic / SharedGroup
    /// Timelines and unaffected by <c>Is3DRenderingDisabled</c> clearing bit <c>0x08</c>).
    /// Always requires <c>hasGraphicsObject &amp;&amp; isLayoutActive &amp;&amp; logicalVisible</c>
    /// so <c>skip3D=true</c> keeps all valid furniture (even with <c>0x08 == 0</c>) while
    /// immediately hiding closed/switched door panels whose logical bit <c>0x01</c> is cleared.
    /// </summary>
    public static bool IsBgPartVisible(
        bool hasGraphicsObject,
        bool isLayoutActive,
        byte graphicsFlags,
        bool skip3D)
    {
        _ = skip3D;
        if (!hasGraphicsObject || !isLayoutActive)
            return false;

        return (graphicsFlags & DrawObjectLogicalVisibleBit) != 0;
    }

    /// <summary>
    /// Evaluates whether an orphan scene-graph <c>BgObject</c> (without a layout instance wrapper)
    /// is logically visible. Always requires bit <c>0x01</c> to be set.
    /// </summary>
    public static bool IsOrphanBgObjectVisible(bool hasGraphicsObject, byte graphicsFlags) =>
        hasGraphicsObject && (graphicsFlags & DrawObjectLogicalVisibleBit) != 0;

    /// <summary>
    /// Selects a 100% read-only bone transform source when both <c>ModelInSync</c> and
    /// <c>LocalInSync</c> are 0 on an <c>hkaPose</c>. Never requires mutating Havok state.
    /// </summary>
    public static FallbackBoneSource SelectFallbackBoneSource(
        bool hasBoneFlags,
        uint boneFlags,
        bool hasLocalPose,
        bool localValid,
        bool hasModelPose,
        bool modelValid)
    {
        if (hasBoneFlags)
        {
            if ((boneFlags & 1u) == 0 && hasLocalPose && localValid)
                return FallbackBoneSource.LocalCompose;
            if ((boneFlags & 2u) == 0 && hasModelPose && modelValid)
                return FallbackBoneSource.ModelDirect;
        }

        if (hasLocalPose && localValid)
            return FallbackBoneSource.LocalCompose;
        if (hasModelPose && modelValid)
            return FallbackBoneSource.ModelDirect;

        return FallbackBoneSource.None;
    }

    /// <summary>
    /// Computes the appearance hash while preventing hash thrashing when dynamic pose extraction
    /// temporarily returns no bone names on the same <c>DrawObject</c> with unchanged appearance JSON.
    /// </summary>
    public static ulong ResolveStableAppearanceHash(
        bool hasPose,
        bool sameDrawPtr,
        bool hasCached,
        ulong cachedAppearanceHash,
        ulong cachedBoneTableHash,
        byte[]? cachedJsonUtf8,
        byte[]? newJsonUtf8,
        ReadOnlySpan<byte> packedBoneNames,
        ulong newBoneTableHash,
        out ulong resolvedBoneTableHash)
    {
        if (newJsonUtf8 == null)
        {
            if (!hasPose && hasCached && sameDrawPtr && cachedAppearanceHash != 0)
            {
                resolvedBoneTableHash = cachedBoneTableHash;
                return cachedAppearanceHash;
            }
            resolvedBoneTableHash = newBoneTableHash;
            return 0UL;
        }

        if (!hasPose &&
            packedBoneNames.IsEmpty &&
            hasCached &&
            sameDrawPtr &&
            cachedAppearanceHash != 0 &&
            cachedJsonUtf8 != null &&
            cachedJsonUtf8.AsSpan().SequenceEqual(newJsonUtf8))
        {
            resolvedBoneTableHash = cachedBoneTableHash;
            return cachedAppearanceHash;
        }

        resolvedBoneTableHash = newBoneTableHash;
        return CrowdBinaryProtocol.ComputeAppearanceHash(newJsonUtf8, packedBoneNames);
    }

    /// <summary>
    /// Maps housing/event objects that carry a <c>CharacterBase</c> draw object (such as housing
    /// mannequins or skeletal interactive props) into the crowd skeletal pipeline.
    /// </summary>
    public static CrowdEntityKind ResolveFallbackCrowdKind(bool isHousingOrEventObj, bool isCharacterBaseDrawObject) =>
        isHousingOrEventObj && isCharacterBaseDrawObject ? CrowdEntityKind.EventNpc : CrowdEntityKind.Unknown;
}
