using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace RenderLab;

// Only the worker touches the socket. Its lifetime is the host's ownership lease.
internal sealed class LocalRuntime(string keyPath, int port = 47165) : IDisposable
{
    private Task? worker;
    private readonly CancellationTokenSource unload = new();
    private volatile bool stopping;
    private volatile string status = "未启动";
    public string Status => stopping ? "正在停止本机进程…" : status;
    public bool Stopping => stopping;
    public bool Busy => worker != null;
    public const int DefaultFps = 120;
    public int Fps { get; set; } = DefaultFps;

    public bool Start()
    {
        if (Busy || Fps is < 1 or > 240) return false;
        status = "连接本机启动服务…";
        var fps = (byte)Fps;
        worker = Task.Run(() => Run(fps, unload.Token));
        return true;
    }

    public void Stop()
    {
        if (Busy) stopping = true;
    }

    // Consumed on the framework thread, even when the window is closed.
    public bool TakeExit()
    {
        if (worker?.IsCompleted != true) return false;
        worker = null;
        stopping = false;
        return true;
    }

    private async Task Run(byte fps, CancellationToken cancel)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(6000);
            var token = timeout.Token;
            var key = await File.ReadAllBytesAsync(keyPath, token);
            if (key.Length != 32) throw new InvalidDataException("本机密钥无效");
            using var tcp = new TcpClient(AddressFamily.InterNetwork);
            await tcp.ConnectAsync(IPAddress.Loopback, port, token);
            using var stream = tcp.GetStream();
            var challenge = new byte[33];
            await stream.ReadExactlyAsync(challenge.AsMemory(0, 32), token);
            if (stopping) { status = "已取消"; return; }
            challenge[32] = fps;
            await stream.WriteAsync(new byte[] { fps }, token);
            await stream.WriteAsync(HMACSHA256.HashData(key, challenge), token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var sentStop = false;
            while (true)
            {
                if (stopping && !sentStop)
                {
                    await stream.WriteAsync(new byte[] { 0 }, token);
                    sentStop = true;
                }
                timeout.CancelAfter(sentStop ? 15000 : 6000);
                var line = await reader.ReadLineAsync(token) ?? throw new IOException("服务断开或已有实例");
                status = line;
                if (line == "已停止" || line.StartsWith("错误：", StringComparison.Ordinal)) return;
            }
        }
        catch (Exception ex)
        {
            status = $"启动服务异常：{ex.Message}。检查本机部署、端口和日志后重试";
        }
    }

    public void Dispose()
    {
        unload.Cancel();
        worker?.GetAwaiter().GetResult();
        unload.Dispose();
    }
}
