using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using RenderLab;
using RenderLab.Scene;

internal static unsafe class CameraFastPathChecks
{
    private static void Require(bool ok, string condition)
    {
        if (!ok) throw new InvalidDataException($"CameraFastPathCheck failed: {condition}");
    }

    public static void Run()
    {
        CheckStructLayout();
        CheckRoundTripAndSelfHeal();
        CheckConcurrentSeqlockZeroTearing();
        CheckHighRefreshSceneSyncPolicy();
        CheckLayoutIdentityHashAndZeroAllocBenchmark();
        CheckCameraToPhotonStats();
        Console.WriteLine("Camera fast-path SHM, 144/240Hz policy, ReadPier FNV-1a zero-alloc, and Camera-to-Photon checks passed");
    }

    private static void CheckStructLayout()
    {
        Require(sizeof(GpuRingProtocol.CameraFastPath) == 128, "CameraFastPath size == 128");
        Require(GpuRingProtocol.CameraFastPathShmOffset == 0x980, "SHM offset == 0x980");
        Require(GpuRingProtocol.CameraFastPathShmOffset % 64 == 0, "64B cache-line aligned");
        Require(GpuRingProtocol.CameraFastPathShmOffset >= GpuRingProtocol.ShmOffset + sizeof(GpuRingProtocol.RingHeader),
            "no overlap with RingHeader");
        Require(GpuRingProtocol.CameraFastPathShmOffset + sizeof(GpuRingProtocol.CameraFastPath) <= 4096,
            "fits in 4096B SHM header page");

        Require((int)Marshal.OffsetOf<GpuRingProtocol.CameraFastPath>(nameof(GpuRingProtocol.CameraFastPath.Seqlock)) == 0x00, "seqlock @ 0x00");
        Require((int)Marshal.OffsetOf<GpuRingProtocol.CameraFastPath>(nameof(GpuRingProtocol.CameraFastPath.CameraSeq)) == 0x08, "camera_seq @ 0x08");
        Require((int)Marshal.OffsetOf<GpuRingProtocol.CameraFastPath>(nameof(GpuRingProtocol.CameraFastPath.CaptureMonoUs)) == 0x10, "capture_mono_us @ 0x10");
        Require((int)Marshal.OffsetOf<GpuRingProtocol.CameraFastPath>(nameof(GpuRingProtocol.CameraFastPath.TerritoryId)) == 0x18, "territory_id @ 0x18");
        Require((int)Marshal.OffsetOf<GpuRingProtocol.CameraFastPath>(nameof(GpuRingProtocol.CameraFastPath.SceneEpoch)) == 0x1C, "scene_epoch @ 0x1C");
        Require((int)Marshal.OffsetOf<GpuRingProtocol.CameraFastPath>(nameof(GpuRingProtocol.CameraFastPath.PosX)) == 0x20, "pos[0] @ 0x20");
        Require((int)Marshal.OffsetOf<GpuRingProtocol.CameraFastPath>(nameof(GpuRingProtocol.CameraFastPath.LookAtX)) == 0x2C, "look_at[0] @ 0x2C");
        Require((int)Marshal.OffsetOf<GpuRingProtocol.CameraFastPath>(nameof(GpuRingProtocol.CameraFastPath.UpX)) == 0x38, "up[0] @ 0x38");
        Require((int)Marshal.OffsetOf<GpuRingProtocol.CameraFastPath>(nameof(GpuRingProtocol.CameraFastPath.VfovRad)) == 0x44, "vfov_rad @ 0x44");
        Require((int)Marshal.OffsetOf<GpuRingProtocol.CameraFastPath>(nameof(GpuRingProtocol.CameraFastPath.Aspect)) == 0x48, "aspect @ 0x48");
        Require((int)Marshal.OffsetOf<GpuRingProtocol.CameraFastPath>(nameof(GpuRingProtocol.CameraFastPath.Flags)) == 0x4C, "flags @ 0x4C");
        Require((int)Marshal.OffsetOf<GpuRingProtocol.CameraFastPath>(nameof(GpuRingProtocol.CameraFastPath.Ff14PresentUs)) == 0x50, "ff14_present_us @ 0x50");
        Require((int)Marshal.OffsetOf<GpuRingProtocol.CameraFastPath>(nameof(GpuRingProtocol.CameraFastPath.Ff14PeriodUs)) == 0x58, "ff14_period_us @ 0x58");
        Require((int)Marshal.OffsetOf<GpuRingProtocol.CameraFastPath>(nameof(GpuRingProtocol.CameraFastPath.Reserved0)) == 0x60, "reserved[0] @ 0x60");
    }

    private static void CheckRoundTripAndSelfHeal()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var bridge = new SharedFrameBridge();
            Require(bridge.Open(path), "open temp shm");
            Require(!bridge.TryReadCameraFastPath(out _), "uninitialized camera block returns false");

            var nowUs = Samples.NowUs;
            bridge.WritePresentTiming(nowUs - 2000, 6944);
            bridge.WriteCameraFastPath(
                cameraSeq: 42,
                captureMonoUs: nowUs,
                territoryId: 641,
                sceneEpoch: 7,
                valid: true,
                cameraCut: true,
                pos: new Vector3(10.5f, 20.25f, -30.75f),
                lookAt: new Vector3(11.5f, 20.25f, -29.75f),
                up: Vector3.UnitY,
                vfovRad: 0.7853982f,
                aspect: 3365f / 1318f);

            Require(bridge.TryReadCameraFastPath(out var snap), "read published camera");
            Require(snap.Seqlock == 2 && snap.CameraSeq == 42 && snap.CaptureMonoUs == nowUs, "seq and capture_mono_us");
            Require(snap.TerritoryId == 641 && snap.SceneEpoch == 7, "territory and epoch");
            Require(snap.IsValid && snap.IsCameraCut, "valid + camera_cut flags");
            Require(snap.Position == new Vector3(10.5f, 20.25f, -30.75f), "pos preserved");
            Require(snap.LookAt == new Vector3(11.5f, 20.25f, -29.75f), "look_at preserved");
            Require(snap.Up == Vector3.UnitY, "up preserved");
            Require(MathF.Abs(snap.VfovRad - 0.7853982f) < 1e-6f && MathF.Abs(snap.Aspect - 3365f / 1318f) < 1e-5f, "fov/aspect");
            // Camera write must preserve independently written render-thread present timing!
            Require(snap.Ff14PresentUs == nowUs - 2000 && snap.Ff14PeriodUs == 6944, "present timing untouched by camera write");

            // Simulate crashed writer leaving odd seqlock in raw memory -> reader rejects, next writer self-heals.
            var mem = Marshal.AllocHGlobal(sizeof(GpuRingProtocol.CameraFastPath));
            try
            {
                var raw = (GpuRingProtocol.CameraFastPath*)mem;
                new Span<byte>(raw, sizeof(GpuRingProtocol.CameraFastPath)).Clear();
                raw->Seqlock = 5; // odd
                Require(!GpuRingProtocol.TryReadCameraFastPath(raw, out _), "odd seqlock rejected");
                GpuRingProtocol.WriteCameraFastPath(raw, 99, nowUs, 130, 2, true, false,
                    Vector3.One, Vector3.UnitZ, Vector3.UnitY, 0.8f, 1.77f);
                Require(GpuRingProtocol.TryReadCameraFastPath(raw, out var healed) &&
                    (healed.Seqlock & 1UL) == 0 && healed.CameraSeq == 99 && healed.IsValid && !healed.IsCameraCut,
                    "odd seqlock self-healed on next write");
            }
            finally
            {
                Marshal.FreeHGlobal(mem);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void CheckConcurrentSeqlockZeroTearing()
    {
        var mem = Marshal.AllocHGlobal(sizeof(GpuRingProtocol.CameraFastPath));
        try
        {
            var cam = (GpuRingProtocol.CameraFastPath*)mem;
            new Span<byte>(cam, sizeof(GpuRingProtocol.CameraFastPath)).Clear();

            const ulong totalWrites = 200_000;
            int done = 0;
            long torn = 0;
            long nonMonotonicCam = 0;
            long nonMonotonicPresent = 0;
            long successfulReads = 0;

            var presentWriter = new Thread(() =>
            {
                long ts = 1_000_000;
                while (Volatile.Read(ref done) == 0)
                {
                    ts += 6944;
                    GpuRingProtocol.WritePresentTiming(cam, ts, 6944);
                }
            });

            var reader = new Thread(() =>
            {
                ulong lastCamSeq = 0;
                long lastPresent = 0;
                while (Volatile.Read(ref done) == 0)
                {
                    if (!GpuRingProtocol.TryReadCameraFastPath(cam, out var snap))
                    {
                        Thread.SpinWait(4);
                        continue;
                    }
                    var k = snap.CameraSeq;
                    if (k < lastCamSeq) Interlocked.Increment(ref nonMonotonicCam);
                    lastCamSeq = k;

                    if (snap.Ff14PresentUs < lastPresent) Interlocked.Increment(ref nonMonotonicPresent);
                    lastPresent = snap.Ff14PresentUs;

                    // Verify every field within the Seqlock snapshot belongs to the exact same write k!
                    float fk = (float)k;
                    uint expectedTerritory = (uint)(k & 0xFFFF);
                    uint expectedEpoch = (uint)((k >> 1) & 0xFFFF);
                    bool expectedCut = (k & 7) == 0;
                    if (snap.CaptureMonoUs != (long)(k * 1000) ||
                        snap.TerritoryId != expectedTerritory ||
                        snap.SceneEpoch != expectedEpoch ||
                        snap.Position.X != fk || snap.Position.Y != fk + 1f || snap.Position.Z != fk + 2f ||
                        snap.LookAt.X != fk + 3f || snap.LookAt.Y != fk + 4f || snap.LookAt.Z != fk + 5f ||
                        snap.Up.X != 0f || snap.Up.Y != 1f || snap.Up.Z != 0f ||
                        snap.VfovRad != 0.5f + (k % 100) * 0.001f ||
                        snap.Aspect != 1.5f + (k % 50) * 0.01f ||
                        !snap.IsValid || snap.IsCameraCut != expectedCut)
                    {
                        Interlocked.Increment(ref torn);
                    }
                    Interlocked.Increment(ref successfulReads);
                }
            });

            presentWriter.Start();
            reader.Start();

            for (ulong k = 1; k <= totalWrites; k++)
            {
                float fk = (float)k;
                GpuRingProtocol.WriteCameraFastPath(
                    cam,
                    cameraSeq: k,
                    captureMonoUs: (long)(k * 1000),
                    territoryId: (uint)(k & 0xFFFF),
                    sceneEpoch: (uint)((k >> 1) & 0xFFFF),
                    valid: true,
                    cameraCut: (k & 7) == 0,
                    pos: new Vector3(fk, fk + 1f, fk + 2f),
                    lookAt: new Vector3(fk + 3f, fk + 4f, fk + 5f),
                    up: Vector3.UnitY,
                    vfovRad: 0.5f + (k % 100) * 0.001f,
                    aspect: 1.5f + (k % 50) * 0.01f);
            }

            Volatile.Write(ref done, 1);
            presentWriter.Join();
            reader.Join();

            Require(torn == 0, $"Seqlock zero torn snapshots across {totalWrites} writes (got {torn})");
            Require(nonMonotonicCam == 0, $"monotonic camera_seq (got {nonMonotonicCam})");
            Require(nonMonotonicPresent == 0, $"monotonic ff14_present_us (got {nonMonotonicPresent})");
            Require(successfulReads > 1000, $"substantial concurrent reads (got {successfulReads})");
            Require(GpuRingProtocol.TryReadCameraFastPath(cam, out var finalSnap) && finalSnap.CameraSeq == totalWrites,
                "final write visible");
            Console.WriteLine($"  [Seqlock] {totalWrites} writes / {successfulReads} concurrent reads: torn=0");
        }
        finally
        {
            Marshal.FreeHGlobal(mem);
        }
    }

    private static void CheckHighRefreshSceneSyncPolicy()
    {
        static Frame MakeFrame(long seq, float camX) =>
            new(1, seq, 641, [camX, 10f, 20f], [camX + 1f, 10f, 21f], 45f, 3365f / 1318f, [], 42000f, 1, 0f, 0, 1);

        // 1) Auto mode must NOT halve 144Hz FF14 (6.944ms +/- jitter) to 72Hz!
        var policy144 = new SceneSyncPolicy(); // AutoTargetHz
        Require(policy144.EffectiveMinIntervalMs <= 3.8,
            $"Auto EffectiveMinIntervalMs must be <= 3.8ms, got {policy144.EffectiveMinIntervalMs:F2}");

        var state = new ChannelSample { Connected = 1 };
        long t = 1_000_000;
        int sent144 = 0;
        long[] jitter144Us = [6_400, 7_500, 6_650, 7_250, 6_800, 7_066];
        for (int i = 0; i < 144; i++)
        {
            // Simulate fast 120-144 FPS UE with occasional 1-2 frame lag glitches
            long ueApplied = Math.Max(0, state.Sequence - (i % 15 == 0 ? 2 : 0));
            if (policy144.ShouldSample(t, state, false, ueAppliedSeq: ueApplied, ueTickMeanUs: 7_500))
            {
                policy144.RecordSampled(t);
                var f = MakeFrame(sent144 + 1, i * 0.05f);
                if (policy144.ShouldPublish(f, t, false))
                {
                    sent144++;
                    state.Sequence = sent144;
                }
            }
            t += jitter144Us[i % jitter144Us.Length];
        }
        Require(sent144 == 144, $"144Hz FF14 Auto mode must capture all 144 frames without halving, got {sent144}");

        // 2) Auto mode at 240Hz (4.167ms) captures all 240 frames!
        var policy240 = new SceneSyncPolicy();
        state = new ChannelSample { Connected = 1 };
        t = 1_000_000;
        int sent240 = 0;
        for (int i = 0; i < 240; i++)
        {
            if (policy240.ShouldSample(t, state, false, ueAppliedSeq: state.Sequence, ueTickMeanUs: 4_200))
            {
                policy240.RecordSampled(t);
                var f = MakeFrame(sent240 + 1, i * 0.02f);
                if (policy240.ShouldPublish(f, t, false))
                {
                    sent240++;
                    state.Sequence = sent240;
                }
            }
            t += 4_167;
        }
        Require(sent240 == 240, $"240Hz Auto mode must capture all 240 frames, got {sent240}");

        // 3) Explicit /renderlab rate auto|60|90|120|144|240 parsing
        foreach (var hz in new[] { 60, 90, 120, 144, 240 })
            Require(SceneCommand.Parse($"rate {hz}") == new SceneCommand(SceneAction.Rate, RateHz: hz), $"rate {hz}");
        Require(SceneCommand.Parse("rate auto") == new SceneCommand(SceneAction.Rate, RateHz: 0), "rate auto");
    }

    private static void CheckLayoutIdentityHashAndZeroAllocBenchmark()
    {
        // 1) Steady-state backoff: 500ms -> 2500ms after 2 consecutive unchanged scans
        Require(LayoutIdentityHash.PierScanIntervalMs(0) == 500.0, "scan 0 -> 500ms");
        Require(LayoutIdentityHash.PierScanIntervalMs(1) == 500.0, "scan 1 -> 500ms");
        Require(LayoutIdentityHash.PierScanIntervalMs(2) == 2500.0, "scan 2 -> 2500ms steady-state");
        Require(LayoutIdentityHash.PierScanIntervalMs(10) == 2500.0, "scan 10 -> 2500ms steady-state");

        // 2) Crowd appearance stagger: 50 entities spread cleanly across 32 buckets [1000..1968.75ms], then 1000ms
        var buckets = new HashSet<double>();
        for (ulong e = 1; e <= 64; e++)
        {
            var first = LayoutIdentityHash.CrowdAppearanceRefreshMs(e, isFirstCycle: true);
            var next = LayoutIdentityHash.CrowdAppearanceRefreshMs(e, isFirstCycle: false);
            Require(first is >= 1000.0 and < 2000.0, $"first stagger in [1000, 2000), got {first}");
            Require(next == 1000.0, $"subsequent interval == 1000ms, got {next}");
            buckets.Add(first);
        }
        Require(buckets.Count == 32, $"expected 32 distinct stagger buckets, got {buckets.Count}");

        // 3) Collision-free determinism across 10,000 simulated layout instances (incl. SharedGroup children)
        const int instanceCount = 5_000;
        var map = new Dictionary<ulong, int>(instanceCount * 2);
        int nextId = 0;
        for (uint layer = 0; layer < 10; layer++)
        {
            ulong root = LayoutIdentityHash.ForLayoutRoot(isGlobal: layer == 9, layoutKey: 100 + layer, layerKey: 1000 + layer);
            for (uint i = 0; i < instanceCount / 10; i++)
            {
                ulong h1 = LayoutIdentityHash.ExtendInstance(root, instanceType: 1, instanceKey: i);
                Require(map.TryAdd(h1, ++nextId), $"unique top-level hash {layer}/{i}");
                ulong sg = LayoutIdentityHash.ExtendInstance(root, instanceType: 6, instanceKey: i);
                ulong child0 = LayoutIdentityHash.ExtendInstance(LayoutIdentityHash.ExtendChild(sg, 0), instanceType: 1, instanceKey: 10000 + i);
                ulong child1 = LayoutIdentityHash.ExtendInstance(LayoutIdentityHash.ExtendChild(sg, 1), instanceType: 1, instanceKey: 10000 + i);
                Require(child0 != child1, "different SharedGroup ordinals hash distinctly");
                Require(map.TryAdd(child0, ++nextId) && map.TryAdd(child1, ++nextId), "unique child hashes");
            }
        }
        Require(map.Count == instanceCount * 3, $"all {instanceCount * 3} distinct hashes registered");

        // 4) Zero-allocation hot-path benchmark simulating 5,000-instance ReadPier lookup pass (x20 passes)
        const int passes = 20;
        // Warmup JIT
        int warmupHits = 0;
        for (uint layer = 0; layer < 10; layer++)
        {
            ulong root = LayoutIdentityHash.ForLayoutRoot(layer == 9, 100 + layer, 1000 + layer);
            for (uint i = 0; i < instanceCount / 10; i++)
                if (map.TryGetValue(LayoutIdentityHash.ExtendInstance(root, 1, i), out _)) warmupHits++;
        }
        Require(warmupHits == instanceCount, "warmup hits");

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long startTs = Stopwatch.GetTimestamp();
        int totalHits = 0;
        for (int p = 0; p < passes; p++)
        {
            for (uint layer = 0; layer < 10; layer++)
            {
                ulong root = LayoutIdentityHash.ForLayoutRoot(layer == 9, 100 + layer, 1000 + layer);
                for (uint i = 0; i < instanceCount / 10; i++)
                {
                    ulong h = LayoutIdentityHash.ExtendInstance(root, 1, i);
                    if (map.TryGetValue(h, out var id) && id > 0) totalHits++;
                }
            }
        }
        var elapsed = Stopwatch.GetElapsedTime(startTs);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        long allocatedBytes = allocAfter - allocBefore;
        Require(totalHits == instanceCount * passes, $"all {instanceCount * passes} hot-path lookups hit");
        Require(allocatedBytes == 0, $"ReadPier FNV-1a hot path must allocate 0 bytes, got {allocatedBytes}");
        double usPerScan = elapsed.TotalMicroseconds / passes;
        Console.WriteLine($"  [ReadPier Hash Bench] {instanceCount} instances x {passes} scans: {usPerScan:F1} us/scan, heap alloc={allocatedBytes} B");
    }

    private static void CheckCameraToPhotonStats()
    {
        var g = new GpuStats(555);
        Require(!g.HasCameraToPhoton && g.CameraToPhoton.MeanUs == -1, "empty stats -> no Camera-to-Photon");

        // Frame without marker_capture_us (0) must NOT pollute Camera-to-Photon
        var utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var noMarker = new GpuStamp(555, 1, utc, 500, Camera: 1, Epoch: 1, CaptureUs: 0, RenderFrame: 1, MarkerMs: utc, SubmitUs: 100, WaitUs: 200);
        g.Received(noMarker, Samples.NowUs);
        g.Submitted(1, Samples.NowUs);
        Require(!g.HasCameraToPhoton, "marker_capture_us==0 keeps Camera-to-Photon unavailable");

        // Frame WITH marker_capture_us > 0 computes real Camera-to-Photon latency
        var capUs = Samples.NowUs - 18_500;
        var withMarker = new GpuStamp(555, 2, utc, 600, Camera: 10, Epoch: 1, CaptureUs: capUs, RenderFrame: 2, MarkerMs: utc, SubmitUs: 120, WaitUs: 250);
        g.Received(withMarker, Samples.NowUs);
        g.Submitted(2, Samples.NowUs);
        Require(g.HasCameraToPhoton && g.LastCameraToPhotonUs is >= 18_000 and < 1_000_000,
            $"real Camera-to-Photon measured (got {g.LastCameraToPhotonUs} us)");
        Require(g.CameraToPhoton.MeanUs >= 18_000, $"CameraToPhoton mean >= 18ms (got {g.CameraToPhoton.MeanUs} us)");
    }
}
