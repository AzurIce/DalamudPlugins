using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text.Json;
using RenderLab.Scene;

internal static class VfxChecks
{
    private static void Require(bool ok, string condition)
    {
        if (!ok) throw new InvalidDataException("VfxChecks failed: " + condition);
    }

    public static async Task Run()
    {
        CheckCommandsAndPorts();
        CheckLayoutVfxItemAndValidation();
        CheckRlvxProtocolRoundTripAndRejections();
        CheckTrackerLifecycleCapOrphanAndReconnect();
        await CheckLayoutVfxDeltaAndRlvxTransport();
        Run256VfxSixtyHzBenchmark();
        Console.WriteLine("VFX layout diff, RLVX v1 protocol, LiveVfxTracker, transport, and 256-VFX 60Hz benchmark checks passed");
    }

    private static void CheckCommandsAndPorts()
    {
        Require(VfxStreamProtocol.DefaultPort == 47167, "default VFX port is 47167");
        Require(VfxStreamProtocol.ResolveVfxPort(47162) == 47167, "47162 -> 47167");
        Require(VfxStreamProtocol.ResolveVfxPort(55000) == 55005, "custom port + 5");
        Require(VfxStreamProtocol.ResolveVfxPort(65531) == 0, "edge port 65531 disables VFX cleanly");
        Require(VfxStreamProtocol.ResolveVfxPort(65534) == 0, "edge port 65534 disables VFX cleanly");

        Require(SceneCommand.Parse("vfx 256") == new SceneCommand(SceneAction.Vfx, VfxMaxActive: 256), "vfx 256");
        Require(SceneCommand.Parse("vfx 16") == new SceneCommand(SceneAction.Vfx, VfxMaxActive: 16), "vfx 16");
        Require(SceneCommand.Parse("vfx 512") == new SceneCommand(SceneAction.Vfx, VfxMaxActive: 512), "vfx 512");
        foreach (var bad in new[] { "vfx", "vfx 0", "vfx 15", "vfx 513", "vfx -1", "vfx abc", "vfx 256 extra" })
            Require(SceneCommand.Parse(bad) == null, "reject invalid vfx cmd: " + bad);
    }

    private static void CheckLayoutVfxItemAndValidation()
    {
        var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.25f);
        var torch = VfxLayoutItem.Create(
            1,
            "bg/ffxiv/sea_s1/twn/s1t1/vfx/eff/s1t1_torch_a.avfx",
            new Vector3(10.5f, 3.2f, -20.1f),
            rot,
            new Vector3(1.2f, 1.2f, 1.2f),
            new Vector4(1f, 0.85f, 0.6f, 0.9f),
            visible: true,
            fadeNearStart: 0.5f,
            fadeFarEnd: 75f,
            triggerIndex: 2)!;
        Require(torch != null && torch.visible && torch.fadeFarEnd == 75f && torch.fadeNearEnd == null && torch.triggerIndex == 2,
            "valid layout vfx item");

        var json = JsonSerializer.Serialize(torch);
        Require(!json.Contains("fadeNearEnd") && json.Contains("fadeFarEnd") && json.Contains("triggerIndex"),
            "null optional fade fields omitted");
        var copy = JsonSerializer.Deserialize<VfxLayoutItem>(json)!;
        Require(torch!.SameSample(copy), "layout vfx JSON round-trip");
        Require(!torch.SameSample(torch with { visible = false }), "visibility change detected");
        Require(!torch.SameSample(torch with { color = [0.5f, 0.5f, 0.5f, 1f] }), "tint change detected");

        // Reject invalid paths, transforms, colors
        Require(VfxLayoutItem.Create(0, "vfx/a.avfx", Vector3.Zero, Quaternion.Identity, Vector3.One, Vector4.One, true) == null, "id <= 0");
        Require(VfxLayoutItem.Create(1, "bg/a.mdl", Vector3.Zero, Quaternion.Identity, Vector3.One, Vector4.One, true) == null, "non-avfx path");
        Require(VfxLayoutItem.Create(1, "vfx/a.avfx", new Vector3(float.NaN, 0, 0), Quaternion.Identity, Vector3.One, Vector4.One, true) == null, "NaN pos");
        Require(VfxLayoutItem.Create(1, "vfx/a.avfx", Vector3.Zero, default, Vector3.One, Vector4.One, true) == null, "zero quat");
        Require(VfxLayoutItem.Create(1, "vfx/a.avfx", Vector3.Zero, Quaternion.Identity, Vector3.Zero, Vector4.One, true) == null, "zero scale");
        Require(VfxLayoutItem.Create(1, "vfx/a.avfx", Vector3.Zero, Quaternion.Identity, Vector3.One, new Vector4(-0.1f, 1, 1, 1), true) == null, "negative color");
    }

    private static void CheckRlvxProtocolRoundTripAndRejections()
    {
        var builder = new VfxStreamProtocol.FrameBuilder();
        builder.BeginFrame(
            seq: 99,
            tsMs: 1766540000999L,
            epoch: 12,
            territory: 129,
            baseFlags: VfxFrameFlags.FullSnapshot | VfxFrameFlags.EpochReset,
            activeVfxCount: 2,
            initialCapacity: 4096);

        Require(builder.WritePathDef(1, "vfx/common/eff/dk04ht_fire0h.avfx"), "write path 1");
        Require(builder.WritePathDef(2, "vfx/monster/m0001/eff/m0001_atk.avfx"), "write path 2");

        var evSpawn = new VfxEventRecord
        {
            VfxId = 0x8000_0001_0000_0042UL,
            CasterEntityId = 0x1000_1234UL,
            TargetEntityId = 0x2000_5678UL,
            PathId = 1,
            EventKind = VfxEventKind.Spawn,
            SourceKind = VfxSourceKind.ActorData,
            Flags = VfxInstanceFlags.IsVisible | VfxInstanceFlags.HasCaster | VfxInstanceFlags.HasTarget | VfxInstanceFlags.HasColorTint,
            WorldPos = new Vector3(1.5f, 2.5f, -3.5f),
            WorldRot = Quaternion.Normalize(new Quaternion(0.1f, 0.7f, -0.1f, 0.7f)),
            Scale = new Vector3(1.25f, 1.5f, 0.75f),
            ColorTint = new Vector4(1.0f, 0.5f, 0.25f, 0.9f),
            Speed = 1.2f,
            ElapsedSec = 0.0f,
        };
        var evFade = evSpawn with
        {
            VfxId = 0x4000_0000_0000_0099UL,
            PathId = 2,
            EventKind = VfxEventKind.FadeOut,
            SourceKind = VfxSourceKind.WorldStatic,
            Flags = VfxInstanceFlags.IsVisible | VfxInstanceFlags.IsFadingOut,
            ElapsedSec = 2.75f,
        };
        var evRemove = new VfxEventRecord
        {
            VfxId = 0x8000_0001_0000_0010UL,
            PathId = 0,
            EventKind = VfxEventKind.Remove,
            SourceKind = VfxSourceKind.ActorData,
            Flags = VfxInstanceFlags.None,
            WorldPos = Vector3.Zero,
            WorldRot = Quaternion.Identity,
            Scale = Vector3.One,
            ColorTint = Vector4.One,
            Speed = 1f,
            ElapsedSec = 4.5f,
        };

        Require(builder.WriteEvent(in evSpawn), "write spawn");
        Require(builder.WriteEvent(in evFade), "write fadeout");
        Require(builder.WriteEvent(in evRemove), "write remove");

        var pkt = builder.Finish();
        try
        {
            var span = pkt.Buffer.AsSpan(0, pkt.Length);
            var paths = new List<DecodedVfxPathDef>();
            var events = new List<VfxEventRecord>();
            var err = VfxStreamProtocol.TryDecodeFrame(span, out var hdr, paths, events);
            Require(err == VfxDecodeError.Ok, $"valid RLVX frame decode: {err}");
            Require(hdr.Magic == VfxStreamProtocol.Magic && hdr.Version == 1, "magic/version");
            Require((hdr.Flags & (VfxFrameFlags.FullSnapshot | VfxFrameFlags.EpochReset | VfxFrameFlags.HasPathDefs | VfxFrameFlags.HasEvents))
                == (VfxFrameFlags.FullSnapshot | VfxFrameFlags.EpochReset | VfxFrameFlags.HasPathDefs | VfxFrameFlags.HasEvents), "flags");
            Require(hdr.FrameSeq == 99 && hdr.TimestampMs == 1766540000999L && hdr.SceneEpoch == 12 &&
                hdr.TerritoryId == 129 && hdr.PathDefCount == 2 && hdr.EventCount == 3 && hdr.ActiveCount == 2, "header fields");
            Require(paths.Count == 2 &&
                paths[0].PathId == 1 && paths[0].GetPathString(span) == "vfx/common/eff/dk04ht_fire0h.avfx" &&
                paths[1].PathId == 2 && paths[1].GetPathString(span) == "vfx/monster/m0001/eff/m0001_atk.avfx", "decoded paths");
            Require(events.Count == 3 &&
                events[0].VfxId == evSpawn.VfxId && events[0].CasterEntityId == evSpawn.CasterEntityId &&
                events[0].TargetEntityId == evSpawn.TargetEntityId && events[0].ColorTint == evSpawn.ColorTint &&
                events[1].EventKind == VfxEventKind.FadeOut && events[1].ElapsedSec == 2.75f &&
                events[2].EventKind == VfxEventKind.Remove && events[2].PathId == 0, "decoded events");

            // Rejection tests: truncated header, bad magic, bad version, unknown flags, truncated payload, trailing bytes, non-finite float, invalid event kind
            Require(VfxStreamProtocol.TryDecodeFrame(span[..39], out _, paths, events) == VfxDecodeError.TruncatedHeader, "truncated header");
            Require(VfxStreamProtocol.TryDecodeFrame(span[..^1], out _, paths, events) == VfxDecodeError.TruncatedPayload, "truncated payload");

            var oversized = new byte[span.Length + 1];
            span.CopyTo(oversized);
            Require(VfxStreamProtocol.TryDecodeFrame(oversized, out _, paths, events) == VfxDecodeError.TrailingBytes, "trailing bytes");

            var mutated = span.ToArray();
            mutated[0] ^= 0xFF;
            Require(VfxStreamProtocol.TryDecodeFrame(mutated, out _, paths, events) == VfxDecodeError.BadMagic, "bad magic");

            mutated = span.ToArray();
            BinaryPrimitives.WriteUInt16LittleEndian(mutated.AsSpan(4, 2), 99);
            Require(VfxStreamProtocol.TryDecodeFrame(mutated, out _, paths, events) == VfxDecodeError.UnsupportedVersion, "bad version");

            mutated = span.ToArray();
            BinaryPrimitives.WriteUInt16LittleEndian(mutated.AsSpan(6, 2), 0x8000);
            Require(VfxStreamProtocol.TryDecodeFrame(mutated, out _, paths, events) == VfxDecodeError.UnknownFlags, "unknown flags");

            mutated = span.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(mutated.AsSpan(36, 4), VfxStreamProtocol.MaxPayloadBytes + 1);
            Require(VfxStreamProtocol.TryDecodeFrame(mutated, out _, paths, events) == VfxDecodeError.PayloadTooLarge, "payload too large");

            // Corrupt event_kind of first event
            int firstEventOffset = span.Length - 3 * VfxStreamProtocol.EventRecordSize;
            mutated = span.ToArray();
            mutated[firstEventOffset + 28] = 9;
            Require(VfxStreamProtocol.TryDecodeFrame(mutated, out _, paths, events) == VfxDecodeError.InvalidEventKind, "invalid event kind");

            // Non-finite float inside WorldPos
            mutated = span.ToArray();
            BinaryPrimitives.WriteSingleLittleEndian(mutated.AsSpan(firstEventOffset + 32, 4), float.NaN);
            Require(VfxStreamProtocol.TryDecodeFrame(mutated, out _, paths, events) == VfxDecodeError.NonFiniteFloat, "NaN world pos");

            // Zero pathId on Spawn
            mutated = span.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(mutated.AsSpan(firstEventOffset + 24, 4), 0);
            Require(VfxStreamProtocol.TryDecodeFrame(mutated, out _, paths, events) == VfxDecodeError.InvalidEventRecord, "zero pathId on Spawn");
        }
        finally { pkt.Return(); }
    }

    private static void CheckTrackerLifecycleCapOrphanAndReconnect()
    {
        var tracker = new LiveVfxTracker { MaxActive = 256, OrphanTimeoutSec = 0.5, HeartbeatSec = 0.25 };
        var builder = new VfxStreamProtocol.FrameBuilder();
        var paths = new List<DecodedVfxPathDef>();
        var events = new List<VfxEventRecord>();
        const ulong LocalId = 0x1000_0001UL;

        PooledVfxPacket RunStep(VfxSample[] samples, double nowSec, bool worldAuth = true, bool actorAuth = true)
        {
            Require(tracker.Step(samples, Vector3.Zero, LocalId, nowSec, 1, 129, (long)(nowSec * 1000),
                builder, worldAuth, actorAuth), $"expected frame at t={nowSec}");
            return builder.Finish();
        }

        // Frame 1: duplicate VfxId 100 (WorldStatic vs richer ActorData) + second VFX 200
        var s100Weak = new VfxSample(100, "vfx/common/eff/fire.avfx", VfxSourceKind.WorldStatic,
            new Vector3(5, 0, 0), Quaternion.Identity, Vector3.One, Vector4.One, 1f, 0, 0, true, false, false);
        var s100Rich = new VfxSample(100, "vfx/common/eff/fire.avfx", VfxSourceKind.ActorData,
            new Vector3(5, 0, 0), Quaternion.Identity, Vector3.One, new Vector4(1, 0.5f, 0.2f, 1), 1.25f, LocalId, 0x2000UL, true, false, false);
        var s200 = new VfxSample(200, "vfx/common/eff/water.avfx", VfxSourceKind.WorldStatic,
            new Vector3(12, 0, 0), Quaternion.Identity, Vector3.One, Vector4.One, 1f, 0, 0, true, false, false);

        var p1 = RunStep([s100Weak, s100Rich, s200], 1.0);
        try
        {
            Require(VfxStreamProtocol.TryDecodeFrame(p1.Buffer.AsSpan(0, p1.Length), out var h1, paths, events) == VfxDecodeError.Ok, "decode p1");
            Require((h1.Flags & (VfxFrameFlags.FullSnapshot | VfxFrameFlags.EpochReset)) != 0, "initial baseline flags");
            Require(paths.Count == 2 && events.Count == 2 && tracker.ActiveCount == 2, "deduped 2 spawns + 2 paths");
            var e100 = events.Single(e => e.VfxId == 100);
            Require(e100.EventKind == VfxEventKind.Spawn && e100.SourceKind == VfxSourceKind.ActorData && e100.CasterEntityId == LocalId,
                "dedup prefers richer ActorData");
        }
        finally { p1.Return(); }

        // Frame 2: unchanged within heartbeat -> no frame emitted!
        Require(!tracker.Step([s100Rich, s200], Vector3.Zero, LocalId, 1.05, 1, 129, 1050, builder),
            "unchanged VFX within heartbeat skips packet");

        // Frame 3: s100 moves + s200 enters FadeOut -> emits Update + FadeOut with 0 PathDefs!
        var s100Moved = s100Rich with { Position = new Vector3(6.5f, 0, 0) };
        var s200Fading = s200 with { IsFadingOut = true };
        var p3 = RunStep([s100Moved, s200Fading], 1.10);
        try
        {
            Require(VfxStreamProtocol.TryDecodeFrame(p3.Buffer.AsSpan(0, p3.Length), out _, paths, events) == VfxDecodeError.Ok, "decode p3");
            Require(paths.Count == 0 && events.Count == 2, "0 new paths, 2 transitions");
            Require(events.Single(e => e.VfxId == 100).EventKind == VfxEventKind.Update &&
                MathF.Abs(events.Single(e => e.VfxId == 100).ElapsedSec - 0.10f) < 1e-3f, "s100 Update + elapsedSec");
            Require(events.Single(e => e.VfxId == 200).EventKind == VfxEventKind.FadeOut, "s200 FadeOut");
        }
        finally { p3.Return(); }

        // Frame 4: actor source torn-read (actorAuth=false) -> s100 must NOT flicker Remove within OrphanTimeoutSec (0.5s)
        // Meanwhile s200 (WorldStatic, worldAuth=true) disappears -> s200 immediately emits Remove!
        var p4 = RunStep([], 1.30, worldAuth: true, actorAuth: false);
        try
        {
            Require(VfxStreamProtocol.TryDecodeFrame(p4.Buffer.AsSpan(0, p4.Length), out _, paths, events) == VfxDecodeError.Ok, "decode p4");
            Require(events.Count == 1 && events[0].VfxId == 200 && events[0].EventKind == VfxEventKind.Remove,
                "s200 removed immediately while torn-read s100 held");
            Require(tracker.ActiveCount == 1, "s100 still active during grace window");
        }
        finally { p4.Return(); }

        // Frame 5: past OrphanTimeoutSec (1.10 + 0.50 = 1.60 < 1.75) -> s100 auto-evicted as orphan Remove!
        var p5 = RunStep([], 1.75, worldAuth: true, actorAuth: false);
        try
        {
            Require(VfxStreamProtocol.TryDecodeFrame(p5.Buffer.AsSpan(0, p5.Length), out _, paths, events) == VfxDecodeError.Ok, "decode p5");
            Require(events.Count == 1 && events[0].VfxId == 100 && events[0].EventKind == VfxEventKind.Remove && tracker.ActiveCount == 0,
                "stale orphan handle auto-evicted");
        }
        finally { p5.Return(); }

        // Cap test: 320 VFX submitted (including a distant LocalPlayer-cast VFX at 95m) -> capped at 256, nearest + local kept!
        var crowdVfx = new VfxSample[320];
        for (int i = 0; i < 319; i++)
        {
            crowdVfx[i] = new VfxSample(
                (ulong)(1000 + i),
                $"vfx/test/e{i % 16:D2}.avfx",
                VfxSourceKind.ActorData,
                new Vector3(1f + i * 0.2f, 0, 0),
                Quaternion.Identity,
                Vector3.One,
                Vector4.One,
                1f, 0, 0, true, false, false);
        }
        crowdVfx[319] = new VfxSample(
            9999UL, "vfx/test/local_cast.avfx", VfxSourceKind.ActorData,
            new Vector3(95f, 0, 0), Quaternion.Identity, Vector3.One, Vector4.One,
            1f, LocalId, 0, true, false, false); // beyond 80m, but cast by LocalPlayer!

        var pCap = RunStep(crowdVfx, 2.0);
        try
        {
            Require(VfxStreamProtocol.TryDecodeFrame(pCap.Buffer.AsSpan(0, pCap.Length), out var hCap, paths, events) == VfxDecodeError.Ok, "decode cap");
            Require(tracker.ActiveCount == 256 && events.Count == 256 && tracker.LastStats.CulledByCap == 64,
                $"256 cap enforced (active={tracker.ActiveCount}, culled={tracker.LastStats.CulledByCap})");
            Require(events.Any(e => e.VfxId == 9999UL), "local-player-cast VFX prioritized even beyond 80m");
            Require(hCap.ActiveCount == 256, "header active count");
        }
        finally { pCap.Return(); }

        // Reconnect replay: RequestFullSnapshot re-emits all PathDefs + all 256 active Spawns with preserved elapsedSec!
        tracker.RequestFullSnapshot();
        var pReplay = RunStep(crowdVfx, 2.5);
        try
        {
            Require(VfxStreamProtocol.TryDecodeFrame(pReplay.Buffer.AsSpan(0, pReplay.Length), out var hRep, paths, events) == VfxDecodeError.Ok, "decode replay");
            Require((hRep.Flags & VfxFrameFlags.FullSnapshot) != 0 && paths.Count == 17 && events.Count == 256,
                "reconnect replays full path table + 256 active spawns");
            Require(events.All(e => e.EventKind == VfxEventKind.Spawn && MathF.Abs(e.ElapsedSec - 0.5f) < 1e-3f),
                "replayed spawns preserve elapsedSec");
        }
        finally { pReplay.Return(); }
    }

    private static async Task CheckLayoutVfxDeltaAndRlvxTransport()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;

        using var stateListener = new TcpListener(IPAddress.Loopback, 0);
        stateListener.Start();
        int port = ((IPEndPoint)stateListener.LocalEndpoint).Port;
        using var layoutListener = new TcpListener(IPAddress.Loopback, port + 1);
        layoutListener.Start();
        using var vfxListener = new TcpListener(IPAddress.Loopback, 0);
        vfxListener.Start();
        int vfxPort = ((IPEndPoint)vfxListener.LocalEndpoint).Port;

        Exception? failure = null;
        using var transport = new SceneTransport(port, e => failure = e, crowdPort: 0, vfxPort: vfxPort);

        // 1. Test pierCommit & pierDelta incremental vfxItems / removedVfx on layout channel
        var torch1 = VfxLayoutItem.Create(1, "bg/test/torch_a.avfx", new Vector3(1, 2, 3), Quaternion.Identity, Vector3.One, Vector4.One, true)!;
        var torch2 = VfxLayoutItem.Create(2, "bg/test/waterfall.avfx", new Vector3(10, 0, -5), Quaternion.Identity, Vector3.One, Vector4.One, true)!;
        transport.PublishLayout(new PierSnapshot(129, 3, "bg/test", [], [], [torch1, torch2]));

        using var layoutPeer = await layoutListener.AcceptTcpClientAsync(token);
        using var layoutReader = new StreamReader(layoutPeer.GetStream());

        async Task<JsonElement> ReadJsonLine() =>
            JsonSerializer.Deserialize<JsonElement>((await layoutReader.ReadLineAsync(token))!);

        var begin = await ReadJsonLine();
        Require(begin.GetProperty("type").GetString() == "pierBegin", "layout begin");
        var commit = await ReadJsonLine();
        Require(commit.GetProperty("type").GetString() == "pierCommit" &&
            commit.GetProperty("vfxItems").GetArrayLength() == 2 &&
            commit.GetProperty("vfxItems")[0].GetProperty("path").GetString() == "bg/test/torch_a.avfx",
            "pierCommit carries initial vfxItems baseline");

        // Toggle torch1 visibility + remove torch2 -> must emit layout-VFX-only pierDelta!
        var torch1Hidden = torch1 with { visible = false, color = [0.2f, 0.2f, 0.2f, 0.5f] };
        transport.PublishLayout(new PierSnapshot(129, 3, "bg/test", [], [], [torch1Hidden]));
        var delta = await ReadJsonLine();
        Require(delta.GetProperty("type").GetString() == "pierDelta" &&
            delta.GetProperty("instances").GetArrayLength() == 0 &&
            delta.GetProperty("removed").GetArrayLength() == 0 &&
            delta.GetProperty("vfxItems").GetArrayLength() == 1 &&
            delta.GetProperty("vfxItems")[0].GetProperty("id").GetInt32() == 1 &&
            delta.GetProperty("vfxItems")[0].GetProperty("visible").GetBoolean() == false &&
            delta.GetProperty("removedVfx").GetArrayLength() == 1 &&
            delta.GetProperty("removedVfx")[0].GetInt32() == 2,
            "pierDelta emits incremental vfxItems update and removedVfx");

        // 2. Test RLVX binary TCP transport: zero send before connect, live delivery, and reconnect
        var tracker = new LiveVfxTracker();
        var builder = new VfxStreamProtocol.FrameBuilder();
        var sample = new VfxSample(777UL, "vfx/common/eff/test_live.avfx", VfxSourceKind.ActorData,
            new Vector3(4, 1, -2), Quaternion.Identity, Vector3.One, Vector4.One, 1f, 0x100UL, 0, true, false, false);

        using (var vfxPeer = await vfxListener.AcceptTcpClientAsync(token))
        {
            while (!transport.VfxConnected) await Task.Delay(5, token);
            Require(tracker.Step([sample], Vector3.Zero, 0x100UL, 1.0, 3, 129, 1000, builder), "step 1");
            builder.SetSequence(1);
            transport.PublishVfx(builder.Finish(), Samples.NowUs);

            var rawFrame = await ReadExactRlvxFrame(vfxPeer.GetStream(), token);
            var decPaths = new List<DecodedVfxPathDef>();
            var decEvents = new List<VfxEventRecord>();
            Require(VfxStreamProtocol.TryDecodeFrame(rawFrame, out var hdr, decPaths, decEvents) == VfxDecodeError.Ok, "tcp frame 1 decode");
            Require(hdr.FrameSeq == 1 && decPaths.Count == 1 && decEvents.Count == 1 &&
                decPaths[0].GetPathString(rawFrame) == "vfx/common/eff/test_live.avfx" &&
                decEvents[0].VfxId == 777UL && decEvents[0].EventKind == VfxEventKind.Spawn,
                "tcp frame 1 payload");
        }

        // Reconnect: verify VfxConnections increments and FullSnapshot replays path + active VFX!
        using (var vfxPeer2 = await vfxListener.AcceptTcpClientAsync(token))
        {
            while (!transport.VfxConnected || transport.VfxConnections < 2) await Task.Delay(5, token);
            tracker.RequestFullSnapshot();
            Require(tracker.Step([sample], Vector3.Zero, 0x100UL, 1.5, 3, 129, 1500, builder), "step reconnect");
            builder.SetSequence(2);
            transport.PublishVfx(builder.Finish(), Samples.NowUs);

            var rawFrame2 = await ReadExactRlvxFrame(vfxPeer2.GetStream(), token);
            var decPaths = new List<DecodedVfxPathDef>();
            var decEvents = new List<VfxEventRecord>();
            Require(VfxStreamProtocol.TryDecodeFrame(rawFrame2, out var hdr2, decPaths, decEvents) == VfxDecodeError.Ok, "tcp reconnect decode");
            Require((hdr2.Flags & VfxFrameFlags.FullSnapshot) != 0 && decPaths.Count == 1 && decEvents.Count == 1 &&
                decEvents[0].EventKind == VfxEventKind.Spawn && MathF.Abs(decEvents[0].ElapsedSec - 0.5f) < 1e-3f,
                "tcp reconnect full snapshot");
        }

        transport.Dispose();
        Require(failure == null, "clean transport shutdown with zero errors");
    }

    private static async Task<byte[]> ReadExactRlvxFrame(NetworkStream stream, CancellationToken token)
    {
        var headerBuf = new byte[VfxStreamProtocol.FrameHeaderSize];
        await stream.ReadExactlyAsync(headerBuf, token);
        Require(VfxStreamProtocol.TryReadFrameHeader(headerBuf, out var hdr) == VfxDecodeError.Ok, "tcp header valid");
        var full = new byte[VfxStreamProtocol.FrameHeaderSize + hdr.PayloadBytes];
        headerBuf.CopyTo(full, 0);
        if (hdr.PayloadBytes > 0)
            await stream.ReadExactlyAsync(full.AsMemory(VfxStreamProtocol.FrameHeaderSize, (int)hdr.PayloadBytes), token);
        return full;
    }

    private static void Run256VfxSixtyHzBenchmark()
    {
        const int VfxCount = 256;
        const int WarmupFrames = 60;
        const int BenchFrames = 600; // 10 seconds @ 60Hz

        var tracker = new LiveVfxTracker { MaxActive = VfxCount };
        var builder = new VfxStreamProtocol.FrameBuilder();
        var samples = new VfxSample[VfxCount];
        var pathsPool = new string[32];
        for (int i = 0; i < pathsPool.Length; i++)
            pathsPool[i] = $"vfx/common/eff/bench_skill_{i:D2}.avfx";

        for (int i = 0; i < VfxCount; i++)
        {
            samples[i] = new VfxSample(
                0x8000_0000_0000_0001UL + (ulong)i,
                pathsPool[i % pathsPool.Length],
                VfxSourceKind.ActorData,
                new Vector3((i % 16) * 2f - 16f, 1.0f, (i / 16) * 2f - 16f),
                Quaternion.Identity,
                Vector3.One,
                new Vector4(1f, 0.9f, 0.8f, 1f),
                1.0f,
                0x1000UL + (ulong)(i % 50),
                0x2000UL + (ulong)(i % 20),
                IsVisible: true,
                IsFadingOut: false,
                IsDead: false);
        }

        void MutateAll(int frameIdx)
        {
            float dx = (frameIdx & 1) == 0 ? 0.05f : -0.05f;
            for (int i = 0; i < VfxCount; i++)
            {
                var p = samples[i].Position;
                samples[i] = samples[i] with { Position = new Vector3(p.X + dx, p.Y, p.Z) };
            }
        }

        // Warmup so dictionaries, scratch lists, and ArrayPool buckets reach steady state.
        for (int f = 0; f < WarmupFrames; f++)
        {
            MutateAll(f);
            if (tracker.Step(samples, Vector3.Zero, 0x1000UL, f / 60.0, 1, 129, f * 16L, builder))
            {
                builder.SetSequence((ulong)(f + 1));
                builder.Finish().Return();
            }
        }

        var frameTimesUs = new double[BenchFrames];
        long totalBytes = 0;
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int f = 0; f < BenchFrames; f++)
        {
            MutateAll(WarmupFrames + f);
            long t0 = Stopwatch.GetTimestamp();
            bool emitted = tracker.Step(samples, Vector3.Zero, 0x1000UL, (WarmupFrames + f) / 60.0,
                1, 129, (WarmupFrames + f) * 16L, builder);
            Require(emitted, "benchmark frame emitted");
            builder.SetSequence((ulong)(WarmupFrames + f + 1));
            var pkt = builder.Finish();
            totalBytes += pkt.Length;
            pkt.Return();
            long t1 = Stopwatch.GetTimestamp();
            frameTimesUs[f] = Stopwatch.GetElapsedTime(t0, t1).TotalMicroseconds;
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        long allocBytesTotal = allocAfter - allocBefore;

        Array.Sort(frameTimesUs);
        double meanUs = frameTimesUs.Average();
        double p95Us = frameTimesUs[(int)(BenchFrames * 0.95)];
        double maxUs = frameTimesUs[^1];
        double avgFrameBytes = (double)totalBytes / BenchFrames;
        double mbPerSec = (avgFrameBytes * 60.0) / (1024.0 * 1024.0);

        Console.WriteLine(
            $"RLVX 256-VFX @ 60Hz benchmark ({BenchFrames} frames): " +
            $"mean={meanUs:F1} us, p95={p95Us:F1} us, max={maxUs:F1} us, " +
            $"avg_frame={avgFrameBytes:F0} B ({mbPerSec:F2} MiB/s), " +
            $"steady_alloc={allocBytesTotal} B ({(double)allocBytesTotal / BenchFrames:F1} B/frame)");

        Require(allocBytesTotal == 0, $"steady-state 256-VFX 60Hz loop must allocate 0 managed bytes, allocated {allocBytesTotal}");
        Require(p95Us < 2000.0, $"p95 encode+track latency must be < 2ms, got {p95Us:F1} us");
        Require((int)avgFrameBytes == VfxStreamProtocol.FrameHeaderSize + VfxCount * VfxStreamProtocol.EventRecordSize,
            "exact 24616-byte steady-state 256-VFX frame size");
    }
}
