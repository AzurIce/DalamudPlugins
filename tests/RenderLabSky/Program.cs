using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using RenderLab.Scene;

static void Require(bool condition, string reason)
{
    if (!condition) throw new InvalidOperationException(reason);
}

var unsupported = LiveSky.Verify(new string('0', 64), 0, (_, _) => throw new Exception("unexpected read"));
Require(LiveSky.Capture(unsupported, (_, _) => throw new Exception("unexpected read")).Status == "unsupported-client",
    "unknown image must never reach module memory");

if (args.Length != 0)
{
    using var file = File.OpenRead(args[0]);
    var hash = Convert.ToHexString(SHA256.HashData(file));
    file.Position = 0;
    using var pe = new PEReader(file);
    bool Image(nint address, Span<byte> output)
    {
        pe.GetSectionData((int)address).GetContent(0, output.Length).AsSpan().CopyTo(output);
        return true;
    }
    int Target(int rva) => rva + 7 + pe.GetSectionData(rva + 3).GetReader().ReadInt32();
    var module = LiveSky.Verify(hash, 0, Image);
    Require(module.Client == "2026.11.25" && module.Status == "verified", "current PE");
    Require(module.Context == Target(0x7534d) && module.Global == Target(0x80013) &&
        module.Global == Target(0x76daa), "RIP targets");
    var envModule = LiveEnvState.Verify(hash, 0, Image);
    Require(envModule.Client == "2026.11.25" && envModule.Status == "verified", "current PE env state");
    var vfxModule = LiveVfx.Verify(hash, 0, Image);
    Require(vfxModule.Client == "2026.11.25" && vfxModule.Status == "verified", "current PE live vfx");
    Require(vfxModule.VfxDataSetHead == Target(0x390953) &&
        vfxModule.VfxDataSetHead == Target(0x40B5A3) &&
        vfxModule.VfxDataSetSize == Target(0x3909AA) &&
        vfxModule.ApricotPoolBase == Target(0x393AA5), "live vfx RIP targets");
    var wrinkleModule = LiveWrinkles.Verify(hash, 0, Image);
    Require(wrinkleModule.Client == "2026.11.25" && wrinkleModule.Status == "verified", "current PE live wrinkles");
    Require(wrinkleModule.BoneNamesTable == Target(0x273041) &&
        wrinkleModule.ConstantName == Target(0x280765), "live wrinkles RIP targets");
    var wrinkleConst = pe.GetSectionData((int)wrinkleModule.ConstantName).GetReader()
        .ReadUTF8(LiveWrinkles.ConstantNameString.Length + 1);
    Require(wrinkleConst == LiveWrinkles.ConstantNameString + "\0", "g_WrinklessWeightRate .rdata string");
    var boneTableReader = pe.GetSectionData((int)wrinkleModule.BoneNamesTable).GetReader();
    var imageBase = pe.PEHeaders.PEHeader!.ImageBase;
    var rightBoneRva = checked((int)(boneTableReader.ReadUInt64() - imageBase));
    var leftBoneRva = checked((int)(boneTableReader.ReadUInt64() - imageBase));
    Require(pe.GetSectionData(rightBoneRva).GetReader().ReadUTF8(LiveWrinkles.RightBoneName.Length + 1) ==
        LiveWrinkles.RightBoneName + "\0", "j_f_wrinkle_a_r pointer entry");
    Require(pe.GetSectionData(leftBoneRva).GetReader().ReadUTF8(LiveWrinkles.LeftBoneName.Length + 1) ==
        LiveWrinkles.LeftBoneName + "\0", "j_f_wrinkle_a_l pointer entry");
    foreach (var changed in new[] { LiveWrinkles.WrinkleBoneBindRva, LiveWrinkles.UpdateWrinkleCBufferRva, LiveWrinkles.RegisterWrinklessWeightRateRva })
    {
        var rejectedWrinkle = LiveWrinkles.Verify(hash, 0, (address, bytes) =>
        {
            Image(address, bytes);
            if (address == changed) bytes[0] ^= 1;
            return true;
        });
        Require(rejectedWrinkle.Status == "code-mismatch", $"changed wrinkle code at 0x{changed:X}");
    }
    foreach (var changed in new[] { 0x390880, 0x40B520, 0x38B540, 0x38E290, 0x38F940, 0x379610, 0x393A72 })
    {
        var rejectedVfx = LiveVfx.Verify(hash, 0, (address, bytes) =>
        {
            Image(address, bytes);
            if (address == changed) bytes[0] ^= 1;
            return true;
        });
        Require(rejectedVfx.Status == "code-mismatch", $"changed vfx code at 0x{changed:X}");
    }
    foreach (var changed in new[] { 0x74735, 0x75422, 0x8b3179, 0x6e162 })
    {
        var rejectedEnv = LiveEnvState.Verify(hash, 0, (address, bytes) =>
        {
            Image(address, bytes);
            if (address == changed) bytes[0] ^= 1;
            return true;
        });
        Require(rejectedEnv.Status == "code-mismatch", $"changed env code at 0x{changed:X}");
    }
    foreach (var changed in new[] { 0x7534d, 0x7ff7e, 0x76daa })
    {
        var rejected = LiveSky.Verify(hash, 0, (address, bytes) =>
        {
            Image(address, bytes);
            if (address == changed) bytes[0] ^= 1;
            return true;
        });
        Require(rejected.Status == "code-mismatch", "changed loaded code");
    }
    var table = Target(0x8001a);
    var counts = Enumerable.Range(0, 600).GroupBy(i =>
        pe.GetSectionData(table + 16*i + 8).GetReader().ReadUInt16());
    Console.WriteLine($"PE {hash} context={module.Context:X} global={module.Global:X} table={table:X} phases/count " +
        string.Join(", ", counts.Select(g => $"{g.Key}/{g.Count()}")));
    if (args.Length > 2)
    {
        using var recipe = JsonDocument.Parse(File.ReadAllBytes(args[2]));
        var slot = recipe.RootElement.GetProperty("camera").GetProperty("sky").GetProperty("primary")
            .Deserialize<LiveSky.Slot>()!;
        Require(slot.id is > 0 and < 600, "recipe slot bounds");
        var entry = pe.GetSectionData(table + 16 * slot.id).GetReader();
        var path = checked((int)(entry.ReadUInt64() - pe.PEHeaders.PEHeader!.ImageBase));
        var expected = $"bgcommon/nature/sky/texture/sky_{slot.id:000}.tex";
        Require(entry.ReadUInt16() == slot.phases &&
            pe.GetSectionData(path).GetReader().ReadUTF8(expected.Length + 1) == expected + "\0",
            "historical sky resource and phase count");
        Console.WriteLine($"Historical recipe matches PE table {expected} phases={slot.phases}");
    }
}

// Unit-only byte buffers. No process, sockets or runtime output.
var fixture = new LiveSky.Module("verified", "unit", 1, 2);
var context = new byte[0x3c];
var block = new byte[0x230];
var renderer = BitConverter.GetBytes(0x100000L);
var unstable = false;
int reads = 0;
bool Read(nint address, Span<byte> bytes)
{
    if (address == 1) context.CopyTo(bytes);
    else if (address == 2) renderer.CopyTo(bytes);
    else if (address == 0x1042b8)
    {
        block.CopyTo(bytes);
        if (unstable && ++reads == 2) bytes[0x200] ^= 1;
    }
    else return false;
    return true;
}

LiveSky.Sample? Expect(string status)
{
    var result = LiveSky.Capture(fixture, Read);
    Require(result.Status == status, $"expected {status}, got {result.Status}");
    Require((result.Sky != null) == (status is "promoted" or "single" or "dual"), "availability");
    return result.Sky;
}

Expect("empty");
Require(LiveSky.Capture(fixture, (_, _) => false).Status == "global-read", "read failure");
foreach (var pointer in new long[] { 0, 8, 0x100001, long.MaxValue, -1 })
{
    var result = LiveSky.Capture(fixture, (address, bytes) =>
    {
        Require(address == fixture.Global, "invalid renderer reached a data read");
        return BitConverter.TryWriteBytes(bytes, pointer);
    });
    Require(result.Sky == null && result.Status == (pointer == 0 ? "no-renderer" : "invalid-renderer"),
        "renderer pointer guard");
}
Require(LiveSky.Capture(fixture, (address, bytes) =>
    address != 0x1042b8 && Read(address, bytes)).Status == "renderer-read", "unmapped renderer");
BitConverter.GetBytes(11L).CopyTo(context, 8);
BitConverter.GetBytes(22L).CopyTo(context, 0x20);
BitConverter.GetBytes(111L).CopyTo(context, 0x10);
BitConverter.GetBytes(222L).CopyTo(context, 0x28);
BitConverter.GetBytes(111L).CopyTo(block, 0);
BitConverter.GetBytes(.125f).CopyTo(block, 0x200);
block[0x204] = 24;
block[0x206] = 1;
BitConverter.GetBytes(1f).CopyTo(block, 0x224);
BitConverter.GetBytes(.75f).CopyTo(block, 0x20c);
Require(Expect("single")!.primary.id == 11, "first slot");
BitConverter.GetBytes(222L).CopyTo(block, 0);
Require(Expect("promoted")!.primary == new LiveSky.Slot(22, 24, .75f), "promotion retains renderer phase count");
BitConverter.GetBytes(111L).CopyTo(block, 0);
BitConverter.GetBytes(.5f).CopyTo(block, 0x210);
Expect("weight-mismatch");
BitConverter.GetBytes(222L).CopyTo(block, 8);
var sky = Expect("dual")!;
Require(sky.secondary == new LiveSky.Slot(22, 1, .5f) && sky.primary.weight == .75f, "raw weights");
unstable = true;
Expect("unstable");
unstable = false;
foreach (var target in new nint[] { fixture.Global, fixture.Context, 0x1042b8 })
{
    int seen = 0;
    var changed = LiveSky.Capture(fixture, (address, bytes) =>
    {
        if (!Read(address, bytes)) return false;
        if (address == target && ++seen == 2) bytes[0] ^= 1;
        return true;
    });
    Require(changed is { Status: "unstable", Sky: null }, "discard torn sky");
    Expect("dual");
}
foreach (var horizon in new[] { MathF.BitIncrement(-1f), 8f })
{
    BitConverter.GetBytes(horizon).CopyTo(block, 0x208);
    Require(Expect("dual")!.horizon == horizon, "preserve valid UE horizon");
}
BitConverter.GetBytes(0f).CopyTo(block, 0x208);
foreach (var (offset, value, status) in new[] {
    (0x200, float.NaN, "invalid-phase"), (0x200, 1f, "invalid-phase"), (0x224, 2f, "invalid-axis"),
    (0x208, -1f, "invalid-horizon"), (0x208, 8.01f, "invalid-horizon"),
    (0x208, MathF.BitIncrement(8f), "invalid-horizon"), (0x208, float.NaN, "invalid-horizon"),
    (0x208, float.PositiveInfinity, "invalid-horizon"), (0x208, float.NegativeInfinity, "invalid-horizon"),
    (0x210, float.PositiveInfinity, "invalid-secondary"),
    (0x20c, 0f, "invalid-primary") })
{
    var saved = block[offset..(offset + 4)];
    BitConverter.GetBytes(value).CopyTo(block, offset);
    Expect(status);
    saved.CopyTo(block, offset);
}
block[0x204] = 0;
Expect("invalid-primary");
block[0x204] = 24;
BitConverter.GetBytes(600L).CopyTo(context, 8);
Expect("invalid-primary");
BitConverter.GetBytes(222L).CopyTo(context, 0x10);
Expect("texture-mismatch");
BitConverter.GetBytes(222L).CopyTo(block, 0);
Expect("ambiguous-id");

var frame = new Frame(1, 1, 3, sceneEpoch: 7, sky: sky, captureUs: 100, skyStatus: "dual",
    environmentTransitionProgress: .4f);
Require(frame.CanReuse(3, 7, 1, 1, 101) && !frame.CanReuse(3, 7, 2, 1, 101) &&
    !frame.CanReuse(0, 7, 1, 1, 101) && !frame.CanReuse(4, 7, 1, 1, 101) &&
    !frame.CanReuse(3, 8, 1, 1, 101) && !frame.CanReuse(3, 7, 1, 1, 200100), "epoch/area/reconnect");
var copy = JsonSerializer.Deserialize<Frame>(JsonSerializer.Serialize(frame));
Require(copy?.sky?.secondary == sky.secondary && copy?.environmentTransitionProgress == .4f, "frame round trip");
if (args.Length > 1)
{
    var history = JsonSerializer.Deserialize<Frame[]>(File.ReadAllBytes(args[1]))!;
    Require(history.Length == 483 && history.All(f => f.sky == null && f.skyStatus == null && f.envProbe == null), "legacy null samples");
    Require(history.Select(f => f.weatherId).Distinct().Count() > 1, "legacy weather change");
    Console.WriteLine($"Legacy {history.Length} frames, all sky=null envProbe=null");
}
Console.WriteLine("RenderLab sky tests passed");

var index = new ProbeIndex();
index.Add(987654321, 2215321, 2464465);
index.Add(42, 123, 0);
var weather = new byte[32];
weather[1] = 2;
var probe = index.Select(987654321, weather);
Require(probe is { status: "current", spaceId: 2215321, boundId: 2464465 } &&
    probe.active.Length == 2 && probe.active[0][0] == 123, "unique active binding");
var json = JsonSerializer.Serialize(frame with { envProbe = probe });
Require(!json.Contains("987654321") && json.Contains("\"weatherIds\":[0,2,") &&
    JsonSerializer.Deserialize<Frame>(json)!.envProbe!.boundId == 2464465, "wire numeric IDs only");
weather[1] = 4;
Require(index.Select(42, weather) is { boundId: 0, weatherIds: [0,4,..] } &&
    probe.weatherIds[1] == 2, "queued frame retains weather");
Require(index.Select(0, []) is { status: "none", spaceId: 0, boundId: 0, weatherIds.Length: 0 } &&
    index.Select(43, weather) is { status: "unresolved", spaceId: 0, boundId: 0 } &&
    new ProbeIndex().Select(987654321, weather).status == "unresolved", "clear and new epoch");
Require(index.Select(42, [2]) == ProbeIndex.Unavailable, "short table");
foreach (var (graphics, id) in new[] { (2, 0), (1, 2), (2, 1) })
{
    var conflict = new ProbeIndex();
    conflict.Add(1, 1, 2);
    conflict.Add(graphics, (uint)id, 3);
    Require(conflict.Select(1, weather) == ProbeIndex.Unavailable, "ambiguous index");
}
var many = new ProbeIndex();
for (int i = 1; i <= 256; i++) many.Add(i, uint.MaxValue - (uint)i, uint.MaxValue);
Array.Fill(weather, byte.MaxValue);
var largest = many.Select(256, weather);
var extra = JsonSerializer.SerializeToUtf8Bytes(frame with { envProbe = largest }).Length -
    JsonSerializer.SerializeToUtf8Bytes(frame).Length;
Require(largest.active.Length == 256 && extra < 6500, "bounded state overhead");
many.Add(257, 1, 1);
Require(many.Select(256, weather) == ProbeIndex.Unavailable, "no partial activity");
Console.WriteLine($"Probe selection, clear, conflicts, overflow passed. Maximum tested addition {extra} bytes");

// --- Multi-EnvLocation nearby ranking, EnvScene active matching, hysteresis caching & cap ---
{
    var multi = new ProbeIndex();
    var eye = new System.Numerics.Vector3(10f, 0f, 10f);
    // Unbound space (boundId=0) must be excluded from envProbes
    multi.Add(100, 10, 0, new(10f, 0f, 10f), new(5f, 5f, 5f), 0);
    // Far current space (> 80m) must STILL be included and ranked first because isCurrent=true
    multi.Add(200, 20, 2001, new(200f, 0f, 10f), new(30f, 10f, 30f), 0x1001);
    // Nearby space in EnvScene (distance 5m)
    multi.Add(300, 30, 3001, new(15f, 0f, 10f), new(8f, 4f, 8f), 0x2001);
    // Closer space NOT in EnvScene (distance 2m) -> ranked after inEnvScene=true
    multi.Add(400, 40, 4001, new(12f, 0f, 10f), new(6f, 4f, 6f), 0);
    // Nearby space matched via EnvLocationLayoutInstance AddLocation (distance 10m)
    multi.Add(500, 50, 5001, new(20f, 0f, 10f), new(10f, 4f, 10f), 0);
    multi.AddLocation(0x3001, 5001);
    // Too far (> 80m) and not current -> excluded
    multi.Add(600, 60, 6001, new(100f, 0f, 10f), new(5f, 5f, 5f), 0x4001);

    ReadOnlySpan<nint> envSceneLocs = [0x2001, 0x3001, 0x4001];
    var list = multi.SelectNearby(200, eye, envSceneLocs)!;
    Require(list.Length == 4, "filtered nearby count");
    Require(list[0] is { spaceId: 20, boundId: 2001, isCurrent: true, inEnvScene: false }, "current first");
    Require(list[1] is { spaceId: 30, boundId: 3001, isCurrent: false, inEnvScene: true, distanceMeters: 5f }, "inEnvScene nearest second");
    Require(list[2] is { spaceId: 50, boundId: 5001, isCurrent: false, inEnvScene: true, distanceMeters: 10f }, "AddLocation matched third");
    Require(list[3] is { spaceId: 40, boundId: 4001, isCurrent: false, inEnvScene: false, distanceMeters: 2f }, "non-EnvScene fourth");
    Require(list[1].position is [15f, 0f, 10f] && list[1].scale is [8f, 4f, 8f], "position and scale preserved");

    // Hysteresis reuse: tiny eye movement (< 0.25m) must reuse exact array reference (0 GC)
    var reused = multi.SelectNearby(200, new(10.1f, 0f, 10f), envSceneLocs);
    Require(ReferenceEquals(list, reused), "hysteresis reuses cached envProbes array");

    // Larger movement (> 0.25m) or current change updates array
    var moved = multi.SelectNearby(200, new(11f, 0f, 10f), envSceneLocs);
    Require(!ReferenceEquals(list, moved) && moved![1].distanceMeters == 4f, "movement updates distances");
    var switched = multi.SelectNearby(300, new(11f, 0f, 10f), envSceneLocs)!;
    Require(switched[0].spaceId == 30 && switched[0].isCurrent, "current switch reorders");

    // Cap at ProbeIndex.MaxNearbyProbes (16)
    var capped = new ProbeIndex();
    for (uint i = 1; i <= 32; i++)
        capped.Add((nint)i, i, 1000 + i, new(i, 0f, 0f), new(4f, 4f, 4f));
    var top16 = capped.SelectNearby(0, System.Numerics.Vector3.Zero, [])!;
    Require(top16.Length == ProbeIndex.MaxNearbyProbes && top16[0].spaceId == 1 && top16[15].spaceId == 16, "top-16 cap sorted by distance");

    // Invalidated index returns null
    capped.Add(1, 999, 999, default, System.Numerics.Vector3.One); // duplicate graphics ptr -> invalid
    Require(capped.SelectNearby(0, System.Numerics.Vector3.Zero, []) is null, "invalid index clears envProbes");
}

// --- StainColor & bgcolorchange conversion checks ---
{
    Require(StainColor.ResolveEffectiveStainId(0, 0) is null, "undyed");
    Require(StainColor.ResolveEffectiveStainId(0, 0xFF) is null, "unset default");
    Require(StainColor.ResolveEffectiveStainId(0xFF, 42) is null, "invalid chosen 0xFF");
    Require(StainColor.ResolveEffectiveStainId(0, 42) == 42, "falls back to default stain");
    Require(StainColor.ResolveEffectiveStainId(85, 42) == 85, "chosen overrides default");
    Require(StainColor.ResolveEffectiveStainId(201, 0) is null, "out of ObjectStainCount range");

    Require(StainColor.FromSrgbByte(255, 255, 255, 0) is null, "alpha=0 means undyed");
    var jetBlack = StainColor.FromSrgbByte(0, 0, 0, 255)!;
    Require(jetBlack is [0f, 0f, 0f], "alpha=255 black is valid stain");
    var snowWhite = StainColor.FromSrgbByte(228, 223, 208, 255)!;
    Require(MathF.Abs(snowWhite[0] - (228f / 255f) * (228f / 255f)) < 1e-6f, "gamma-2 square match");
    var luminaSnow = StainColor.FromLuminaColor(0x00E4DFD0u);
    Require(StainColor.SameTint(snowWhite, luminaSnow), "Lumina 0x00RRGGBB matches sRGB bytes");

    Require(StainColor.TryReadLinearTint(228, 223, 208, 0, 0.8f, 0.7f, 0.6f, 1f) is null, "srgbA=0 ignored");
    var directLin = StainColor.TryReadLinearTint(10, 20, 30, 255, 0.25f, 0.5f, 0.75f, 1f)!;
    Require(directLin is [0.25f, 0.5f, 0.75f], "prefers valid native LinearFloatColor");
    var fallbackLin = StainColor.TryReadLinearTint(255, 0, 0, 255, float.NaN, 0f, 0f, 1f)!;
    Require(fallbackLin is [1f, 0f, 0f], "falls back to sRGB bytes when linear is NaN");
}

// --- LiveEnvState verification, capture, wind math & backward-compatible WeatherState ---
{
    var badEnv = LiveEnvState.Verify(new string('0', 64), 0, (_, _) => throw new Exception("unexpected read"));
    Require(badEnv.Status == "unsupported-client", "unknown image never reads memory");
    Require(LiveEnvState.Capture(badEnv, 0x100000, (_, _) => throw new Exception("unexpected read")).Status == "unsupported-client",
        "unsupported client degrades safely");

    var envBuf = new byte[0x300];
    var verifiedEnv = new LiveEnvState.Module("verified", "unit");
    envBuf[LiveEnvState.PrevWeatherOffset] = 3; // Clouds
    BitConverter.GetBytes(0.6f).CopyTo(envBuf, LiveEnvState.RainDensityOffset);
    BitConverter.GetBytes(0.15f).CopyTo(envBuf, LiveEnvState.PrecipDensityOffset);
    // Primary wind: az=pi/2, el=0, speed=10 -> direction (+1, 0, 0), speed 10
    BitConverter.GetBytes(MathF.PI * 0.5f).CopyTo(envBuf, LiveEnvState.WindBlockOffset + 0x00);
    BitConverter.GetBytes(0f).CopyTo(envBuf, LiveEnvState.WindBlockOffset + 0x04);
    BitConverter.GetBytes(10f).CopyTo(envBuf, LiveEnvState.WindBlockOffset + 0x08);
    // Secondary wind: off (speed=0)
    BitConverter.GetBytes(0f).CopyTo(envBuf, LiveEnvState.WindBlockOffset + 0x1C);

    int tearOffset = -1;
    int envReads = 0;
    bool ReadEnv(nint addr, Span<byte> outSpan)
    {
        int off = (int)(addr - 0x200000);
        if (off < 0 || off + outSpan.Length > envBuf.Length) return false;
        envBuf.AsSpan(off, outSpan.Length).CopyTo(outSpan);
        if (tearOffset >= 0 && ++envReads == 2) outSpan[tearOffset - off] ^= 1;
        return true;
    }

    var envRes = LiveEnvState.Capture(verifiedEnv, 0x200000, ReadEnv);
    Require(envRes.Status == "verified" && envRes.Extra is { PrevWeatherId: 3, RainIntensity: 0.6f, PrecipIntensity: 0.15f },
        "verified env fields");
    Require(envRes.Extra?.Wind is { speed: > 9.99f and < 10.01f, secondarySpeed: null } w &&
        MathF.Abs(w.direction[0] - 1f) < 1e-5f && MathF.Abs(w.direction[1]) < 1e-5f && MathF.Abs(w.direction[2]) < 1e-5f,
        "wind vector matches client trig");

    // Dual wind weighted blend: primary (+1,0,0) speed=10, secondary (0,0,-1) speed=10 -> (+0.707, 0, -0.707)
    BitConverter.GetBytes(0f).CopyTo(envBuf, LiveEnvState.WindBlockOffset + 0x10);
    BitConverter.GetBytes(0f).CopyTo(envBuf, LiveEnvState.WindBlockOffset + 0x18);
    BitConverter.GetBytes(10f).CopyTo(envBuf, LiveEnvState.WindBlockOffset + 0x1C);
    var dualEnv = LiveEnvState.Capture(verifiedEnv, 0x200000, ReadEnv);
    Require(dualEnv.Extra?.Wind is { secondarySpeed: 10f } dw &&
        MathF.Abs(dw.direction[0] - MathF.Sqrt(0.5f)) < 1e-4f &&
        MathF.Abs(dw.direction[2] + MathF.Sqrt(0.5f)) < 1e-4f, "dual wind blend");

    foreach (var tornField in new[] { LiveEnvState.PrevWeatherOffset, LiveEnvState.RainDensityOffset,
        LiveEnvState.PrecipDensityOffset, LiveEnvState.WindBlockOffset + 8 })
    {
        tearOffset = tornField;
        envReads = 0;
        Require(LiveEnvState.Capture(verifiedEnv, 0x200000, ReadEnv).Status == "unstable", $"torn env read at 0x{tornField:X} rejected");
    }
    tearOffset = -1;

    Require(LiveEnvState.Capture(verifiedEnv, 0, ReadEnv).Status == "no-environment", "null env pointer");
    Require(LiveEnvState.Capture(verifiedEnv, 0x100001, ReadEnv).Status == "invalid-env-manager", "unaligned env pointer");

    // SDK-only degradation preserves typed SDK weather + wetness while extra fields stay null
    var degraded = LiveEnvState.BuildWeatherState(
        activeWeather: 7, transitionProgress: 0.25f, activeTransitionTime: 10f, currentTransitionTime: 2.5f,
        sdkRain: 0.4f, nextWeatherId: 2, weatherOverride: null, fadeTimeLeft: 30f, fadeLength: 60f,
        weatherWetness: 0.75f, swimmingWetness: 0f, isCoveredFromRain: false,
        new LiveEnvState.Result("unsupported-client"));
    Require(degraded is { status: "unsupported-client", weatherId: 7, nextWeatherId: 2, prevWeatherId: null,
        rain: 0.4f, wetness: 0.75f, wind: null, isCoveredFromRain: false }, "SDK-only degradation");

    // Backward-compatible Frame serialization omits null optional extensions and round-trips populated ones
    var bareJson = JsonSerializer.Serialize(new Frame(1, 2, 641));
    Require(!bareJson.Contains("envProbes") && !bareJson.Contains("\"weather\""), "null optional fields omitted");
    var fullFrame = new Frame(1, 3, 641, weatherId: 7, rain: 0.6f,
        envProbes: [new(2215321, 2464465, true, true, 1.25f, [1f, 2f, 3f], [10f, 5f, 10f])],
        weather: LiveEnvState.BuildWeatherState(7, 0.5f, 10f, 5f, 0f, 2, null, 20f, 60f, 0.8f, 0f, false, envRes));
    var rt = JsonSerializer.Deserialize<Frame>(JsonSerializer.Serialize(fullFrame))!;
    Require(rt.envProbes?.Length == 1 && rt.envProbes[0].boundId == 2464465 &&
        rt.weather is { status: "verified", weatherId: 7, prevWeatherId: 3, nextWeatherId: 2, rain: 0.6f, wetness: 0.8f },
        "full frame round trip");
}
Console.WriteLine("Multi-EnvLocation, StainColor, and LiveEnvState tests passed");

// --- LiveVfx verification, synthetic RB-tree + ApricotPool capture, torn-read & decomposition checks ---
{
    var badVfx = LiveVfx.Verify(new string('0', 64), 0, (_, _) => throw new Exception("unexpected read"));
    Require(badVfx.Status == "unsupported-client", "unknown image never touches vfx memory");
    var outSamples = new List<LiveVfx.RawVfxSample>();
    var visitedSet = new HashSet<nint>();
    var stackBuf = new List<nint>();
    var pathCache = new Dictionary<nint, string>();
    Require(LiveVfx.Capture(badVfx, (_, _) => throw new Exception("unexpected read"), outSamples, visitedSet, stackBuf, pathCache).Status == "unsupported-client",
        "unsupported client degrades safely in LiveVfx.Capture");

    // Verify 3x4 decomposition round-trip (translation + 90 deg Y rotation + non-uniform scale)
    var expectedPos = new System.Numerics.Vector3(12.5f, -3.25f, 44.75f);
    var expectedRot = System.Numerics.Quaternion.CreateFromAxisAngle(System.Numerics.Vector3.UnitY, MathF.PI * 0.5f);
    var expectedScale = new System.Numerics.Vector3(2.0f, 1.5f, 0.75f);
    var mat = System.Numerics.Matrix4x4.CreateScale(expectedScale) *
        System.Numerics.Matrix4x4.CreateFromQuaternion(expectedRot) *
        System.Numerics.Matrix4x4.CreateTranslation(expectedPos);
    float[] m12 = [mat.M11, mat.M12, mat.M13, mat.M21, mat.M22, mat.M23, mat.M31, mat.M32, mat.M33, mat.M41, mat.M42, mat.M43];
    Require(LiveVfx.TryDecompose3x4(m12, out var dPos, out var dRot, out var dScale), "valid 3x4 decomposes");
    Require(System.Numerics.Vector3.Distance(dPos, expectedPos) < 1e-4f, "decomposed pos");
    Require(MathF.Abs(System.Numerics.Quaternion.Dot(dRot, expectedRot)) > 0.9999f, "decomposed rot");
    Require(System.Numerics.Vector3.Distance(dScale, expectedScale) < 1e-4f, "decomposed scale");
    m12[0] = float.NaN;
    Require(!LiveVfx.TryDecompose3x4(m12, out _, out _, out _), "NaN 3x4 rejected");

    // Synthetic virtual address space for VfxData std::set + VfxResourceInstance + ApricotPool + StdString (heap & SSO)
    var mem = new Dictionary<nint, byte[]>();
    void Map(nint addr, byte[] bytes) => mem[addr] = bytes;
    const nint GlobalsBase = 0x100000;
    const nint HeadPtrAddr = GlobalsBase + 0x00;
    const nint SizePtrAddr = GlobalsBase + 0x08;
    const nint PoolPtrAddr = GlobalsBase + 0x10;
    const nint HeadNodeAddr = 0x200000;
    const nint Node1Addr = 0x200100;
    const nint Node2Addr = 0x200200;
    const nint Vfx1Addr = 0x300000;
    const nint Vfx2Addr = 0x300400;
    const nint ResInst1Addr = 0x400000;
    const nint ResInst2Addr = 0x400200;
    const nint ResObj1Addr = 0x500000;
    const nint ResObj2Addr = 0x500100;
    const nint Handle1Addr = 0x600000;
    const nint Handle2Addr = 0x600200;
    const nint HeapPath1Addr = 0x700000;
    const nint ApricotPoolAddr = 0x800000;

    Map(HeadPtrAddr, BitConverter.GetBytes((long)HeadNodeAddr));
    Map(SizePtrAddr, BitConverter.GetBytes(2UL));
    Map(PoolPtrAddr, BitConverter.GetBytes((long)ApricotPoolAddr));

    // Sentinel head node (_Parent = Node1, _Isnil = 1)
    var headNode = new byte[LiveVfx.TreeNodeSize];
    BitConverter.GetBytes((long)Node1Addr).CopyTo(headNode, 0x08);
    headNode[0x19] = 1;
    Map(HeadNodeAddr, headNode);

    // Node 1 (root, right child = Node 2) -> Vfx1
    var node1 = new byte[LiveVfx.TreeNodeSize];
    BitConverter.GetBytes((long)HeadNodeAddr).CopyTo(node1, 0x00);
    BitConverter.GetBytes((long)HeadNodeAddr).CopyTo(node1, 0x08);
    BitConverter.GetBytes((long)Node2Addr).CopyTo(node1, 0x10);
    node1[0x19] = 0;
    BitConverter.GetBytes((long)Vfx1Addr).CopyTo(node1, 0x20);
    Map(Node1Addr, node1);

    // Node 2 (leaf) -> Vfx2
    var node2 = new byte[LiveVfx.TreeNodeSize];
    BitConverter.GetBytes((long)HeadNodeAddr).CopyTo(node2, 0x00);
    BitConverter.GetBytes((long)Node1Addr).CopyTo(node2, 0x08);
    BitConverter.GetBytes((long)HeadNodeAddr).CopyTo(node2, 0x10);
    node2[0x19] = 0;
    BitConverter.GetBytes((long)Vfx2Addr).CopyTo(node2, 0x20);
    Map(Node2Addr, node2);

    // Vfx1: ActorData with ApricotPool live world transform, caster+target, fading out, heap StdString path
    var vfx1 = new byte[LiveVfx.VfxDataSize];
    BitConverter.GetBytes(0x1000_0001UL).CopyTo(vfx1, LiveVfx.VfxDataCasterEntityIdOffset);
    BitConverter.GetBytes((ushort)1).CopyTo(vfx1, LiveVfx.VfxDataTargetCountOffset);
    BitConverter.GetBytes(0x2000_0002UL).CopyTo(vfx1, LiveVfx.VfxDataTargetEntityId0Offset);
    BitConverter.GetBytes((long)ResInst1Addr).CopyTo(vfx1, LiveVfx.VfxDataResourceInstanceOffset);
    Map(Vfx1Addr, vfx1);

    ulong handle1 = (3UL << 32) | 0x00001234UL; // slot 3, gen 0x1234
    var resInst1 = new byte[LiveVfx.VfxResourceInstanceSize];
    BitConverter.GetBytes((long)ResObj1Addr).CopyTo(resInst1, LiveVfx.VfxResInstObjectOffset);
    BitConverter.GetBytes(handle1).CopyTo(resInst1, LiveVfx.VfxResInstApricotHandleOffset);
    BitConverter.GetBytes(1.5f).CopyTo(resInst1, LiveVfx.VfxResInstSpeedOffset);
    BitConverter.GetBytes(1f).CopyTo(resInst1, LiveVfx.VfxResInstScaleOffset + 0);
    BitConverter.GetBytes(1f).CopyTo(resInst1, LiveVfx.VfxResInstScaleOffset + 4);
    BitConverter.GetBytes(1f).CopyTo(resInst1, LiveVfx.VfxResInstScaleOffset + 8);
    BitConverter.GetBytes(0.9f).CopyTo(resInst1, LiveVfx.VfxResInstColorOffset + 0);
    BitConverter.GetBytes(0.4f).CopyTo(resInst1, LiveVfx.VfxResInstColorOffset + 4);
    BitConverter.GetBytes(0.1f).CopyTo(resInst1, LiveVfx.VfxResInstColorOffset + 8);
    BitConverter.GetBytes(0.8f).CopyTo(resInst1, LiveVfx.VfxResInstColorOffset + 12);
    Map(ResInst1Addr, resInst1);

    var resObj1 = new byte[0x20];
    BitConverter.GetBytes((long)Handle1Addr).CopyTo(resObj1, LiveVfx.VfxResObjHandleOffset);
    Map(ResObj1Addr, resObj1);

    const string path1Str = "vfx/common/eff/dk04ht_fire0h.avfx";
    var path1Bytes = System.Text.Encoding.ASCII.GetBytes(path1Str);
    Map(HeapPath1Addr, path1Bytes);
    var handleObj1 = new byte[0x80];
    BitConverter.GetBytes((long)HeapPath1Addr).CopyTo(handleObj1, LiveVfx.ApricotHandleFileNameOffset + 0x00);
    BitConverter.GetBytes((ulong)path1Bytes.Length).CopyTo(handleObj1, LiveVfx.ApricotHandleFileNameOffset + 0x10);
    BitConverter.GetBytes(64UL).CopyTo(handleObj1, LiveVfx.ApricotHandleFileNameOffset + 0x18);
    Map(Handle1Addr, handleObj1);

    // Apricot slot 3 with live 3x4 transform (pos = 12.5, -3.25, 44.75), fading flag 0x2, matching gen 0x1234
    var slot3 = new byte[LiveVfx.ApricotSlotStride];
    float[] slotMat = [mat.M11, mat.M12, mat.M13, mat.M21, mat.M22, mat.M23, mat.M31, mat.M32, mat.M33, mat.M41, mat.M42, mat.M43];
    for (int i = 0; i < 12; i++) BitConverter.GetBytes(slotMat[i]).CopyTo(slot3, i * 4);
    BitConverter.GetBytes((ushort)0x2).CopyTo(slot3, LiveVfx.ApricotSlotFlags56Offset);
    BitConverter.GetBytes((ushort)1).CopyTo(slot3, LiveVfx.ApricotSlotState58Offset);
    BitConverter.GetBytes(0x00001234u).CopyTo(slot3, LiveVfx.ApricotSlotGenerationOffset);
    Map(ApricotPoolAddr + LiveVfx.ApricotPoolSlotsOffset + 3 * LiveVfx.ApricotSlotStride, slot3);

    // Vfx2: inline SSO StdString (< 16 bytes), no Apricot slot -> falls back to VfxResourceInstance 4x4 matrix
    var vfx2 = new byte[LiveVfx.VfxDataSize];
    BitConverter.GetBytes((long)ResInst2Addr).CopyTo(vfx2, LiveVfx.VfxDataResourceInstanceOffset);
    Map(Vfx2Addr, vfx2);

    var resInst2 = new byte[LiveVfx.VfxResourceInstanceSize];
    BitConverter.GetBytes((long)ResObj2Addr).CopyTo(resInst2, LiveVfx.VfxResInstObjectOffset);
    BitConverter.GetBytes(1f).CopyTo(resInst2, LiveVfx.VfxResInstMatrixOffset + 0x00); // M11
    BitConverter.GetBytes(1f).CopyTo(resInst2, LiveVfx.VfxResInstMatrixOffset + 0x14); // M22
    BitConverter.GetBytes(1f).CopyTo(resInst2, LiveVfx.VfxResInstMatrixOffset + 0x28); // M33
    BitConverter.GetBytes(5f).CopyTo(resInst2, LiveVfx.VfxResInstMatrixOffset + 0x30); // Tx
    BitConverter.GetBytes(2f).CopyTo(resInst2, LiveVfx.VfxResInstMatrixOffset + 0x34); // Ty
    BitConverter.GetBytes(-7f).CopyTo(resInst2, LiveVfx.VfxResInstMatrixOffset + 0x38); // Tz
    BitConverter.GetBytes(1f).CopyTo(resInst2, LiveVfx.VfxResInstSpeedOffset);
    BitConverter.GetBytes(2f).CopyTo(resInst2, LiveVfx.VfxResInstScaleOffset + 0);
    BitConverter.GetBytes(2f).CopyTo(resInst2, LiveVfx.VfxResInstScaleOffset + 4);
    BitConverter.GetBytes(2f).CopyTo(resInst2, LiveVfx.VfxResInstScaleOffset + 8);
    BitConverter.GetBytes(1f).CopyTo(resInst2, LiveVfx.VfxResInstColorOffset + 0);
    BitConverter.GetBytes(1f).CopyTo(resInst2, LiveVfx.VfxResInstColorOffset + 4);
    BitConverter.GetBytes(1f).CopyTo(resInst2, LiveVfx.VfxResInstColorOffset + 8);
    BitConverter.GetBytes(1f).CopyTo(resInst2, LiveVfx.VfxResInstColorOffset + 12);
    Map(ResInst2Addr, resInst2);

    var resObj2 = new byte[0x20];
    BitConverter.GetBytes((long)Handle2Addr).CopyTo(resObj2, LiveVfx.VfxResObjHandleOffset);
    Map(ResObj2Addr, resObj2);

    const string path2Str = "vfx/a.avfx"; // 10 chars -> SSO inline (cap = 15)
    var handleObj2 = new byte[0x80];
    System.Text.Encoding.ASCII.GetBytes(path2Str).CopyTo(handleObj2, LiveVfx.ApricotHandleFileNameOffset);
    BitConverter.GetBytes((ulong)path2Str.Length).CopyTo(handleObj2, LiveVfx.ApricotHandleFileNameOffset + 0x10);
    BitConverter.GetBytes(15UL).CopyTo(handleObj2, LiveVfx.ApricotHandleFileNameOffset + 0x18);
    Map(Handle2Addr, handleObj2);

    bool tearSize = false;
    int sizeReads = 0;
    bool ReadVfxMem(nint addr, Span<byte> dst)
    {
        if (tearSize && addr == SizePtrAddr && ++sizeReads == 2)
        {
            BitConverter.TryWriteBytes(dst, 3UL);
            return true;
        }
        foreach (var kv in mem)
        {
            long off = (long)addr - (long)kv.Key;
            if (off >= 0 && off + dst.Length <= kv.Value.Length)
            {
                kv.Value.AsSpan((int)off, dst.Length).CopyTo(dst);
                return true;
            }
        }
        return false;
    }

    var vfxMod = new LiveVfx.Module("verified", "unit", HeadPtrAddr, SizePtrAddr, PoolPtrAddr);
    var capStatus = LiveVfx.Capture(vfxMod, ReadVfxMem, outSamples, visitedSet, stackBuf, pathCache);
    Require(capStatus is { Status: "verified", Count: 2 }, $"expected 2 captured VfxData, got {capStatus}");
    var s1 = outSamples.Single(s => s.Path == path1Str);
    Require(s1.CasterEntityId == 0x1000_0001UL && s1.TargetEntityId == 0x2000_0002UL &&
        s1.IsFadingOut && !s1.IsDead && s1.Speed == 1.5f && s1.HasExplicitTransform &&
        System.Numerics.Vector3.Distance(s1.Position, expectedPos) < 1e-4f &&
        MathF.Abs(s1.ColorTint.X - 0.9f) < 1e-5f && MathF.Abs(s1.ColorTint.W - 0.8f) < 1e-5f,
        "Vfx1 ApricotPool live transform + fade + caster/target + heap path");
    var s2 = outSamples.Single(s => s.Path == path2Str);
    Require(!s2.IsFadingOut && !s2.IsDead && s2.HasExplicitTransform &&
        s2.Position == new System.Numerics.Vector3(5f, 2f, -7f) &&
        s2.Scale == new System.Numerics.Vector3(2f, 2f, 2f),
        "Vfx2 SSO inline path + fallback 4x4 matrix * scale");

    // Torn _Mysize read must reject the sample cleanly as "unstable"
    tearSize = true;
    sizeReads = 0;
    var torn = LiveVfx.Capture(vfxMod, ReadVfxMem, outSamples, visitedSet, stackBuf, pathCache);
    Require(torn is { Status: "unstable", Count: 0 } && outSamples.Count == 0, "torn VfxDataSet rejected");
    tearSize = false;

    // Tree cycle detection
    BitConverter.GetBytes((long)Node1Addr).CopyTo(node2, 0x00); // cycle back to Node1
    var cyc = LiveVfx.Capture(vfxMod, ReadVfxMem, outSamples, visitedSet, stackBuf, pathCache);
    Require(cyc is { Status: "tree-cycle", Count: 0 } && outSamples.Count == 0, "RB-tree cycle rejected");

    Console.WriteLine("LiveVfx PE gate, synthetic VfxData/ApricotPool traversal, torn-read, and cycle checks passed");
}

// --- LiveWrinkles PE gate & local-pose weight math checks ---
{
    var badWrinkles = LiveWrinkles.Verify(new string('0', 64), 0, (_, _) => throw new Exception("unexpected read"));
    Require(badWrinkles.Status == "unsupported-client", "unknown image never touches wrinkle code");

    var w = default(FacialWrinkleWeights);
    w.SetSideFromLocal(new System.Numerics.Vector3(1.25f, 1.5f, 0.75f), new System.Numerics.Vector3(2.0f, 1.125f, 5.5f), side: 0);
    w.SetSideFromLocal(new System.Numerics.Vector3(float.NaN, -3.5f, 1.0f), new System.Numerics.Vector3(1.0f, float.PositiveInfinity, 1.5f), side: 1);
    Require(MathF.Abs(w.R0 - 0.25f) < 1e-6f && MathF.Abs(w.R1 - 0.5f) < 1e-6f && MathF.Abs(w.R2 - (-0.25f)) < 1e-6f &&
        MathF.Abs(w.R3 - 1.0f) < 1e-6f && MathF.Abs(w.R4 - 0.125f) < 1e-6f && MathF.Abs(w.R5 - 4.0f) < 1e-6f,
        "right wrinkle channels T/S - 1 and clamp");
    Require(w.L0 == 0f && w.L1 == -2.0f && w.L2 == 0f && w.L3 == 0f && w.L4 == 0f && MathF.Abs(w.L5 - 0.5f) < 1e-6f,
        "left wrinkle NaN/Inf sanitization and lower clamp");

    // Verify Havok ModelPose -> LocalPose inverse composition matches forward transform
    var pPos = new System.Numerics.Vector3(0.1f, 1.65f, -0.05f);
    var pRot = System.Numerics.Quaternion.CreateFromAxisAngle(System.Numerics.Vector3.UnitY, MathF.PI * 0.5f);
    var pScale = new System.Numerics.Vector3(1.0f, 1.0f, 1.0f);
    var expectedLocalT = new System.Numerics.Vector3(1.4f, 1.2f, 1.6f);
    var expectedLocalS = new System.Numerics.Vector3(1.3f, 1.8f, 1.1f);
    var childModelPos = pPos + System.Numerics.Vector3.Transform(expectedLocalT, pRot);
    var childModelScale = pScale * expectedLocalS;
    Require(FacialWrinkleWeights.TryComputeLocalFromModel(pPos, pRot, pScale, childModelPos, childModelScale, out var recT, out var recS),
        "ModelPose fallback inverse compose");
    Require(System.Numerics.Vector3.Distance(recT, expectedLocalT) < 1e-5f &&
        System.Numerics.Vector3.Distance(recS, expectedLocalS) < 1e-5f,
        "ModelPose fallback recovers exact local T/S");
    Console.WriteLine("LiveWrinkles PE gate and local-pose math checks passed");
}
