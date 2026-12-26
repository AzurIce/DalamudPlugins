using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Dalamud.Plugin.Services;
using Dalamud.Game.ClientState.Conditions;
using Lumina.Excel.Sheets;
using CameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;
using WeatherManager = FFXIVClientStructs.FFXIV.Client.Game.WeatherManager;
using HousingManager = FFXIVClientStructs.FFXIV.Client.Game.HousingManager;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Group;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using NativeObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using RenderManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Manager;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;
using SceneWorld = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.World;
using SceneVfxObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.VfxObject;
using BgObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.BgObject;
using ModelResourceHandle = FFXIVClientStructs.FFXIV.Client.System.Resource.Handle.ModelResourceHandle;

namespace RenderLab.Scene;

/// <summary>Read-only scene capture on the framework thread. No network IO on the framework thread.</summary>
internal sealed class SceneSync(IFramework framework, IClientState client, ICondition condition, IDataManager data, IObjectTable objects, IPluginLog log) : IDisposable
{
    private SceneTransport? transport;
    private SharedFrameBridge? feedbackBridge;
    private Func<bool>? skip3DProvider;
    private readonly SceneSyncPolicy policy = new();
    private readonly CrowdScheduler crowdScheduler = new();
    private readonly LiveBodyPose.PoseScratch poseScratch = new();
    private readonly CrowdBinaryProtocol.FrameBuilder poseBuilder = new();
    private readonly CrowdBinaryProtocol.FrameBuilder appearanceBuilder = new();
    private readonly LiveVfxTracker vfxTracker = new();
    private readonly VfxStreamProtocol.FrameBuilder vfxBuilder = new();
    public int Port => transport?.Port ?? 0;
    public int CrowdPort => transport?.CrowdPort ?? 0;
    public int VfxPort => transport?.VfxPort ?? 0;
    public int TargetHz { get => policy.TargetHz; set => policy.TargetHz = value; }
    public int MaxCrowdBodies { get => crowdScheduler.MaxBodies; set => crowdScheduler.MaxBodies = value; }
    public CrowdStreamOptions CrowdOptions { get; set; } = new(CrowdWrinkleMode.Disabled);
    public CrowdWrinkleMode CrowdWrinkleMode
    {
        get => CrowdOptions.WrinkleMode;
        set
        {
            if (CrowdOptions.WrinkleMode == value) return;
            CrowdOptions = CrowdOptions with { WrinkleMode = value };
            activeWrinkleEntities.Clear();
        }
    }
    public bool CrowdWrinklesEnabled => CrowdOptions.WrinklesEnabled;
    public int MaxActiveVfx { get => vfxTracker.MaxActive; set => vfxTracker.MaxActive = value; }
    public CrowdTierCounts CrowdCounts => crowdScheduler.LastCounts;
    public VfxTrackerStats VfxStats => vfxTracker.LastStats;
    public int LayoutVfxCount => pier?.VfxList.Length ?? 0;
    public string VfxRuntimeStatus { get; private set; } = "idle";
    public long DedupSkipped => policy.DedupSkipped;
    public long BackpressureSkipped => policy.BackpressureSkipped;
    public long PoseFallbackCount => Volatile.Read(ref poseFallbackCount);
    public int MovingBgPartsCount => movingBgParts.Count;
    public long LayoutHashCollisions => Volatile.Read(ref layoutHashCollisions);
    public bool LastSkip3D => lastSkip3D;
    public uint SceneEpoch => (uint)Volatile.Read(ref sceneEpoch);
    public void AttachBridge(SharedFrameBridge? bridge) => feedbackBridge = bridge;
    public void SetSkip3DProvider(Func<bool>? provider) => skip3DProvider = provider;
    public (ChannelSample State, ChannelSample Layout) Snapshot() => transport?.Snapshot() ?? default;
    public ChannelSample CrowdSnapshot() => transport?.CrowdSnapshot() ?? default;
    public ChannelSample VfxSnapshot() => transport?.VfxSnapshot() ?? default;
    private long sequence, lastConnection, lastCrowdConnection, lastVfxConnection;
    private ulong crowdFrameIndex, crowdSequence, vfxSequence;
    private bool pendingCrowdEpochReset;
    private long lastPierCapture;
    private int stablePierScans;
    private long lastVfxCaptureTick;
    private long lastCaptureStats;
    private long poseFallbackCount;
    private long layoutHashCollisions;
    private bool lastSkip3D;
    private int layoutScans;
    private double layoutScanMs, maxLayoutScanMs;
    private PierSnapshot? pier;
    private Frame? latest;
    private ProbeIndex? probes;
    private long lastSkyLog;
    private (string? Status, int? Weather, int? Primary, int? Secondary, string? EnvStatus) loggedSky;
    public Frame? RecentCamera => latest is { } frame && transport is { Connected: true } sender &&
        frame.CanReuse(currentTerritory, sceneEpoch, sender.Connections, lastConnection, Samples.NowUs)
        ? frame : null;

    public (Frame Camera, PierSnapshot Scene)? Environment()
    {
        if (!client.IsLoggedIn || condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51])
            return null;
        var territory = client.TerritoryType;
        if (territory == 0) return null;
        if (RecentCamera is { } frame && frame.territoryId == territory && pier != null)
            return (frame with { actors = null }, pier);

        // A standalone native capture has no wire sequence or scene epoch.
        var layout = FindLayoutResource(territory);
        var level = layout?.LastIndexOf("/level/", StringComparison.Ordinal) ?? -1;
        if (ReadPier(territory, 0, level > 0 ? layout![..level] : null, out var standalone) is not { } items ||
            ReadCamera(territory, Samples.NowUs, layout, false, standalone) is not { } camera)
            return null;
        return (camera, items);
    }

    private uint currentTerritory;
    private long sceneEpoch;
    private string? terrainRoot, layoutResource;
    private int nextActorId;
    public bool LivePoseEnabled { get; set; } = true;
    public bool DiagnosticSamples { get; set; }
    private long lastDiagnosticSample;
    private long lastLayoutDiagnostic;
    private readonly Dictionary<ulong, int> actorIds = [];
    private readonly Dictionary<int,(long Tick,nint Draw,string? Value)> appearances = [];

    private struct CrowdNativeRef
    {
        public ulong EntityId;
        public ulong OwnerEntityId;
        public nint NativeObjectPtr;
        public nint DrawObjectPtr;
        public Vector3 LogicalPos;
        public float LogicalYaw;
        public CrowdEntityKind Kind;
        public bool IsCharacter;
    }

    private struct CrowdAppearanceCache
    {
        public long Tick;
        public double NextRefreshMs;
        public nint DrawPtr;
        public ulong BoneTableHash;
        public ulong AppearanceHash;
        public byte[]? JsonUtf8;
        public ushort RaceSexId;
        public byte ModelType;
    }

    private struct FrameObjectEntry
    {
        public ulong GameObjectId;
        public uint EntityId;
        public uint OwnerId;
        public nint Address;
        public Vector3 Position;
        public float Rotation;
        public ObjectKind ObjectKind;
        public bool IsCharacter;
    }

    private readonly List<FrameObjectEntry> frameObjectsScratch = new(256);
    private readonly List<CrowdCandidate> crowdCandidates = new(128);
    private readonly List<CrowdNativeRef> crowdNativeRefs = new(128);
    private readonly List<CrowdScheduledItem> crowdDue = new(64);
    private readonly List<ulong> crowdRemoved = new(64);
    private readonly HashSet<nint> seenDrawObjects = new(128);
    private readonly Dictionary<uint, ulong> entityIdLookup = new(128);
    private readonly Dictionary<ulong, CrowdAppearanceCache> crowdAppearances = new(128);
    private readonly Dictionary<ulong, ulong> sentCrowdAppearanceHashes = new(128);
    private readonly Dictionary<ulong, ulong> activeAttachmentOwners = new(128);
    private readonly HashSet<ulong> seenAttachmentsThisFrame = new(64);
    private readonly List<ulong> attachmentRemoveScratch = new(64);
    private readonly HashSet<ulong> activeWrinkleEntities = new(64);

    private readonly Dictionary<ulong, int> layoutIds = new(4096);
    private int nextLayoutId;
    private readonly Dictionary<ulong, int> lineIds = new(64);
    private int nextLineId;
    private readonly Dictionary<ulong, int> vfxLayoutIds = new(256);
    private int nextVfxLayoutId;
    private readonly Dictionary<int, PierItem> pierFoundScratch = new(4096);
    private readonly Dictionary<int, LineLight> pierLinesScratch = new(64);
    private readonly Dictionary<int, VfxLayoutItem> pierVfxsScratch = new(256);
    private readonly HashSet<nint> pierSeenVfxPtrsScratch = new(256);
    private readonly HashSet<nint> pierVisitedScratch = new(8192);
    private readonly Dictionary<int, BgPartScanDescriptor> pierBgDescriptorsScratch = new(4096);
    private readonly HashSet<nint> pierBgInstancePtrsScratch = new(4096);
    private readonly HashSet<nint> pierSeenBgObjectsScratch = new(4096);
    private readonly List<PierItem> movingBgDeltaScratch = new(128);
    private readonly List<PierItem> movingBgAppearedScratch = new(32);
    private readonly List<int> movingBgRemovedScratch = new(32);
    private readonly List<WatchedTimelineGroup> pierWatchedGroupsScratch = new(64);
    private readonly HashSet<int> loggedSkeletalBgParts = new(64);
    private readonly MovingBgPartTracker movingBgParts = new();
    private readonly List<nint> sceneWorldStackScratch = new(512);
    private readonly HashSet<nint> sceneWorldVisitedScratch = new(512);
    private readonly Dictionary<nint, string> bgModelPathCache = new(512);
    private readonly Dictionary<nint, PierItem> committedOutdoorOrphans = new(128);
    private readonly Dictionary<nint, PierItem> pendingOutdoorOrphans = new(128);
    private int outdoorOrphanCursor;
    private double nextOutdoorOrphanSweepSec;

    private struct RawWorldVfxEntry
    {
        public ulong Id;
        public string Path;
        public Vector3 Position;
        public Quaternion Rotation;
        public Vector3 Scale;
        public Vector4 Color;
        public float Speed;
        public int ActorCaster;
        public int StaticCaster;
        public int ActorTarget;
        public int StaticTarget;
        public bool IsVisible;
        public bool IsFadingOut;
    }

    private readonly List<RawWorldVfxEntry> cachedWorldVfxScratch = new(128);
    private long lastSceneWorldWalkTick;
    private bool cachedWorldVfxAuthoritative;
    private const ulong HousingLayoutKeySentinel = ulong.MaxValue;
    private readonly List<PierItem> pierItemsSortScratch = new(4096);
    private readonly List<LineLight> pierLinesSortScratch = new(64);
    private readonly List<VfxLayoutItem> pierVfxsSortScratch = new(256);
    private static readonly Comparison<PierItem> ComparePierItemById = static (a, b) => a.id.CompareTo(b.id);
    private static readonly Comparison<LineLight> CompareLineLightById = static (a, b) => a.id.CompareTo(b.id);
    private static readonly Comparison<VfxLayoutItem> CompareVfxLayoutById = static (a, b) => a.id.CompareTo(b.id);
    private readonly HashSet<nint> layoutVfxObjects = new(256);
    private readonly List<VfxSample> vfxSamplesScratch = new(512);
    private readonly List<LiveVfx.RawVfxSample> rawActorVfxScratch = new(512);
    private readonly HashSet<nint> vfxVisitedScratch = new(512);
    private readonly List<nint> vfxStackScratch = new(512);
    private readonly Dictionary<nint, string> vfxPathCache = new(256);
    private readonly Dictionary<ulong, Vector3> vfxEntityPosLookup = new(128);

    public void Start(int port = SceneCommand.DefaultPort)
    {
        if (Port == port) return;
        Stop();
        transport = new(port, e => log.Error(e, "RenderLab 场景发送异常停止"));
        framework.Update += Capture;
    }

    public void Stop()
    {
        if (transport is not { } active) return;
        framework.Update -= Capture;
        transport = null;
        active.Dispose();
        lastConnection = 0;
        lastCrowdConnection = 0;
        lastVfxConnection = 0;
        lastPierCapture = lastCaptureStats = 0;
        stablePierScans = 0;
        lastVfxCaptureTick = 0;
        policy.Reset();
        ResetCrowdState();
        ResetVfxState();
        poseBuilder.Discard();
        appearanceBuilder.Discard();
        vfxBuilder.Discard();
        layoutScans = 0;
        layoutScanMs = maxLayoutScanMs = 0;
        pier = null;
        probes = null;
        currentTerritory = 0;
        latest = null;
        terrainRoot = null;
        layoutResource = null;
        layoutIds.Clear();
        lineIds.Clear();
        vfxLayoutIds.Clear();
        layoutVfxObjects.Clear();
        vfxPathCache.Clear();
        bgModelPathCache.Clear();
        loggedSkeletalBgParts.Clear();
        committedOutdoorOrphans.Clear();
        pendingOutdoorOrphans.Clear();
        outdoorOrphanCursor = 0;
        nextOutdoorOrphanSweepSec = 0;
        cachedWorldVfxScratch.Clear();
        lastSceneWorldWalkTick = 0;
        cachedWorldVfxAuthoritative = false;
        movingBgParts.Clear();
        nextLayoutId = 0;
        nextLineId = 0;
        nextVfxLayoutId = 0;
        Interlocked.Exchange(ref poseFallbackCount, 0);
        Interlocked.Exchange(ref layoutHashCollisions, 0);
        lastSkip3D = false;
        actorIds.Clear();
        appearances.Clear();
    }

    public void Dispose() => Stop();

    private void ResetVfxState()
    {
        vfxTracker.ResetEpoch();
        vfxSamplesScratch.Clear();
        rawActorVfxScratch.Clear();
        vfxVisitedScratch.Clear();
        vfxStackScratch.Clear();
        vfxEntityPosLookup.Clear();
        lastVfxCaptureTick = 0;
        VfxRuntimeStatus = "idle";
    }

    private void ResetCrowdState()
    {
        crowdScheduler.Reset();
        crowdCandidates.Clear();
        crowdNativeRefs.Clear();
        crowdDue.Clear();
        crowdRemoved.Clear();
        seenDrawObjects.Clear();
        entityIdLookup.Clear();
        crowdAppearances.Clear();
        sentCrowdAppearanceHashes.Clear();
        activeAttachmentOwners.Clear();
        seenAttachmentsThisFrame.Clear();
        attachmentRemoveScratch.Clear();
        activeWrinkleEntities.Clear();
        poseScratch.ClearWrinkleCache();
        crowdFrameIndex = 0;
        pendingCrowdEpochReset = true;
    }

    private unsafe void Capture(IFramework _)
    {
        if (transport is not { AnyConnected: true } sender) return;
        var now = Stopwatch.GetTimestamp();
        var captureUs = Samples.NowUs;
        uint territory = client.IsLoggedIn && !condition[ConditionFlag.BetweenAreas] && !condition[ConditionFlag.BetweenAreas51]
            ? client.TerritoryType : 0u;
        // A same-map reload can occur while the state socket is disconnected.
        var connection = sender.Connections;
        var crowdConnection = sender.CrowdConnections;
        var vfxConnection = sender.VfxConnections;
        var stateChanged = territory != currentTerritory || connection != lastConnection;
        var crowdReset = territory != currentTerritory || crowdConnection != lastCrowdConnection;
        var vfxEpochChanged = territory != currentTerritory;
        var vfxReconnected = vfxConnection != lastVfxConnection;

        // Read live UE consumer feedback (applied seq + tick mean us) if profile SHM is available.
        long ueAppliedSeq = -1, ueTickMeanUs = -1;
        if (!stateChanged && feedbackBridge is { IsMapped: true })
        {
            Span<long> ue = stackalloc long[48];
            Span<long> marker = stackalloc long[6];
            if (feedbackBridge.ReadProfile(ue, marker, out long _))
            {
                var utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (utc - ue[1] is >= 0 and < 2000 && ue[2] == sender.Port && ue[8] == 1)
                {
                    if (ue[5] == sceneEpoch && ue[6] > 0) ueAppliedSeq = ue[6];
                    if (ue[32] > 0) ueTickMeanUs = ue[32];
                }
            }
        }

        var channelState = sender.Connected
            ? sender.Snapshot().State
            : sender.CrowdConnected ? sender.CrowdSnapshot() : sender.VfxSnapshot();
        if (!policy.ShouldSample(captureUs, channelState, stateChanged || crowdReset || vfxEpochChanged || vfxReconnected, ueAppliedSeq, ueTickMeanUs))
            return;
        policy.RecordSampled(captureUs);

        if (crowdReset)
        {
            lastCrowdConnection = crowdConnection;
            ResetCrowdState();
        }
        if (vfxEpochChanged)
        {
            lastVfxConnection = vfxConnection;
            ResetVfxState();
        }
        else if (vfxReconnected)
        {
            lastVfxConnection = vfxConnection;
            vfxTracker.RequestFullSnapshot();
        }

        if (stateChanged)
        {
            latest = null;
            policy.Reset();
            policy.RecordSampled(captureUs);
            lastSkyLog = 0;
            lastConnection = connection;
            currentTerritory = territory;
            ++sceneEpoch;
            actorIds.Clear();
            appearances.Clear();
            layoutIds.Clear();
            lineIds.Clear();
            vfxLayoutIds.Clear();
            layoutVfxObjects.Clear();
            bgModelPathCache.Clear();
            loggedSkeletalBgParts.Clear();
            committedOutdoorOrphans.Clear();
            pendingOutdoorOrphans.Clear();
            outdoorOrphanCursor = 0;
            nextOutdoorOrphanSweepSec = 0;
            cachedWorldVfxScratch.Clear();
            lastSceneWorldWalkTick = 0;
            cachedWorldVfxAuthoritative = false;
            movingBgParts.Clear();
            nextLayoutId = 0;
            nextLineId = 0;
            nextVfxLayoutId = 0;
            pier = null;
            probes = null;
            lastPierCapture = 0;
            stablePierScans = 0;
            layoutResource = FindLayoutResource(territory);
            int level = layoutResource?.LastIndexOf("/level/",StringComparison.Ordinal) ?? -1;
            terrainRoot = level>0 ? layoutResource![..level] : null;
            if (territory == 0 && sender.Connected) sender.PublishLayout(new(0,sceneEpoch,null,[],[]));
        }
        if (territory == 0)
        {
            if (sender.Connected)
            {
                var idle = new Frame(1, 0, 0, sceneEpoch:sceneEpoch, captureUs:captureUs,
                    skyStatus:client.IsLoggedIn ? "between-areas" : "logged-out");
                if (policy.ShouldPublish(idle, captureUs, stateChanged))
                    sender.Publish(idle with { seq = ++sequence }, captureUs);
            }
            if (sender.CrowdConnected && pendingCrowdEpochReset)
            {
                poseBuilder.BeginPoseFrame(++crowdSequence, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    (uint)sceneEpoch, 0, CrowdFrameFlags.EpochReset, 1024);
                sender.PublishCrowdPose(poseBuilder.Finish(), captureUs);
                pendingCrowdEpochReset = false;
            }
            if (sender.VfxConnected)
            {
                var vfxNowSec = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                if (vfxTracker.Step([], Vector3.Zero, 0, vfxNowSec, (uint)sceneEpoch, 0,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), vfxBuilder))
                {
                    vfxBuilder.SetSequence(++vfxSequence);
                    sender.PublishVfx(vfxBuilder.Finish(), captureUs);
                }
            }
            return;
        }
        var nowSec = now / (double)Stopwatch.Frequency;
        var hasRefPos = TryGetReferencePosition(out var refPos);
        var vfxConnected = sender.VfxConnected;
        var runVfx = false;
        if (vfxConnected)
        {
            bool vfxResync = sender.TakeVfxResyncNeeded();
            if (vfxResync) vfxTracker.RequestFullSnapshot();
            runVfx = vfxEpochChanged || vfxReconnected || vfxResync || lastVfxCaptureTick == 0 ||
                Stopwatch.GetElapsedTime(lastVfxCaptureTick, now).TotalMilliseconds >= LayoutIdentityHash.VfxCaptureMinIntervalMs;
        }
        var pierIntervalMs = LayoutIdentityHash.PierScanIntervalMs(stablePierScans);
        if (sender.Connected && (lastPierCapture == 0 || Stopwatch.GetElapsedTime(lastPierCapture, now).TotalMilliseconds >= pierIntervalMs))
        {
            lastPierCapture = now;
            var started = Stopwatch.GetTimestamp();
            var scanUs = Samples.NowUs;
            var next = ReadPier(territory, sceneEpoch, terrainRoot, out probes, frameNow: now, nowSec: nowSec, collectWorldVfx: runVfx, isInitialScan: pier is null);
            if (next is not null)
            {
                movingBgParts.SetWatchedGroups(pierWatchedGroupsScratch);
                var reconcile = movingBgParts.ReconcileFullScan(
                    pier, next, pierBgDescriptorsScratch, pierBgInstancePtrsScratch, refPos, hasRefPos, nowSec, movingBgDeltaScratch);
                if (reconcile == FullScanReconcileResult.PublishFullAndResetBackoff)
                {
                    pier = next;
                    stablePierScans = 0;
                    sender.PublishLayout(next);
                }
                else
                {
                    pier = next;
                    if (stablePierScans < LayoutIdentityHash.SteadyScanThreshold)
                        stablePierScans++;
                    if (movingBgDeltaScratch.Count > 0)
                        sender.PublishLayoutDelta(territory, sceneEpoch, movingBgDeltaScratch.ToArray());
                }
            }
            sender.RecordScan(scanUs);
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            layoutScans++;
            layoutScanMs += elapsed;
            maxLayoutScanMs = Math.Max(maxLayoutScanMs, elapsed);
            if (Stopwatch.GetElapsedTime(lastCaptureStats, now).TotalSeconds >= 5)
            {
                log.Debug($"UE layout territory={territory} instances={pier?.instances.Length ?? 0} scans={layoutScans} mean_ms={layoutScanMs/layoutScans:F2} max_ms={maxLayoutScanMs:F2} movingBg={movingBgParts.Count} watchedGroups={movingBgParts.WatchedGroupCount} collisions={LayoutHashCollisions} poseFallback={PoseFallbackCount} skip3D={lastSkip3D}");
                lastCaptureStats = now;
                layoutScans = 0;
                layoutScanMs = maxLayoutScanMs = 0;
            }
        }
        else if (sender.Connected && pier is not null)
        {
            CaptureFastLaneAndSentinel(sender, territory, refPos, hasRefPos, nowSec, ueTickMeanUs);
        }
        captureUs = Samples.NowUs;
        var crowdConnected = sender.CrowdConnected;
        var camForward = Vector3.Zero;
        var hasCamForward = false;
        if (sender.Connected)
        {
            var frame = ReadCamera(territory, captureUs, layoutResource, true, probes, includeLegacyActors: !crowdConnected);
            if (frame == null)
            {
                latest = null;
            }
            else
            {
                if (frame.position is { Length: 3 } cp && frame.lookAt is { Length: 3 } cl)
                {
                    camForward = new Vector3(cl[0] - cp[0], cl[1] - cp[1], cl[2] - cp[2]);
                    hasCamForward = camForward.LengthSquared() > 1e-6f;
                }
                // Bound logging during alternating empty/unstable reads.
                var summary = (frame.skyStatus, frame.weatherId, frame.sky?.primary.id, frame.sky?.secondary?.id, frame.weather?.status);
                if (lastSkyLog == 0 || (summary != loggedSky && Stopwatch.GetElapsedTime(lastSkyLog, now).TotalMilliseconds >= 500))
                {
                    loggedSky = summary;
                    lastSkyLog = now;
                    log.Debug($"RenderLab sky territory={territory} epoch={sceneEpoch} client={frame.skyClient} " +
                        $"status={frame.skyStatus} weather={frame.weatherId} prev={frame.weather?.prevWeatherId} next={frame.weather?.nextWeatherId} " +
                        $"envStatus={frame.weather?.status} rain={frame.weather?.rain} wet={frame.weather?.wetness} " +
                        $"transition={frame.environmentTransitionProgress} probes={frame.envProbes?.Length ?? 0} " +
                        $"primary={frame.sky?.primary} secondary={frame.sky?.secondary} phase={frame.sky?.phase} key={frame.keyLightSource}");
                }
                if (policy.ShouldPublish(frame, captureUs, stateChanged))
                {
                    var published = frame with { seq = ++sequence };
                    latest = published;
                    sender.Publish(published, captureUs);
                    if (DiagnosticSamples && Stopwatch.GetElapsedTime(lastDiagnosticSample,now).TotalSeconds>=3)
                    {
                        lastDiagnosticSample=now;
                        // Local developer log, opt-in; no character names, network
                        // traffic, screenshots, or game assets are captured.
                        log.Information("UE sample "+JsonSerializer.Serialize(published));
                    }
                }
                else if (latest is { } previous)
                {
                    latest = previous with { captureUs = captureUs };
                }
            }
        }
        if (crowdConnected || runVfx)
        {
            CollectFrameObjects(collectCrowdEntries: crowdConnected, collectVfxPositions: runVfx);
        }
        if (crowdConnected)
        {
            if (!hasCamForward)
                hasCamForward = TryReadCameraForward(out camForward);
            CaptureCrowd(sender, territory, captureUs, camForward, hasCamForward);
        }
        if (runVfx)
        {
            lastVfxCaptureTick = now;
            CaptureVfx(sender, territory, captureUs, frameNow: now, nowSec: nowSec);
        }
    }

    private static unsafe bool TryReadCameraForward(out Vector3 forward)
    {
        forward = Vector3.Zero;
        var manager = CameraManager.Instance();
        var camera = manager == null ? null : manager->GetActiveCamera();
        if (camera == null) return false;
        var scene = &camera->CameraBase.SceneCamera;
        var eye = scene->Object.Position;
        var look = scene->LookAtVector;
        var delta = new Vector3(look.X - eye.X, look.Y - eye.Y, look.Z - eye.Z);
        if (!float.IsFinite(delta.X) || !float.IsFinite(delta.Y) || !float.IsFinite(delta.Z) || delta.LengthSquared() <= 1e-6f)
            return false;
        forward = delta;
        return true;
    }

    private unsafe Frame? ReadCamera(uint territory, long captureUs, string? layout, bool publish, ProbeIndex? index, bool includeLegacyActors = true)
    {
        var manager = CameraManager.Instance();
        var camera = manager == null ? null : manager->GetActiveCamera();
        if (camera == null) return null;
        var scene = &camera->CameraBase.SceneCamera;
        var render = scene->RenderCamera;
        if (render == null) return null;
        var eye = scene->Object.Position;
        var look = scene->LookAtVector;
        var pos = new[] { eye.X, eye.Y, eye.Z };
        var target = new[] { look.X, look.Y, look.Z };
        var aspect = render->AspectRatio;
        var fov = render->FoV * (180f / MathF.PI);
        if (!pos.All(float.IsFinite) || !target.All(float.IsFinite) || !float.IsFinite(fov) || !float.IsFinite(aspect)) return null;
        var environment = EnvManager.Instance();
        var seconds = environment == null ? float.NaN : (float)environment->DayTimeSeconds;
        var sdkRainRaw = environment == null ? float.NaN : environment->EnvState.Rain;
        float? sdkRain = float.IsFinite(sdkRainRaw) && sdkRainRaw is >= 0f and <= 1f ? sdkRainRaw : null;
        var ray=environment==null ? null : LiveLightDirection.Copy();
        var sky = environment == null ? new LiveSky.Result("no-environment") : LiveSky.Copy();
        var extraEnv = environment == null ? new LiveEnvState.Result("no-environment") : LiveEnvState.Copy((nint)environment);
        var progress = environment == null ? float.NaN : environment->TransitionProgress;
        int? weather = environment == null ? null : environment->ActiveWeather;
        float? rain = extraEnv.Extra?.RainIntensity is { } verifiedRain
            ? Math.Clamp(verifiedRain, 0f, 1f)
            : sdkRain;
        var (probe, envProbes) = ReadProbes(environment, index, new(eye.X, eye.Y, eye.Z), weather);
        var weatherState = ReadWeatherState(environment, weather, progress, sdkRain, extraEnv);
        return new Frame(1, 0, territory, pos, target, fov, aspect, publish ? (includeLegacyActors ? CaptureActors() : []) : null,
            float.IsFinite(seconds) && seconds >= 0 && seconds < 86400 ? seconds : null,
            weather,
            rain,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), publish ? sceneEpoch : 0,ray,ray is null ? null : "shadow-camera",
            sky.Sky, layout, captureUs, sky.Status, sky.Client, progress is >= 0 and <= 1 ? progress : null,
            probe, envProbes, weatherState);
    }

    private unsafe WeatherState? ReadWeatherState(EnvManager* environment, int? weather, float progress,
        float? sdkRain, LiveEnvState.Result extraEnv)
    {
        if (environment == null || !weather.HasValue) return null;

        float? activeTransitionTime = float.IsFinite(environment->ActiveTransitionTime) && environment->ActiveTransitionTime > 0f
            ? environment->ActiveTransitionTime
            : (float.IsFinite(environment->TransitionTime) && environment->TransitionTime > 0f ? environment->TransitionTime : null);
        float? currentTransitionTime = float.IsFinite(environment->CurrentTransitionTime) && environment->CurrentTransitionTime >= 0f
            ? environment->CurrentTransitionTime
            : null;

        int? nextWeatherId = null, weatherOverride = null;
        float? fadeTimeLeft = null, fadeLength = null;
        var wm = WeatherManager.Instance();
        if (wm != null)
        {
            if (wm->WeatherOverride != 0) weatherOverride = wm->WeatherOverride;
            var idx = wm->WeatherIndex;
            if (idx < wm->Weathers.Length)
            {
                ref var sw = ref wm->Weathers[idx];
                if (sw.NextWeatherId != 0) nextWeatherId = sw.NextWeatherId;
                if (float.IsFinite(sw.DaytimeFadeTimeLeft) && sw.DaytimeFadeTimeLeft >= 0f)
                    fadeTimeLeft = sw.DaytimeFadeTimeLeft;
                if (float.IsFinite(sw.DaytimeFadeLength) && sw.DaytimeFadeLength > 0f)
                    fadeLength = sw.DaytimeFadeLength;
            }
        }

        float? weatherWetness = null, swimmingWetness = null;
        bool? isCoveredFromRain = null;
        if (objects.LocalPlayer is { Address: not 0 } lp)
        {
            var draw = ((NativeObject*)lp.Address)->DrawObject;
            if (draw != null && draw->GetObjectType() == ObjectType.CharacterBase)
            {
                var cb = (CharacterBase*)draw;
                if (float.IsFinite(cb->WeatherWetness) && cb->WeatherWetness is >= 0f and <= 1f)
                    weatherWetness = cb->WeatherWetness;
                if (float.IsFinite(cb->SwimmingWetness) && cb->SwimmingWetness is >= 0f and <= 1f)
                    swimmingWetness = cb->SwimmingWetness;
                isCoveredFromRain = cb->IsCoveredFromRain;
            }
        }

        return LiveEnvState.BuildWeatherState(
            weather,
            progress is >= 0f and <= 1f ? progress : null,
            activeTransitionTime,
            currentTransitionTime,
            sdkRain,
            nextWeatherId,
            weatherOverride,
            fadeTimeLeft,
            fadeLength,
            weatherWetness,
            swimmingWetness,
            isCoveredFromRain,
            extraEnv);
    }

    private static unsafe (EnvProbe Probe, EnvProbeEntry[]? Nearby) ReadProbes(
        EnvManager* environment, ProbeIndex? index, System.Numerics.Vector3 eye, int? weather)
    {
        if (environment == null || index == null) return (ProbeIndex.Unavailable, null);
        var current = environment->EnvSpace;
        var scene = environment->EnvScene;
        ReadOnlySpan<byte> source = scene == null ? [] : scene->WeatherIds;
        Span<byte> copy = stackalloc byte[source.Length];
        source.CopyTo(copy);

        Span<nint> activeLocations = stackalloc nint[256];
        int locationCount = 0;
        if (scene != null && scene->Locations != null && scene->LocationCount > 0)
        {
            var count = (int)Math.Min(scene->LocationCount, (uint)activeLocations.Length);
            for (int i = 0; i < count; i++)
            {
                var ptr = (nint)scene->Locations[i];
                if (ptr != 0) activeLocations[locationCount++] = ptr;
            }
        }

        var result = index.Select((nint)current, copy);
        var nearby = index.SelectNearby((nint)current, eye, activeLocations[..locationCount]);
        return environment->EnvSpace == current && environment->EnvScene == scene &&
            environment->ActiveWeather == weather && source.SequenceEqual(copy)
            ? (result, nearby) : (ProbeIndex.Unavailable, null);
    }

    private string? FindLayoutResource(uint territory)
    {
        if (territory == 0 || !data.GetExcelSheet<TerritoryType>().TryGetRow(territory,out var row)) return null;
        var bg = row.Bg.ToString();
        var level = bg.LastIndexOf("/level/",StringComparison.Ordinal);
        if (level <= 0) return null;
        if (!bg.StartsWith("bg/",StringComparison.Ordinal)) bg="bg/"+bg;
        return bg.EndsWith(".lvb",StringComparison.Ordinal) ? bg : bg+".lvb";
    }

    private static bool AllFinite(ReadOnlySpan<float> values)
    {
        for (int i = 0; i < values.Length; i++)
            if (!float.IsFinite(values[i])) return false;
        return true;
    }

    private unsafe bool Is3DRenderingSkipped()
    {
        if (skip3DProvider != null && skip3DProvider()) return true;
        var rm = RenderManager.Instance();
        return rm != null && rm->Is3DRenderingDisabled;
    }

    private static unsafe bool IsDrawObjectVisible(
        DrawObject* draw,
        NativeObject* nativeObj,
        bool isLocalPlayer,
        bool isAttachmentHidden,
        bool skip3D)
    {
        if (draw == null || isAttachmentHidden) return false;
        if (!skip3D) return draw->IsVisible;

        bool hasNative = nativeObj != null;
        uint renderFlags = hasNative ? (uint)nativeObj->RenderFlags : 0u;
        bool readyToDraw = hasNative && !isLocalPlayer &&
            (renderFlags & SceneVisibilityPolicy.GameObjectRenderFlagModelHidden) == 0 &&
            nativeObj->IsReadyToDraw();
        return SceneVisibilityPolicy.IsDrawObjectVisible(
            hasDrawObject: true,
            drawFlags: draw->Flags,
            hasNativeObject: hasNative,
            nativeReadyToDraw: readyToDraw,
            nativeRenderFlags: renderFlags,
            isLocalPlayer: isLocalPlayer,
            isAttachmentHidden: false,
            skip3D: true);
    }

    private static bool TryComputeTransformMatrix(Vector3 pos, Quaternion rot, Vector3 scale, Span<float> dst12)
    {
        float qLenSq = rot.X * rot.X + rot.Y * rot.Y + rot.Z * rot.Z + rot.W * rot.W;
        if (!float.IsFinite(qLenSq) || qLenSq is < 0.9f or > 1.1f) return false;
        var m = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rot);
        dst12[0] = m.M11; dst12[1] = m.M12; dst12[2] = m.M13;
        dst12[3] = m.M21; dst12[4] = m.M22; dst12[5] = m.M23;
        dst12[6] = m.M31; dst12[7] = m.M32; dst12[8] = m.M33;
        dst12[9] = pos.X; dst12[10] = pos.Y; dst12[11] = pos.Z;
        return AllFinite(dst12) && MathF.Abs(m.GetDeterminant()) >= .0001f;
    }

    private static int ResolveUniqueId<TValue>(
        Dictionary<int, TValue> target,
        Dictionary<ulong, int> idTable,
        ref int nextId,
        ulong baseHash,
        nint instancePtr,
        ref int collisions)
    {
        if (!idTable.TryGetValue(baseHash, out var id))
            idTable[baseHash] = id = ++nextId;
        if (!target.ContainsKey(id)) return id;

        collisions++;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            var disambiguated = LayoutIdentityHash.DisambiguateCollision(baseHash, instancePtr, attempt);
            if (!idTable.TryGetValue(disambiguated, out id))
                idTable[disambiguated] = id = ++nextId;
            if (!target.ContainsKey(id)) return id;
        }
        return id;
    }

    private unsafe string? TryReadSdkBgModelPath(ModelResourceHandle* handle)
    {
        if (handle == null) return null;
        nint key = (nint)handle;
        if (bgModelPathCache.TryGetValue(key, out var cached)) return cached;
        var span = handle->FileName.AsSpan();
        if (span.Length is < 8 or > 260) return null;
        for (int i = 0; i < span.Length; i++)
            if (span[i] is < 0x20 or > 0x7E) return null;
        var path = Encoding.ASCII.GetString(span);
        if ((!path.StartsWith("bg/", StringComparison.Ordinal) && !path.StartsWith("bgcommon/", StringComparison.Ordinal)) ||
            !path.EndsWith(".mdl", StringComparison.Ordinal))
            return null;
        if (bgModelPathCache.Count >= 4096) bgModelPathCache.Clear();
        bgModelPathCache[key] = path;
        return path;
    }

    private unsafe bool TryGetReferencePosition(out Vector3 pos)
    {
        if (objects.LocalPlayer is { } lp)
        {
            var p = lp.Position;
            if (float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z))
            {
                pos = p;
                return true;
            }
        }
        var manager = CameraManager.Instance();
        var camera = manager == null ? null : manager->GetActiveCamera();
        if (camera != null)
        {
            var eye = camera->CameraBase.SceneCamera.Object.Position;
            if (float.IsFinite(eye.X) && float.IsFinite(eye.Y) && float.IsFinite(eye.Z))
            {
                pos = new Vector3(eye.X, eye.Y, eye.Z);
                return true;
            }
        }
        pos = Vector3.Zero;
        return false;
    }

    /// <summary>
    /// Reads the runtime transform of a <c>BgPartsLayoutInstance</c>, preferring the live
    /// <c>BgObject</c> scene-graph transform (<c>Position/Rotation/Scale</c> in world space,
    /// identical coordinate basis to <c>GetTransformImpl()</c> and <c>CollectOrphanWorldBgObjects</c>)
    /// so Timeline/ActionController animations that drive <c>BgObject</c> directly are captured
    /// immediately without waiting for layout-layer writeback.
    /// </summary>
    private static unsafe bool TryReadBgPartTransform(BgPartsLayoutInstance* bg, Span<float> dst12)
    {
        var tr = bg->GetTransformImpl();
        var bgGfx = bg->GraphicsObject;
        if (bgGfx != null)
        {
            Vector3 gfxPos = bgGfx->Position;
            Quaternion gfxRot = bgGfx->Rotation;
            Vector3 gfxScale = bgGfx->Scale;
            bool gfxDegenerateIdentity =
                tr != null &&
                gfxPos == Vector3.Zero &&
                gfxRot == Quaternion.Identity &&
                gfxScale == Vector3.One &&
                tr->Translation.LengthSquared() > 1e-4f;
            if (!gfxDegenerateIdentity && TryComputeTransformMatrix(gfxPos, gfxRot, gfxScale, dst12))
                return true;
        }
        return tr != null && TryComputeTransformMatrix(tr->Translation, tr->Rotation, tr->Scale, dst12);
    }

    private unsafe void TryLogSkeletalBgPart(int layoutId, string modelPath, BgObject* bgGfx)
    {
        if (bgGfx == null) return;
        var animData = bgGfx->LoadedAnimationData;
        if (animData == null || animData->RenderSkeleton == null) return;
        if (!loggedSkeletalBgParts.Add(layoutId)) return;

        var skel = animData->RenderSkeleton;
        int boneCount = 0;
        int partialCount = skel->PartialSkeletonCount;
        if (partialCount is >= 1 and <= 32 && skel->PartialSkeletons != null)
        {
            for (int p = 0; p < partialCount; p++)
            {
                var pose = skel->PartialSkeletons[p].GetHavokPose(0);
                if (pose != null && pose->Skeleton != null)
                {
                    int len = pose->Skeleton->Bones.Length;
                    if (len is > 0 and <= 512) boneCount += len;
                }
            }
        }
        log.Information($"[RenderLab] Skeletal BgPart detected: layoutId={layoutId} modelPath={modelPath} boneCount={boneCount} partials={partialCount}");
    }

    private static unsafe bool IsLayoutKeyLoaded(LayoutWorld* world, ulong layoutKey)
    {
        if (layoutKey == 0UL)
            return world->GlobalLayout != null;
        if (layoutKey == HousingLayoutKeySentinel)
            return true;
        foreach (var (loadedKey, loadedLayout) in world->LoadedLayouts)
        {
            if (unchecked((ulong)loadedKey) == layoutKey && loadedLayout.Value != null)
                return true;
        }
        return false;
    }

    private unsafe void CaptureFastLaneAndSentinel(
        SceneTransport sender,
        uint territory,
        Vector3 refPos,
        bool hasRefPos,
        double nowSec,
        long ueTickMeanUs)
    {
        var world = LayoutWorld.Instance();
        if (world == null)
        {
            movingBgParts.Clear();
            return;
        }

        bool skip3D = Is3DRenderingSkipped();
        lastSkip3D = skip3D;
        movingBgDeltaScratch.Clear();
        movingBgAppearedScratch.Clear();
        movingBgRemovedScratch.Clear();

        // O(k) microsecond per-frame sentinel for < 25m SharedGroupLayoutInstance timelines and child 0x01 flips.
        PollNearTimelineGroups(world, refPos, hasRefPos, nowSec, skip3D);

        if (movingBgParts.ShouldRefresh(nowSec, ueTickMeanUs))
        {
            CaptureMovingBgParts(world, refPos, hasRefPos, nowSec, skip3D);
            movingBgParts.RecordRefresh(
                nowSec,
                movingBgDeltaScratch.Count + movingBgAppearedScratch.Count + movingBgRemovedScratch.Count);
        }

        if (movingBgDeltaScratch.Count > 0 || movingBgAppearedScratch.Count > 0 || movingBgRemovedScratch.Count > 0)
        {
            sender.PublishLayoutFastDelta(
                territory,
                sceneEpoch,
                movingBgDeltaScratch.Count > 0 ? movingBgDeltaScratch.ToArray() : null,
                movingBgAppearedScratch.Count > 0 ? movingBgAppearedScratch.ToArray() : null,
                movingBgRemovedScratch.Count > 0 ? movingBgRemovedScratch.ToArray() : null);
        }
    }

    private unsafe void PollNearTimelineGroups(
        LayoutWorld* world,
        Vector3 refPos,
        bool hasRefPos,
        double nowSec,
        bool skip3D)
    {
        if (!movingBgParts.HasWatchedGroups) return;
        Span<float> mat = stackalloc float[12];

        for (int g = movingBgParts.WatchedGroupCount - 1; g >= 0; g--)
        {
            var group = movingBgParts.GetWatchedGroup(g);
            if (!movingBgParts.IsValidGroupPtr(group.GroupPtr) || !IsLayoutKeyLoaded(world, group.LayoutKey))
            {
                movingBgParts.RemoveWatchedGroupAt(g);
                continue;
            }

            if (!MovingBgPartTracker.IsWithinPriorityRange(group.Position, refPos, hasRefPos))
                continue;

            var sg = (SharedGroupLayoutInstance*)group.GroupPtr;
            if (sg->Id.Type != InstanceType.SharedGroup)
            {
                movingBgParts.RemoveWatchedGroupAt(g);
                continue;
            }

            bool anyChildVisFlipped = false;
            for (int c = 0; c < group.Children.Count; c++)
            {
                var child = group.Children[c];
                if (!movingBgParts.IsValidInstancePtr(child.InstancePtr)) continue;
                var bg = (BgPartsLayoutInstance*)child.InstancePtr;
                if (bg->Id.Type != InstanceType.BgPart) continue;
                var bgGfx = bg->GraphicsObject;
                bool ptrMatches = bgGfx != null && (nint)bgGfx == child.GraphicsObjectPtr;
                bool nowVisible = ptrMatches && SceneVisibilityPolicy.IsBgPartVisible(true, bg->IsActive, bgGfx->Flags, skip3D);

                if (child.LastVisible && !nowVisible)
                {
                    child.LastVisible = false;
                    anyChildVisFlipped = true;
                    movingBgRemovedScratch.Add(child.LayoutId);
                    // Also remove from fast-lane tracking if currently present.
                    for (int idx = movingBgParts.Count - 1; idx >= 0; idx--)
                    {
                        if (movingBgParts.GetEntry(idx).LayoutId == child.LayoutId)
                        {
                            movingBgParts.RemoveAt(idx);
                            break;
                        }
                    }
                }
                else if (!child.LastVisible && nowVisible)
                {
                    if (TryReadBgPartTransform(bg, mat))
                    {
                        child.LastVisible = true;
                        anyChildVisFlipped = true;
                        var matCopy = new float[12];
                        mat.CopyTo(matCopy);
                        child.LastMatrix = matCopy;
                        var wireCopy = new float[12];
                        mat.CopyTo(wireCopy);
                        movingBgAppearedScratch.Add(new PierItem(
                            child.LayoutId,
                            child.ModelKey,
                            wireCopy,
                            water: false,
                            stainId: child.StainId,
                            tintRgb: child.TintRgb));
                        movingBgParts.WakeChild(group.GroupPtr, child, nowSec);
                    }
                }
            }

            byte playingIdx = sg->PlayingTimelineIndex;
            bool isPlaying = sg->TimelineObject != null &&
                             sg->IsTimelineIndexValid(playingIdx) &&
                             sg->IsTimelinePlaying(playingIdx);
            bool timelineWoke = movingBgParts.EvaluateWatchedGroupTimeline(
                g,
                playingIdx,
                isPlaying,
                nowSec,
                static child =>
                {
                    var bgPtr = (BgPartsLayoutInstance*)child.InstancePtr;
                    if (bgPtr == null || bgPtr->Id.Type != InstanceType.BgPart) return null;
                    var arr = new float[12];
                    return TryReadBgPartTransform(bgPtr, arr) ? arr : null;
                });

            if (anyChildVisFlipped && !timelineWoke)
            {
                movingBgParts.WakeWatchedGroup(group, nowSec, static child =>
                {
                    var bgPtr = (BgPartsLayoutInstance*)child.InstancePtr;
                    if (bgPtr == null || bgPtr->Id.Type != InstanceType.BgPart) return null;
                    var arr = new float[12];
                    return TryReadBgPartTransform(bgPtr, arr) ? arr : null;
                });
            }
        }
    }

    private unsafe void CaptureMovingBgParts(
        LayoutWorld* world,
        Vector3 refPos,
        bool hasRefPos,
        double nowSec,
        bool skip3D)
    {
        Span<float> mat = stackalloc float[12];

        for (int i = movingBgParts.Count - 1; i >= 0; i--)
        {
            var entry = movingBgParts.GetEntry(i);
            if (!movingBgParts.IsValidInstancePtr(entry.InstancePtr))
            {
                movingBgParts.RemoveAt(i);
                continue;
            }

            if (!IsLayoutKeyLoaded(world, entry.LayoutKey))
            {
                if (entry.LayoutKey != 0UL && entry.LayoutKey != HousingLayoutKeySentinel)
                {
                    movingBgParts.Clear();
                    return;
                }
                movingBgParts.RemoveAt(i);
                continue;
            }

            var bg = (BgPartsLayoutInstance*)entry.InstancePtr;
            if (bg->Id.Type != InstanceType.BgPart)
            {
                movingBgParts.RemoveAt(i);
                continue;
            }

            if (bg->GraphicsObject == null)
            {
                movingBgParts.HandleVisibilityLost(i, movingBgRemovedScratch);
                continue;
            }

            if ((nint)bg->GraphicsObject != entry.GraphicsObjectPtr)
            {
                movingBgParts.RemoveAt(i);
                continue;
            }

            if (!SceneVisibilityPolicy.IsBgPartVisible(true, bg->IsActive, bg->GraphicsObject->Flags, skip3D))
            {
                movingBgParts.HandleVisibilityLost(i, movingBgRemovedScratch);
                continue;
            }

            if (!movingBgParts.IsDueForFastSample(i, refPos, hasRefPos, nowSec, out bool evictBecauseFar))
            {
                if (evictBecauseFar)
                    movingBgParts.RemoveAt(i);
                continue;
            }

            if (!TryReadBgPartTransform(bg, mat))
                continue;

            if (movingBgParts.ApplyFastSample(i, mat, nowSec, refPos, hasRefPos, out var changedItem) && changedItem != null)
                movingBgDeltaScratch.Add(changedItem);
        }
    }

    private unsafe PierSnapshot? ReadPier(
        uint territory,
        long epoch,
        string? root,
        out ProbeIndex? index,
        long frameNow = 0,
        double nowSec = 0,
        bool collectWorldVfx = false,
        bool isInitialScan = false)
    {
        index = null;
        var world = LayoutWorld.Instance();
        if (world == null) return null;
        bool skip3D = Is3DRenderingSkipped();
        lastSkip3D = skip3D;
        var bindings = new ProbeIndex();
        pierFoundScratch.Clear();
        pierLinesScratch.Clear();
        pierVfxsScratch.Clear();
        pierSeenVfxPtrsScratch.Clear();
        pierVisitedScratch.Clear();
        pierBgDescriptorsScratch.Clear();
        pierBgInstancePtrsScratch.Clear();
        pierSeenBgObjectsScratch.Clear();
        pierWatchedGroupsScratch.Clear();
        var found = pierFoundScratch;
        var lines = pierLinesScratch;
        var layoutVfxs = pierVfxsScratch;
        var seenLayoutVfxPtrs = pierSeenVfxPtrsScratch;
        var visited = pierVisitedScratch;
        var bgDescriptors = pierBgDescriptorsScratch;
        var bgInstancePtrs = pierBgInstancePtrsScratch;
        var seenBgObjects = pierSeenBgObjectsScratch;
        int scanCollisions = 0;
        var now = Stopwatch.GetTimestamp();
        var diagnose = DiagnosticSamples && (lastLayoutDiagnostic == 0 ||
            Stopwatch.GetElapsedTime(lastLayoutDiagnostic, now).TotalSeconds >= 5);
        List<string>? spaces = diagnose ? [] : null;
        List<string>? lights = diagnose ? [] : null;
        if (diagnose) lastLayoutDiagnostic = now;
        void ReadInstance(ILayoutInstance* item, ulong parentHash, ulong layoutKey, int? inheritedStain, bool parentAnimated, WatchedTimelineGroup? parentGroup)
        {
                    if (item == null || !visited.Add((nint)item)) return;
                    var identityHash = LayoutIdentityHash.ExtendInstance(
                        parentHash, (uint)item->Id.Type, item->Id.InstanceKey, item->SubId, item->IndexInPool);
                    if (item->Id.Type == InstanceType.SharedGroup)
                    {
                        var group = (SharedGroupLayoutInstance*)item;
                        bool hasTimeline = group->TimelineObject != null ||
                                           group->PlayingTimelineIndex != 0 ||
                                           group->ActionController1 != null ||
                                           group->ActionController2 != null ||
                                           group->TimeLineContainer.Instances.Count > 0;
                        bool groupAnimated = parentAnimated || hasTimeline;
                        WatchedTimelineGroup? watchedGroup = parentGroup;
                        bool ownWatchedGroup = false;
                        if (hasTimeline && parentGroup == null)
                        {
                            byte playingIdx = group->PlayingTimelineIndex;
                            bool isPlaying = group->TimelineObject != null &&
                                             group->IsTimelineIndexValid(playingIdx) &&
                                             group->IsTimelinePlaying(playingIdx);
                            watchedGroup = new WatchedTimelineGroup
                            {
                                GroupPtr = (nint)group,
                                LayoutKey = layoutKey,
                                Position = group->Transform.Translation,
                                LastPlayingTimelineIndex = playingIdx,
                                LastTimelinePlaying = isPlaying,
                            };
                            ownWatchedGroup = true;
                        }
                        int? groupStain = inheritedStain;
                        if (group->StainInfo != null)
                        {
                            var resolved = StainColor.ResolveEffectiveStainId(
                                group->StainInfo->ChosenStainIndex,
                                group->StainInfo->DefaultStainIndex);
                            if (resolved.HasValue) groupStain = resolved;
                        }
                        var ordinal = 0;
                        foreach (var child in group->Instances.Instances)
                        {
                            if (child.Value != null)
                                ReadInstance(child.Value->Instance, LayoutIdentityHash.ExtendChild(identityHash, ordinal), layoutKey, groupStain, groupAnimated, watchedGroup);
                            ++ordinal;
                        }
                        if (ownWatchedGroup && watchedGroup != null && watchedGroup.Children.Count > 0)
                        {
                            if (watchedGroup.Position == Vector3.Zero)
                            {
                                for (int c = 0; c < watchedGroup.Children.Count; c++)
                                {
                                    if (watchedGroup.Children[c].LastMatrix.Length == 12)
                                    {
                                        watchedGroup.Position = MovingBgPartTracker.ExtractPosition(watchedGroup.Children[c].LastMatrix);
                                        break;
                                    }
                                }
                            }
                            pierWatchedGroupsScratch.Add(watchedGroup);
                        }
                        return;
                    }
                    // Layout activity alone does not establish camera containment or blend weight.
                    if (item->Id.Type == InstanceType.EnvSpace && item->IsActive)
                    {
                        var space = (EnvSpaceLayoutInstance*)item;
                        var trSpace = item->GetTransformImpl();
                        var spacePos = trSpace != null
                            ? new System.Numerics.Vector3(trSpace->Translation.X, trSpace->Translation.Y, trSpace->Translation.Z)
                            : space->GraphicsObject != null
                                ? new System.Numerics.Vector3(space->GraphicsObject->Position.X, space->GraphicsObject->Position.Y, space->GraphicsObject->Position.Z)
                                : new System.Numerics.Vector3(float.NaN, float.NaN, float.NaN);
                        var spaceScale = trSpace != null
                            ? new System.Numerics.Vector3(trSpace->Scale.X, trSpace->Scale.Y, trSpace->Scale.Z)
                            : space->GraphicsObject != null
                                ? new System.Numerics.Vector3(space->GraphicsObject->Scale.X, space->GraphicsObject->Scale.Y, space->GraphicsObject->Scale.Z)
                                : new System.Numerics.Vector3(float.NaN, float.NaN, float.NaN);
                        nint locPtr = space->GraphicsObject != null ? (nint)space->GraphicsObject->EnvLocation : 0;
                        bindings.Add((nint)space->GraphicsObject, item->Id.InstanceKey, space->BoundInstanceId,
                            spacePos, spaceScale, locPtr);
                        if (spaces is { Count: < 64 }) spaces.Add($"{item->Id.InstanceKey}/{space->BoundInstanceId}");
                    }
                    if (item->Id.Type == InstanceType.EnvLocation && item->IsActive)
                    {
                        var envLoc = (EnvLocationLayoutInstance*)item;
                        if (envLoc->GraphicsObject != null)
                            bindings.AddLocation((nint)envLoc->GraphicsObject, item->Id.InstanceKey);
                        return;
                    }
                    if (item->Id.Type == InstanceType.Light)
                    {
                        var light = (LightLayoutInstance*)item;
                        if (lights is { Count: < 24 } && light->LightType is not (LightType.Point or LightType.Spot))
                        {
                            var detail = $"id={item->Id.InstanceKey} type={light->LightType} active={item->IsActive}";
                            var graphics = light->GraphicsObject;
                            if (graphics != null)
                            {
                                var transform = item->GetTransformImpl();
                                if (transform != null)
                                    detail += $" pos={transform->Translation} rot={transform->Rotation} scale={transform->Scale}";
                                var source = graphics->RenderLight;
                                detail += $" visible={graphics->IsVisible} render={source != null}";
                                if (source != null)
                                    detail += $" rgb={source->Color} intensity={source->Intensity} range={source->Range}";
                            }
                            else detail += " graphics=false";
                            lights.Add(detail);
                        }
                        if (light->LightType == LightType.Line)
                        {
                            var graphics = light->GraphicsObject;
                            if (!item->IsActive || graphics == null || !graphics->IsVisible) return;
                            var source = graphics->RenderLight;
                            if (source == null) return;
                            var transform = item->GetTransformImpl();
                            if (transform == null) return;
                            var lineId = ResolveUniqueId(lines, lineIds, ref nextLineId, identityHash, (nint)item, ref scanCollisions);
                            var sample = LineLight.Create(lineId, transform->Translation, transform->Rotation,
                                transform->Scale.X, source->Color, source->Intensity, source->Range);
                            if (sample != null) lines[lineId] = sample;
                            return;
                        }
                        if (light->GraphicsObject == null || light->LightType is not (LightType.Point or LightType.Spot)) return;
                        var lt = item->GetTransformImpl();
                        if (lt == null) return;
                        var lp = lt->Translation;
                        if (!float.IsFinite(lp.X) || !float.IsFinite(lp.Y) || !float.IsFinite(lp.Z)) return;
                        var color = light->Color;
                        if (color.W <= 0 || !float.IsFinite(color.W) || !float.IsFinite(color.X) || !float.IsFinite(color.Y) || !float.IsFinite(color.Z)) return;
                        var render = light->GraphicsObject->RenderLight;
                        float? renderIntensity = item->IsActive && light->GraphicsObject->IsVisible && render != null &&
                            float.IsFinite(render->Intensity) && render->Intensity > 0 ? render->Intensity : null;
                        var renderedColor = render != null ? render->Color : default;
                        var rgb = renderIntensity.HasValue && float.IsFinite(renderedColor.X) &&
                            float.IsFinite(renderedColor.Y) && float.IsFinite(renderedColor.Z)
                            ? new[] {renderedColor.X, renderedColor.Y, renderedColor.Z}
                            : new[] {color.X, color.Y, color.Z};
                        float? range = render != null && float.IsFinite(render->Range) && render->Range > 0 ? render->Range : null;
                        float? cone = light->LightType == LightType.Spot && render != null && float.IsFinite(render->SpotLightAngleDegrees)
                            ? render->SpotLightAngleDegrees*.5f : null;
                        var lm = System.Numerics.Matrix4x4.CreateFromQuaternion(lt->Rotation);
                        float[] lightMatrix = [lm.M11,lm.M12,lm.M13,lm.M21,lm.M22,lm.M23,lm.M31,lm.M32,lm.M33,lp.X,lp.Y,lp.Z];
                        if (!AllFinite(lightMatrix) || MathF.Abs(lm.GetDeterminant()) < .0001f) return;
                        var lid = ResolveUniqueId(found, layoutIds, ref nextLayoutId, identityHash, (nint)item, ref scanCollisions);
                        found[lid] = new(lid,null,lightMatrix,false,
                            null,rgb,range,cone,color.W,renderIntensity);
                        return;
                    }
                    if (item->Id.Type == InstanceType.Vfx)
                    {
                        var vfx = (VfxLayoutInstance*)item;
                        var graphics = vfx->GraphicsObject;
                        if (graphics != null) seenLayoutVfxPtrs.Add((nint)graphics);

                        string? vfxPath = null;
                        var nativeVfxPath = item->GetPrimaryPath();
                        if (nativeVfxPath.HasValue)
                        {
                            var candidate = nativeVfxPath.ToString();
                            if (candidate.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase))
                                vfxPath = candidate;
                        }
                        vfxPath ??= TryReadSdkVfxPath(graphics);
                        if (vfxPath is null) return;

                        var trVfx = item->GetTransformImpl();
                        Vector3 vPos;
                        Quaternion vRot;
                        Vector3 vScale;
                        if (trVfx != null)
                        {
                            vPos = new(trVfx->Translation.X, trVfx->Translation.Y, trVfx->Translation.Z);
                            vRot = new(trVfx->Rotation.X, trVfx->Rotation.Y, trVfx->Rotation.Z, trVfx->Rotation.W);
                            vScale = new(trVfx->Scale.X, trVfx->Scale.Y, trVfx->Scale.Z);
                        }
                        else if (graphics != null)
                        {
                            vPos = new(graphics->Position.X, graphics->Position.Y, graphics->Position.Z);
                            vRot = new(graphics->Rotation.X, graphics->Rotation.Y, graphics->Rotation.Z, graphics->Rotation.W);
                            vScale = new(graphics->Scale.X, graphics->Scale.Y, graphics->Scale.Z);
                        }
                        else return;

                        Vector4 vColor;
                        if (graphics != null &&
                            float.IsFinite(graphics->Color.X) && float.IsFinite(graphics->Color.Y) &&
                            float.IsFinite(graphics->Color.Z) && float.IsFinite(graphics->Color.W))
                        {
                            vColor = new(graphics->Color.X, graphics->Color.Y, graphics->Color.Z, graphics->Color.W);
                        }
                        else
                        {
                            vColor = new(vfx->Color.R / 255f, vfx->Color.G / 255f, vfx->Color.B / 255f, vfx->Color.A / 255f);
                        }

                        bool visible = item->IsActive && (graphics == null || graphics->IsVisible);
                        var vfxLayoutId = ResolveUniqueId(layoutVfxs, vfxLayoutIds, ref nextVfxLayoutId, identityHash, (nint)item, ref scanCollisions);

                        var vfxSample = VfxLayoutItem.Create(
                            vfxLayoutId, vfxPath, vPos, vRot, vScale, vColor, visible,
                            vfx->FadeNearStart, vfx->FadeNearEnd, vfx->FadeFarStart, vfx->FadeFarEnd,
                            vfx->SoftParticleFadeRange, vfx->TriggerIndex);
                        if (vfxSample != null) layoutVfxs[vfxLayoutId] = vfxSample;
                        return;
                    }
                    if (item->Id.Type != InstanceType.BgPart) return;
                    var bg = (BgPartsLayoutInstance*)item;
                    var bgGfx = bg->GraphicsObject;
                    if (bgGfx != null) seenBgObjects.Add((nint)bgGfx);
                    var nativePath = bg->GetPrimaryPath();
                    if (!nativePath.HasValue) return;
                    var path = nativePath.ToString();
                    if ((!path.StartsWith("bg/", StringComparison.Ordinal) && !path.StartsWith("bgcommon/",StringComparison.Ordinal)) || !path.EndsWith(".mdl",StringComparison.Ordinal)) return;

                    bool isVisible = SceneVisibilityPolicy.IsBgPartVisible(bgGfx != null, item->IsActive, bgGfx != null ? bgGfx->Flags : (byte)0, skip3D);
                    if (!isVisible)
                    {
                        if (parentGroup != null && bgGfx != null)
                        {
                            int hiddenKey = ResolveUniqueId(found, layoutIds, ref nextLayoutId, identityHash, (nint)item, ref scanCollisions);
                            TryLogSkeletalBgPart(hiddenKey, path, bgGfx);
                            int? hiddenStain = null;
                            float[]? hiddenTint = null;
                            var hiddenStainBuf = bgGfx->StainBuffer;
                            if (hiddenStainBuf != null)
                            {
                                var srgb = hiddenStainBuf->SrgbByteColor;
                                var lin = hiddenStainBuf->LinearFloatColor;
                                hiddenTint = StainColor.TryReadLinearTint(srgb.R, srgb.G, srgb.B, srgb.A, lin.X, lin.Y, lin.Z, lin.W);
                                if (hiddenTint != null) hiddenStain = inheritedStain;
                            }
                            var hiddenMat = new float[12];
                            bool hasHiddenMat = TryReadBgPartTransform(bg, hiddenMat);
                            bgInstancePtrs.Add((nint)bg);
                            parentGroup.Children.Add(new WatchedGroupChild
                            {
                                LayoutId = hiddenKey,
                                IdentityHash = identityHash,
                                LayoutKey = layoutKey,
                                InstancePtr = (nint)bg,
                                GraphicsObjectPtr = (nint)bgGfx,
                                ModelKey = path,
                                StainId = hiddenStain,
                                TintRgb = hiddenTint,
                                LastVisible = false,
                                LastMatrix = hasHiddenMat ? hiddenMat : [],
                            });
                        }
                        return;
                    }

                    var columns = new float[12];
                    if (!TryReadBgPartTransform(bg, columns)) return;
                    var key = ResolveUniqueId(found, layoutIds, ref nextLayoutId, identityHash, (nint)item, ref scanCollisions);
                    TryLogSkeletalBgPart(key, path, bgGfx);
                    int? stainId = null;
                    float[]? tintRgb = null;
                    var stainBuf = bgGfx->StainBuffer;
                    if (stainBuf != null)
                    {
                        var srgb = stainBuf->SrgbByteColor;
                        var lin = stainBuf->LinearFloatColor;
                        tintRgb = StainColor.TryReadLinearTint(srgb.R, srgb.G, srgb.B, srgb.A, lin.X, lin.Y, lin.Z, lin.W);
                        if (tintRgb != null) stainId = inheritedStain;
                    }
                    found[key] = new(key,path,columns,false,stainId:stainId,tintRgb:tintRgb);
                    bgInstancePtrs.Add((nint)bg);
                    bgDescriptors[key] = new BgPartScanDescriptor
                    {
                        LayoutId = key,
                        IdentityHash = identityHash,
                        LayoutKey = layoutKey,
                        InstancePtr = (nint)bg,
                        GraphicsObjectPtr = (nint)bgGfx,
                        ModelKey = path,
                        StainId = stainId,
                        TintRgb = tintRgb,
                        HasAnimationHint = parentAnimated || bgGfx->LoadedAnimationData != null,
                        IsTimelineGroupMember = parentGroup != null || parentAnimated,
                        SharedGroupPtr = parentGroup?.GroupPtr ?? 0,
                    };
                    if (parentGroup != null)
                    {
                        var childMat = new float[12];
                        columns.AsSpan().CopyTo(childMat);
                        parentGroup.Children.Add(new WatchedGroupChild
                        {
                            LayoutId = key,
                            IdentityHash = identityHash,
                            LayoutKey = layoutKey,
                            InstancePtr = (nint)bg,
                            GraphicsObjectPtr = (nint)bgGfx,
                            ModelKey = path,
                            StainId = stainId,
                            TintRgb = tintRgb,
                            LastVisible = true,
                            LastMatrix = childMat,
                        });
                    }
        }
        void ReadLayout(LayoutManager* layout, bool isGlobal, ulong layoutKey)
        {
            if (layout == null) return;
            foreach (var (layerKey, layer) in layout->Layers)
            {
                if (layer.Value == null) continue;
                var layerHash = LayoutIdentityHash.ForLayoutRoot(isGlobal, layoutKey, unchecked((ulong)layerKey));
                foreach (var (mapKey, instance) in layer.Value->Instances)
                    ReadInstance(instance.Value, LayoutIdentityHash.ExtendLayerMapKey(layerHash, mapKey), layoutKey, null, parentAnimated: false, parentGroup: null);
            }
            foreach (var (instType, mapPtr) in layout->InstancesByType)
            {
                if (mapPtr.Value == null) continue;
                if (instType is not (InstanceType.SharedGroup or InstanceType.BgPart or InstanceType.Light or InstanceType.Vfx or InstanceType.EnvSpace or InstanceType.EnvLocation))
                    continue;
                foreach (var (mapKey, instance) in *mapPtr.Value)
                {
                    if (instance.Value == null) continue;
                    var typeRootHash = LayoutIdentityHash.ForInstancesByTypeRoot(isGlobal, layoutKey, (uint)instType, mapKey);
                    ReadInstance(instance.Value, typeRootHash, layoutKey, null, parentAnimated: false, parentGroup: null);
                }
            }
        }
        bool ReadHousingObjects()
        {
            var hm = HousingManager.Instance();
            bool isIndoor = hm != null && hm->IndoorTerritory != null;
            if (isIndoor)
            {
                ref var objArr = ref hm->IndoorTerritory->FurnitureManager.ObjectManager.ObjectArray;
                var span = objArr.Objects;
                int objCount = Math.Min((int)objArr.ObjectCount, span.Length);
                if (objCount > 1024) objCount = 1024;
                for (int i = 0; i < objCount; i++)
                {
                    var go = span[i].Value;
                    if (go == null || go->SharedGroupLayoutInstance == null) continue;
                    ulong hKey = go->LayoutId != 0
                        ? ((ulong)go->LayoutId << 32) | (uint)i
                        : unchecked((ulong)(long)go->SharedGroupLayoutInstance);
                    ReadInstance((ILayoutInstance*)go->SharedGroupLayoutInstance, LayoutIdentityHash.ForHousingObjectRoot(hKey), HousingLayoutKeySentinel, null, parentAnimated: false, parentGroup: null);
                }
                if (objArr.TempObject != null && objArr.TempObject->SharedGroupLayoutInstance != null)
                {
                    var tempSg = objArr.TempObject->SharedGroupLayoutInstance;
                    ReadInstance((ILayoutInstance*)tempSg, LayoutIdentityHash.ForHousingObjectRoot(unchecked((ulong)(long)tempSg)), HousingLayoutKeySentinel, null, parentAnimated: false, parentGroup: null);
                }
            }

            foreach (var obj in objects)
            {
                if (obj.Address == 0) continue;
                if (obj.ObjectKind is not (ObjectKind.HousingEventObject or ObjectKind.EventObj)) continue;
                var go = (NativeObject*)obj.Address;
                if (go->SharedGroupLayoutInstance == null) continue;
                ulong objKey = obj.GameObjectId != 0 ? obj.GameObjectId : unchecked((ulong)(long)go->SharedGroupLayoutInstance);
                ReadInstance((ILayoutInstance*)go->SharedGroupLayoutInstance, LayoutIdentityHash.ForHousingObjectRoot(objKey), HousingLayoutKeySentinel, null, parentAnimated: false, parentGroup: null);
            }
            return isIndoor;
        }
        foreach (var (layoutKey, layout) in world->LoadedLayouts)
            ReadLayout(layout.Value, false, unchecked((ulong)layoutKey));
        ReadLayout(world->GlobalLayout, true, 0UL);
        bool isIndoorHousing = ReadHousingObjects();
        layoutVfxObjects.Clear();
        foreach (var ptr in seenLayoutVfxPtrs) layoutVfxObjects.Add(ptr);

        bool scanOrphans = LayoutIdentityHash.ShouldScanOrphanBgObjects(
            isIndoorHousing,
            isInitialScan,
            sweepInProgress: outdoorOrphanCursor > 0,
            nowSec,
            nextOutdoorOrphanSweepSec);
        if (scanOrphans || collectWorldVfx)
        {
            WalkSceneWorld(
                frameNow: frameNow,
                nowSec: nowSec,
                collectOrphanBg: scanOrphans,
                collectWorldVfx: collectWorldVfx,
                isIndoorHousing: isIndoorHousing,
                seenBgObjects: seenBgObjects,
                found: found,
                scanCollisions: ref scanCollisions);
        }
        if (!isIndoorHousing && committedOutdoorOrphans.Count > 0)
        {
            foreach (var (bgPtr, orphanItem) in committedOutdoorOrphans)
            {
                if (!seenBgObjects.Contains(bgPtr) && !found.ContainsKey(orphanItem.id))
                    found[orphanItem.id] = orphanItem;
            }
        }
        if (scanCollisions > 0)
            Interlocked.Add(ref layoutHashCollisions, scanCollisions);
        index = bindings;
        if (spaces != null && lights != null)
            log.Information($"UE layout diagnostic territory={client.TerritoryType} activeEnvSpace/bound=[{string.Join(",", spaces)}] layoutVfx={layoutVfxs.Count} collisions={scanCollisions} otherLights=[{string.Join(" | ", lights)}]");

        pierItemsSortScratch.Clear();
        foreach (var item in found.Values) pierItemsSortScratch.Add(item);
        pierItemsSortScratch.Sort(ComparePierItemById);
        var itemsArray = pierItemsSortScratch.ToArray();

        pierLinesSortScratch.Clear();
        foreach (var line in lines.Values) pierLinesSortScratch.Add(line);
        pierLinesSortScratch.Sort(CompareLineLightById);
        var lineCount = Math.Min(pierLinesSortScratch.Count, LineLight.Limit);
        var linesArray = lineCount == 0 ? Array.Empty<LineLight>() : new LineLight[lineCount];
        for (int i = 0; i < lineCount; i++) linesArray[i] = pierLinesSortScratch[i];

        pierVfxsSortScratch.Clear();
        foreach (var vfxItem in layoutVfxs.Values) pierVfxsSortScratch.Add(vfxItem);
        pierVfxsSortScratch.Sort(CompareVfxLayoutById);
        var vfxCount = Math.Min(pierVfxsSortScratch.Count, VfxLayoutItem.Limit);
        var vfxsArray = vfxCount == 0 ? Array.Empty<VfxLayoutItem>() : new VfxLayoutItem[vfxCount];
        for (int i = 0; i < vfxCount; i++) vfxsArray[i] = pierVfxsSortScratch[i];

        return new(territory, epoch, root, itemsArray, linesArray, vfxsArray);
    }

    private unsafe Actor[] CaptureActors()
    {
        var local = objects.LocalPlayer;
        if (local is null)
        {
            actorIds.Clear();
            appearances.Clear();
            return [];
        }
        bool skip3D = Is3DRenderingSkipped();
        lastSkip3D = skip3D;
        IGameObject? nearest = null;
        var best = 40f * 40f;
        var nearbyNpcs = new List<(IGameObject Actor,float Distance)>(2);
        foreach (var candidate in objects)
        {
            if (candidate.GameObjectId == local.GameObjectId) continue;
            var distance = System.Numerics.Vector3.DistanceSquared(local.Position, candidate.Position);
            if (!float.IsFinite(distance) || distance>=40f*40f) continue;
            if (actorIds.ContainsKey(candidate.GameObjectId)) distance *= .8f;
            if (candidate is Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter && distance<best)
            {
                best = distance;
                nearest = candidate;
            }
            else if (candidate is IBattleNpc && candidate.Address!=0 &&
                ((NativeObject*)candidate.Address)->DrawObject is var draw &&
                IsDrawObjectVisible(draw, (NativeObject*)candidate.Address, isLocalPlayer: false, isAttachmentHidden: false, skip3D))
            {
                int insert=nearbyNpcs.FindIndex(entry=>distance<entry.Distance);
                if (insert<0) insert=nearbyNpcs.Count;
                if (insert>=2) continue;
                nearbyNpcs.Insert(insert,(candidate,distance));
                if (nearbyNpcs.Count>2) nearbyNpcs.RemoveAt(2);
            }
        }
        var selected = new List<IGameObject>(4) {local};
        if (nearest!=null) selected.Add(nearest);
        selected.AddRange(nearbyNpcs.Select(entry=>entry.Actor));
        foreach (var id in actorIds.Keys.Where(id => !selected.Any(actor=>actor.GameObjectId==id)).ToArray())
        {
            for (int part=0;part<5;++part) appearances.Remove(actorIds[id]+part);
            actorIds.Remove(id);
        }
        var current = new List<Actor>(20);
        foreach (var obj in selected)
        {
            if (!float.IsFinite(obj.Rotation)) continue;
            var p = obj.Position;
            var draw = obj.Address == 0 ? null : ((NativeObject*)obj.Address)->DrawObject;
            float[]? drawRotation = null;
            if (draw != null)
            {
                // Havok pose is model space, so use its render object's world
                // transform rather than the logical player origin (e.g. when seated).
                var renderPosition = draw->Object.Position;
                var q = draw->Object.Rotation;
                float lengthSquared = q.X*q.X + q.Y*q.Y + q.Z*q.Z + q.W*q.W;
                if (float.IsFinite(renderPosition.X) && float.IsFinite(renderPosition.Y) &&
                    float.IsFinite(renderPosition.Z) && MathF.Abs(lengthSquared - 1f) <= .005f)
                {
                    p = new(renderPosition.X, renderPosition.Y, renderPosition.Z);
                    drawRotation = [q.X, q.Y, q.Z, q.W];
                }
            }
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) continue;
            if (!actorIds.TryGetValue(obj.GameObjectId, out var id))
            {
                actorIds[obj.GameObjectId] = id = nextActorId + 1;
                nextActorId += 5;
            }
            var (body, head, pose, appearance, drawScale) = ReadAppearance(draw,id);
            current.Add(new(id, [p.X, p.Y, p.Z], obj.Rotation, body, head, pose,appearance,drawScale,drawRotation,pose is null?null:"affine"));

            if (obj.Address==0 || draw==null || draw->GetObjectType()!=ObjectType.CharacterBase) continue;
            var owner=(FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)obj.Address;
            var weapons=owner->DrawData.WeaponData;
            for (int slot=0;slot<Math.Min(weapons.Length,3);++slot)
            {
                ref var weapon=ref weapons[slot];
                if (!weapon.IsHidden) AddCompanion(weapon.DrawData.DrawObject, null, id+slot+1, current, skip3D);
            }
            var mount=owner->Mount.MountObject;
            if (mount!=null) AddCompanion(mount->GameObject.DrawObject, &mount->GameObject, id+4, current, skip3D);
        }
        return current.ToArray();
    }

    private unsafe (int, string?, byte[]?,string?,float) ReadAppearance(DrawObject* draw,int id)
    {
        if (draw == null || draw->GetObjectType() != ObjectType.CharacterBase) return (0, null, null,null,1f);
        var character = (CharacterBase*)draw;
        var type=character->GetModelType();
        var human=type==CharacterBase.ModelType.Human?(Human*)character:null;
        var weapon=type==CharacterBase.ModelType.Weapon?(Weapon*)character:null;
        int body=human==null?0:human->RaceSexId;
        var tick=Stopwatch.GetTimestamp();
        if (!appearances.TryGetValue(id,out var appearance) || appearance.Draw!=(nint)draw ||
            Stopwatch.GetElapsedTime(appearance.Tick,tick).TotalMilliseconds>=LayoutIdentityHash.CrowdAppearanceIntervalMs)
            appearances[id]=appearance=(tick,(nint)draw,LiveAppearance.Copy(character,human,weapon));
        var head=human==null?null:$"e{human->Head.Id:D4}v{human->Head.Variant:D2}";
        return (body, head,
            LivePoseEnabled && appearance.Value!=null ? LiveBodyPose.Copy(character) : null,appearance.Value,
            draw->Object.Scale.X is >=.1f and <=10f ? draw->Object.Scale.X : 1f);
    }

    private unsafe void AddCompanion(DrawObject* draw, NativeObject* nativeObj, int id, List<Actor> current, bool skip3D)
    {
        if (!IsDrawObjectVisible(draw, nativeObj, isLocalPlayer: false, isAttachmentHidden: false, skip3D)) return;
        var p=draw->Object.Position;
        var q=draw->Object.Rotation;
        var length=q.X*q.X+q.Y*q.Y+q.Z*q.Z+q.W*q.W;
        if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z) ||
            !float.IsFinite(length) || MathF.Abs(length-1f)>.005f) return;
        var (body,head,pose,appearance,scale)=ReadAppearance(draw,id);
        if (appearance!=null) current.Add(new(id,[p.X,p.Y,p.Z],0,body,head,pose,appearance,scale,
            [q.X,q.Y,q.Z,q.W],pose is null?null:"affine"));
    }

    private static ulong DeriveAttachmentId(ulong ownerEntityId, byte slotTag) =>
        (1UL << 63) | ((ulong)slotTag << 56) | (ownerEntityId & 0x00FFFFFFFFFFFFFFUL);

    private static CrowdEntityKind ClassifyObjectKind(ObjectKind kind) => kind switch
    {
        ObjectKind.Pc => CrowdEntityKind.Player,
        ObjectKind.BattleNpc => CrowdEntityKind.BattleNpc,
        ObjectKind.EventNpc => CrowdEntityKind.EventNpc,
        ObjectKind.Companion => CrowdEntityKind.Companion,
        ObjectKind.Mount or ObjectKind.FollowMount => CrowdEntityKind.Mount,
        ObjectKind.Retainer => CrowdEntityKind.Retainer,
        ObjectKind.Ornament => CrowdEntityKind.Ornament,
        _ => CrowdEntityKind.Unknown,
    };

    private void CollectFrameObjects(bool collectCrowdEntries, bool collectVfxPositions)
    {
        frameObjectsScratch.Clear();
        entityIdLookup.Clear();
        if (collectVfxPositions)
            vfxEntityPosLookup.Clear();

        foreach (var obj in objects)
        {
            var goId = obj.GameObjectId;
            if (goId == 0) continue;
            var entId = obj.EntityId;
            if (entId != 0)
                entityIdLookup[entId] = goId;
            var pos = obj.Position;
            if (collectVfxPositions)
                vfxEntityPosLookup[goId] = pos;
            if (collectCrowdEntries && obj.Address != 0)
            {
                frameObjectsScratch.Add(new FrameObjectEntry
                {
                    GameObjectId = goId,
                    EntityId = entId,
                    OwnerId = obj.OwnerId,
                    Address = obj.Address,
                    Position = pos,
                    Rotation = obj.Rotation,
                    ObjectKind = obj.ObjectKind,
                    IsCharacter = obj is ICharacter,
                });
            }
        }
    }

    private unsafe void CaptureCrowd(
        SceneTransport sender,
        uint territory,
        long captureUs,
        Vector3 camForward,
        bool hasCamForward)
    {
        var local = objects.LocalPlayer;
        if (local is null || local.Address == 0)
        {
            if (crowdScheduler.TrackedCount > 0)
            {
                ResetCrowdState();
                poseBuilder.BeginPoseFrame(++crowdSequence, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    (uint)sceneEpoch, (ushort)Math.Min(territory, ushort.MaxValue), CrowdFrameFlags.EpochReset, 1024);
                sender.PublishCrowdPose(poseBuilder.Finish(), captureUs);
                pendingCrowdEpochReset = false;
            }
            return;
        }

        bool skip3D = Is3DRenderingSkipped();
        lastSkip3D = skip3D;

        crowdCandidates.Clear();
        crowdNativeRefs.Clear();
        seenDrawObjects.Clear();

        var origin = local.Position;
        var localObjId = local.GameObjectId;

        // LocalPlayer is always candidate 0 and never dropped by distance or cap.
        var localDraw = ((NativeObject*)local.Address)->DrawObject;
        if (localDraw != null && localDraw->GetObjectType() == ObjectType.CharacterBase)
        {
            seenDrawObjects.Add((nint)localDraw);
            int idx = crowdNativeRefs.Count;
            crowdNativeRefs.Add(new CrowdNativeRef
            {
                EntityId = localObjId,
                OwnerEntityId = 0,
                NativeObjectPtr = local.Address,
                DrawObjectPtr = (nint)localDraw,
                LogicalPos = local.Position,
                LogicalYaw = local.Rotation,
                Kind = CrowdEntityKind.LocalPlayer,
                IsCharacter = true,
            });
            crowdCandidates.Add(new CrowdCandidate(localObjId, 0, CrowdEntityKind.LocalPlayer, local.Position, idx, IsVisible: true));
        }

        for (int i = 0; i < frameObjectsScratch.Count; i++)
        {
            var candidate = frameObjectsScratch[i];
            if (candidate.GameObjectId == localObjId)
                continue;

            var nativeObj = (NativeObject*)candidate.Address;
            var draw = nativeObj->DrawObject;
            if (draw == null || draw->GetObjectType() != ObjectType.CharacterBase)
                continue;

            var kind = ClassifyObjectKind(candidate.ObjectKind);
            if (kind == CrowdEntityKind.Unknown)
            {
                bool isHousingOrEvent = candidate.ObjectKind is ObjectKind.HousingEventObject or ObjectKind.EventObj;
                kind = SceneVisibilityPolicy.ResolveFallbackCrowdKind(isHousingOrEvent, isCharacterBaseDrawObject: true);
                if (kind == CrowdEntityKind.Unknown) continue;
            }

            if (!IsDrawObjectVisible(draw, nativeObj, isLocalPlayer: false, isAttachmentHidden: false, skip3D))
                continue;
            if (!seenDrawObjects.Add((nint)draw)) continue;

            ulong ownerId = 0;
            if (candidate.OwnerId is not 0 and not 0xE0000000)
                ownerId = entityIdLookup.TryGetValue(candidate.OwnerId, out var resolved) ? resolved : candidate.OwnerId;

            int idx = crowdNativeRefs.Count;
            crowdNativeRefs.Add(new CrowdNativeRef
            {
                EntityId = candidate.GameObjectId,
                OwnerEntityId = ownerId,
                NativeObjectPtr = candidate.Address,
                DrawObjectPtr = (nint)draw,
                LogicalPos = candidate.Position,
                LogicalYaw = candidate.Rotation,
                Kind = kind,
                IsCharacter = candidate.IsCharacter,
            });
            crowdCandidates.Add(new CrowdCandidate(candidate.GameObjectId, ownerId, kind, candidate.Position, idx, IsVisible: true));
        }

        ulong frameIdx = crowdFrameIndex++;
        crowdScheduler.Schedule(
            CollectionsMarshal.AsSpan(crowdCandidates),
            origin,
            camForward,
            hasCamForward,
            frameIdx,
            crowdDue,
            crowdRemoved);

        // Cascade removals from departing primary entities to their synthetic attachments (weapons/mounts/ornaments).
        if (crowdRemoved.Count > 0)
        {
            int primaryRemovedCount = crowdRemoved.Count;
            for (int i = 0; i < primaryRemovedCount; i++)
            {
                ulong removedOwner = crowdRemoved[i];
                crowdAppearances.Remove(removedOwner);
                sentCrowdAppearanceHashes.Remove(removedOwner);
                activeWrinkleEntities.Remove(removedOwner);
                poseScratch.RemoveWrinkleCache(removedOwner);
                CollectAttachmentsForOwner(removedOwner, attachmentRemoveScratch);
                for (int j = 0; j < attachmentRemoveScratch.Count; j++)
                {
                    ulong attId = attachmentRemoveScratch[j];
                    activeAttachmentOwners.Remove(attId);
                    crowdAppearances.Remove(attId);
                    sentCrowdAppearanceHashes.Remove(attId);
                    crowdRemoved.Add(attId);
                }
            }
        }

        var nowTick = Stopwatch.GetTimestamp();
        var tsMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var epochU32 = (uint)sceneEpoch;
        var territoryU16 = (ushort)Math.Min(territory, ushort.MaxValue);
        var baseFlags = (LivePoseEnabled ? CrowdFrameFlags.LivePoseActive : CrowdFrameFlags.None) |
            (pendingCrowdEpochReset ? CrowdFrameFlags.EpochReset : CrowdFrameFlags.None);

        bool appearanceBatchOpen = false;
        poseBuilder.BeginPoseFrame(0, tsMs, epochU32, territoryU16, baseFlags,
            Math.Max(16 * 1024, crowdDue.Count * 6144), CrowdOptions.WrinkleMode);

        for (int i = 0; i < crowdDue.Count; i++)
        {
            var scheduled = crowdDue[i];
            var nativeRef = crowdNativeRefs[scheduled.CandidateIndex];
            var draw = (DrawObject*)nativeRef.DrawObjectPtr;
            var nativeObj = (NativeObject*)nativeRef.NativeObjectPtr;
            var ownerChar = nativeRef.IsCharacter ? (NativeCharacter*)nativeRef.NativeObjectPtr : null;

            EmitCrowdBody(
                nativeRef.EntityId,
                nativeRef.OwnerEntityId,
                nativeRef.Kind,
                scheduled.Tier,
                draw,
                nativeObj,
                ownerChar,
                skip3D,
                nativeRef.LogicalPos,
                nativeRef.LogicalYaw,
                nowTick,
                tsMs,
                epochU32,
                territoryU16,
                ref appearanceBatchOpen);

            if (ownerChar == null) continue;

            // Emit attached Weapons / Mount / Ornament for due characters without consuming primary MaxBodies slots.
            seenAttachmentsThisFrame.Clear();

            var weapons = ownerChar->DrawData.WeaponData;
            int weaponSlots = Math.Min(weapons.Length, 3);
            for (int slot = 0; slot < weaponSlots; ++slot)
            {
                ref var weapon = ref weapons[slot];
                var wDraw = weapon.DrawData.DrawObject;
                if (!IsDrawObjectVisible(wDraw, nativeObj: null, isLocalPlayer: false, isAttachmentHidden: weapon.IsHidden, skip3D) ||
                    wDraw->GetObjectType() != ObjectType.CharacterBase)
                    continue;
                if (!seenDrawObjects.Add((nint)wDraw)) continue;
                ulong attId = DeriveAttachmentId(nativeRef.EntityId, (byte)(slot + 1));
                seenAttachmentsThisFrame.Add(attId);
                activeAttachmentOwners[attId] = nativeRef.EntityId;
                EmitCrowdBody(attId, nativeRef.EntityId, CrowdEntityKind.Weapon, scheduled.Tier,
                    wDraw, null, null, skip3D, nativeRef.LogicalPos, nativeRef.LogicalYaw,
                    nowTick, tsMs, epochU32, territoryU16, ref appearanceBatchOpen);
            }

            var mount = ownerChar->Mount.MountObject;
            if (mount != null)
            {
                var mDraw = mount->GameObject.DrawObject;
                if (IsDrawObjectVisible(mDraw, &mount->GameObject, isLocalPlayer: false, isAttachmentHidden: false, skip3D) &&
                    mDraw->GetObjectType() == ObjectType.CharacterBase &&
                    seenDrawObjects.Add((nint)mDraw))
                {
                    ulong attId = DeriveAttachmentId(nativeRef.EntityId, 4);
                    seenAttachmentsThisFrame.Add(attId);
                    activeAttachmentOwners[attId] = nativeRef.EntityId;
                    EmitCrowdBody(attId, nativeRef.EntityId, CrowdEntityKind.Mount, scheduled.Tier,
                        mDraw, &mount->GameObject, mount, skip3D, nativeRef.LogicalPos, nativeRef.LogicalYaw,
                        nowTick, tsMs, epochU32, territoryU16, ref appearanceBatchOpen);
                }
            }

            var ornament = ownerChar->OrnamentData.OrnamentObject;
            if (ornament != null)
            {
                var oDraw = ornament->DrawObject;
                if (IsDrawObjectVisible(oDraw, (NativeObject*)ornament, isLocalPlayer: false, isAttachmentHidden: false, skip3D) &&
                    oDraw->GetObjectType() == ObjectType.CharacterBase &&
                    seenDrawObjects.Add((nint)oDraw))
                {
                    ulong attId = DeriveAttachmentId(nativeRef.EntityId, 5);
                    seenAttachmentsThisFrame.Add(attId);
                    activeAttachmentOwners[attId] = nativeRef.EntityId;
                    EmitCrowdBody(attId, nativeRef.EntityId, CrowdEntityKind.Ornament, scheduled.Tier,
                        oDraw, (NativeObject*)ornament, null, skip3D, nativeRef.LogicalPos, nativeRef.LogicalYaw,
                        nowTick, tsMs, epochU32, territoryU16, ref appearanceBatchOpen);
                }
            }

            // Remove any previously active attachment on this owner that was hidden/dismounted.
            CollectAttachmentsForOwner(nativeRef.EntityId, attachmentRemoveScratch);
            for (int j = 0; j < attachmentRemoveScratch.Count; j++)
            {
                ulong attId = attachmentRemoveScratch[j];
                if (!seenAttachmentsThisFrame.Contains(attId))
                {
                    activeAttachmentOwners.Remove(attId);
                    crowdAppearances.Remove(attId);
                    sentCrowdAppearanceHashes.Remove(attId);
                    crowdRemoved.Add(attId);
                }
            }
        }

        if (crowdRemoved.Count > 0)
            poseBuilder.WriteRemovals(CollectionsMarshal.AsSpan(crowdRemoved));

        // Publish AppearanceBatch strictly before PoseFrame with monotonic frame_seq.
        if (appearanceBatchOpen && appearanceBuilder.BodyCount > 0)
        {
            appearanceBuilder.SetSequence(++crowdSequence);
            sender.PublishCrowdAppearance(appearanceBuilder.Finish());
        }
        else if (appearanceBatchOpen)
            appearanceBuilder.Discard();

        if (poseBuilder.BodyCount > 0 || poseBuilder.RemovedCount > 0 || pendingCrowdEpochReset)
        {
            poseBuilder.SetSequence(++crowdSequence);
            sender.PublishCrowdPose(poseBuilder.Finish(), captureUs);
            pendingCrowdEpochReset = false;
        }
        else
        {
            poseBuilder.Discard();
        }
    }

    private void CollectAttachmentsForOwner(ulong ownerEntityId, List<ulong> output)
    {
        output.Clear();
        foreach (var kv in activeAttachmentOwners)
            if (kv.Value == ownerEntityId) output.Add(kv.Key);
    }

    private unsafe void EmitCrowdBody(
        ulong entityId,
        ulong ownerEntityId,
        CrowdEntityKind kind,
        CrowdTier tier,
        DrawObject* draw,
        NativeObject* nativeObj,
        NativeCharacter* ownerChar,
        bool skip3D,
        Vector3 fallbackPos,
        float fallbackYaw,
        long nowTick,
        long tsMs,
        uint epochU32,
        ushort territoryU16,
        ref bool appearanceBatchOpen)
    {
        if (poseBuilder.BodyCount >= CrowdBinaryProtocol.MaxBodiesPerFrame) return;
        if (draw == null || draw->GetObjectType() != ObjectType.CharacterBase) return;

        var character = (CharacterBase*)draw;
        var modelType = character->GetModelType();
        var human = modelType == CharacterBase.ModelType.Human ? (Human*)character : null;
        var weapon = modelType == CharacterBase.ModelType.Weapon ? (Weapon*)character : null;
        var drawData = ownerChar != null ? &ownerChar->DrawData : null;

        var pos = fallbackPos;
        var rot = float.IsFinite(fallbackYaw) ? Quaternion.CreateFromAxisAngle(Vector3.UnitY, fallbackYaw) : Quaternion.Identity;
        var rPos = draw->Object.Position;
        var rRot = draw->Object.Rotation;
        float qLenSq = rRot.X * rRot.X + rRot.Y * rRot.Y + rRot.Z * rRot.Z + rRot.W * rRot.W;
        if (float.IsFinite(rPos.X) && float.IsFinite(rPos.Y) && float.IsFinite(rPos.Z) &&
            float.IsFinite(qLenSq) && MathF.Abs(qLenSq - 1f) <= 0.01f)
        {
            pos = new Vector3(rPos.X, rPos.Y, rPos.Z);
            rot = new Quaternion(rRot.X, rRot.Y, rRot.Z, rRot.W);
        }
        if (!float.IsFinite(pos.X) || !float.IsFinite(pos.Y) || !float.IsFinite(pos.Z)) return;

        var rScale = draw->Object.Scale;
        var scale = new Vector3(
            float.IsFinite(rScale.X) && rScale.X is >= 0.05f and <= 20f ? rScale.X : 1f,
            float.IsFinite(rScale.Y) && rScale.Y is >= 0.05f and <= 20f ? rScale.Y : 1f,
            float.IsFinite(rScale.Z) && rScale.Z is >= 0.05f and <= 20f ? rScale.Z : 1f);

        int boneCount = 0;
        int appearanceBoneCount = 0;
        byte partialSkeletonCount = 0;
        int boneNamesBytes = 0;
        ulong boneTableHash = 0;
        bool hasPose = false;
        if (LivePoseEnabled)
        {
            hasPose = poseScratch.Extract(character, out boneCount, out partialSkeletonCount, out boneNamesBytes, out boneTableHash, out bool usedFallback);
            if (hasPose)
            {
                appearanceBoneCount = boneCount;
                if (usedFallback)
                    Interlocked.Increment(ref poseFallbackCount);
            }
            else
            {
                boneCount = 0;
                boneNamesBytes = 0;
                boneTableHash = 0;
            }
        }
        if (!hasPose)
        {
            if (poseScratch.ExtractStaticBoneNames(character, out int staticBoneCount, out byte staticPartials, out int staticNamesBytes, out ulong staticTableHash))
            {
                appearanceBoneCount = staticBoneCount;
                boneNamesBytes = staticNamesBytes;
                boneTableHash = staticTableHash;
                if (partialSkeletonCount == 0) partialSkeletonCount = staticPartials;
            }
            else if (character->Skeleton != null && character->Skeleton->PartialSkeletonCount is >= 1 and <= 32)
            {
                partialSkeletonCount = (byte)character->Skeleton->PartialSkeletonCount;
            }
        }

        // Refresh low-frequency appearance metadata immediately on first sight, DrawObject swap, bone table change,
        // or equipment update bitfield; periodic fallback runs every 1,000 ms staggered across 32 buckets by entityId.
        bool hasCached = crowdAppearances.TryGetValue(entityId, out var cached);
        bool sameDrawPtr = hasCached && cached.DrawPtr == (nint)draw;
        bool boneTableChanged = boneTableHash != 0 && cached.BoneTableHash != boneTableHash;
        bool equipDirty = human != null && human->SlotNeedsUpdateBitfield != 0;
        if (!hasCached || !sameDrawPtr || boneTableChanged || equipDirty ||
            Stopwatch.GetElapsedTime(cached.Tick, nowTick).TotalMilliseconds >= cached.NextRefreshMs)
        {
            var json = LiveAppearance.Copy(character, human, weapon, drawData);
            var jsonUtf8 = json != null ? Encoding.UTF8.GetBytes(json) : null;
            var packedNames = boneNamesBytes > 0 ? poseScratch.PackedBoneNamesSpan(boneNamesBytes) : ReadOnlySpan<byte>.Empty;
            ulong hash = SceneVisibilityPolicy.ResolveStableAppearanceHash(
                hasPose,
                sameDrawPtr,
                hasCached,
                cached.AppearanceHash,
                cached.BoneTableHash,
                cached.JsonUtf8,
                jsonUtf8,
                packedNames,
                boneTableHash,
                out ulong resolvedBoneTableHash);
            cached = new CrowdAppearanceCache
            {
                Tick = nowTick,
                NextRefreshMs = LayoutIdentityHash.CrowdAppearanceRefreshMs(entityId, isFirstCycle: !hasCached),
                DrawPtr = (nint)draw,
                BoneTableHash = resolvedBoneTableHash,
                AppearanceHash = hash,
                JsonUtf8 = jsonUtf8 ?? (sameDrawPtr ? cached.JsonUtf8 : null),
                RaceSexId = human != null ? human->RaceSexId : (ushort)0,
                ModelType = (byte)modelType,
            };
            crowdAppearances[entityId] = cached;
        }

        if (cached.AppearanceHash != 0 && cached.JsonUtf8 != null &&
            (!sentCrowdAppearanceHashes.TryGetValue(entityId, out var lastSentHash) || lastSentHash != cached.AppearanceHash))
        {
            if (!appearanceBatchOpen)
            {
                appearanceBuilder.BeginAppearanceBatch(0, tsMs, epochU32, territoryU16, CrowdFrameFlags.None, 32 * 1024);
                appearanceBatchOpen = true;
            }
            if (appearanceBuilder.BodyCount < CrowdBinaryProtocol.MaxBodiesPerFrame)
            {
                var packedNames = boneNamesBytes > 0 ? poseScratch.PackedBoneNamesSpan(boneNamesBytes) : ReadOnlySpan<byte>.Empty;
                var entryHeader = new CrowdAppearanceEntryHeader
                {
                    EntityId = entityId,
                    AppearanceHash = cached.AppearanceHash,
                    OwnerEntityId = ownerEntityId,
                    Kind = kind,
                    ModelType = cached.ModelType,
                    RaceSexId = cached.RaceSexId,
                    BoneCount = (ushort)appearanceBoneCount,
                    Reserved = 0,
                    BoneNamesBytes = (uint)packedNames.Length,
                    AppearanceJsonBytes = (uint)cached.JsonUtf8.Length,
                };
                appearanceBuilder.WriteAppearance(in entryHeader, packedNames, cached.JsonUtf8);
                sentCrowdAppearanceHashes[entityId] = cached.AppearanceHash;
            }
        }

        var bodyFlags = CrowdBodyFlags.None;
        if (IsDrawObjectVisible(draw, nativeObj, isLocalPlayer: kind == CrowdEntityKind.LocalPlayer, isAttachmentHidden: false, skip3D))
            bodyFlags |= CrowdBodyFlags.IsVisible;
        if (ownerChar != null)
        {
            if (ownerChar->InCombat) bodyFlags |= CrowdBodyFlags.IsInCombat;
            if (ownerChar->IsWeaponDrawn) bodyFlags |= CrowdBodyFlags.IsWeaponDrawn;
            if (ownerChar->LifeSkillContainer.IsOffhandDrawn) bodyFlags |= CrowdBodyFlags.IsOffhandDrawn;
            if (ownerChar->Mount.MountObject != null) bodyFlags |= CrowdBodyFlags.IsMounted;
        }
        if (hasPose && boneCount > 0)
            bodyFlags |= CrowdBodyFlags.HasPose | CrowdBodyFlags.PoseFormatAffine;

        bool facingCamera = ownerChar != null && ownerChar->LookAt.IsFacingCamera;
        var visorFlags = LiveAppearance.ReadVisorFlags(character, drawData, facingCamera);
        ushort emoteId = ownerChar != null ? ownerChar->EmoteController.EmoteId : (ushort)0;
        ushort lipsOverride = ownerChar != null ? ownerChar->Timeline.LipsOverride : (ushort)0;
        float wetness = float.IsFinite(character->WeatherWetness) ? Math.Clamp(character->WeatherWetness, 0f, 1f) : 0f;

        var recordHeader = new CrowdBodyRecordHeader
        {
            EntityId = entityId,
            AppearanceHash = cached.AppearanceHash,
            OwnerEntityId = ownerEntityId,
            WorldPos = pos,
            WorldRot = rot,
            Scale = scale,
            Kind = kind,
            Tier = tier,
            PartialSkeletonCount = partialSkeletonCount,
            BodyFlags = bodyFlags,
            BoneCount = (ushort)boneCount,
            VisorFlags = visorFlags,
            EmoteId = emoteId,
            LipsOverride = lipsOverride,
            Wetness = wetness,
        };
        var bonesSpan = boneCount > 0 ? poseScratch.MatricesSpan(boneCount) : ReadOnlySpan<float>.Empty;
        if (CrowdOptions.WrinklesEnabled)
        {
            FacialWrinkleWeights wrinkles = default;
            bool hasWrinkles = (modelType is CharacterBase.ModelType.Human or CharacterBase.ModelType.DemiHuman) &&
                poseScratch.ExtractWrinkles(entityId, character, out wrinkles);
            if (!hasWrinkles) wrinkles = default;
            bool activeNow = hasWrinkles && wrinkles.HasAnyActivity();
            bool wasActive = activeWrinkleEntities.Contains(entityId);
            bool emitWrinkles = activeNow || wasActive;
            if (activeNow) activeWrinkleEntities.Add(entityId);
            else if (wasActive) activeWrinkleEntities.Remove(entityId);
            poseBuilder.WriteBody(in recordHeader, bonesSpan, in wrinkles, emitWrinkles);
        }
        else
        {
            poseBuilder.WriteBody(in recordHeader, bonesSpan);
        }
    }

    private unsafe string? TryReadSdkVfxPath(SceneVfxObject* vfxObj)
    {
        if (vfxObj == null) return null;
        var resInst = vfxObj->VfxResourceInstance;
        if (resInst == null) return null;
        var resObj = resInst->VfxResourceObject;
        if (resObj == null) return null;
        var handle = resObj->ApricotResourceHandle;
        if (handle == null) return null;
        nint key = (nint)handle;
        if (vfxPathCache.TryGetValue(key, out var cached)) return cached;
        var span = handle->FileName.AsSpan();
        if (span.Length is < 6 or > VfxStreamProtocol.MaxPathLengthBytes) return null;
        for (int i = 0; i < span.Length; i++)
            if (span[i] is < 0x20 or > 0x7E) return null;
        var path = Encoding.ASCII.GetString(span);
        if (!path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase)) return null;
        if (vfxPathCache.Count >= 4096) vfxPathCache.Clear();
        vfxPathCache[key] = path;
        return path;
    }

    private unsafe void CaptureVfx(SceneTransport sender, uint territory, long captureUs, long frameNow, double nowSec)
    {
        var local = objects.LocalPlayer;
        Vector3 origin = local != null ? local.Position : Vector3.Zero;
        ulong localId = local != null ? local.GameObjectId : 0UL;

        vfxSamplesScratch.Clear();

        // Source 1 (100% SDK-typed): Unified single-pass SceneWorld traversal (reuses ReadPier's walk on the same frame).
        bool worldOk;
        if (frameNow != 0 && lastSceneWorldWalkTick == frameNow)
        {
            worldOk = cachedWorldVfxAuthoritative;
        }
        else
        {
            int unusedCollisions = 0;
            worldOk = WalkSceneWorld(
                frameNow: frameNow,
                nowSec: nowSec,
                collectOrphanBg: false,
                collectWorldVfx: true,
                isIndoorHousing: false,
                seenBgObjects: null,
                found: null,
                scanCollisions: ref unusedCollisions);
        }

        for (int i = 0; i < cachedWorldVfxScratch.Count; i++)
        {
            var raw = cachedWorldVfxScratch[i];
            ulong caster = ResolveVfxActorId(raw.ActorCaster, raw.StaticCaster);
            ulong target = ResolveVfxActorId(raw.ActorTarget, raw.StaticTarget);
            vfxSamplesScratch.Add(new VfxSample(
                raw.Id,
                raw.Path,
                VfxSourceKind.WorldStatic,
                raw.Position,
                raw.Rotation,
                raw.Scale,
                raw.Color,
                raw.Speed,
                caster,
                target,
                IsVisible: raw.IsVisible,
                IsFadingOut: raw.IsFadingOut,
                IsDead: false));
        }

        // Source 2 (version-verified read-only): Global VfxData set + ApricotPool (combat/skill/status/actor VFX).
        var actorStatus = LiveVfx.Copy(rawActorVfxScratch, vfxVisitedScratch, vfxStackScratch, vfxPathCache);
        VfxRuntimeStatus = actorStatus.Status;
        bool actorAuthoritative = actorStatus.Status == "verified";

        if (actorAuthoritative)
        {
            for (int i = 0; i < rawActorVfxScratch.Count; i++)
            {
                var raw = rawActorVfxScratch[i];
                Vector3 pos = raw.Position;
                bool usedFallback = false;
                if (!raw.HasExplicitTransform && raw.CasterEntityId != 0 &&
                    vfxEntityPosLookup.TryGetValue(raw.CasterEntityId, out var casterPos))
                {
                    pos = casterPos;
                    usedFallback = true;
                }

                vfxSamplesScratch.Add(new VfxSample(
                    raw.VfxId,
                    raw.Path,
                    VfxSourceKind.ActorData,
                    pos,
                    raw.Rotation,
                    raw.Scale,
                    raw.ColorTint,
                    raw.Speed,
                    raw.CasterEntityId,
                    raw.TargetEntityId,
                    IsVisible: !raw.IsDead,
                    IsFadingOut: raw.IsFadingOut,
                    IsDead: raw.IsDead,
                    UsesCasterFallbackPos: usedFallback));
            }
        }

        double vfxNowSec = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        long tsMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (vfxTracker.Step(
                CollectionsMarshal.AsSpan(vfxSamplesScratch),
                origin,
                localId,
                vfxNowSec,
                (uint)sceneEpoch,
                (ushort)Math.Min(territory, ushort.MaxValue),
                tsMs,
                vfxBuilder,
                worldSourceAuthoritative: worldOk,
                actorSourceAuthoritative: actorAuthoritative))
        {
            vfxBuilder.SetSequence(++vfxSequence);
            sender.PublishVfx(vfxBuilder.Finish(), captureUs);
        }
    }

    /// <summary>
    /// Single-pass <c>SceneWorld</c> scene-graph traversal combining orphan <c>BgObject</c>
    /// collection and dynamic <c>VfxObject</c> capture so both channels never traverse the
    /// 16,384-node scene tree twice on the same frame. In outdoor non-housing maps
    /// (<c>IndoorTerritory == null</c>), orphan <c>BgObject</c> work is progressively sliced
    /// within a strict node/item/time budget to eliminate main-thread hitches.
    /// </summary>
    private unsafe bool WalkSceneWorld(
        long frameNow,
        double nowSec,
        bool collectOrphanBg,
        bool collectWorldVfx,
        bool isIndoorHousing,
        HashSet<nint>? seenBgObjects,
        Dictionary<int, PierItem>? found,
        ref int scanCollisions)
    {
        var sceneWorld = SceneWorld.Instance();
        if (sceneWorld == null)
        {
            if (collectWorldVfx)
            {
                cachedWorldVfxScratch.Clear();
                cachedWorldVfxAuthoritative = false;
                if (frameNow != 0) lastSceneWorldWalkTick = frameNow;
            }
            return false;
        }

        if (collectWorldVfx)
            cachedWorldVfxScratch.Clear();

        bool outdoorSlicedOrphans = collectOrphanBg && !isIndoorHousing && found != null && seenBgObjects != null;
        int sliceStart = outdoorSlicedOrphans ? outdoorOrphanCursor : 0;
        int sliceEnd = outdoorSlicedOrphans ? sliceStart + LayoutIdentityHash.OutdoorOrphanNodeSlice : LayoutIdentityHash.MaxSceneWorldNodes;
        int outdoorProcessedOrphans = 0;
        bool orphanBudgetExhausted = false;
        if (outdoorSlicedOrphans && sliceStart == 0)
            pendingOutdoorOrphans.Clear();

        long walkStartTick = outdoorSlicedOrphans ? Stopwatch.GetTimestamp() : 0;
        long orphanBudgetTicks = outdoorSlicedOrphans
            ? (long)(LayoutIdentityHash.OutdoorOrphanTimeBudgetMs * 0.001 * Stopwatch.Frequency)
            : 0;

        sceneWorldVisitedScratch.Clear();
        sceneWorldStackScratch.Clear();
        sceneWorldStackScratch.Add((nint)sceneWorld);

        int visitedNodes = 0;
        bool vfxAuthoritative = true;
        bool reachedTreeEnd = true;

        while (sceneWorldStackScratch.Count > 0)
        {
            var objPtr = (SceneObject*)sceneWorldStackScratch[^1];
            sceneWorldStackScratch.RemoveAt(sceneWorldStackScratch.Count - 1);
            if (objPtr == null || !sceneWorldVisitedScratch.Add((nint)objPtr)) continue;
            if (++visitedNodes > LayoutIdentityHash.MaxSceneWorldNodes)
            {
                vfxAuthoritative = false;
                break;
            }

            bool doOrphanHere = collectOrphanBg && found != null && seenBgObjects != null && !orphanBudgetExhausted;
            if (doOrphanHere && outdoorSlicedOrphans)
            {
                int nodeIndex = visitedNodes - 1;
                if (nodeIndex < sliceStart)
                {
                    doOrphanHere = false;
                }
                else if (nodeIndex >= sliceEnd ||
                         outdoorProcessedOrphans >= LayoutIdentityHash.OutdoorOrphanMaxItemsPerSlice ||
                         ((nodeIndex & 63) == 0 && (Stopwatch.GetTimestamp() - walkStartTick) >= orphanBudgetTicks))
                {
                    orphanBudgetExhausted = true;
                    doOrphanHere = false;
                    if (!collectWorldVfx)
                    {
                        reachedTreeEnd = false;
                        break;
                    }
                }
            }

            if (doOrphanHere || collectWorldVfx)
            {
                var objType = objPtr->GetObjectType();
                if (doOrphanHere && objType == ObjectType.BgObject && !seenBgObjects!.Contains((nint)objPtr))
                {
                    var bgObj = (BgObject*)objPtr;
                    // Strictly check bit 0x01 (logical visibility) — never emit hidden orphan BgObjects.
                    if (SceneVisibilityPolicy.IsOrphanBgObjectVisible(true, bgObj->Flags))
                    {
                        var path = TryReadSdkBgModelPath(bgObj->ModelResourceHandle);
                        if (path != null)
                        {
                            var columns = new float[12];
                            if (TryComputeTransformMatrix(bgObj->Position, bgObj->Rotation, bgObj->Scale, columns))
                            {
                                float[]? tintRgb = null;
                                var stainBuf = bgObj->StainBuffer;
                                if (stainBuf != null)
                                {
                                    var srgb = stainBuf->SrgbByteColor;
                                    var lin = stainBuf->LinearFloatColor;
                                    tintRgb = StainColor.TryReadLinearTint(srgb.R, srgb.G, srgb.B, srgb.A, lin.X, lin.Y, lin.Z, lin.W);
                                }
                                var orphanHash = LayoutIdentityHash.ForOrphanBgObject((nint)bgObj);
                                var key = ResolveUniqueId(found!, layoutIds, ref nextLayoutId, orphanHash, (nint)bgObj, ref scanCollisions);
                                TryLogSkeletalBgPart(key, path, bgObj);
                                var item = new PierItem(key, path, columns, false, tintRgb: tintRgb);
                                if (outdoorSlicedOrphans)
                                {
                                    pendingOutdoorOrphans[(nint)bgObj] = item;
                                    outdoorProcessedOrphans++;
                                }
                                else
                                {
                                    found![key] = item;
                                }
                                seenBgObjects.Add((nint)bgObj);
                            }
                        }
                    }
                }
                else if (collectWorldVfx && objType == ObjectType.VfxObject && !layoutVfxObjects.Contains((nint)objPtr))
                {
                    var vfx = (SceneVfxObject*)objPtr;
                    var path = TryReadSdkVfxPath(vfx);
                    if (path != null)
                    {
                        var pos = new Vector3(vfx->Position.X, vfx->Position.Y, vfx->Position.Z);
                        var rot = new Quaternion(vfx->Rotation.X, vfx->Rotation.Y, vfx->Rotation.Z, vfx->Rotation.W);
                        var scale = new Vector3(vfx->Scale.X, vfx->Scale.Y, vfx->Scale.Z);
                        var color = new Vector4(vfx->Color.X, vfx->Color.Y, vfx->Color.Z, vfx->Color.W);
                        bool fading = (vfx->SomeFlags & 0x40) != 0 || (float.IsFinite(vfx->FadeOutFrames) && vfx->FadeOutFrames > 0f);
                        ulong id = LiveVfx.DeriveVfxId((ulong)vfx, 0UL, VfxSourceKind.WorldStatic);

                        cachedWorldVfxScratch.Add(new RawWorldVfxEntry
                        {
                            Id = id,
                            Path = path,
                            Position = pos,
                            Rotation = rot,
                            Scale = scale,
                            Color = color,
                            Speed = vfx->Speed,
                            ActorCaster = vfx->ActorCaster,
                            StaticCaster = vfx->StaticCaster,
                            ActorTarget = vfx->ActorTarget,
                            StaticTarget = vfx->StaticTarget,
                            IsVisible = vfx->IsVisible,
                            IsFadingOut = fading,
                        });
                    }
                }
            }

            var firstChild = objPtr->ChildObject;
            if (firstChild != null)
            {
                var cur = firstChild;
                int guard = 0;
                do
                {
                    if (cur != null && !sceneWorldVisitedScratch.Contains((nint)cur))
                        sceneWorldStackScratch.Add((nint)cur);
                    cur = cur != null ? cur->NextSiblingObject : null;
                }
                while (cur != null && cur != firstChild && ++guard < LayoutIdentityHash.MaxSceneWorldNodes);
            }
        }

        if (outdoorSlicedOrphans)
        {
            if (reachedTreeEnd && !orphanBudgetExhausted)
            {
                committedOutdoorOrphans.Clear();
                foreach (var kv in pendingOutdoorOrphans)
                    committedOutdoorOrphans[kv.Key] = kv.Value;
                pendingOutdoorOrphans.Clear();
                outdoorOrphanCursor = 0;
                nextOutdoorOrphanSweepSec = nowSec + LayoutIdentityHash.OutdoorOrphanSweepCooldownSeconds;
            }
            else
            {
                outdoorOrphanCursor = Math.Max(sliceStart + 1, Math.Min(visitedNodes, sliceEnd));
            }
        }

        if (collectWorldVfx)
        {
            cachedWorldVfxAuthoritative = vfxAuthoritative;
            if (frameNow != 0) lastSceneWorldWalkTick = frameNow;
        }

        return vfxAuthoritative;
    }

    private ulong ResolveVfxActorId(int actorId, int staticId)
    {
        uint candidate = actorId is not 0 and not -1 ? (uint)actorId :
            staticId is not 0 and not -1 ? (uint)staticId : 0u;
        if (candidate is 0u or 0xE0000000u) return 0UL;
        return entityIdLookup.TryGetValue(candidate, out var resolved) ? resolved : candidate;
    }
}
