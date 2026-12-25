using System.Runtime.InteropServices;
using RenderLab;
using RenderLab.Scene;

internal static unsafe class RingBufferChecks
{
    private static void Require(bool ok, string condition)
    {
        if (!ok) throw new InvalidDataException($"RingBufferCheck failed: {condition}");
    }

    public static void Run()
    {
        CheckStructLayout();
        CheckStateMachineScenarios();
        CheckConcurrentAtomicOrdering();
        CheckSceneSyncPolicy();
        Console.WriteLine("Ring buffer protocol, concurrency, and 60Hz+ SceneSync checks passed");
    }

    private static void CheckStructLayout()
    {
        Require(sizeof(GpuRingProtocol.RingSlot) == 128, "RingSlot size == 128");
        Require(sizeof(GpuRingProtocol.RingHeader) == 0x240, "RingHeader size == 0x240");
        Require(GpuRingProtocol.ShmOffset + sizeof(GpuRingProtocol.RingHeader) <= 4096, "Fits in 4096B page");
        Require((int)Marshal.OffsetOf<GpuRingProtocol.RingHeader>(nameof(GpuRingProtocol.RingHeader.LatestReadySeq)) == 0x40, "cache line 1");
        Require((int)Marshal.OffsetOf<GpuRingProtocol.RingHeader>(nameof(GpuRingProtocol.RingHeader.ConsumerAckSeq)) == 0x80, "cache line 2");
        Require((int)Marshal.OffsetOf<GpuRingProtocol.RingHeader>(nameof(GpuRingProtocol.RingHeader.Slot0)) == 0xC0, "slot0 offset");
        Require((int)Marshal.OffsetOf<GpuRingProtocol.RingHeader>(nameof(GpuRingProtocol.RingHeader.Slot1)) == 0x140, "slot1 offset");
        Require((int)Marshal.OffsetOf<GpuRingProtocol.RingHeader>(nameof(GpuRingProtocol.RingHeader.Slot2)) == 0x1C0, "slot2 offset");
    }

    private static void CheckStateMachineScenarios()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var bridge = new SharedFrameBridge();
            Require(bridge.Open(path), "open temp shm");

            using var raw = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            using var mmf = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(
                raw, null, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.ReadWrite,
                HandleInheritability.None, leaveOpen: true);
            using var acc = mmf.CreateViewAccessor(0, 4096);
            byte* basePtr = null;
            acc.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
            try
            {
                var hdr = (GpuRingProtocol.RingHeader*)(basePtr + GpuRingProtocol.ShmOffset);
                var utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                ReadOnlySpan<nint> handles = [0x1001, 0x1002, 0x1003];

                // 1) Inactive before Activate()
                GpuRingProtocol.Initialize(hdr, 1920, 1080, 28, generation: 1, handles, utc);
                Require(!bridge.TryGetGpuRingSession(out _), "inactive before activate");

                // 2) Normal 60/120 FPS round-robin: 100% FREE slot hit rate, zero drops
                GpuRingProtocol.Activate(hdr, sessionId: 777, utc);
                Require(bridge.TryGetGpuRingSession(out var sess) &&
                    sess is { Session: 777, Generation: 1, SlotCount: 3, Width: 1920, Height: 1080, Handle0: 0x1001, Handle1: 0x1002, Handle2: 0x1003 },
                    "active session metadata");

                uint cursor = 0;
                ulong lastClaimed = 0;
                var stats = new GpuStats(777);
                for (ulong seq = 1; seq <= 12; seq++)
                {
                    int s = GpuRingProtocol.TryProducerAcquire(hdr, ref cursor, out var overwrite);
                    Require(s >= 0 && !overwrite, $"seq {seq} acquired FREE slot");
                    GpuRingProtocol.ProducerPublish(hdr, s, 1, seq, utc, 120, 450, 620,
                        camera: (long)seq, epoch: 3, captureUs: Samples.NowUs - 2000, renderFrame: (long)seq, markerMs: utc);
                    Require(bridge.TryClaimGpuRingSlot(777, 1, lastClaimed, out var cs, out var cseq, out var stamp), $"claim {seq}");
                    Require(cs == s && cseq == seq && stamp.WaitUs == 450 && stamp.SubmitUs == 120, "claimed matches published");
                    lastClaimed = cseq;
                    stats.Received(stamp, Samples.NowUs);
                    Require(bridge.ReleaseGpuRingSlot(777, 1, cs, cseq, 180), "release reading -> free");
                    stats.Confirmed(180);
                }
                Require(bridge.TryGetGpuRingSession(out sess) &&
                    sess.SlotHits == 12 && sess.DroppedOverwrite == 0 && sess.DroppedBusy == 0 && sess.Consumed == 12,
                    "100% slot hit rate in lockstep");
                stats.UpdateRingTelemetry(sess);
                Require(stats.RingSlotHitRate == 100.0 && stats.Wait.Read().MeanUs == 450 && stats.Query.Read().MeanUs == 180,
                    "GpuStats ring telemetry");

                // 3) Slow producer / repeat present: claiming again with no new frame returns false cleanly
                Require(!bridge.TryClaimGpuRingSlot(777, 1, lastClaimed, out _, out _, out _), "no duplicate claim");

                // 4) Slow consumer drop-oldest: consumer holds 1 slot in READING while producer writes 5 frames
                int sA = GpuRingProtocol.TryProducerAcquire(hdr, ref cursor, out _);
                GpuRingProtocol.ProducerPublish(hdr, sA, 1, 13, utc, 100, 300, 500);
                Require(bridge.TryClaimGpuRingSlot(777, 1, lastClaimed, out var heldSlot, out var heldSeq, out _) && heldSlot == sA && heldSeq == 13,
                    "consumer holds slot in READING");
                lastClaimed = 13;

                // Producer writes frames 14, 15 (into the 2 FREE slots), then 16, 17, 18 (must drop-oldest READY, NEVER touching heldSlot!)
                for (ulong seq = 14; seq <= 18; seq++)
                {
                    int s = GpuRingProtocol.TryProducerAcquire(hdr, ref cursor, out var ow);
                    Require(s >= 0 && s != heldSlot, $"producer never touches READING slot (seq {seq})");
                    Require(ow == (seq >= 16), $"drop-oldest triggered on seq {seq}");
                    GpuRingProtocol.ProducerPublish(hdr, s, 1, seq, utc, 100, 300, 500);
                }
                // Release heldSlot, then consumer must immediately jump to newest frame (18) and reclaim older READY (17)!
                Require(bridge.ReleaseGpuRingSlot(777, 1, heldSlot, heldSeq, 200), "release held");
                Require(bridge.TryClaimGpuRingSlot(777, 1, lastClaimed, out var latestSlot, out var latestSeq, out _), "claim newest after burst");
                Require(latestSeq == 18, $"expected newest frame 18, got {latestSeq}");
                Require(bridge.ReleaseGpuRingSlot(777, 1, latestSlot, latestSeq, 150), "release latest");
                Require(bridge.TryGetGpuRingSession(out sess) && sess.DroppedOverwrite == 3 && sess.SkippedOlder == 1 && sess.DroppedBusy == 0,
                    $"drop-oldest={sess.DroppedOverwrite} skipped={sess.SkippedOlder} busy={sess.DroppedBusy}");

                // 5) All 3 slots busy -> producer never blocks, increments DroppedBusy
                int b0 = GpuRingProtocol.TryProducerAcquire(hdr, ref cursor, out _);
                int b1 = GpuRingProtocol.TryProducerAcquire(hdr, ref cursor, out _);
                int b2 = GpuRingProtocol.TryProducerAcquire(hdr, ref cursor, out _);
                Require(b0 >= 0 && b1 >= 0 && b2 >= 0, "all 3 slots WRITING");
                int bNone = GpuRingProtocol.TryProducerAcquire(hdr, ref cursor, out _);
                Require(bNone == -1 && Volatile.Read(ref hdr->ProducerDroppedBusyCount) == 1, "non-blocking busy drop");
                // Clean up WRITING slots
                for (int i = 0; i < 3; i++) Interlocked.Exchange(ref hdr->GetSlot(i)->State, (int)GpuRingProtocol.SlotFree);

                // 6) Resize generation increment (1 -> 2): new resolution & handles, old gen rejected
                ReadOnlySpan<nint> handles2 = [0x2001, 0x2002, 0x2003];
                GpuRingProtocol.Deactivate(hdr);
                Require(!bridge.TryGetGpuRingSession(out _), "deactivated during resize");
                GpuRingProtocol.Initialize(hdr, 2560, 1440, 28, generation: 2, handles2, utc);
                GpuRingProtocol.Activate(hdr, sessionId: 888, utc);
                Require(bridge.TryGetGpuRingSession(out sess) &&
                    sess is { Session: 888, Generation: 2, Width: 2560, Height: 1440, Handle0: 0x2001, Handle2: 0x2003 },
                    "resize gen 2 active");
                int g2s = GpuRingProtocol.TryProducerAcquire(hdr, ref cursor, out _);
                GpuRingProtocol.ProducerPublish(hdr, g2s, 2, 1, utc, 80, 250, 350);
                // Claim with stale generation=1 must fail
                Require(!bridge.TryClaimGpuRingSlot(888, 1, 0, out _, out _, out _), "stale generation rejected");
                Require(bridge.TryClaimGpuRingSlot(888, 2, 0, out var g2c, out var g2seq, out _) && g2c == g2s && g2seq == 1,
                    "new generation claimed");
                Require(bridge.ReleaseGpuRingSlot(888, 2, g2c, g2seq, 100), "release gen 2");

                // 7) Stale producer heartbeat rejected & reconnect recovers
                Volatile.Write(ref hdr->ProducerHeartbeatMs, utc - 5000);
                Require(!bridge.TryGetGpuRingSession(out _), "stale heartbeat rejected");
                Require(!bridge.TryGetGpuFrame(out _, out _, out _, out _, out _, out _), "TryGetGpuFrame rejects stale ring");
                Volatile.Write(ref hdr->ProducerHeartbeatMs, utc);
                Require(bridge.TryGetGpuRingSession(out _), "heartbeat recovery");
                Require(bridge.TryGetGpuFrame(out var fs, out var fh, out var fseq, out var fack, out _, out _) &&
                    fs == 888 && fh == 0x2001 && fseq == 1 && fack == 1, "TryGetGpuFrame bridges ring v2");
            }
            finally
            {
                acc.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void CheckConcurrentAtomicOrdering()
    {
        // Hammer 3-slot lock-free ring across real producer + consumer threads for 100,000 frames.
        // Each slot carries a multi-word canary payload [seq, ~seq, seq*0x9E3779B97F4A7C15] to detect ANY tearing!
        var mem = Marshal.AllocHGlobal(sizeof(GpuRingProtocol.RingHeader));
        try
        {
            var hdr = (GpuRingProtocol.RingHeader*)mem;
            var utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            GpuRingProtocol.Initialize(hdr, 1920, 1080, 28, 1, [0x10, 0x20, 0x30], utc);
            GpuRingProtocol.Activate(hdr, 42, utc);

            var payloadA = new ulong[3];
            var payloadB = new ulong[3];
            var payloadC = new ulong[3];
            const ulong totalFrames = 100_000;
            int done = 0;
            long torn = 0;
            long nonMonotonic = 0;
            long consumedCount = 0;

            var consumer = new Thread(() =>
            {
                ulong lastSeq = 0;
                while (Volatile.Read(ref done) == 0 || Volatile.Read(ref hdr->LatestReadySeq) > lastSeq)
                {
                    if (GpuRingProtocol.TryConsumerClaimLatest(hdr, 42, 1, lastSeq, out var s, out var seq, out _))
                    {
                        if (seq <= lastSeq) Interlocked.Increment(ref nonMonotonic);
                        var a = Volatile.Read(ref payloadA[s]);
                        var b = Volatile.Read(ref payloadB[s]);
                        var c = Volatile.Read(ref payloadC[s]);
                        if (a != seq || b != ~seq || c != seq * 0x9E3779B97F4A7C15UL)
                            Interlocked.Increment(ref torn);
                        lastSeq = seq;
                        Interlocked.Increment(ref consumedCount);
                        GpuRingProtocol.TryConsumerRelease(hdr, 42, 1, s, seq, 10, utc);
                    }
                    else
                    {
                        Thread.SpinWait(8);
                    }
                }
            });
            consumer.Start();

            uint cursor = 0;
            for (ulong seq = 1; seq <= totalFrames; seq++)
            {
                int s = GpuRingProtocol.TryProducerAcquire(hdr, ref cursor, out _);
                if (s < 0)
                {
                    Thread.SpinWait(4);
                    continue;
                }
                Volatile.Write(ref payloadA[s], seq);
                Volatile.Write(ref payloadB[s], ~seq);
                Volatile.Write(ref payloadC[s], seq * 0x9E3779B97F4A7C15UL);
                GpuRingProtocol.ProducerPublish(hdr, s, 1, seq, utc, 50, 100, 150);
            }
            Volatile.Write(ref done, 1);
            consumer.Join();

            Require(torn == 0, $"zero torn frames (got {torn})");
            Require(nonMonotonic == 0, $"strictly monotonic consumer seq (got {nonMonotonic})");
            Require(consumedCount > 1000, $"substantial concurrent throughput (consumed={consumedCount})");
            // All slots must end in FREE or READY (never stuck in WRITING or READING)
            for (int i = 0; i < 3; i++)
            {
                var st = Volatile.Read(ref hdr->GetSlot(i)->State);
                Require(st is (int)GpuRingProtocol.SlotFree or (int)GpuRingProtocol.SlotReady, $"slot {i} clean final state {st}");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(mem);
        }
    }

    private static void CheckSceneSyncPolicy()
    {
        static Frame MakeFrame(long seq, float camX) =>
            new(1, seq, 962, [camX, 10f, 20f], [camX + 1f, 10f, 21f], 45f, 16f / 9f, [], 42000f, 1, 0f, 0, 1);

        // 1) 60 Hz game input with real-world 15.5..17.5ms jitter -> must achieve 60 Hz (never halved to 30 Hz!)
        var policy60 = new SceneSyncPolicy { TargetHz = 60 };
        var state = new ChannelSample { Connected = 1 };
        long t = 1_000_000;
        int sent60 = 0;
        long[] jitterUs = [15_800, 17_400, 16_100, 17_200, 15_900, 17_500];
        for (int i = 0; i < 60; i++)
        {
            if (policy60.ShouldSample(t, state, false, ueAppliedSeq: sent60, ueTickMeanUs: 16_667))
            {
                policy60.RecordSampled(t);
                var f = MakeFrame(sent60 + 1, i * 0.1f);
                if (policy60.ShouldPublish(f, t, false))
                {
                    sent60++;
                    state.Sequence = sent60;
                }
            }
            t += jitterUs[i % jitterUs.Length];
        }
        Require(sent60 == 60, $"60Hz input with jitter must publish all 60 frames, got {sent60}");

        // 2) Auto mode at 120 Hz input with 60 FPS UE -> publishes >= 60 Hz smoothly!
        var policyAuto = new SceneSyncPolicy(); // AutoTargetHz (up to 120Hz)
        state = new ChannelSample { Connected = 1 };
        t = 1_000_000;
        int sentAuto = 0;
        long ueApplied = 0;
        for (int i = 0; i < 120; i++) // 1 second at 120 Hz (8333 us/frame)
        {
            if (i % 2 == 1) ueApplied = state.Sequence; // UE consuming at 60 FPS
            if (policyAuto.ShouldSample(t, state, false, ueAppliedSeq: ueApplied, ueTickMeanUs: 16_667))
            {
                policyAuto.RecordSampled(t);
                var f = MakeFrame(sentAuto + 1, i * 0.05f);
                if (policyAuto.ShouldPublish(f, t, false))
                {
                    sentAuto++;
                    state.Sequence = sentAuto;
                }
            }
            t += 8_333;
        }
        Require(sentAuto >= 60, $"Auto mode at 120Hz input / 60Hz UE must push >= 60Hz, got {sentAuto}");

        // 3) Item 274 regression: 144 Hz input against slow 12 FPS UE (83.3ms/tick) -> strict anti-backlog!
        var policySlowUe = new SceneSyncPolicy();
        state = new ChannelSample { Connected = 1 };
        t = 1_000_000;
        int sentSlow = 0;
        ueApplied = 0;
        long maxLag = 0;
        for (int i = 0; i < 288; i++) // 2 seconds at 144 Hz (6944 us/frame)
        {
            if (i > 0 && i % 12 == 0 && ueApplied < state.Sequence) ueApplied = state.Sequence; // UE ticks at 12 FPS
            if (policySlowUe.ShouldSample(t, state, false, ueAppliedSeq: ueApplied, ueTickMeanUs: 83_333))
            {
                policySlowUe.RecordSampled(t);
                var f = MakeFrame(sentSlow + 1, i * 0.1f);
                if (policySlowUe.ShouldPublish(f, t, false))
                {
                    sentSlow++;
                    state.Sequence = sentSlow;
                }
            }
            maxLag = Math.Max(maxLag, state.Sequence - ueApplied);
            t += 6_944;
        }
        Require(maxLag <= 3, $"12 FPS UE anti-backlog max lag must stay <= 3 frames, got {maxLag}");
        Require(policySlowUe.BackpressureSkipped > 100, $"backpressure actively throttled 144Hz -> 12FPS (skipped={policySlowUe.BackpressureSkipped})");

        // 4) Static scene deduplication + 250ms keepalive
        var policyDedup = new SceneSyncPolicy { KeepaliveMs = 250.0 };
        state = new ChannelSample { Connected = 1 };
        t = 1_000_000;
        int sentStatic = 0;
        for (int i = 0; i < 120; i++) // 1 second at 120 Hz, completely static camera
        {
            if (policyDedup.ShouldSample(t, state, false))
            {
                policyDedup.RecordSampled(t);
                var f = MakeFrame(sentStatic + 1, 10.0f);
                if (policyDedup.ShouldPublish(f, t, false))
                {
                    sentStatic++;
                    state.Sequence = sentStatic;
                }
            }
            t += 8_333;
        }
        Require(sentStatic is >= 4 and <= 5, $"static 1s should send ~4-5 keepalives, got {sentStatic}");
        Require(policyDedup.DedupSkipped >= 100, $"static dedup skipped redundant frames ({policyDedup.DedupSkipped})");

        // 5) SceneCommand rate parsing
        Require(SceneCommand.Parse("rate auto") == new SceneCommand(SceneAction.Rate, RateHz: 0), "rate auto");
        Require(SceneCommand.Parse("rate 60") == new SceneCommand(SceneAction.Rate, RateHz: 60), "rate 60");
        Require(SceneCommand.Parse("rate 120") == new SceneCommand(SceneAction.Rate, RateHz: 120), "rate 120");
        Require(SceneCommand.Parse("rate 5") == null && SceneCommand.Parse("rate 300") == null && SceneCommand.Parse("rate x") == null, "invalid rates rejected");
    }
}
