using System.Diagnostics;
using System.Numerics;
using RenderLab.Scene;
using TerraFX.Interop.DirectX;
using Dalamud.Hooking;
using Dalamud.Interface;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using CameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;
using RenderManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Manager;

namespace RenderLab;

internal sealed unsafe class RenderLabController : IDisposable
{
    private readonly IFramework framework;
    private readonly IClientState clientState;
    private readonly IObjectTable objects;
    private readonly IUiBuilder uiBuilder;
    private readonly IPluginLog log;
    private readonly RenderCommands commands = new();
    private readonly IGameInteropProvider interop;
    private Hook<D3D11Clear.ClearRenderTargetView>? clearHook;
    private nint immediate;
    private bool clearUnavailable;
    private readonly Hook<ImmediateContext.Delegates.ProcessCommands> processCommandsHook;
    private readonly WorldSkipPipeline worldSkip;
    private readonly D3D11Interop.DynamicUploader uploader = new();

    private readonly GpuFrameBridge gpu = new();
    public GpuStats GpuStats => gpu.Stats;
    public ulong FrameworkSequence => Volatile.Read(ref gameFrameSeq);
    public ulong GpuSequence => gpu.Sequence;
    public bool GpuFresh => gpu.IsFresh && BackBufferSampleCount == 1 &&
        gpu.Matches(BackBufferWidth, BackBufferHeight, BackBufferFormat) &&
        ((Bridge.TryGetGpuRingSession(out var ring) && gpu.Stats.Session == ring.Session && gpu.Generation == ring.Generation) ||
         (Bridge.TryGetGpuFrame(out var session, out _, out _, out _, out _, out _) && gpu.Stats.Session == session));

    public SharedFrameBridge Bridge { get; } = new();

    // User-facing Debug toggles
    private volatile RenderRequest request = new();
    private volatile RenderMode output;
    private volatile RenderRequest? submitted;
    private ulong lastSubmission;
    private volatile string? injectError;
    public RenderRequest Request => request;
    private volatile bool gpuPaused;
    public bool GpuPaused => gpuPaused;
    public void PauseGpu(bool paused)
    {
        gpuPaused = paused;
        if (Request.Source == RenderMode.Gpu) RefreshInjection();
    }
    public RenderMode Submitted => ReferenceEquals(submitted, Request) && LastInjectError == null &&
        FrameworkSequence - Volatile.Read(ref lastSubmission) <= 1 ? output : RenderMode.Off;
    public bool ExternalReady { get; private set; }
    public bool Compatible => BackBufferD3D11Ptr != 0 && HookEnabled && BackBufferSampleCount == 1 &&
        D3D11Interop.IsSupported8BitFormat(BackBufferFormat) && BackBufferWidth > 0 && BackBufferHeight > 0;

    // Lifecycle & render-thread synchronization
    private int disposing;
    private int inDetour;
    // Observe only the first 120 logged-in batches when presentation is disabled.
    private int sampleRemaining = 120;
    private volatile bool loggedIn;
    private long lastCommandReport = Stopwatch.GetTimestamp();
    private ulong gameFrameSeq;
    private uint patternTick;
    private Func<uint>? sceneEpochProvider;
    private ulong cameraFastPathSeq;
    private bool lastFastPathValid;
    private uint lastFastPathTerritory;
    private uint lastFastPathEpoch;
    private Vector3 lastFastPathPos;
    private Vector3 lastFastPathForward = Vector3.UnitZ;
    private float lastFastPathFovRad;
    private long lastPresentUs;
    private long smoothedPresentPeriodUs;
    private ulong lastPresentFrameworkSeq;

    public void SetSceneEpochProvider(Func<uint>? provider) => sceneEpochProvider = provider;
    public long LastPresentPeriodUs => Volatile.Read(ref smoothedPresentPeriodUs);

    // Telemetry
    private long totalProcessCalls;
    private long injectedFrames;
    private long externalFramesUploaded;
    private long lastUploadTicks;
    private long statsWindowStart = Stopwatch.GetTimestamp();
    private long statsWindowHits;
    private long statsWindowInjected;
    private double hitsPerSec;
    private double injectedPerSec;

    public nint LastRenderManagerPtr { get; private set; }
    public bool ActualIs3DRenderingDisabled { get; private set; }
    public bool ActualSkip3D { get; private set; }
    public bool ActualSkipWorldVfx { get; private set; }
    public bool SurgicalSkipAvailable => worldSkip.Available && !worldSkip.Faulted;
    public string SkipBackendStatus => worldSkip.StatusSummary;
    public string SkipModeTag => worldSkip.ModeTag;
    public long SkippedViewBatches => worldSkip.SkippedViewBatches;
    public long InterceptedMainViews => worldSkip.InterceptedMainViews;
    public long DrainedDeferredTasks => worldSkip.DrainedDeferredTasks;
    public long SkippedTargetLineRenders => worldSkip.SkippedTargetLineRenders;
    public long SkippedWorldParticles => worldSkip.SkippedWorldParticles;
    public long SkippedDistortionCopies => worldSkip.SkippedDistortionCopies;
    public long SkippedFrameTargetClears => worldSkip.SkippedFrameTargetClears;
    public uint BackBufferWidth { get; private set; }
    public uint BackBufferHeight { get; private set; }
    public uint BackBufferFormat { get; private set; }
    public uint BackBufferSampleCount { get; private set; }
    public nint BackBufferD3D11Ptr { get; private set; }
    public ulong LastExternalSeq { get; private set; }
    public long LastEchoLagFrames { get; private set; }
    public string? LastInjectError { get => injectError; private set => injectError = value; }

    public Vector3 LastCamPos { get; private set; }
    public Vector3 LastCamLook { get; private set; }
    public float LastVerticalFovDeg { get; private set; }
    public float LastAspect { get; private set; }
    public uint LastTerritory { get; private set; }
    public bool LastCameraValid { get; private set; }

    public long TotalProcessCalls => Volatile.Read(ref totalProcessCalls);
    public long BackBufferClearHits => commands.Matches;
    public long SubmissionAttempts => commands.Frames;
    public long BatchClears => commands.InBatch;
    public long ClearDispatches => commands.Dispatches;
    public long InjectedFrames => Volatile.Read(ref injectedFrames);
    public long ExternalFramesUploaded => Volatile.Read(ref externalFramesUploaded);
    public double LastUploadMs => Stopwatch.GetElapsedTime(0, Volatile.Read(ref lastUploadTicks)).TotalMilliseconds;
    public double HitsPerSec => hitsPerSec;
    public double InjectedPerSec => injectedPerSec;
    public bool ClearUnavailable => clearUnavailable;
    public bool HookEnabled => processCommandsHook.IsEnabled && clearHook?.IsEnabled == true;

    internal EnvironmentCapture Capture { get; }

    public RenderLabController(
        IFramework framework,
        IClientState clientState,
        IObjectTable objects,
        IUiBuilder uiBuilder,
        IGameInteropProvider interop,
        IPluginLog log,
        EnvironmentCapture capture)
    {
        Capture = capture;
        this.framework = framework;
        this.clientState = clientState;
        this.objects = objects;
        this.uiBuilder = uiBuilder;
        this.log = log;
        this.interop = interop;

        try
        {
            Bridge.Open(SharedFrameBridge.DefaultPath());
            worldSkip = new WorldSkipPipeline(interop, log);
            processCommandsHook = interop.HookFromAddress<ImmediateContext.Delegates.ProcessCommands>(
                ImmediateContext.Addresses.ProcessCommands.Value, ProcessCommandsDetour);
            processCommandsHook.Enable();
        }
        catch
        {
            try
            {
                try { processCommandsHook?.Dispose(); }
                finally { worldSkip?.Dispose(); }
            }
            finally { Bridge.Dispose(); }
            throw;
        }

        uiBuilder.Draw += ReadEnvironment;
        framework.Update += OnFrameworkUpdate;
        log.Information($"[RenderLab] Initialized. ProcessCommands=0x{ImmediateContext.Addresses.ProcessCommands.Value:X}, SkipMode={worldSkip.StatusSummary}, Shm={Bridge.CurrentPath}");
    }

    // On cold startup the graphics device can be unavailable until the first Present.
    private void AttachClear()
    {
        if (clearHook != null || clearUnavailable || !uiBuilder.UiPrepared) return;
        try
        {
            var handle = uiBuilder.DeviceHandle;
            if (handle == 0) return;
            var api = D3D11Clear.Resolve(handle);
            immediate = api.Context;
            clearHook = interop.HookFromAddress<D3D11Clear.ClearRenderTargetView>(api.Method, ClearRenderTargetView);
            clearHook.Enable();
            log.Information("[RenderLab] ClearRenderTargetView ready");
        }
        catch (Exception ex)
        {
            clearUnavailable = true;
            clearHook?.Dispose();
            clearHook = null;
            log.Error(ex, "[RenderLab] ClearRenderTargetView unavailable, presentation disabled");
        }
    }

    public void SetRequest(RenderRequest next)
    {
        if (next.Skip == request.Skip || next.Source != request.Source) LastInjectError = null;
        submitted = null;
        request = next;
        Apply3DRenderingFlagNow();
        RefreshInjection();
    }

    private bool probePending;
    private nint pendingSharedFrame;

    public void RequestSharedFrameProbe(nint handle) => Interlocked.Exchange(ref pendingSharedFrame, handle);

    public void RequestSharedTextureProbe() => probePending = true;

    private void OnFrameworkUpdate(IFramework _)
    {
        if (Volatile.Read(ref disposing) != 0) return;

        AttachClear();
        loggedIn = clientState.IsLoggedIn;
        var now = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(lastCommandReport, now).TotalSeconds >= 15)
        {
            lastCommandReport = now;
            var intent = Request;
            log.Information($"[RenderLab] Commands batches={TotalProcessCalls} observed={commands.Observed} " +
                $"rtv={ClearDispatches} inBatch={BatchClears} immediate={commands.OnContext} " +
                $"matches={BackBufferClearHits} attempts={SubmissionAttempts} " +
                $"uploads={InjectedFrames} skip={ActualSkip3D} skipVfx={ActualSkipWorldVfx} nativeFlag={ActualIs3DRenderingDisabled} " +
                $"skipMode={SkipModeTag} skipBatches={SkippedViewBatches} mainViews={InterceptedMainViews} " +
                $"drained={DrainedDeferredTasks} worldVfxSkip={SkippedWorldParticles} distortSkip={SkippedDistortionCopies} source={intent.Source} " +
                $"receiveOnly={intent.ReceiveOnly} output={output} capture={Capture.Active} diagnosticsFailed={commands.DiagnosticErrors} failed={LastInjectError != null}");
        }
        var windowSec = Stopwatch.GetElapsedTime(statsWindowStart, now).TotalSeconds;
        if (windowSec >= 0.5)
        {
            hitsPerSec = Interlocked.Exchange(ref statsWindowHits, 0) / windowSec;
            injectedPerSec = Interlocked.Exchange(ref statsWindowInjected, 0) / windowSec;
            statsWindowStart = now;
        }

        // Inspect BackBuffer descriptor on framework thread so we always publish live resolution/format to external wgpu.
        uint bbW = 0, bbH = 0, bbFmt = 0, bbSamples = 0;
        nint bbPtr = 0;
        var device = Device.Instance();
        if (device != null && device->SwapChain != null && device->SwapChain->BackBuffer != null)
        {
            var bbTex = device->SwapChain->BackBuffer;
            bbPtr = (nint)bbTex->D3D11Texture2D;
            if (bbPtr != 0)
            {
                D3D11Interop.GetTexture2DDesc(bbPtr, out var desc);
                bbW = desc.Width;
                bbH = desc.Height;
                bbFmt = desc.Format;
                bbSamples = desc.SampleDesc.Count;
            }
            else
            {
                bbW = bbTex->ActualWidth;
                bbH = bbTex->ActualHeight;
            }
        }

        BackBufferWidth = bbW;
        BackBufferHeight = bbH;
        BackBufferFormat = bbFmt;
        BackBufferSampleCount = bbSamples;
        BackBufferD3D11Ptr = bbPtr;
        if (probePending && bbPtr != 0)
        {
            probePending = false;
            try
            {
                log.Information($"[GPU probe] {SharedTextureProbe.Run(log, uiBuilder.DeviceHandle, bbPtr)}");
            }
            catch (Exception e)
            {
                log.Error(e, "[GPU probe] Failed");
            }
        }

        // Apply surgical 3D world-rendering skip (or fallback to Is3DRenderingDisabled).
        Apply3DRenderingFlagNow();
        RefreshInjection();

        // Publish camera & target resolution to shared memory every frame.
        var seq = ++gameFrameSeq;
        var territory = clientState.IsLoggedIn ? clientState.TerritoryType : 0u;
        LastTerritory = territory;

        var camValid = false;
        var camPos = Vector3.Zero;
        var camLook = new Vector3(0, 0, 1);
        var camUp = Vector3.UnitY;
        var fovRad = MathF.PI / 4f;
        var aspect = bbH > 0 ? (float)bbW / bbH : 16f / 9f;
        var nearPlane = 0.1f;
        var farPlane = 1000f;

        var camMgr = CameraManager.Instance();
        var cam = camMgr == null ? null : camMgr->GetActiveCamera();
        if (cam != null)
        {
            var sceneCam = &cam->CameraBase.SceneCamera;
            var renderCam = sceneCam->RenderCamera;
            if (renderCam != null)
            {
                var eye = sceneCam->Object.Position;
                var look = sceneCam->LookAtVector;
                var up = sceneCam->Vector_1;
                if (float.IsFinite(eye.X) && float.IsFinite(eye.Y) && float.IsFinite(eye.Z)
                    && float.IsFinite(look.X) && float.IsFinite(look.Y) && float.IsFinite(look.Z)
                    && float.IsFinite(renderCam->FoV) && renderCam->FoV > 0.01f
                    && float.IsFinite(renderCam->AspectRatio) && renderCam->AspectRatio > 0.01f)
                {
                    camValid = true;
                    camPos = new Vector3(eye.X, eye.Y, eye.Z);
                    camLook = new Vector3(look.X, look.Y, look.Z);
                    if (float.IsFinite(up.X) && float.IsFinite(up.Y) && float.IsFinite(up.Z)
                        && (up.X * up.X + up.Y * up.Y + up.Z * up.Z) > 0.01f)
                    {
                        camUp = Vector3.Normalize(new Vector3(up.X, up.Y, up.Z));
                    }
                    fovRad = renderCam->FoV;
                    aspect = renderCam->AspectRatio;
                    if (float.IsFinite(renderCam->NearPlane) && renderCam->NearPlane > 0f)
                        nearPlane = renderCam->NearPlane;
                    if (float.IsFinite(renderCam->FarPlane) && renderCam->FarPlane > nearPlane)
                        farPlane = renderCam->FarPlane;
                }
            }
        }

        LastCameraValid = camValid;
        LastCamPos = camPos;
        LastCamLook = camLook;
        LastVerticalFovDeg = fovRad * (180f / MathF.PI);
        LastAspect = aspect;

        var captureMonoUs = Samples.NowUs;
        var sceneEpoch = sceneEpochProvider?.Invoke() ?? 0u;
        var cameraCut = false;
        if (camValid)
        {
            var curForward = camLook - camPos;
            var fwdLenSq = curForward.LengthSquared();
            curForward = fwdLenSq > 1e-8f ? curForward / MathF.Sqrt(fwdLenSq) : lastFastPathForward;
            cameraCut = !lastFastPathValid
                || territory != lastFastPathTerritory
                || sceneEpoch != lastFastPathEpoch
                || Vector3.DistanceSquared(camPos, lastFastPathPos) > 64.0f
                || Vector3.Dot(curForward, lastFastPathForward) < 0.5f
                || MathF.Abs(fovRad - lastFastPathFovRad) > 0.15f;
            lastFastPathValid = true;
            lastFastPathTerritory = territory;
            lastFastPathEpoch = sceneEpoch;
            lastFastPathPos = camPos;
            lastFastPathForward = curForward;
            lastFastPathFovRad = fovRad;
        }
        else
        {
            lastFastPathValid = false;
        }

        Bridge.WriteCameraFastPath(
            ++cameraFastPathSeq,
            captureMonoUs,
            territory,
            sceneEpoch,
            camValid,
            cameraCut,
            camPos,
            camLook,
            camUp,
            fovRad,
            aspect);

        var playerPos = objects.LocalPlayer is { } lp ? lp.Position : Vector3.Zero;

        Bridge.WriteGameState(
            bbW,
            bbH,
            bbFmt,
            externalActive: Request.Source == RenderMode.ExternalSharedMemory,
            seq,
            camValid,
            camPos,
            camLook,
            camUp,
            fovRad,
            aspect,
            nearPlane,
            farPlane,
            playerPos,
            territory);
    }

    private void Apply3DRenderingFlagNow()
    {
        var renderMgr = RenderManager.Instance();
        LastRenderManagerPtr = (nint)renderMgr;
        var wantSkip3D = Request.Skip && !Capture.Active;
        var wantSkipVfx = Request.SkipWorldVfx && !Capture.Active;
        if (worldSkip.Available && !worldSkip.Faulted)
        {
            worldSkip.SetSkipActive(wantSkip3D, wantSkipVfx);
            if (renderMgr != null && renderMgr->Is3DRenderingDisabled)
                renderMgr->Is3DRenderingDisabled = false;
            ActualIs3DRenderingDisabled = renderMgr != null && renderMgr->Is3DRenderingDisabled;
            ActualSkip3D = wantSkip3D && renderMgr != null;
            ActualSkipWorldVfx = wantSkipVfx && renderMgr != null;
        }
        else
        {
            worldSkip.SetSkipActive(false, false);
            if (renderMgr != null)
                renderMgr->Is3DRenderingDisabled = wantSkip3D;
            ActualIs3DRenderingDisabled = renderMgr != null && renderMgr->Is3DRenderingDisabled;
            ActualSkip3D = ActualIs3DRenderingDisabled;
            ActualSkipWorldVfx = ActualIs3DRenderingDisabled;
        }
    }

    private void RefreshInjection()
    {
        var current = Request;
        ExternalReady = false;
        if (current.Source == RenderMode.ExternalSharedMemory &&
            Bridge.TryAcquireLatestFrame(out var view, out var online))
        {
            ExternalReady = online && D3D11Interop.IsSupported8BitFormat(view.DxgiFormat);
            Bridge.ReleaseFrameView();
        }
        output = current.Resolve(Compatible && LastInjectError == null,
            current.Source == RenderMode.Gpu ? !gpuPaused && GpuFresh : ExternalReady);
        if (output == RenderMode.Off) submitted = null;
    }

    private void ProcessCommandsDetour(ImmediateContext* self, RenderCommandBufferGroup* entries, uint count)
    {
        Interlocked.Increment(ref totalProcessCalls);
        Interlocked.Increment(ref inDetour);
        try
        {
            RenderRequest? observe = null;
            Device* device = null;
            ulong captureSequence = 0;
            try
            {
                var current = Request;
                var valid = Volatile.Read(ref disposing) == 0 && self != null && entries != null && count > 0;
                device = valid ? Device.Instance() : null;
                if (device != null && device->ImmediateContext == self)
                {
                    PollGpu(self, current);
                    if (Capture.Ready) captureSequence = FrameworkSequence;
                    if (loggedIn && HookEnabled && (RenderCommands.Eligible(current, Request, output, Capture.Active,
                        LastInjectError != null) || (Volatile.Read(ref sampleRemaining) > 0 &&
                        Interlocked.Decrement(ref sampleRemaining) >= 0))) observe = current;
                }
            }
            catch (Exception ex) { LastInjectError = ex.Message; }

            commands.Process(processCommandsHook.Original, self, entries, count, observe, device,
                BackBufferD3D11Ptr, FrameworkSequence);
            if (captureSequence != 0)
            {
                captureThread = Environment.CurrentManagedThreadId;
                Volatile.Write(ref completedSequence, captureSequence);
            }
        }
        finally { Interlocked.Decrement(ref inDetour); }
    }

    private int captureThread;
    private ulong completedSequence;

    // One ProcessCommands call may cover only part of a frame. Wait for Dalamud's UI draw.
    private void ReadEnvironment()
    {
        if (!Capture.Ready) return;
        Interlocked.Increment(ref inDetour);
        try
        {
            var seq = Volatile.Read(ref completedSequence);
            if (seq == 0 || seq != FrameworkSequence || captureThread != Environment.CurrentManagedThreadId ||
                Volatile.Read(ref disposing) != 0 || commands.ActiveRequest != null) return;
            var device = Device.Instance();
            if (device == null || device->ImmediateContext == null || device->RequestResolutionChange != 0) return;
            var self = device->ImmediateContext;
            var context = (nint)self->D3D11DeviceContext_2;
            if (context == 0) context = (nint)self->D3D11DeviceContext;
            Capture.Read(seq, LastTerritory, uiBuilder.DeviceHandle, context, BackBufferD3D11Ptr, gpu, Request, ActualSkip3D);
        }
        finally { Interlocked.Decrement(ref inDetour); }
    }

    private void PollGpu(ImmediateContext* self, RenderRequest current)
    {
        if (Volatile.Read(ref pendingSharedFrame) != 0 && BackBufferWidth != 0 && BackBufferHeight != 0)
        {
            try
            {
                var handle = Interlocked.Exchange(ref pendingSharedFrame, 0);
                if (handle != 0 && Volatile.Read(ref disposing) == 0)
                {
                    var context = (nint)self->D3D11DeviceContext_2;
                    if (context == 0) context = (nint)self->D3D11DeviceContext;
                    var result = SharedTextureProbe.ReadSharedFrame(uiBuilder.DeviceHandle, context, handle,
                        BackBufferWidth, BackBufferHeight, BackBufferFormat);
                    log.Information($"[GPU probe] {result}");
                }
            }
            catch (Exception e)
            {
                log.Error(e, "[GPU probe] Shared frame test failed");
            }
        }

        var receive = !gpuPaused && current.Source == RenderMode.Gpu && LastInjectError == null;
        if (receive || gpu.IsOpen)
        {
            var context = (nint)self->D3D11DeviceContext_2;
            if (context == 0) context = (nint)self->D3D11DeviceContext;
            try
            {
                if (!receive) gpu.Dispose(Bridge, context);
                else if (Volatile.Read(ref disposing) == 0)
                {
                    gpu.Poll(Bridge, uiBuilder.DeviceHandle, context, BackBufferWidth, BackBufferHeight, BackBufferFormat);
                }
            }
            catch (Exception ex)
            {
                gpu.Dispose(Bridge, context);
                if (ReferenceEquals(current, Request))
                {
                    output = RenderMode.Off;
                    LastInjectError = ex.Message;
                }
                log.Error(ex, "[RenderLab] GPU bridge stopped");
            }
        }
    }

    private void ClearRenderTargetView(ID3D11DeviceContext* context, ID3D11RenderTargetView* view, float* rgba)
    {
        Interlocked.Increment(ref inDetour);
        try
        {
            var buffer = commands.Clear(clearHook!.Original, context, view, rgba, immediate);
            if (buffer == null) return;
            Interlocked.Increment(ref statsWindowHits);
            try
            {
                var current = commands.ActiveRequest;
                if (current == null || Volatile.Read(ref disposing) != 0 || !loggedIn) return;
                if (current.Source == RenderMode.Gpu && current.ReceiveOnly &&
                    (nint)buffer->D3D11Texture2D == BackBufferD3D11Ptr)
                {
                    RecordFf14PresentTiming(Samples.NowUs, FrameworkSequence);
                }
                if (!RenderCommands.Eligible(current, Request, output, Capture.Active, LastInjectError != null) ||
                    (nint)buffer->D3D11Texture2D != BackBufferD3D11Ptr || !commands.TrySubmit()) return;

                submitted = null;
                InjectIntoBackBuffer((nint)context, buffer, current);
            }
            catch (Exception ex)
            {
                LastInjectError = ex.Message;
            }
        }
        finally { Interlocked.Decrement(ref inDetour); }
    }

    private void InjectIntoBackBuffer(nint d3dContext, Texture* backBufferKernelTex, RenderRequest current)
    {
        var source = current.Source;
        var d3dDevice = uiBuilder.DeviceHandle;
        var backBufferD3D = (nint)backBufferKernelTex->D3D11Texture2D;
        if (d3dDevice == 0 || d3dContext == 0 || backBufferD3D == 0) return;

        D3D11Interop.GetTexture2DDesc(backBufferD3D, out var bbDesc);
        if (bbDesc.Width == 0 || bbDesc.Height == 0) return;

        var startTs = Stopwatch.GetTimestamp();
        string? err = null;
        var uploaded = false;

        if (source == RenderMode.Gpu)
        {
            uploaded = !gpuPaused && output == RenderMode.Gpu && gpu.Blit(d3dContext, backBufferD3D, bbDesc);
            if (uploaded)
                RecordFf14PresentTiming(Samples.NowUs, FrameworkSequence);
        }
        else if (source == RenderMode.BuiltInTestPattern)
        {
            uploaded = uploader.UploadTestPatternAndBlit(
                d3dDevice,
                d3dContext,
                backBufferD3D,
                bbDesc.Width,
                bbDesc.Height,
                bbDesc.Format,
                ++patternTick,
                out err);
        }
        else if (source == RenderMode.ExternalSharedMemory)
        {
            if (Bridge.TryAcquireLatestFrame(out var frameView, out var rendererConnected))
            {
                try
                {
                    if (rendererConnected && D3D11Interop.IsSupported8BitFormat(frameView.DxgiFormat))
                    {
                        uploaded = uploader.UploadPixelsAndBlit(
                            d3dDevice,
                            d3dContext,
                            backBufferD3D,
                            bbDesc.Width,
                            bbDesc.Height,
                            bbDesc.Format,
                            frameView.Pixels,
                            frameView.Width,
                            frameView.Height,
                            frameView.StrideBytes,
                            frameView.DxgiFormat,
                            out err);
                        if (uploaded)
                        {
                            LastExternalSeq = frameView.FrameSeq;
                            LastEchoLagFrames = (long)Volatile.Read(ref gameFrameSeq) - (long)frameView.EchoGameFrameSeq;
                            Interlocked.Increment(ref externalFramesUploaded);
                        }
                    }
                }
                finally
                {
                    Bridge.ReleaseFrameView();
                }
            }
        }

        Volatile.Write(ref lastUploadTicks, Stopwatch.GetTimestamp() - startTs);
        if (!uploaded && err != null && ReferenceEquals(current, Request)) LastInjectError = err;

        if (uploaded)
        {
            Volatile.Write(ref lastSubmission, FrameworkSequence);
            submitted = current;
            Interlocked.Increment(ref injectedFrames);
            Interlocked.Increment(ref statsWindowInjected);
        }
    }

    private void RecordFf14PresentTiming(long presentMonoUs, ulong frameworkSeq)
    {
        if (presentMonoUs <= 0 || frameworkSeq == lastPresentFrameworkSeq) return;
        lastPresentFrameworkSeq = frameworkSeq;

        var prev = lastPresentUs;
        lastPresentUs = presentMonoUs;
        var period = smoothedPresentPeriodUs;
        if (prev > 0)
        {
            var delta = presentMonoUs - prev;
            // Filter out alt-tab / loading stalls (>100ms) and duplicate sub-2ms hits.
            if (delta is >= 2_000 and <= 100_000)
            {
                period = period <= 0 ? delta : (period * 9 + delta) / 10;
                period = Math.Clamp(period, 2_000, 100_000);
                Volatile.Write(ref smoothedPresentPeriodUs, period);
            }
        }
        Bridge.WritePresentTiming(presentMonoUs, period);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref disposing, 1);
        framework.Update -= OnFrameworkUpdate;
        uiBuilder.Draw -= ReadEnvironment;

        // Always restore vanilla 3D rendering immediately before tearing down hooks!
        worldSkip.SetSkipActive(false, false);
        var renderMgr = RenderManager.Instance();
        if (renderMgr != null)
            renderMgr->Is3DRenderingDisabled = false;

        worldSkip.Dispose();
        processCommandsHook.Disable();
        clearHook?.Disable();

        var sw = new SpinWait();
        while (Volatile.Read(ref inDetour) > 0)
            sw.SpinOnce();

        clearHook?.Dispose();
        processCommandsHook.Dispose();
        gpu.Dispose();
        uploader.Dispose();
        Bridge.Dispose();
    }
}
