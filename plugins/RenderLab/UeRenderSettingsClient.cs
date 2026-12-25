using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RenderLab;

internal sealed class UeRenderSettingsClient : IDisposable
{
    internal const int MinFps = 1;
    internal const int MaxFps = 240;
    internal const int DefaultScreenPercentage = 75;
    internal const int MinScreenPercentage = 50;
    internal const int MaxScreenPercentage = 125;
    internal const bool DefaultLowLatency = false;

    internal sealed record Reading(float Value, string Reason, bool Changed);
    internal sealed record Snapshot(IReadOnlyDictionary<string, Reading> Values, string Result, string? Offline)
    {
        public int GetScreenPercentageOrDefault() =>
            Values.TryGetValue("screenPercentage", out var r) && r.Reason == "ok" &&
            r.Value is >= MinScreenPercentage and <= MaxScreenPercentage
                ? (int)MathF.Round(r.Value)
                : DefaultScreenPercentage;

        public bool GetLowLatencyOrDefault() =>
            Values.TryGetValue("lowLatency", out var r) && r.Reason == "ok"
                ? r.Value >= 0.5f
                : DefaultLowLatency;
    }

    private readonly CancellationTokenSource stop = new();
    private readonly object gate = new();
    private readonly Task worker;
    private Snapshot snapshot = new(new Dictionary<string, Reading>(), "", "正在连接");
    private string? pending;
    private int disposed;

    internal UeRenderSettingsClient(int port = 47164)
    {
        worker = Task.Run(() => Run(port, stop.Token));
    }

    internal Snapshot Read(out bool busy)
    {
        lock (gate)
        {
            busy = pending != null;
            return snapshot;
        }
    }

    internal static bool IsValidRequest(string request)
    {
        if (string.IsNullOrWhiteSpace(request) || request.Length > 59) return false;
        var parts = request.Split(' ');
        if (parts is ["get"]) return true;
        if (parts is ["reset", { Length: > 0 }]) return true;
        if (parts is not ["set", { Length: > 0 } id, { Length: > 0 } raw]) return false;
        if (!int.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var step)) return false;
        if (step.ToString(CultureInfo.InvariantCulture) != raw) return false;
        return id switch
        {
            "fps" => step == 0 || step is >= MinFps and <= MaxFps,
            "screenPercentage" => step is >= MinScreenPercentage and <= MaxScreenPercentage,
            "lowLatency" => step is 0 or 1,
            "scale" => step is >= 50 and <= 125,
            "distance" => step is >= 5 and <= 30,
            "shadow" or "bloom" => step is >= 0 and <= 5,
            "aa" => step is 0 or 1 or 2 or 4,
            "sharp" => step is >= 0 and <= 20,
            "ev" => step is >= -40 and <= 40,
            "indoorDiffuse" or "indoorSpecular" or "colorGrading" => step is >= 0 and <= 100,
            "localShadows" => step is >= 0 and <= 16,
            "grass" or "vfx" => step is 0 or 1,
            "renderPreset" => step is 0 or 1 or 2,
            "white" => step is >= 0 and <= 9999,
            _ => true,
        };
    }

    internal bool Submit(Snapshot current, string request)
    {
        if (!IsValidRequest(request)) return false;
        lock (gate)
        {
            if (pending != null || current.Offline != null || snapshot != current) return false;
            pending = request;
            return true;
        }
    }

    private async Task Run(int port, CancellationToken token)
    {
        var buffer = new byte[2048];
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                using (var connect = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    connect.CancelAfter(1500);
                    await client.ConnectAsync(IPAddress.Loopback, port, connect.Token);
                }
                using var stream = client.GetStream();
                while (!token.IsCancellationRequested)
                {
                    string? command;
                    lock (gate) command = pending;
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(1800);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"RL1 {command ?? "get"}\n"), deadline.Token);
                    var count = 0;
                    while (true)
                    {
                        if (count == buffer.Length) throw new InvalidDataException("响应过长");
                        var bytes = await stream.ReadAsync(buffer.AsMemory(count), deadline.Token);
                        if (bytes == 0) throw new EndOfStreamException("UE 已断开");
                        count += bytes;
                        if (buffer[count - 1] == '\n') break;
                    }
                    var data = Parse(Encoding.ASCII.GetString(buffer, 0, count - 1));
                    lock (gate)
                    {
                        if (command != null) pending = null;
                        snapshot = command == null && data.Result == "ok"
                            ? data with { Result = snapshot.Result } : data;
                    }
                    await Task.Delay(350, token);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or SocketException or OperationCanceledException)
            {
                if (token.IsCancellationRequested) return;
                lock (gate)
                {
                    var reason = ex is OperationCanceledException ? "响应超时" : ex.Message;
                    snapshot = new(new Dictionary<string, Reading>(), pending != null || snapshot.Result == "unknown" ? "unknown" : "", reason);
                    pending = null; // A lost reply must never cause a write on the next connection.
                }
                await Task.Delay(1000, token);
            }
        }
    }

    private static Snapshot Parse(string response)
    {
        var fields = response.Split(' ');
        if (fields.Length < 3 || fields[0] != "RL1" ||
            (fields[1] is not ("ok" or "invalid") && fields[1].Split(':') is not [{ Length: > 0 }, { Length: > 0 }]))
            throw new InvalidDataException("协议不匹配");
        var values = new Dictionary<string, Reading>();
        for (var i = 2; i < fields.Length; ++i)
        {
            var row = fields[i].Split(',');
            if (row.Length != 4 || row[0].Length == 0 || row[3] is not ("0" or "1") ||
                !float.TryParse(row[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
                !float.IsFinite(number) || row[2].Length == 0 ||
                (row[0] == "fps" && row[2] == "ok" && (number < 0 || number > MaxFps)) ||
                (row[0] == "screenPercentage" &&
                    (!int.TryParse(row[1], NumberStyles.None, CultureInfo.InvariantCulture, out var screenPct) ||
                        (row[2] == "ok"
                            ? screenPct is < MinScreenPercentage or > MaxScreenPercentage
                            : screenPct != 0 && screenPct is < MinScreenPercentage or > MaxScreenPercentage))) ||
                (row[0] == "lowLatency" && row[1] is not ("0" or "1")) ||
                (row[0] is "indoorDiffuse" or "indoorSpecular" or "colorGrading" &&
                    (!byte.TryParse(row[1], NumberStyles.None, CultureInfo.InvariantCulture, out var percent) || percent > 100)) ||
                (row[0] == "localShadows" &&
                    (!byte.TryParse(row[1], NumberStyles.None, CultureInfo.InvariantCulture, out var shadowBudget) || shadowBudget > 16)) ||
                (row[0] is "grass" or "vfx" && row[1] is not ("0" or "1")) ||
                (row[0] == "renderPreset" && row[1] is not ("0" or "1" or "2")) ||
                (row[0] == "white" && (number is < 0 or > 9999 || number != MathF.Truncate(number))) ||
                !values.TryAdd(row[0], new(number, row[2], row[3] == "1")))
                throw new InvalidDataException("UE 回读格式错误");
        }
        return new(values, fields[1], null);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stop.Cancel();
        _ = worker.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
    }
}
