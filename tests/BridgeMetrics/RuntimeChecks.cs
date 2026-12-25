using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using RenderLab;

internal static class RuntimeChecks
{
    public static async Task Run()
    {
        static void Check(bool value)
        {
            if (!value) throw new InvalidDataException("Runtime control failed");
        }

        foreach (var skip in new[] { false, true })
        foreach (var (command, source) in new[] { ("empty", RenderMode.Off), ("pattern", RenderMode.BuiltInTestPattern),
                     ("wgpu", RenderMode.ExternalSharedMemory), ("gpu", RenderMode.Gpu) })
        {
            var request = new RenderRequest(Skip: skip).Apply(command)!;
            Check(request == new RenderRequest(source, skip));
            Check(request.Resolve(true, true) == source);
            Check(request.Resolve(false, true) == RenderMode.Off);
            Check(request.Resolve(true, false) == (source == RenderMode.BuiltInTestPattern ? source : RenderMode.Off));
            Check(request.Resolve(true, true) == source);
            Check(request.Apply(skip ? "skip off" : "skip on") == request with { Skip = !skip });
            Check(request.Apply("off") == new RenderRequest());
            var test = request.Apply("gpu-test")!;
            Check(test.Skip == skip && test.ReceiveOnly && test.Resolve(true, true) == RenderMode.Off);
            Check(test.Apply(command) == request);
            Check(test.Apply("on") == request.Apply("wgpu"));
            Console.WriteLine($"skip={skip} source={source} ready / invalid / lost / resume / restore OK");
        }

        var history = new RenderLab.Windows.MetricHistory("test");
        for (int i=0; i<=600; ++i) history.Add(i*250000, i*10, 1, true);
        Check(history.Count == 121 && history.Current == 40 && history.Peak == 40);
        history.Add(150250000, 6010, 2, true);
        Check(double.IsNaN(history.Current));
        for (int i=1; i<=4; ++i) history.Add(150250000+i*250000, 6010, 2, true);
        Check(history.Current == 0);
        history.Add(151500000, 6010, 2, false);
        Check(double.IsNaN(history.Current));
        history.Add(151750000, 6011, 2, true);
        Check(double.IsNaN(history.Current));
        history.Add(152000000, 0, 2, true);
        Check(double.IsNaN(history.Current));
        history.Add(190000000, 5000, 2, true);
        Check(double.IsNaN(history.Current) && history.Count == 1);

        var age = new RenderLab.Windows.MetricHistory("ages");
        age.Gauge(250000, 500, 1, true);
        Check(age.Current == 500);
        age.Gauge(500000, 700, 2, true);
        Check(double.IsNaN(age.Current));
        age.Gauge(750000, 0, 2, true);
        Check(age.Current == 0);
        age.Gauge(1000000, 0, 2, false);
        Check(double.IsNaN(age.Current));

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var keyPath = Path.GetTempFileName();
        try
        {
            var key = RandomNumberGenerator.GetBytes(32);
            File.WriteAllBytes(keyPath, key);
            var runtime = new LocalRuntime(keyPath, ((IPEndPoint)server.LocalEndpoint).Port);
            Check(runtime.Fps == LocalRuntime.DefaultFps && runtime.Fps == 120);
            runtime.Fps = 241;
            Check(!runtime.Start());
            runtime.Fps = 0;
            Check(!runtime.Start());
            runtime.Fps = 60;
            Check(runtime.Fps == 60);
            runtime.Fps = 144;

            async Task<TcpClient> Launch()
            {
                Check(runtime.Start() && !runtime.Start());
                var client = await server.AcceptTcpClientAsync(token);
                var stream = client.GetStream();
                var nonce = RandomNumberGenerator.GetBytes(32);
                await stream.WriteAsync(nonce, token);
                var packet = new byte[33];
                await stream.ReadExactlyAsync(packet, token);
                Check(packet[0] == 144 && HMACSHA256.HashData(key, nonce.Append((byte)144).ToArray()).SequenceEqual(packet[1..]));
                return client;
            }

            async Task Finish()
            {
                while (!runtime.TakeExit()) await Task.Delay(10, token);
                Check(!runtime.Busy);
            }

            using (await Launch()) { } // abrupt host exit
            await Finish();
            Check(runtime.Status.Contains("异常"));
            using (var client = await Launch())
            {
                runtime.Stop();
                var stream = client.GetStream();
                await stream.WriteAsync("GPU ready\n"u8.ToArray(), token);
                var stop = new byte[1];
                await stream.ReadExactlyAsync(stop, token);
                Check(stop[0] == 0);
                await stream.WriteAsync("已停止\n"u8.ToArray(), token);
                await Finish();
                Check(runtime.Status == "已停止");
            }
            using (var client = await Launch())
            {
                runtime.Dispose();
                Check(await client.GetStream().ReadAsync(new byte[1], token) == 0);
            }
        }
        finally { File.Delete(keyPath); }
        Console.WriteLine("Runtime lifecycle and mode checks passed");
    }
}
