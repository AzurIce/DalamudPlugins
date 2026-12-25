using System.Numerics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Runtime.InteropServices;
using RenderLab;
using RenderLab.Scene;

static void Require(bool ok, string condition)
{
    if (!ok) throw new InvalidDataException(condition);
}

await RuntimeChecks.Run();
RingBufferChecks.Run();
CameraFastPathChecks.Run();

var samples = new Samples();
Require(samples.Read().MeanUs == -1, "empty window");
for (var i = 1; i <= 256; ++i) samples.Add(i);
Require(samples.Read() == new Timing(192, 250), "bounded window and nearest rank P95");

var sender = new SendState(55382) { Connected = true };
sender.Dropped();
sender.Capture(Samples.NowUs);
sender.Begin();
sender.Sent(120);
sender.Commit(4, 98);
sender.Failed(new OperationCanceledException());
sender.Connected = false;
sender.Connected = true;
var snapshot = sender.Snapshot(1);
Require(snapshot is { Connections: 2, Errors: 1, Drops: 1, Depth: 1, Lines: 1, Bytes: 120, Sequence: 0, LastSend: 0 },
        "reconnect clears live IDs, preserves totals");

var path = Path.GetTempFileName();
try
{
    using var bridge = new SharedFrameBridge();
    Require(bridge.Open(path), "temporary RenderLab mapping");
    using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
    void Write(int offset, params long[] values) =>
        RandomAccess.Write(file.SafeFileHandle, MemoryMarshal.AsBytes(values.AsSpan()), offset);
    var utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    Require(!bridge.TryAcquireLatestFrame(out _, out _), "no wgpu frame");
    Write(0x100, (long)SharedFrameBridge.ProtocolVersion << 32 | SharedFrameBridge.RendererMagic,
        16L << 32, 64L << 32 | 16, 28, 1, utc);
    foreach (var age in new[] { 0, 5000, 0 })
    {
        Write(0x128, utc - age);
        Require(bridge.TryAcquireLatestFrame(out _, out var online), "wgpu frame");
        bridge.ReleaseFrameView();
        Require(online == (age == 0), "wgpu disconnect and resume");
    }
    Write(0x108, 16L << 32 | SharedFrameBridge.SlotCount);
    Require(!bridge.TryAcquireLatestFrame(out _, out _), "invalid wgpu slot");
    Write(0x200, 199, 8, 10, 9, utc);
    Write(0x228, 199, 10, utc, 2345, 75, 7, Samples.NowUs, 36, utc, 215, 221);
    Require(bridge.TryGetGpuFrame(out _, out _, out _, out _, out var stamp, out _) &&
        stamp is { Session: 199, Sequence: 10, Camera: 75, Epoch: 7, RenderFrame: 36, WaitUs: 221 }, "broker layout");
    var g = new GpuStats(199);
    g.Received(stamp, Samples.NowUs);
    g.Submitted(10, Samples.NowUs);
    g.Submitted(10, Samples.NowUs);
    Require(g.Blits == 2 && g.Unique == 1 && g.EndToEnd.Read().MeanUs >= 0 && g.Acks == 0, "repeat before ack");
    Require(!bridge.AcknowledgeGpuFrame(198, 10) && bridge.AcknowledgeGpuFrame(199, 10), "session guard");
    Write(0x210, 11);
    Require(bridge.TryGetGpuFrame(out _, out _, out _, out var ack, out stamp, out _) &&
        ack == 10 && stamp == default, "mismatched metadata ignored");
    Write(0x220, utc-5000);
    Require(!bridge.TryGetGpuFrame(out _, out _, out _, out _, out _, out _), "stale publisher");
    Span<long> ue = stackalloc long[48], marker = stackalloc long[6];
    Write(0x400, 1, utc);
    Write(0x400+44*8, 1);
    Require(!bridge.ReadProfile(ue, marker, out _), "reject writer in progress");
    Write(0x400, 2);
    Require(bridge.ReadProfile(ue, marker, out _) && ue[1] == utc, "stable UE page");
}
finally { File.Delete(path); }
Console.WriteLine("Bridge metrics checks passed");

Require(SceneCommand.Parse("sync on") == new SceneCommand(SceneAction.Start, 47162), "default port");
Require(SceneCommand.Parse("sync on 65534") == new SceneCommand(SceneAction.Start, 65534), "adjacent ports");
Require(SceneCommand.Parse("sync off") is { Action: SceneAction.Stop }, "stop");
Require(SceneCommand.Parse("pose off") is { Action: SceneAction.Pose, Enabled: false }, "pose");
Require(SceneCommand.Parse("sample on") is { Action: SceneAction.Sample, Enabled: true }, "samples");
foreach (var invalid in new[] { "sync on 0", "sync on 65535", "sync on x", "sync off 1", "off", "gpu", "gpu-test" })
    Require(SceneCommand.Parse(invalid) == null, invalid);

CheckLineLights();
CheckStainAndPolicy();
await CheckTransport();
await CrowdChecks.Run();
await VfxChecks.Run();
await LiveFixesChecks.Run();
Console.WriteLine("Scene command, transport, crowd binary protocol, VFX protocol/tracker, live fixes, and shutdown checks passed");

static void CheckStainAndPolicy()
{
    // Verify PierItem stain omission when undyed and serialization + SameItem diff when dyed
    var undyed = new PierItem(10, "bg/ffxiv/est_e1/hou/e1h0/bgparts/e1h0_s_rof0001.mdl", new float[12], false);
    var undyedJson = JsonSerializer.Serialize(undyed);
    Require(!undyedJson.Contains("stainId") && !undyedJson.Contains("tintRgb"), "undyed pier item omits stain fields");

    var dyedA = undyed with { stainId = 10, tintRgb = StainColor.FromSrgbByte(120, 26, 26, 255) };
    var dyedB = undyed with { stainId = 86, tintRgb = StainColor.FromSrgbByte(228, 0, 17, 255) };
    Require(!SceneTransport.SameItem(undyed, dyedA) && !SceneTransport.SameItem(dyedA, dyedB),
        "SameItem detects stain addition and color change");
    var dyedCopy = JsonSerializer.Deserialize<PierItem>(JsonSerializer.Serialize(dyedA))!;
    Require(dyedCopy.stainId == 10 && SceneTransport.SameItem(dyedA, dyedCopy), "dyed PierItem round-trip");

    // Verify SceneSyncPolicy detects envProbes & weather changes while respecting 0.5m hysteresis
    var baseFrame = new Frame(1, 1, 641, [0, 0, 0], [0, 0, 1], 60f, 1.77f, [], 36000f, 7, 0.6f, 0, 1,
        envProbes: [new(20, 2001, true, true, 1.0f)],
        weather: new("verified", 7, prevWeatherId: 3, nextWeatherId: 2, transitionProgress: 0.2f, rain: 0.6f, wetness: 0.3f,
            isCoveredFromRain: false, wind: new([1f, 0f, 0f], 10f, 1.57f, 0f, 10f)));
    var jitteredProbe = baseFrame with { envProbes = [new(20, 2001, true, true, 1.3f)] };
    Require(!SceneSyncPolicy.HasMeaningfulChange(baseFrame, jitteredProbe), "probe distance within 0.5m deduped");
    var movedProbe = baseFrame with { envProbes = [new(20, 2001, true, true, 2.0f)] };
    Require(SceneSyncPolicy.HasMeaningfulChange(baseFrame, movedProbe), "probe distance > 0.5m triggers publish");
    var addedProbe = baseFrame with { envProbes = [new(20, 2001, true, true, 1.0f), new(30, 3001, false, true, 5.0f)] };
    Require(SceneSyncPolicy.HasMeaningfulChange(baseFrame, addedProbe), "new nearby probe triggers publish");
    var wetnessChanged = baseFrame with { weather = baseFrame.weather! with { wetness = 0.5f } };
    Require(SceneSyncPolicy.HasMeaningfulChange(baseFrame, wetnessChanged), "wetness change triggers publish");
    var windChanged = baseFrame with { weather = baseFrame.weather! with { wind = new([0f, 0f, -1f], 10f, 0f, 0f, 10f) } };
    Require(SceneSyncPolicy.HasMeaningfulChange(baseFrame, windChanged), "wind direction change triggers publish");
    var shelterChanged = baseFrame with { weather = baseFrame.weather! with { isCoveredFromRain = true } };
    Require(SceneSyncPolicy.HasMeaningfulChange(baseFrame, shelterChanged), "rain shelter toggle triggers publish");

    // Verify keyLightDirection 4e-3f (~0.23 deg) deadzone suppresses <0.2 deg drift while >=0.3 deg publishes immediately
    var keyLightBase = baseFrame with { keyLightDirection = [1f, 0f, 0f] };
    float smallAngleRad = 0.195f * (MathF.PI / 180f); // ~3.4e-3 rad (< 0.2 deg)
    var smallDrift = keyLightBase with { keyLightDirection = [MathF.Cos(smallAngleRad), MathF.Sin(smallAngleRad), 0f] };
    float bigAngleRad = 0.30f * (MathF.PI / 180f); // ~5.2e-3 rad (>= 0.3 deg)
    var bigDrift = keyLightBase with { keyLightDirection = [MathF.Cos(bigAngleRad), MathF.Sin(bigAngleRad), 0f] };
    Require(!SceneSyncPolicy.HasMeaningfulChange(keyLightBase, smallDrift), "keyLightDirection drift < 0.2 deg (~3.4e-3) deduped");
    Require(SceneSyncPolicy.HasMeaningfulChange(keyLightBase, bigDrift), "keyLightDirection drift >= 0.3 deg (~5.2e-3) triggers publish");
    var policy = new SceneSyncPolicy { KeepaliveMs = 1000.0 };
    Require(policy.ShouldPublish(keyLightBase, 1_000_000, forceImmediate: false), "initial keyLight frame publishes");
    Require(!policy.ShouldPublish(smallDrift, 1_100_000, forceImmediate: false), "stationary <0.2 deg keyLight drift does not send 10Hz packet");
    Require(policy.ShouldPublish(bigDrift, 1_200_000, forceImmediate: false), ">=0.3 deg keyLight shift publishes immediately");
}

static void CheckLineLights()
{
    var rotation = new Quaternion(0, .7069847f, 0, .70722884f);
    var rgb = new Vector3(80.788376f, 51.840004f, 19.986158f);
    LineLight? Make(float length, float radius = 16.03146f, float intensity = 1) =>
        LineLight.Create(1, new(168, 21.80698f, -96), rotation, length, rgb, intensity, radius);
    var line = Make(8)!;
    Require(line.lengthMeters == 8 && line.rgb[0] == rgb.X && MathF.Abs(line.axis[0] - .00034529f) < .000001f
        && MathF.Abs(line.axis[2] + 1) < .000001f, "local X axis and linear HDR color");
    Require(line.SameSample(Make(-8)!) && Make(10000,10000,100000) != null, "line scale and bounds");
    foreach (var value in new[] { 0f, float.NaN, float.PositiveInfinity, 10001f })
        Require(Make(value) == null && Make(1, value) == null, "bad line dimensions");
    Require(Make(1, 1, 100001) == null && Make(1, 1, -1) == null &&
        LineLight.Create(1, default, default, 1, rgb, 1, 1) == null &&
        LineLight.Create(1, default, rotation, 1, Vector3.Zero, 1, 1) == null &&
        LineLight.Create(1, default, rotation, 1, new(float.NaN,1,1), 1, 1) == null &&
        LineLight.Create(1, new(10001,0,0), rotation, 1, rgb, 1, 1) == null, "bad line transform or energy");
    foreach (var change in new[] { line with { id = 2 }, line with { axis = [1,0,0] },
        line with { position = [0,0,0] }, line with { rgb = [1,2,3] }, Make(9)!, Make(8, 10)!, Make(8, 16, 2)! })
        Require(!line.SameSample(change), "every line field participates in change detection");
}

static async Task CheckTransport()
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var token = timeout.Token;
    using var state = new TcpListener(IPAddress.Loopback, 0);
    state.Start();
    var port = ((IPEndPoint)state.LocalEndpoint).Port;
    using var layout = new TcpListener(IPAddress.Loopback, port + 1);
    layout.Start();
    Exception? failure = null;
    using var transport = new SceneTransport(port, e => failure = e);
    using var peer = await state.AcceptTcpClientAsync(token);
    using var reader = new StreamReader(peer.GetStream());
    {
        while (!transport.Connected) await Task.Delay(5, token);
        var frame = new Frame(1, 9, 962, actors: [], sceneEpoch: 7,
            envProbe: new("current", 12, 13, new int[32], [[12, 13]]));
        transport.Publish(frame, Samples.NowUs);
        var camera = await Read(reader);
        Require(camera.GetProperty("seq").GetInt32() == 9 &&
            camera.GetProperty("envProbe").GetProperty("boundId").GetUInt32() == 13, "camera before layout");
        var payload = frame with { layoutResource = "", envProbes = [new(12, 13, true, true, 0.5f)], weather = new("verified", 7) };
        var budget = 2304 * 1024 - SceneTransport.Serialize(payload with { envProbe = null, envProbes = null, weather = null }).Length;
        var exact = SceneTransport.Serialize(payload with { layoutResource = new string('a', budget) });
        var exactJson = JsonSerializer.Deserialize<JsonElement>(exact);
        Require(exact.Length == 2304 * 1024 &&
            !exactJson.TryGetProperty("envProbe", out _) &&
            !exactJson.TryGetProperty("envProbes", out _) &&
            !exactJson.TryGetProperty("weather", out _), "camera budget sheds optional extensions");
        var probeOnlyBudget = 2304 * 1024 - SceneTransport.Serialize(payload with { envProbes = null }).Length;
        var shedMultiOnly = SceneTransport.Serialize(payload with { layoutResource = new string('a', probeOnlyBudget) });
        var shedMultiJson = JsonSerializer.Deserialize<JsonElement>(shedMultiOnly);
        Require(shedMultiOnly.Length == 2304 * 1024 &&
            !shedMultiJson.TryGetProperty("envProbes", out _) &&
            shedMultiJson.TryGetProperty("envProbe", out _), "budget sheds envProbes before envProbe");
        var line = LineLight.Create(1, default, Quaternion.Identity, 8, Vector3.One, 1, 16)!;
        var roof = new PierItem(1, "bg/ffxiv/est_e1/hou/e1h0/bgparts/e1h0_s_rof0001.mdl", new float[12], false);
        transport.PublishLayout(new(962, 7, null, [roof], [line]));
        using (var first = await layout.AcceptTcpClientAsync(token))
        using (var channel = new StreamReader(first.GetStream()))
        {
            await Full(channel, 7, 8);
            // Repaint housing roof -> must emit pierDelta carrying stainId + tintRgb
            var dyedRoof = roof with { stainId = 10, tintRgb = [0.22f, 0.01f, 0.01f] };
            transport.PublishLayout(new(962, 7, null, [dyedRoof], [line]));
            var stainDelta = await Read(channel);
            Require(stainDelta.GetProperty("type").GetString() == "pierDelta" &&
                stainDelta.GetProperty("instances").GetArrayLength() == 1 &&
                stainDelta.GetProperty("instances")[0].GetProperty("stainId").GetInt32() == 10 &&
                stainDelta.GetProperty("instances")[0].GetProperty("tintRgb").GetArrayLength() == 3,
                "housing stain change triggers pierDelta");
            transport.PublishLayout(new(962, 7, null, [dyedRoof], [line with { lengthMeters = 24 }]));
            var only = await Read(channel);
            Require(only.GetProperty("instances").GetArrayLength() == 0 &&
                only.GetProperty("removed").GetArrayLength() == 0 &&
                only.GetProperty("lineLights")[0].GetProperty("lengthMeters").GetSingle() == 24,
                "line-only delta, independent key space");
            transport.PublishLayout(new(962, 7, null, [dyedRoof], []));
            var clear = await Read(channel);
            Require(clear.GetProperty("lineLights").GetArrayLength() == 0 &&
                clear.GetProperty("base").GetInt64() == only.GetProperty("revision").GetInt64(), "line clear");
            transport.PublishLayout(new(962, 7, null, [], [line]));
            var delta = await Read(channel);
            Require(delta.GetProperty("type").GetString() == "pierDelta" &&
                    delta.GetProperty("removed")[0].GetInt32() == 1, "layout removal");
        }
        using var second = await layout.AcceptTcpClientAsync(token);
        using var next = new StreamReader(second.GetStream());
        await Full(next, 7, 8);
        transport.PublishLayout(new(962, 8, null, [], []));
        await Full(next, 8);
        Require(transport.Snapshot() is { State.Lines: 1, Layout.Connections: 2 }, "direct snapshot");
        transport.PublishLayout(new(0, 9, null, [], []));
        Require(await next.ReadLineAsync(token) == null, "unload scene");
    }
    transport.Dispose();
    Require(await reader.ReadLineAsync(token) == null && failure == null, "shutdown");
    using var restarted = new SceneTransport(port, e => failure = e);
    using var reconnected = await state.AcceptTcpClientAsync(token);

    async Task<JsonElement> Read(StreamReader input) =>
        JsonSerializer.Deserialize<JsonElement>((await input.ReadLineAsync(token))!);

    async Task Full(StreamReader input, long epoch, int length = 0)
    {
        var begin = await Read(input);
        Require(begin.GetProperty("type").GetString() == "pierBegin" &&
                begin.GetProperty("sceneEpoch").GetInt64() == epoch, "full baseline");
        if (begin.GetProperty("count").GetInt32() > 0)
            Require((await Read(input)).GetProperty("type").GetString() == "pierChunk", "chunk");
        var commit = await Read(input);
        var lines = commit.GetProperty("lineLights");
        Require(commit.GetProperty("type").GetString() == "pierCommit" &&
            (length == 0 ? lines.GetArrayLength() == 0 :
                lines.GetArrayLength() == 1 && lines[0].GetProperty("lengthMeters").GetSingle() == length &&
                !lines[0].TryGetProperty("nativeLightAlpha", out _)), "line commit and reset");
    }
}
