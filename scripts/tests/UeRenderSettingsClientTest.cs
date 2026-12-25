using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using RenderLab;

if (args.Length > 0)
{
    if (args is not ["--isolated-port", var portText, "get" or "verify-indoor"] ||
        !int.TryParse(portText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port) ||
        port is < 1024 or > 65535 or (>= 47162 and <= 47165))
        throw new ArgumentException("Expected --isolated-port PORT get|verify-indoor (exclude 47162–47165)");

    using var remote = new UeRenderSettingsClient(port);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
    async Task<UeRenderSettingsClient.Snapshot> Receive(string command)
    {
        while (true)
        {
            var state = remote.Read(out var pending);
            if (state.Offline != null && state.Offline != "正在连接") throw new IOException(state.Offline);
            if (!pending && state.Offline == null)
            {
                Console.WriteLine($"{command} {System.Text.Json.JsonSerializer.Serialize(state)}");
                if ((state.Result != "ok" && !(command == "get" && state.Result == "")) || state.Values.Count is < 16 or > 18)
                    throw new InvalidDataException($"Expected successful 16-to-18-setting response, got {state.Values.Count}");
                return state;
            }
            await Task.Delay(10, timeout.Token);
        }
    }

    async Task<UeRenderSettingsClient.Snapshot> Send(string command)
    {
        var current = remote.Read(out var pending);
        if (pending || !remote.Submit(current, command)) throw new IOException("Stale or pending request");
        return await Receive(command);
    }

    var initial = await Receive("get");
    if (args[2] == "get") return;
    foreach (var (key, original, target) in new[] {
        ("indoorDiffuse", 50, 0), ("indoorDiffuse", 50, 37), ("indoorDiffuse", 50, 100),
        ("indoorSpecular", 50, 0), ("indoorSpecular", 50, 63), ("indoorSpecular", 50, 100),
        ("white", 0, 1988) })
    {
        Check(initial.Values[key] == new UeRenderSettingsClient.Reading(original, "ok", false));
        try
        {
            var set = await Send($"set {key} {target}");
            foreach (var (id, value) in initial.Values)
                Check(set.Values[id] == (id == key ? new UeRenderSettingsClient.Reading(target, "ok", true) : value));
        }
        finally
        {
            var restored = await Send($"reset {key}");
            foreach (var (id, value) in initial.Values) Check(restored.Values[id] == value);
        }
    }
    Console.WriteLine("PASS indoor overrides restored; other settings unchanged");
    return;
}

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
var token = deadline.Token;
using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
using var client = new UeRenderSettingsClient(((IPEndPoint)listener.LocalEndpoint).Port);

async Task<UeRenderSettingsClient.Snapshot> Wait(Func<UeRenderSettingsClient.Snapshot, bool> matches)
{
    while (true)
    {
        var snapshot = client.Read(out var busy);
        if (!busy && matches(snapshot)) return snapshot;
        await Task.Delay(10, token);
    }
}

static void Check(bool ok)
{
    if (!ok) throw new InvalidOperationException("Unexpected settings state or request");
}

using (var peer = await listener.AcceptTcpClientAsync(token))
{
    using var stream = peer.GetStream();
    using var reader = new StreamReader(stream);
    Check(await reader.ReadLineAsync(token) == "RL1 get");
    await stream.WriteAsync("RL1 ok fps,0,ok,0 ev,-"u8.ToArray(), token);
    await Task.Delay(25, token);
    await stream.WriteAsync("1.2,post,0\n"u8.ToArray(), token);
    var first = await Wait(s => s.Offline == null);
    Check(first.Values["ev"] == new UeRenderSettingsClient.Reading(-1.2f, "post", false));
    Check(client.Submit(first, "set fps 60"));
    Check(!client.Submit(first, "reset all"));
    Check(await reader.ReadLineAsync(token) == "RL1 set fps 60");
    await stream.WriteAsync("RL1 fps:rejected fps,30,ok,1\n"u8.ToArray(), token);
    var reply = await Wait(s => s.Result == "fps:rejected");
    Check(reply.Values["fps"].Value == 30 && reply.Values["fps"].Changed);
    Check(!reply.Values.ContainsKey("indoorDiffuse"));
    Check(await reader.ReadLineAsync(token) == "RL1 get");
    async Task Full(string indoor)
    {
        const string firstEight = "RL1 ok fps,30,ok,1 scale,0,ok,0 distance,1,ok,0 shadow,5,ok,0 " +
            "aa,4,ok,0 sharp,-1,ok,0 bloom,5,ok,0 ev,0,ok,0 ";
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(firstEight + indoor + "\n"), token);
    }
    await Full("indoorDiffuse,50,ok,0 indoorSpecular,50,ok,0 localShadows,8,ok,0 colorGrading,35,ok,0 grass,1,ok,0 vfx,1,ok,0 renderPreset,0,ok,0 white,0,ok,0");
    var legacy16 = await Wait(s => s.Values.ContainsKey("white"));
    Check(legacy16.Values.Count == 16 &&
        legacy16.GetScreenPercentageOrDefault() == 75 &&
        legacy16.GetLowLatencyOrDefault() == false);
    // Client-side patch validation rejects illegal values before sending anything on the wire.
    Check(!client.Submit(legacy16, "set fps 241") && !client.Submit(legacy16, "set fps -1") &&
        !client.Submit(legacy16, "set screenPercentage 49") && !client.Submit(legacy16, "set screenPercentage 126") &&
        !client.Submit(legacy16, "set lowLatency 2") && !client.Submit(legacy16, "set lowLatency -1"));

    // Now test full 18-setting server including fps 1..240, screenPercentage 50..125, lowLatency 0/1.
    Check(client.Submit(legacy16, "set fps 240"));
    Check(await reader.ReadLineAsync(token) == "RL1 set fps 240");
    async Task Full18(string tail, int fps = 240, int sp = 75, int spChanged = 0, int ll = 0, int llChanged = 0)
    {
        var head = $"RL1 ok fps,{fps},ok,1 screenPercentage,{sp},ok,{spChanged} lowLatency,{ll},ok,{llChanged} " +
            "scale,0,ok,0 distance,1,ok,0 shadow,5,ok,0 aa,4,ok,0 sharp,-1,ok,0 bloom,5,ok,0 ev,0,ok,0 ";
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(head + tail + "\n"), token);
    }
    await Full18("indoorDiffuse,50,ok,0 indoorSpecular,50,ok,0 localShadows,8,ok,0 colorGrading,35,ok,0 grass,1,ok,0 vfx,1,ok,0 renderPreset,0,ok,0 white,0,ok,0");
    var initial = await Wait(s => s.Values.Count == 18 && s.Values["fps"].Value == 240);
    Check(initial.Values.Count == 18 && initial.Values["fps"].Changed && initial.Values["sharp"].Value == -1 &&
        initial.GetScreenPercentageOrDefault() == 75 && initial.GetLowLatencyOrDefault() == false &&
        initial.Values["localShadows"].Value == 8 && initial.Values["colorGrading"].Value == 35 &&
        initial.Values["grass"].Value == 1 && initial.Values["vfx"].Value == 1 && initial.Values["renderPreset"].Value == 0);
    Check(client.Submit(initial, "set fps 1"));
    Check(await reader.ReadLineAsync(token) == "RL1 set fps 1");
    await Full18("indoorDiffuse,50,ok,0 indoorSpecular,50,ok,0 localShadows,8,ok,0 colorGrading,35,ok,0 grass,1,ok,0 vfx,1,ok,0 renderPreset,0,ok,0 white,0,ok,0", fps: 1);
    var fpsOne = await Wait(s => s.Values["fps"].Value == 1);
    Check(client.Submit(fpsOne, "set screenPercentage 100"));
    Check(await reader.ReadLineAsync(token) == "RL1 set screenPercentage 100");
    await Full18("indoorDiffuse,50,ok,0 indoorSpecular,50,ok,0 localShadows,8,ok,0 colorGrading,35,ok,0 grass,1,ok,0 vfx,1,ok,0 renderPreset,0,ok,0 white,0,ok,0", fps: 144, sp: 100, spChanged: 1);
    var spSet = await Wait(s => s.Values["screenPercentage"].Value == 100 && s.Values["screenPercentage"].Changed);
    Check(spSet.GetScreenPercentageOrDefault() == 100 && client.Submit(spSet, "set lowLatency 1"));
    Check(await reader.ReadLineAsync(token) == "RL1 set lowLatency 1");
    await Full18("indoorDiffuse,50,ok,0 indoorSpecular,50,ok,0 localShadows,8,ok,0 colorGrading,35,ok,0 grass,1,ok,0 vfx,1,ok,0 renderPreset,0,ok,0 white,0,ok,0", fps: 144, sp: 100, spChanged: 1, ll: 1, llChanged: 1);
    var llSet = await Wait(s => s.Values["lowLatency"].Value == 1 && s.Values["lowLatency"].Changed);
    Check(llSet.GetLowLatencyOrDefault() == true && client.Submit(llSet, "set renderPreset 2"));
    Check(await reader.ReadLineAsync(token) == "RL1 set renderPreset 2");
    await Full18("indoorDiffuse,50,ok,0 indoorSpecular,50,ok,0 localShadows,12,ok,0 colorGrading,35,ok,0 grass,1,ok,0 vfx,1,ok,0 renderPreset,2,ok,1 white,0,ok,0", fps: 144, sp: 100, spChanged: 1, ll: 1, llChanged: 1);
    var lumen = await Wait(s => s.Values["renderPreset"].Value == 2 && s.Values["renderPreset"].Changed);
    Check(lumen.Values["localShadows"].Value == 12 && client.Submit(lumen, "set colorGrading 75"));
    Check(await reader.ReadLineAsync(token) == "RL1 set colorGrading 75");
    await Full("indoorDiffuse,50,ok,0 indoorSpecular,50,ok,0 localShadows,12,ok,0 colorGrading,75,ok,1 grass,1,ok,0 vfx,1,ok,0 renderPreset,2,ok,1 white,0,ok,0");
    var graded = await Wait(s => s.Values["colorGrading"].Value == 75 && s.Values["colorGrading"].Changed);
    Check(client.Submit(graded, "set grass 0"));
    Check(await reader.ReadLineAsync(token) == "RL1 set grass 0");
    await Full("indoorDiffuse,50,ok,0 indoorSpecular,50,ok,0 localShadows,12,ok,0 colorGrading,75,ok,1 grass,0,ok,1 vfx,1,ok,0 renderPreset,2,ok,1 white,0,ok,0");
    var noGrass = await Wait(s => s.Values["grass"].Value == 0 && s.Values["grass"].Changed);
    Check(client.Submit(noGrass, "set vfx 0"));
    Check(await reader.ReadLineAsync(token) == "RL1 set vfx 0");
    await Full("indoorDiffuse,50,ok,0 indoorSpecular,50,ok,0 localShadows,12,ok,0 colorGrading,75,ok,1 grass,0,ok,1 vfx,0,ok,1 renderPreset,2,ok,1 white,0,ok,0");
    var noVfx = await Wait(s => s.Values["vfx"].Value == 0 && s.Values["vfx"].Changed);
    Check(client.Submit(noVfx, "set indoorDiffuse 37"));
    Check(await reader.ReadLineAsync(token) == "RL1 set indoorDiffuse 37");
    await Full("indoorDiffuse,37,ok,1 indoorSpecular,50,ok,0 localShadows,12,ok,0 colorGrading,75,ok,1 grass,0,ok,1 vfx,0,ok,1 renderPreset,2,ok,1 white,0,ok,0");
    var diffuse = await Wait(s => s.Values["indoorDiffuse"].Changed);
    Check(diffuse.Values["indoorDiffuse"].Value == 37 && diffuse.Values["indoorSpecular"].Value == 50 && client.Submit(diffuse, "set white 1988"));
    Check(await reader.ReadLineAsync(token) == "RL1 set white 1988");
    await Full("indoorDiffuse,37,ok,1 indoorSpecular,50,ok,0 localShadows,12,ok,0 colorGrading,75,ok,1 grass,0,ok,1 vfx,0,ok,1 renderPreset,2,ok,1 white,1988,ok,1");
    var fixedWhite = await Wait(s => s.Values["white"].Value == 1988);
    Check(client.Submit(fixedWhite, "reset white"));
    Check(await reader.ReadLineAsync(token) == "RL1 reset white");
    await Full("indoorDiffuse,37,ok,1 indoorSpecular,50,ok,0 localShadows,12,ok,0 colorGrading,75,ok,1 grass,0,ok,1 vfx,0,ok,1 renderPreset,2,ok,1 white,0,ok,0");
    var restored = await Wait(s => !s.Values["white"].Changed);
    Check(client.Submit(restored, "set indoorSpecular 100"));
    Check(await reader.ReadLineAsync(token) == "RL1 set indoorSpecular 100");
    await Full("indoorDiffuse,37,ok,1 indoorSpecular,100,ok,1 localShadows,12,ok,0 colorGrading,75,ok,1 grass,0,ok,1 vfx,0,ok,1 renderPreset,2,ok,1 white,0,ok,0");
    var both = await Wait(s => s.Values["indoorSpecular"].Changed);
    Check(client.Submit(both, "reset indoorDiffuse"));
    Check(await reader.ReadLineAsync(token) == "RL1 reset indoorDiffuse");
    await Full("indoorDiffuse,50,ok,0 indoorSpecular,100,ok,1 localShadows,12,ok,0 colorGrading,75,ok,1 grass,0,ok,1 vfx,0,ok,1 renderPreset,2,ok,1 white,0,ok,0");
    var one = await Wait(s => !s.Values["indoorDiffuse"].Changed);
    Check(one.Values["indoorDiffuse"].Value == 50 && one.Values["indoorSpecular"].Value == 100 && client.Submit(one, "reset all"));
    Check(await reader.ReadLineAsync(token) == "RL1 reset all");
    // Drop the reply after receiving the write.
}
await Wait(s => s.Offline != null && s.Values.Count == 0);
using (var peer = await listener.AcceptTcpClientAsync(token))
{
    using var stream = peer.GetStream();
    using var reader = new StreamReader(stream);
    Check(await reader.ReadLineAsync(token) == "RL1 get");
    await stream.WriteAsync("RL1 ok fps,0,ok,0\n"u8.ToArray(), token);
    var fresh = await Wait(s => s.Offline == null);
    Check(fresh.Result == "unknown" && !fresh.Values["fps"].Changed);
    Check(await reader.ReadLineAsync(token) == "RL1 get");
    await stream.WriteAsync("RL1 ok fps,NaN,ok,0\n"u8.ToArray(), token);
    await Wait(s => s.Offline == "UE 回读格式错误");
}
Console.WriteLine("PASS fragmented read, rejection, disconnect, reconnect, no replay, invalid float");

foreach (var invalid in new[] {
    "fps,-1", "fps,241",
    "screenPercentage,49", "screenPercentage,126", "screenPercentage,75.5",
    "lowLatency,2", "lowLatency,-1",
    "indoorDiffuse,101", "indoorSpecular,-1", "indoorSpecular,0.5",
    "localShadows,17", "localShadows,-1", "colorGrading,101", "colorGrading,0.5",
    "grass,2", "vfx,-1", "renderPreset,3", "renderPreset,1.5",
    "white,10000", "white,0.1988" })
{
    using var peer = await listener.AcceptTcpClientAsync(token);
    using var stream = peer.GetStream();
    using var reader = new StreamReader(stream);
    Check(await reader.ReadLineAsync(token) == "RL1 get");
    await stream.WriteAsync("RL1 ok indoorDiffuse,50,ok,0\n"u8.ToArray(), token);
    await Wait(s => s.Offline == null);
    Check(await reader.ReadLineAsync(token) == "RL1 get");
    await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"RL1 ok {invalid},ok,0\n"), token);
    await Wait(s => s.Offline == "UE 回读格式错误" && s.Values.Count == 0);
}
Console.WriteLine("PASS 18 settings (incl. fps 1..240, screenPercentage 50..125, lowLatency), legacy 16 fallback, and invalid readback");
