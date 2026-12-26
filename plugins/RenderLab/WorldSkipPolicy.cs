using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace RenderLab;

internal enum ViewBatchAction : byte
{
    Empty = 0,
    PassThrough = 1,
    SkipAndClear = 2,
}

/// <summary>
/// Pure, zero-dependency policy, AOB uniqueness scanner, RIP-relative resolver,
/// and native struct helpers for Option A surgical 3D world-rendering skip.
/// </summary>
internal static unsafe class WorldSkipPolicy
{
    // Native FF14 Render.Manager view IDs
    public const int ViewOffscreen8Slot = 0x19; // OffscreenRenderingManager 8-slot UI-3D (CharaView / Portraits / Try-On)
    public const int ViewMain = 0x1E;           // Main 3D world view
    public const int ViewPresentation = 0x1F;   // Presentation / UI view
    public const int ViewOffscreenUi = 0x55;    // Offscreen UI view

    // Native Render.Manager deferred queue & JobList offsets (verified on ffxiv_dx11.exe 2026.11.25.0000.0000)
    public const int RenderMgrDeferredFixedOffset = 0x88C0;
    public const int RenderMgrDeferredFixedCapacity = 0x1000;
    public const int RenderMgrDeferredCountOffset = 0x108C0;
    public const int RenderMgrDeferredVecBeginOffset = 0x108C8;
    public const int RenderMgrDeferredVecEndOffset = 0x108D0;
    public const int RenderMgrSyncObjOffset = 0x29138;
    public const int FrameworkJobSystemOffset = 0x1700;

    // ApricotRenderer & ApricotPool layout (verified on ffxiv_dx11.exe 2026.11.25.0000.0000):
    //   0x02000..0x46000: 2048 emitter descriptors (stride 0x88; layerId at +0x80 => pool + 0x2080 + idx*0x88)
    //   0x46000..0x7A000: 13 contiguous pass buckets (stride 0x4000, max 2048 * 8-byte {float sortKey, uint emitterIdx})
    //                     passes 0..11 drawn by 0x1403B9400, pass 12 (+0x76000) drawn by 0x1403B8C30
    //   0x7A000..0x7A030: 12 auxiliary per-layer counts (Layer 0 = +0x7A000, Layer 9 = +0x7A024)
    public const int ApricotRendererPoolOffset = 0x1498;
    public const int ApricotMaxEmitterSlots = 2048;
    public const int ApricotEmitterStride = 0x88;
    public const int ApricotEmitterLayerIdBaseOffset = 0x2080;
    public const int ApricotPassCount = 13;
    public const int ApricotPassItemsBaseOffset = 0x46000;
    public const int ApricotPassItemsStride = 0x4000;
    public const int ApricotMaxPassEntries = ApricotPassItemsStride / sizeof(ulong);
    public const int ApricotBucketLayer0Offset = 0x7A000; // View 0x1E, SubView 0x0C (Main world 3D VFX)
    public const int ApricotBucketLayer9Offset = 0x7A024; // View 0x1E, SubView 0x0E (Main post-tone VFX)

    // RenderTargetManager ClearFrameTargets & distortion offsets
    public const int RtmMainColorSourceOffset = 0x68;
    public const int RtmMainDepthSourceOffset = 0x70;
    public const int RtmClearedFlagOffset = 0x45C;
    public const int RtmScratchArrayOffset = 0x470;
    public const int RtmScratchArrayBytes = 0x100;
    public const int RtmActiveBackBufferOffset = 0x570;
    public const int RtmActiveDepthOffset = 0x578;

    // Apricot distortion source descriptor offset
    public const int ApricotDistortionSrcTexOffset = 0x10;

    // RenderContext offsets
    public const int RenderCtxSortKeyOffset = 0x08;
    public const int RenderCtxSubViewByteOffset = 0x0B;
    public const int RenderCtxViewIdOffset = 0x0C;
    public const int RenderCtxLockSubViewOffset = 0x2F70;
    public const uint ClearCmdBytes = 0x38;

    // CullingManager batch offsets
    public const int CullingBatchCountOffset = 0x28;
    public const int CullingBatchViewsOffset = 0x2C;
    public const int CullingBatchMaskOffset = 0x4C;
    public const int CullingMaxBatchViews = 4;

    // Native JobList offsets (identical layout across all Render.Manager & LightManager job queues)
    public const int JobListEntriesPtrOffset = 0x08;
    public const int JobListEntryCountOffset = 0x10;
    public const int JobListActiveCtxOffset = 0x20;
    public const int JobListActiveFnOffset = 0x28;
    public const int JobListCountersOffset = 0x30;
    public const int JobListCounterSlots = 16;
    public const int JobListTotalCountOffset = 0xB0;
    public const int JobEntryStride = 0x28;
    public const int JobEntryStatusOffset = 0x10;
    public const int JobEntryOutPtrOffset = 0x20;

    public static bool IsPreservedView(int viewId) =>
        viewId is ViewOffscreen8Slot or ViewOffscreenUi or ViewMain;

    /// <summary>
    /// Apricot 12-layer view table at 0x142160778:
    ///   Layer 0     -> View 0x1E (SubView 0x0C): Main 3D world VFX (DROP)
    ///   Layers 1..8 -> View 0x19 (SubView 0..7): UI-3D 8-slot Offscreen (KEEP)
    ///   Layer 9     -> View 0x1E (SubView 0x0E): Main Post-Tone / BackBuffer VFX (DROP)
    ///   Layer 10    -> View 0x55 (SubView 0x0C): Offscreen UI VFX (KEEP)
    ///   Layer 11    -> View 0x00 (SubView 0x800000): Shadow/World (DROP)
    /// </summary>
    public static bool IsPreservedApricotLayer(int layerId) =>
        layerId is (>= 1 and <= 8) or 10;

    /// <summary>
    /// Compacts all 13 Apricot pass buckets (0..11 + pass 12) in-place right between Worker 1
    /// (collection) and Worker 2 (draw) inside Apricot_SortAndPreparePasses (0x1403B98D0),
    /// removing every world-view particle entry while preserving all UI-3D entries (Layers 1..8, 10).
    /// Returns the total number of world particle entries filtered out.
    /// </summary>
    public static int FilterWorldParticlePasses(byte* pool, uint* passCounts)
    {
        if (pool == null || passCounts == null)
            return 0;

        int filtered = 0;
        for (int pass = 0; pass < ApricotPassCount; pass++)
        {
            uint count = passCounts[pass];
            if (count == 0)
                continue;
            if (count > ApricotMaxPassEntries)
                count = ApricotMaxPassEntries;

            ulong* items = (ulong*)(pool + ApricotPassItemsBaseOffset + pass * ApricotPassItemsStride);
            uint writeIdx = 0;
            for (uint i = 0; i < count; i++)
            {
                ulong entry = items[i];
                uint emitterIdx = (uint)(entry >> 32);
                bool keep = false;
                if (emitterIdx < ApricotMaxEmitterSlots)
                {
                    int layerId = *(int*)(pool + ApricotEmitterLayerIdBaseOffset + emitterIdx * ApricotEmitterStride);
                    keep = IsPreservedApricotLayer(layerId);
                }

                if (keep)
                {
                    if (writeIdx != i)
                        items[writeIdx] = entry;
                    writeIdx++;
                }
                else
                {
                    filtered++;
                }
            }

            passCounts[pass] = writeIdx;
        }

        // Also clear auxiliary Layer 0 / Layer 9 counters populated by Worker 1 so Worker 2 skips
        // Layer 0 distortion checks cleanly.
        *(uint*)(pool + ApricotBucketLayer0Offset) = 0;
        *(uint*)(pool + ApricotBucketLayer9Offset) = 0;
        return filtered;
    }

    /// <summary>
    /// Classifies a CullingManager view batch when surgical 3D skip is active.
    /// Shadow/environment/reflection batches (Views 0x00..0x18, 0x1A..0x1D) are skipped and cleared;
    /// any batch containing UI-3D (0x19 / 0x55) or Main (0x1E, which runs CullingManager then is
    /// intercepted inside RenderView) passes through.
    /// </summary>
    public static ViewBatchAction ClassifyViewBatch(ReadOnlySpan<int> viewIds)
    {
        if (viewIds.IsEmpty)
            return ViewBatchAction.Empty;

        for (int i = 0; i < viewIds.Length; i++)
        {
            if (IsPreservedView(viewIds[i]))
                return ViewBatchAction.PassThrough;
        }

        return ViewBatchAction.SkipAndClear;
    }

    public static bool ShouldInterceptRenderView(bool skipActive, int viewId) =>
        skipActive && viewId == ViewMain;

    public static bool ShouldSkipTargetLineRender(bool skipActive) => skipActive;

    public static bool ShouldSkipZoneLines(bool skipActive) => skipActive;

    /// <summary>
    /// Apricot_CopyDistortion (0x1403874D0) is only ever called from Apricot_RenderLayerWorker for
    /// Layer 0 (Main 3D world view 0x1E), with mode=1 (copy into RenderTargetManager+0x470[SubView])
    /// or mode=0 (copy into MainColor). Both modes target Main 3D RTs and must be skipped when
    /// surgical 3D world skip is active; mode=1 also crashes ProcessCommands (C0000005 @ +0x5C)
    /// if RTM+0x470[SubView] is null because RenderView(0x1E) was skipped.
    /// </summary>
    public static bool ShouldSkipDistortionCopy(bool skipActive, int mode) =>
        skipActive && mode is 0 or 1;

    /// <summary>
    /// Defensive null-target check for Apricot_CopyDistortion even when surgical skip is inactive
    /// (e.g., mid-frame toggle-off or uninitialized frame), preventing Command Type 0x0C with a
    /// null src/dst texture from crashing ImmediateContext::ProcessCommands.
    /// </summary>
    public static bool HasValidDistortionTargets(int mode, nint srcTexture, nint mainColorTexture, nint scratchSlotTexture) =>
        mode switch
        {
            0 => srcTexture != 0 && mainColorTexture != 0,
            1 => srcTexture != 0 && scratchSlotTexture != 0,
            _ => true,
        };

    public static bool ShouldSkipFrameTargetClears(bool skipActive) => skipActive;

    /// <summary>
    /// Parses an IDA-style hex signature with ?? or ? wildcards into byte + mask arrays.
    /// Returns false on empty or malformed patterns, or if the first byte is wildcarded.
    /// </summary>
    public static bool TryParseSignature(string signature, out byte[] bytes, out byte[] mask)
    {
        bytes = [];
        mask = [];
        if (string.IsNullOrWhiteSpace(signature))
            return false;

        var tokens = signature.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
            return false;

        var b = new byte[tokens.Length];
        var m = new byte[tokens.Length];
        for (int i = 0; i < tokens.Length; i++)
        {
            var tok = tokens[i];
            if (tok is "?" or "??")
            {
                if (i == 0) return false;
                b[i] = 0;
                m[i] = 0;
            }
            else if (tok.Length == 2 && byte.TryParse(tok, System.Globalization.NumberStyles.HexNumber, null, out var parsed))
            {
                b[i] = parsed;
                m[i] = 0xFF;
            }
            else
            {
                return false;
            }
        }

        bytes = b;
        mask = m;
        return true;
    }

    /// <summary>
    /// Scans <paramref name="haystack"/> for <paramref name="signature"/> and succeeds ONLY if
    /// there is exactly 1 match (rejects both 0 matches and ambiguous >1 matches).
    /// </summary>
    public static bool TryFindUniquePattern(
        ReadOnlySpan<byte> haystack,
        string signature,
        out int matchOffset,
        out int matchCount)
    {
        matchOffset = -1;
        matchCount = 0;

        if (!TryParseSignature(signature, out var pat, out var mask))
            return false;

        int patLen = pat.Length;
        if (haystack.Length < patLen)
            return false;

        byte first = pat[0];
        int searchLimit = haystack.Length - patLen;
        int pos = 0;

        while (pos <= searchLimit)
        {
            int rel = haystack.Slice(pos, searchLimit - pos + 1).IndexOf(first);
            if (rel < 0)
                break;

            int candidate = pos + rel;
            bool ok = true;
            for (int j = 1; j < patLen; j++)
            {
                if (mask[j] != 0 && haystack[candidate + j] != pat[j])
                {
                    ok = false;
                    break;
                }
            }

            if (ok)
            {
                matchCount++;
                if (matchCount == 1)
                    matchOffset = candidate;
                else
                {
                    matchOffset = -1;
                    return false;
                }
            }

            pos = candidate + 1;
        }

        return matchCount == 1;
    }

    /// <summary>
    /// Finds a unique sub-pattern inside <paramref name="fnBytes"/> and resolves its x64 RIP-relative
    /// displacement into an absolute target address.
    /// </summary>
    public static bool TryResolveRipRelative(
        ReadOnlySpan<byte> fnBytes,
        nint fnBase,
        string subSignature,
        int dispOffsetInPattern,
        int instructionLength,
        nint moduleBase,
        int moduleSize,
        out nint targetAddress)
    {
        targetAddress = 0;
        if (dispOffsetInPattern < 0 || instructionLength < dispOffsetInPattern + 4)
            return false;

        if (!TryFindUniquePattern(fnBytes, subSignature, out int offset, out _))
            return false;

        if (offset + dispOffsetInPattern + 4 > fnBytes.Length)
            return false;

        int disp = BinaryPrimitives.ReadInt32LittleEndian(fnBytes.Slice(offset + dispOffsetInPattern, 4));
        long resolved = (long)fnBase + offset + instructionLength + disp;
        long modStart = (long)moduleBase;
        long modEnd = modStart + moduleSize;
        if (resolved < modStart || resolved + 8 > modEnd)
            return false;

        targetAddress = (nint)resolved;
        return true;
    }

    /// <summary>
    /// Resets a native Render.Manager / LightManager JobList structure when its worker jobs were not launched.
    /// Mirrors the non-worker epilogue cleanup in RenderManager::RenderView (0x1402BAF78..0x1402BB605).
    /// </summary>
    public static void ResetJobList(byte* jobList, uint resetStatus)
    {
        if (jobList == null)
            return;

        // Only reset cleanly when no async worker batch is in flight (+0x28 == 0).
        if (*(nint*)(jobList + JobListActiveFnOffset) != 0)
            return;

        uint entryCount = *(uint*)(jobList + JobListEntryCountOffset);
        byte* entries = *(byte**)(jobList + JobListEntriesPtrOffset);
        if (entries != null && entryCount > 0 && entryCount <= 4096)
        {
            for (uint i = 0; i < entryCount; i++)
            {
                byte* entry = entries + i * JobEntryStride;
                *(uint*)(entry + JobEntryStatusOffset) = resetStatus;
                *(nint*)(entry + JobEntryOutPtrOffset) = 0;
            }
        }

        for (int i = 0; i < JobListCounterSlots; i++)
        {
            uint* counter = *(uint**)(jobList + JobListCountersOffset + i * sizeof(nint));
            if (counter != null)
                *counter = 0;
        }

        *(uint*)(jobList + JobListTotalCountOffset) = 0;
    }

    /// <summary>
    /// Computes the SortKey value used by RenderManager::Render's BackBuffer clear (0x1402BA6DF..0x1402BA711):
    /// forces upper nibble to 0xC when subview lock byte (+0x2F70) is 0, then masks low 28 bits.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ComputeBackBufferClearSortKey(uint existingSortKey, byte subViewLocked)
    {
        uint sortKey = existingSortKey;
        if (subViewLocked == 0)
            sortKey = (sortKey & 0x0FFFFFFFu) | 0xC0000000u;
        return sortKey & 0xF0000000u;
    }

    /// <summary>
    /// Formats a native 0x38-byte ClearRenderTargetView render command (cmd type 4) matching
    /// RenderManager::Render 0x1402BA7C9..0x1402BA7EE byte-for-byte.
    /// </summary>
    public static void FormatClearCommand(byte* cmd, float r, float g, float b, float a)
    {
        if (cmd == null)
            return;

        *(uint*)(cmd + 0x00) = 4u;          // Command type: Clear
        *(uint*)(cmd + 0x04) = 1u;          // Clear color flag
        *(float*)(cmd + 0x08) = r;
        *(float*)(cmd + 0x0C) = g;
        *(float*)(cmd + 0x10) = b;
        *(float*)(cmd + 0x14) = a;
        *(float*)(cmd + 0x18) = 1.0f;       // Depth 0x3F800000
        *(ushort*)(cmd + 0x1C) = 0xFF00;    // Stencil / flags
        *(ulong*)(cmd + 0x20) = 0UL;
    }
}
