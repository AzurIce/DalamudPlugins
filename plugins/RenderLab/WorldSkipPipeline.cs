using System.Diagnostics;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using Framework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace RenderLab;

/// <summary>
/// Option A surgical 3D world-rendering skip pipeline.
/// Keeps <c>Render.Manager.Is3DRenderingDisabled</c> == false so RenderManager::Render's outer
/// lifecycle (Skeleton hkaPose sync, +0x38384 4-frame ring counter, View 0x1F Presentation,
/// TargetLineManager::Update, TargetRingVfxManager::Update, and UI-3D Offscreen views 0x19/0x55)
/// runs natively, while narrowly gating only expensive 3D world rasterization and emitting a single
/// BackBuffer Bind + Clear command for RenderLab's ClearRenderTargetView UE blit hook.
/// </summary>
internal sealed unsafe class WorldSkipPipeline : IDisposable
{
    // Wildcard AOB signatures (every signature must uniquely match 1 location in ffxiv_dx11.exe .text).
    internal const string SigRenderViewBatch =
        "88 54 24 10 53 56 41 55 41 57 48 83 EC 38 48 8B 35 ?? ?? ?? ?? 4C 8B F9 0F B6 DA 44 8B 6E 28";

    internal const string SigRenderView =
        "48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 41 54 41 55 41 56 41 57 48 83 EC 20 44 8B 0D ?? ?? ?? ?? 45 8B E0";

    internal const string SigTargetLineRender =
        "40 53 55 57 41 56 48 81 EC 18 01 00 00 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ??";

    internal const string SigApricotZoneLines =
        "4C 8B DC 55 49 8D AB ?? ?? ?? ?? 48 81 EC 60 03 00 00 41 0F 29 73 C8 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 85 ?? ?? ?? ?? 83 3D ?? ?? ?? ?? 00";

    internal const string SigApricotSortPasses =
        "44 89 44 24 18 48 89 54 24 10 48 89 4C 24 08 53 55 56 57 41 54 41 55 41 56 41 57 48 83 EC 48 48 8B FA 48 8B F1 E8 ?? ?? ?? ??";

    internal const string SigApricotCopyDistortion =
        "48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 48 89 7C 24 20 41 54 41 56 41 57 48 83 EC 30 8B 0D ?? ?? ?? ?? 49 8B E8 65 48 8B 04 25 58 00 00 00 8B DA 4C 8B 0D ?? ?? ?? ??";

    internal const string SigClearFrameTargets =
        "4C 8B DC 55 53 56 57 41 55 49 8D 6B A1 48 81 EC 90 00 00 00 41 0F 29 73 C8";

    internal const string SigGetThreadRenderContext =
        "40 53 48 83 EC 20 65 48 8B 04 25 58 00 00 00 8B 0D ?? ?? ?? ?? 48 8B 1C C8 B8 C4 03 02 00 80 3C 18 00 75 05 E8 ?? ?? ?? ?? B8 38 02 00 00 48 8B 04 18 48 83 C4 20 5B C3";

    internal const string SigSetRenderTargets =
        "48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 48 89 7C 24 20 41 56 48 83 EC 20 8B EA 4D 8B F1 BA 40 00 00 00";

    internal const string SigAllocCmd =
        "4C 8B D1 4C 8D 42 0F 48 8B 89 40 08 00 00 49 83 E0 F0 48 83 C1 07 41 B9 00 00 02 00";

    internal const string SigSubmitCmd =
        "48 63 41 0C 4C 8B DA 4C 8D 04 40 8B 41 08 42 83 44 C1 28 FF";

    internal const string SigJobSystemRun =
        "45 85 C9 0F 84 ?? ?? ?? ?? 4C 8B DC 49 89 73 20 57 48 81 EC 00 01 00 00 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 F0 00 00 00";

    internal const string SigJobSystemWait =
        "40 53 57 48 83 EC 58 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 44 24 40 48 8B 02 48 8B F9 48 8B CA 48 8B DA FF 50 20";

    internal const string SigSkeletonSync =
        "48 85 C9 0F 84 ?? ?? ?? ?? 56 48 83 EC 30 48 89 5C 24 48 48 8D 05 ?? ?? ?? ?? 48 89 6C 24 50 48 8B F1 48 89 7C 24 58 48 8D 2D";

    // Sub-patterns inside matched functions for RIP-relative global pointer extraction
    internal const string SubSigCullingMgrPtr =
        "48 8B 35 ?? ?? ?? ?? 4C 8B F9 0F B6 DA 44 8B 6E 28";

    internal const string SubSigSkeletonListHeadPtr =
        "48 8B 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 8B 83 08 88 00 00";

    internal const string SubSigLightMgrPtr =
        "48 8B 3D ?? ?? ?? ?? 44 38 AF CD 09 00 00";

    internal const string SubSigFrameworkPtr =
        "48 8B 0D ?? ?? ?? ?? 48 8D 93 38 91 02 00 48 81 C1 00 17 00 00";

    internal const string SubSigRenderTargetMgrPtr =
        "4C 8B 0D ?? ?? ?? ?? 41 BC C4 03 02 00";

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void RenderViewBatchDelegate(byte* renderManager, byte isMainOrOffscreen55);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void RenderViewDelegate(byte* renderManager, byte isMainOrOffscreen55, int viewId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void TargetLineRenderDelegate(byte* targetLineManager);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ZoneLinesDelegate(float dt);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ApricotSortPassesDelegate(byte* apricotRenderer, uint* passCounts, uint workerCount);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ApricotCopyDistortionDelegate(byte* ctx, int mode, byte* srcDesc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ClearFrameTargetsDelegate(byte* renderTargetManager);

    private readonly IPluginLog log;

    private Hook<RenderViewBatchDelegate>? renderViewBatchHook;
    private Hook<RenderViewDelegate>? renderViewHook;
    private Hook<TargetLineRenderDelegate>? targetLineRenderHook;
    private Hook<ZoneLinesDelegate>? zoneLinesHook;
    private Hook<ApricotSortPassesDelegate>? apricotSortPassesHook;
    private Hook<ApricotCopyDistortionDelegate>? apricotCopyDistortionHook;
    private Hook<ClearFrameTargetsDelegate>? clearFrameTargetsHook;

    // Resolved native function pointers (called strictly on the FF14 render thread inside detours)
    private delegate* unmanaged[Stdcall]<byte*> getThreadRenderContext;
    private delegate* unmanaged[Stdcall]<byte*, uint, nint*, nint, uint, uint, uint, uint, void> setRenderTargets;
    private delegate* unmanaged[Stdcall]<byte*, uint, byte*> allocCmd;
    private delegate* unmanaged[Stdcall]<byte*, byte*, void> submitCmd;
    private delegate* unmanaged[Stdcall]<byte*, byte*, byte*, uint, void> jobSystemRun;
    private delegate* unmanaged[Stdcall]<byte*, byte*, void> jobSystemWait;
    private delegate* unmanaged[Stdcall]<byte*, void> skeletonSync;

    // Resolved RIP-relative global double-pointers
    private byte** cullingManagerPtr;
    private byte** skeletonListHeadPtr;
    private byte** lightManagerPtr;
    private byte** frameworkPtr;
    private byte** renderTargetManagerPtr;

    private volatile bool skipActive;
    private volatile bool skipWorldVfxActive;
    private volatile bool frameSkipActive;
    private volatile bool frameSkipWorldVfxActive;
    private int disposing;
    private int inDetour;
    private int faulted;

    // Telemetry counters
    private long skippedViewBatches;
    private long interceptedMainViews;
    private long drainedDeferredTasks;
    private long skippedTargetLineRenders;
    private long skippedWorldParticles;
    private long skippedDistortionCopies;
    private long skippedFrameTargetClears;

    public bool Available { get; }
    public bool Faulted => Volatile.Read(ref faulted) != 0;
    public bool Active => Available && !Faulted && skipActive;
    public bool WorldVfxSkipActive => Available && !Faulted && skipWorldVfxActive;
    public string ModeTag => Available && !Faulted ? "surgical-hooks" : "fallback-flag";
    public string StatusSummary { get; }

    public long SkippedViewBatches => Volatile.Read(ref skippedViewBatches);
    public long InterceptedMainViews => Volatile.Read(ref interceptedMainViews);
    public long DrainedDeferredTasks => Volatile.Read(ref drainedDeferredTasks);
    public long SkippedTargetLineRenders => Volatile.Read(ref skippedTargetLineRenders);
    public long SkippedWorldParticles => Volatile.Read(ref skippedWorldParticles);
    public long SkippedDistortionCopies => Volatile.Read(ref skippedDistortionCopies);
    public long SkippedFrameTargetClears => Volatile.Read(ref skippedFrameTargetClears);

    public WorldSkipPipeline(IGameInteropProvider interop, IPluginLog log)
    {
        this.log = log;

        if (!TryLocateTextSection(out var modBase, out var modSize, out var textAddr, out var textSize, out var cleanText))
        {
            StatusSummary = "fallback-flag (ffxiv_dx11.exe .text unavailable)";
            log.Warning($"[RenderLab] WorldSkipPipeline disabled: {StatusSummary}");
            return;
        }

        var failures = new List<string>();

        nint ResolveText(string name, string sig)
        {
            var textSpan = cleanText != null
                ? new ReadOnlySpan<byte>(cleanText, 0, textSize)
                : new ReadOnlySpan<byte>((void*)textAddr, textSize);
            if (WorldSkipPolicy.TryFindUniquePattern(textSpan, sig, out int off, out int count))
                return textAddr + off;
            failures.Add($"{name}(matches={count})");
            return 0;
        }

        nint fnRenderViewBatch = ResolveText("RenderViewBatch", SigRenderViewBatch);
        nint fnRenderView = ResolveText("RenderView", SigRenderView);
        nint fnTargetLineRender = ResolveText("TargetLineRender", SigTargetLineRender);
        nint fnZoneLines = ResolveText("ApricotZoneLines", SigApricotZoneLines);
        nint fnApricotSortPasses = ResolveText("ApricotSortPasses", SigApricotSortPasses);
        nint fnApricotDistort = ResolveText("ApricotCopyDistortion", SigApricotCopyDistortion);
        nint fnClearFrameTargets = ResolveText("ClearFrameTargets", SigClearFrameTargets);
        nint fnGetRenderCtx = ResolveText("GetThreadRenderContext", SigGetThreadRenderContext);
        nint fnSetRenderTargets = ResolveText("SetRenderTargets", SigSetRenderTargets);
        nint fnAllocCmd = ResolveText("AllocCmd", SigAllocCmd);
        nint fnSubmitCmd = ResolveText("SubmitCmd", SigSubmitCmd);
        nint fnJobRun = ResolveText("JobSystemRun", SigJobSystemRun);
        nint fnJobWait = ResolveText("JobSystemWait", SigJobSystemWait);
        nint fnSkeletonSync = ResolveText("SkeletonSync", SigSkeletonSync);

        nint ResolveGlobal(string name, nint fnAddr, int scanLen, string subSig, int dispOff, int instrLen)
        {
            if (fnAddr == 0)
            {
                failures.Add($"{name}(no-fn)");
                return 0;
            }
            long fnOffsetInText = (long)fnAddr - (long)textAddr;
            int len = (int)Math.Min(scanLen, Math.Max(0, textSize - fnOffsetInText));
            var fnSpan = cleanText != null
                ? new ReadOnlySpan<byte>(cleanText, (int)fnOffsetInText, len)
                : new ReadOnlySpan<byte>((void*)fnAddr, len);
            if (WorldSkipPolicy.TryResolveRipRelative(fnSpan, fnAddr, subSig, dispOff, instrLen, modBase, modSize, out var target))
                return target;
            failures.Add($"{name}(rip-unresolved)");
            return 0;
        }

        nint ppCulling = ResolveGlobal("CullingManager*", fnRenderViewBatch, 0x80, SubSigCullingMgrPtr, 3, 7);
        nint ppSkeleton = ResolveGlobal("SkeletonListHead*", fnRenderView, 0x200, SubSigSkeletonListHeadPtr, 3, 7);
        nint ppLight = ResolveGlobal("LightManager*", fnRenderView, 0x600, SubSigLightMgrPtr, 3, 7);
        nint ppFramework = ResolveGlobal("Framework*", fnRenderView, 0x200, SubSigFrameworkPtr, 3, 7);
        nint ppRenderTargetMgr = ResolveGlobal("RenderTargetManager*", fnApricotDistort, 0x80, SubSigRenderTargetMgrPtr, 3, 7);

        if (failures.Count > 0)
        {
            StatusSummary = $"fallback-flag (failed: {string.Join(", ", failures)})";
            log.Warning($"[RenderLab] WorldSkipPipeline AOB validation failed, falling back safely to Is3DRenderingDisabled: {string.Join(", ", failures)}");
            return;
        }

        getThreadRenderContext = (delegate* unmanaged[Stdcall]<byte*>)fnGetRenderCtx;
        setRenderTargets = (delegate* unmanaged[Stdcall]<byte*, uint, nint*, nint, uint, uint, uint, uint, void>)fnSetRenderTargets;
        allocCmd = (delegate* unmanaged[Stdcall]<byte*, uint, byte*>)fnAllocCmd;
        submitCmd = (delegate* unmanaged[Stdcall]<byte*, byte*, void>)fnSubmitCmd;
        jobSystemRun = (delegate* unmanaged[Stdcall]<byte*, byte*, byte*, uint, void>)fnJobRun;
        jobSystemWait = (delegate* unmanaged[Stdcall]<byte*, byte*, void>)fnJobWait;
        skeletonSync = (delegate* unmanaged[Stdcall]<byte*, void>)fnSkeletonSync;

        cullingManagerPtr = (byte**)ppCulling;
        skeletonListHeadPtr = (byte**)ppSkeleton;
        lightManagerPtr = (byte**)ppLight;
        frameworkPtr = (byte**)ppFramework;
        renderTargetManagerPtr = (byte**)ppRenderTargetMgr;

        try
        {
            renderViewBatchHook = interop.HookFromAddress<RenderViewBatchDelegate>(fnRenderViewBatch, RenderViewBatchDetour);
            renderViewHook = interop.HookFromAddress<RenderViewDelegate>(fnRenderView, RenderViewDetour);
            targetLineRenderHook = interop.HookFromAddress<TargetLineRenderDelegate>(fnTargetLineRender, TargetLineRenderDetour);
            zoneLinesHook = interop.HookFromAddress<ZoneLinesDelegate>(fnZoneLines, ZoneLinesDetour);
            apricotSortPassesHook = interop.HookFromAddress<ApricotSortPassesDelegate>(fnApricotSortPasses, ApricotSortPassesDetour);
            apricotCopyDistortionHook = interop.HookFromAddress<ApricotCopyDistortionDelegate>(fnApricotDistort, ApricotCopyDistortionDetour);
            clearFrameTargetsHook = interop.HookFromAddress<ClearFrameTargetsDelegate>(fnClearFrameTargets, ClearFrameTargetsDetour);

            renderViewBatchHook.Enable();
            renderViewHook.Enable();
            targetLineRenderHook.Enable();
            zoneLinesHook.Enable();
            apricotSortPassesHook.Enable();
            apricotCopyDistortionHook.Enable();
            clearFrameTargetsHook.Enable();

            Available = true;
            StatusSummary = "surgical-hooks (14/14 AOB + 5/5 RIP OK)";
            log.Information(
                $"[RenderLab] WorldSkipPipeline ready (14/14 AOB + 5/5 RIP OK): " +
                $"RenderViewBatch=0x{fnRenderViewBatch:X} RenderView=0x{fnRenderView:X} " +
                $"TargetLineRender=0x{fnTargetLineRender:X} ZoneLines=0x{fnZoneLines:X} " +
                $"ApricotSortPasses=0x{fnApricotSortPasses:X} ApricotDistort=0x{fnApricotDistort:X} " +
                $"ClearFrameTargets=0x{fnClearFrameTargets:X} GetRenderCtx=0x{fnGetRenderCtx:X}");
        }
        catch (Exception ex)
        {
            CleanupHooks();
            StatusSummary = $"fallback-flag (hook init error: {ex.Message})";
            log.Error(ex, "[RenderLab] WorldSkipPipeline hook installation failed, falling back to Is3DRenderingDisabled");
        }
    }

    public void SetSkipActive(bool skip3D, bool skipWorldVfx)
    {
        var ok = Available && !Faulted;
        skipActive = ok && skip3D;
        skipWorldVfxActive = ok && skipWorldVfx;
    }

    private bool ShouldSkipRequested() =>
        skipActive && Volatile.Read(ref disposing) == 0 && Volatile.Read(ref faulted) == 0;

    private bool ShouldSkipWorldVfxRequested() =>
        skipWorldVfxActive && Volatile.Read(ref disposing) == 0 && Volatile.Read(ref faulted) == 0;

    /// <summary>
    /// Per-frame latched skip decisions set once at the start of RenderManager::Render inside
    /// ClearFrameTargetsDetour so every hook in a frame sees a consistent skip state without
    /// mid-frame split-brain races.
    /// </summary>
    private bool IsFrameSkipping() =>
        frameSkipActive && Volatile.Read(ref disposing) == 0 && Volatile.Read(ref faulted) == 0;

    private bool IsFrameSkippingWorldVfx() =>
        frameSkipWorldVfxActive && Volatile.Read(ref disposing) == 0 && Volatile.Read(ref faulted) == 0;

    private void OnDetourFault(string site, Exception ex)
    {
        skipActive = false;
        skipWorldVfxActive = false;
        frameSkipActive = false;
        frameSkipWorldVfxActive = false;
        if (Interlocked.Exchange(ref faulted, 1) == 0)
            log.Error(ex, $"[RenderLab] WorldSkipPipeline fault in {site}; surgical skip disabled for safety");
    }

    private void RenderViewBatchDetour(byte* renderManager, byte isMainOrOffscreen55)
    {
        Interlocked.Increment(ref inDetour);
        try
        {
            if (IsFrameSkipping() && renderManager != null && cullingManagerPtr != null)
            {
                byte* cullingMgr = *cullingManagerPtr;
                if (cullingMgr != null)
                {
                    uint count = *(uint*)(cullingMgr + WorldSkipPolicy.CullingBatchCountOffset);
                    if (count == 0)
                        return;

                    int clamped = (int)Math.Min(count, WorldSkipPolicy.CullingMaxBatchViews);
                    var views = new ReadOnlySpan<int>(cullingMgr + WorldSkipPolicy.CullingBatchViewsOffset, clamped);
                    if (WorldSkipPolicy.ClassifyViewBatch(views) == ViewBatchAction.SkipAndClear)
                    {
                        *(uint*)(cullingMgr + WorldSkipPolicy.CullingBatchCountOffset) = 0;
                        *(uint*)(cullingMgr + WorldSkipPolicy.CullingBatchMaskOffset) = 0;
                        Interlocked.Increment(ref skippedViewBatches);
                        return;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            OnDetourFault(nameof(RenderViewBatchDetour), ex);
        }
        finally
        {
            Interlocked.Decrement(ref inDetour);
        }

        renderViewBatchHook!.Original(renderManager, isMainOrOffscreen55);
    }

    private void RenderViewDetour(byte* renderManager, byte isMainOrOffscreen55, int viewId)
    {
        Interlocked.Increment(ref inDetour);
        try
        {
            if (WorldSkipPolicy.ShouldInterceptRenderView(IsFrameSkipping(), viewId) && renderManager != null)
            {
                ExecuteMainViewSkipOnRenderThread(renderManager);
                Interlocked.Increment(ref interceptedMainViews);
                return;
            }
        }
        catch (Exception ex)
        {
            OnDetourFault(nameof(RenderViewDetour), ex);
        }
        finally
        {
            Interlocked.Decrement(ref inDetour);
        }

        renderViewHook!.Original(renderManager, isMainOrOffscreen55, viewId);
    }

    /// <summary>
    /// Runs strictly on the FF14 render thread inside RenderManager::RenderView(Main = 0x1E).
    /// Preserves deferred callback queue consumption, skeleton sync, and per-view JobList resets,
    /// then emits one BackBuffer Bind + Clear command at (View=0x1E, SortKey=0xC0000000) so
    /// RenderLab's ClearRenderTargetView hook blits the UE frame right before 2D UI draws.
    /// </summary>
    private void ExecuteMainViewSkipOnRenderThread(byte* renderManager)
    {
        // 1. Drain RenderManager+0x88C0 (fixed 4096) + +0x108C8 (overflow std::vector) deferred queue.
        byte* fw = frameworkPtr != null ? *frameworkPtr : (byte*)Framework.Instance();
        if (fw != null)
        {
            byte* jobSys = fw + WorldSkipPolicy.FrameworkJobSystemOffset;
            jobSystemWait(jobSys, renderManager + WorldSkipPolicy.RenderMgrSyncObjOffset);

            uint qCount = *(uint*)(renderManager + WorldSkipPolicy.RenderMgrDeferredCountOffset);
            uint fixedCount = Math.Min(qCount, (uint)WorldSkipPolicy.RenderMgrDeferredFixedCapacity);
            if (fixedCount > 0)
            {
                jobSystemRun(jobSys, null, renderManager + WorldSkipPolicy.RenderMgrDeferredFixedOffset, fixedCount);
                Interlocked.Add(ref drainedDeferredTasks, fixedCount);
            }

            byte* vecBegin = *(byte**)(renderManager + WorldSkipPolicy.RenderMgrDeferredVecBeginOffset);
            byte* vecEnd = *(byte**)(renderManager + WorldSkipPolicy.RenderMgrDeferredVecEndOffset);
            if (vecBegin != null && vecEnd > vecBegin)
            {
                long overflowCount = (vecEnd - vecBegin) >> 3;
                if (overflowCount > 0 && overflowCount <= int.MaxValue)
                {
                    jobSystemRun(jobSys, null, vecBegin, (uint)overflowCount);
                    Interlocked.Add(ref drainedDeferredTasks, overflowCount);
                }
                *(byte**)(renderManager + WorldSkipPolicy.RenderMgrDeferredVecEndOffset) = vecBegin;
            }

            *(uint*)(renderManager + WorldSkipPolicy.RenderMgrDeferredCountOffset) = 0;
        }

        // 2. Sync global skeleton model space poses.
        if (skeletonListHeadPtr != null)
        {
            byte* head = *skeletonListHeadPtr;
            if (head != null)
                skeletonSync(head);
        }

        // 3. Reset all 10 per-view JobLists populated by CullingManager::0x14024B7E0 (no 3D draw workers launched),
        // matching RenderManager::RenderView's exact non-worker epilogue order (0x1402BAF32..0x1402BB60C).
        WorldSkipPolicy.ResetJobList(renderManager + 0x87F8, 0x10u);

        if (lightManagerPtr != null)
        {
            byte* lightMgr = *lightManagerPtr;
            if (lightMgr != null && *(lightMgr + 0x9CD) != 0)
                WorldSkipPolicy.ResetJobList(lightMgr + 0x30, 0x08u);
        }

        WorldSkipPolicy.ResetJobList(renderManager + 0x36DF8, 0x08u);

        if (*(renderManager + 0x2E0F4) != 0)
            WorldSkipPolicy.ResetJobList(renderManager + 0x2E020, 0x08u);
        if (*(renderManager + 0x2E66A) != 0)
            WorldSkipPolicy.ResetJobList(renderManager + 0x2E3E8, 0x08u);

        WorldSkipPolicy.ResetJobList(renderManager + 0x2E918, 0x08u);

        if (*(ushort*)(renderManager + 0x30DD8) != 0)
            WorldSkipPolicy.ResetJobList(renderManager + 0x31240, 0x08u);

        WorldSkipPolicy.ResetJobList(renderManager + 0x2EA70, 0x08u);
        WorldSkipPolicy.ResetJobList(renderManager + 0x10E80, 0x08u);

        if (*(renderManager + 0x29068) != 0)
        {
            WorldSkipPolicy.ResetJobList(renderManager + 0x29070, 0x10u);
            *(renderManager + 0x2947B) = 0;
        }

        // 4. Emit BackBuffer Bind + Clear command at (View=0x1E, SortKey=0xC0000000) on this thread's RenderContext.
        EmitBackBufferClearOnRenderThread();
    }

    private void EmitBackBufferClearOnRenderThread()
    {
        var device = Device.Instance();
        if (device == null || device->SwapChain == null || device->SwapChain->BackBuffer == null)
            return;

        byte* ctx = getThreadRenderContext();
        if (ctx == null)
            return;

        *(int*)(ctx + WorldSkipPolicy.RenderCtxViewIdOffset) = WorldSkipPolicy.ViewMain;
        uint existingSortKey = *(uint*)(ctx + WorldSkipPolicy.RenderCtxSortKeyOffset);
        byte locked = *(ctx + WorldSkipPolicy.RenderCtxLockSubViewOffset);
        *(uint*)(ctx + WorldSkipPolicy.RenderCtxSortKeyOffset) =
            WorldSkipPolicy.ComputeBackBufferClearSortKey(existingSortKey, locked);

        nint backBuffer = (nint)device->SwapChain->BackBuffer;
        setRenderTargets(ctx, 1u, &backBuffer, 0, 0u, 0u, 0u, 0u);

        byte* cmd = allocCmd(ctx, WorldSkipPolicy.ClearCmdBytes);
        if (cmd != null)
        {
            WorldSkipPolicy.FormatClearCommand(cmd, 0f, 0f, 0f, 1f);
            submitCmd(ctx, cmd);
        }
    }

    private void TargetLineRenderDetour(byte* targetLineManager)
    {
        Interlocked.Increment(ref inDetour);
        try
        {
            if (WorldSkipPolicy.ShouldSkipTargetLineRender(IsFrameSkippingWorldVfx()))
            {
                Interlocked.Increment(ref skippedTargetLineRenders);
                return;
            }
        }
        catch (Exception ex)
        {
            OnDetourFault(nameof(TargetLineRenderDetour), ex);
        }
        finally
        {
            Interlocked.Decrement(ref inDetour);
        }

        targetLineRenderHook!.Original(targetLineManager);
    }

    private void ZoneLinesDetour(float dt)
    {
        Interlocked.Increment(ref inDetour);
        try
        {
            if (WorldSkipPolicy.ShouldSkipZoneLines(IsFrameSkippingWorldVfx()))
                return;
        }
        catch (Exception ex)
        {
            OnDetourFault(nameof(ZoneLinesDetour), ex);
        }
        finally
        {
            Interlocked.Decrement(ref inDetour);
        }

        zoneLinesHook!.Original(dt);
    }

    /// <summary>
    /// Runs single-threaded on FF14's render thread inside Apricot_RenderSubmit right after Worker 1
    /// populates all 13 pass buckets (0..11 + pass 12) and right before Worker 2 draws them.
    /// Compacts out every world-view particle (Layer 0, Layer 9, Layer 11) while keeping UI-3D
    /// particles (Layers 1..8 = View 0x19, Layer 10 = View 0x55) and full VFX lifecycle intact.
    /// </summary>
    private void ApricotSortPassesDetour(byte* apricotRenderer, uint* passCounts, uint workerCount)
    {
        Interlocked.Increment(ref inDetour);
        try
        {
            if (IsFrameSkippingWorldVfx() && apricotRenderer != null && passCounts != null)
            {
                byte* pool = *(byte**)(apricotRenderer + WorldSkipPolicy.ApricotRendererPoolOffset);
                if (pool != null)
                {
                    int filtered = WorldSkipPolicy.FilterWorldParticlePasses(pool, passCounts);
                    if (filtered > 0)
                        Interlocked.Add(ref skippedWorldParticles, filtered);
                }
            }
        }
        catch (Exception ex)
        {
            OnDetourFault(nameof(ApricotSortPassesDetour), ex);
        }
        finally
        {
            Interlocked.Decrement(ref inDetour);
        }

        apricotSortPassesHook!.Original(apricotRenderer, passCounts, workerCount);
    }

    private void ApricotCopyDistortionDetour(byte* ctx, int mode, byte* srcDesc)
    {
        Interlocked.Increment(ref inDetour);
        try
        {
            if (WorldSkipPolicy.ShouldSkipDistortionCopy(IsFrameSkipping() || IsFrameSkippingWorldVfx(), mode))
            {
                Interlocked.Increment(ref skippedDistortionCopies);
                return;
            }

            // Defensive guard even outside active skip (e.g., unload/transition/skip3D-with-vfx-on):
            // never allow Apricot_CopyDistortion to submit a Command Type 0x0C (CopyTexture) with
            // null src/dst, which dereferences [NULL + 0x5C] in ImmediateContext::ProcessCommands.
            if (mode is 0 or 1 && Volatile.Read(ref disposing) == 0 && renderTargetManagerPtr != null)
            {
                byte* rtm = *renderTargetManagerPtr;
                nint srcTex = srcDesc != null ? *(nint*)(srcDesc + WorldSkipPolicy.ApricotDistortionSrcTexOffset) : 0;
                nint mainColor = rtm != null ? *(nint*)(rtm + WorldSkipPolicy.RtmMainColorSourceOffset) : 0;
                nint scratchSlot = 0;
                if (mode == 1 && rtm != null)
                {
                    byte* tlsCtx = getThreadRenderContext();
                    if (tlsCtx != null)
                    {
                        int subView = *(tlsCtx + WorldSkipPolicy.RenderCtxSubViewByteOffset) & 0x0F;
                        scratchSlot = *(nint*)(rtm + WorldSkipPolicy.RtmScratchArrayOffset + subView * sizeof(nint));
                    }
                }

                if (!WorldSkipPolicy.HasValidDistortionTargets(mode, srcTex, mainColor, scratchSlot))
                {
                    Interlocked.Increment(ref skippedDistortionCopies);
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            OnDetourFault(nameof(ApricotCopyDistortionDetour), ex);
        }
        finally
        {
            Interlocked.Decrement(ref inDetour);
        }

        apricotCopyDistortionHook!.Original(ctx, mode, srcDesc);
    }

    private void ClearFrameTargetsDetour(byte* renderTargetManager)
    {
        Interlocked.Increment(ref inDetour);
        try
        {
            var device = Device.Instance();
            var hasBackBuffer = device != null && device->SwapChain != null && device->SwapChain->BackBuffer != null;
            var latchSkip = ShouldSkipRequested() && renderTargetManager != null && hasBackBuffer;
            var latchWorldVfx = ShouldSkipWorldVfxRequested() && renderTargetManager != null;
            frameSkipActive = latchSkip;
            frameSkipWorldVfxActive = latchWorldVfx;

            if (WorldSkipPolicy.ShouldSkipFrameTargetClears(latchSkip))
            {
                // Skip ~24 unused G-Buffer/Shadow RTV clears, keeping the exact 4-line epilogue (0x1402D832A..0x1402D8366)
                // so RenderTargetManager::0x1402DA2A0 binds SwapChain->BackBuffer cleanly at frame end.
                NativeMemory.Clear(renderTargetManager + WorldSkipPolicy.RtmScratchArrayOffset, WorldSkipPolicy.RtmScratchArrayBytes);
                *(nint*)(renderTargetManager + WorldSkipPolicy.RtmActiveBackBufferOffset) = (nint)device->SwapChain->BackBuffer;
                *(nint*)(renderTargetManager + WorldSkipPolicy.RtmActiveDepthOffset) =
                    *(nint*)(renderTargetManager + WorldSkipPolicy.RtmMainDepthSourceOffset);
                *(renderTargetManager + WorldSkipPolicy.RtmClearedFlagOffset) = 0;
                Interlocked.Increment(ref skippedFrameTargetClears);
                return;
            }
        }
        catch (Exception ex)
        {
            OnDetourFault(nameof(ClearFrameTargetsDetour), ex);
        }
        finally
        {
            Interlocked.Decrement(ref inDetour);
        }

        clearFrameTargetsHook!.Original(renderTargetManager);
    }

    private static bool TryLocateTextSection(
        out nint moduleBase,
        out int moduleSize,
        out nint textAddress,
        out int textSize,
        out byte[]? cleanText)
    {
        moduleBase = 0;
        moduleSize = 0;
        textAddress = 0;
        textSize = 0;
        cleanText = null;

        try
        {
            using var process = Process.GetCurrentProcess();
            using var module = process.MainModule;
            if (module == null || !module.ModuleName.Equals("ffxiv_dx11.exe", StringComparison.OrdinalIgnoreCase))
                return false;

            moduleBase = module.BaseAddress;
            moduleSize = module.ModuleMemorySize;
            if (moduleBase == 0 || moduleSize < 0x1000)
                return false;

            byte* basePtr = (byte*)moduleBase;
            if (basePtr[0] != (byte)'M' || basePtr[1] != (byte)'Z')
                return false;

            int peOffset = *(int*)(basePtr + 0x3C);
            if (peOffset < 0 || peOffset + 0x78 >= moduleSize)
                return false;

            if (*(uint*)(basePtr + peOffset) != 0x00004550u) // "PE\0\0"
                return false;

            ushort numSections = *(ushort*)(basePtr + peOffset + 6);
            uint memTimeDateStamp = *(uint*)(basePtr + peOffset + 8);
            ushort optHeaderSize = *(ushort*)(basePtr + peOffset + 20);
            uint memEntryPoint = *(uint*)(basePtr + peOffset + 24 + 16);
            uint memSizeOfImage = *(uint*)(basePtr + peOffset + 24 + 56);
            int sectionTableOffset = peOffset + 24 + optHeaderSize;
            if (sectionTableOffset + numSections * 40 > moduleSize)
                return false;

            for (int i = 0; i < numSections; i++)
            {
                byte* sec = basePtr + sectionTableOffset + i * 40;
                if (sec[0] == (byte)'.' && sec[1] == (byte)'t' && sec[2] == (byte)'e' &&
                    sec[3] == (byte)'x' && sec[4] == (byte)'t' && sec[5] == 0)
                {
                    uint virtualSize = *(uint*)(sec + 8);
                    uint virtualAddress = *(uint*)(sec + 12);
                    uint rawSize = *(uint*)(sec + 16);
                    uint rawPtr = *(uint*)(sec + 20);
                    if (virtualAddress > 0 && virtualSize > 0 && (long)virtualAddress + virtualSize <= moduleSize)
                    {
                        textAddress = moduleBase + (nint)virtualAddress;
                        textSize = (int)virtualSize;
                        cleanText = TryReadCleanDiskText(
                            module.FileName,
                            peOffset,
                            memTimeDateStamp,
                            memEntryPoint,
                            memSizeOfImage,
                            rawPtr,
                            rawSize,
                            virtualSize);
                        if (cleanText != null)
                            textSize = cleanText.Length;
                        return true;
                    }
                }
            }
        }
        catch
        {
            // Fall through safely.
        }

        return false;
    }

    /// <summary>
    /// Reads the unpatched .text section from the on-disk ffxiv_dx11.exe image (after verifying PE
    /// TimeDateStamp, EntryPoint, and SizeOfImage match the mapped module) so Dalamud hot-reloads
    /// still uniquely match function prologues even when Reloaded.Hooks leaves JMP trampolines in RAM.
    /// </summary>
    private static byte[]? TryReadCleanDiskText(
        string? fileName,
        int expectedPeOffset,
        uint expectedTimeDateStamp,
        uint expectedEntryPoint,
        uint expectedSizeOfImage,
        uint rawPtr,
        uint rawSize,
        uint virtualSize)
    {
        if (string.IsNullOrEmpty(fileName) || rawSize == 0)
            return null;

        try
        {
            using var fs = new FileStream(fileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int headerLen = expectedPeOffset + 24 + 64;
            if (fs.Length < headerLen)
                return null;

            byte[] hdr = new byte[headerLen];
            fs.ReadExactly(hdr);
            if (hdr[0] != (byte)'M' || hdr[1] != (byte)'Z')
                return null;
            if (BitConverter.ToInt32(hdr, 0x3C) != expectedPeOffset)
                return null;
            if (BitConverter.ToUInt32(hdr, expectedPeOffset) != 0x00004550u)
                return null;
            if (BitConverter.ToUInt32(hdr, expectedPeOffset + 8) != expectedTimeDateStamp ||
                BitConverter.ToUInt32(hdr, expectedPeOffset + 24 + 16) != expectedEntryPoint ||
                BitConverter.ToUInt32(hdr, expectedPeOffset + 24 + 56) != expectedSizeOfImage)
                return null;

            int readLen = (int)Math.Min(virtualSize, rawSize);
            if (readLen <= 0 || (long)rawPtr + readLen > fs.Length)
                return null;

            fs.Position = rawPtr;
            byte[] buf = new byte[readLen];
            fs.ReadExactly(buf);
            return buf;
        }
        catch
        {
            return null;
        }
    }

    private void CleanupHooks()
    {
        renderViewBatchHook?.Disable();
        renderViewHook?.Disable();
        targetLineRenderHook?.Disable();
        zoneLinesHook?.Disable();
        apricotSortPassesHook?.Disable();
        apricotCopyDistortionHook?.Disable();
        clearFrameTargetsHook?.Disable();

        var sw = new SpinWait();
        while (Volatile.Read(ref inDetour) > 0)
            sw.SpinOnce();

        renderViewBatchHook?.Dispose();
        renderViewHook?.Dispose();
        targetLineRenderHook?.Dispose();
        zoneLinesHook?.Dispose();
        apricotSortPassesHook?.Dispose();
        apricotCopyDistortionHook?.Dispose();
        clearFrameTargetsHook?.Dispose();

        renderViewBatchHook = null;
        renderViewHook = null;
        targetLineRenderHook = null;
        zoneLinesHook = null;
        apricotSortPassesHook = null;
        apricotCopyDistortionHook = null;
        clearFrameTargetsHook = null;
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref disposing, 1);
        skipActive = false;
        skipWorldVfxActive = false;
        frameSkipActive = false;
        frameSkipWorldVfxActive = false;
        CleanupHooks();
    }
}
