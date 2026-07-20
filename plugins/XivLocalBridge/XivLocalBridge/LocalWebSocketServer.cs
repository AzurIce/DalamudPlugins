using Dalamud.Plugin.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace XivLocalBridge;

public sealed class LocalWebSocketServer : IDisposable
{
    private readonly Configuration configuration;
    private readonly IPluginLog log;
    private readonly EventHub events;
    private readonly RequestRouter requests;
    private readonly ConcurrentDictionary<Guid, ClientSession> clients = new();
    private CancellationTokenSource? cancellation;
    private TcpListener? listener;
    private Task? acceptTask;

    public LocalWebSocketServer(Configuration configuration, IPluginLog log, EventHub events, RequestRouter requests)
    {
        this.configuration = configuration;
        this.log = log;
        this.events = events;
        this.requests = requests;
        events.EventPublished += Broadcast;
        EnsureToken();
    }

    public bool IsRunning => listener != null;
    public int ClientCount => clients.Count;
    public string ListenAddress => NormalizeListenAddress(configuration.ListenAddress);
    public string Url => $"ws://{FormatHostForUrl(ListenAddress)}:{configuration.Port}/v1/events?token={configuration.Token}";

    public void EnsureDesiredState()
    {
        if (configuration.Enabled) Start(); else Stop();
    }

    public void Start()
    {
        if (listener != null) return;
        try
        {
            configuration.Port = Math.Clamp(configuration.Port, 1024, 65535);
            var address = ParseListenAddress(configuration.ListenAddress);
            configuration.ListenAddress = address.ToString();
            listener = new TcpListener(address, configuration.Port);
            listener.Start();
            cancellation = new CancellationTokenSource();
            acceptTask = Task.Run(() => AcceptLoopAsync(listener, cancellation.Token));
            log.Information($"[XivLocalBridge] Listening on {Url}");
        }
        catch (Exception ex)
        {
            listener?.Stop();
            listener = null;
            log.Error($"[XivLocalBridge] Failed to start WebSocket server: {ex}");
        }
    }

    public void Stop()
    {
        cancellation?.Cancel();
        listener?.Stop();
        cancellation?.Dispose();
        cancellation = null;
        listener = null;
        foreach (var session in clients.Values) session.Dispose();
        clients.Clear();
    }

    public void RegenerateToken()
    {
        configuration.Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        configuration.Save();
        foreach (var session in clients.Values) session.Dispose();
        clients.Clear();
    }

    public void Restart()
    {
        Stop();
        EnsureDesiredState();
    }

    public static bool TryNormalizeListenAddress(string? address, out string normalized)
    {
        if (string.Equals(address?.Trim(), "localhost", StringComparison.OrdinalIgnoreCase))
        {
            normalized = IPAddress.Loopback.ToString();
            return true;
        }

        if (IPAddress.TryParse(address?.Trim(), out var parsed))
        {
            normalized = parsed.ToString();
            return true;
        }

        normalized = IPAddress.Loopback.ToString();
        return false;
    }

    private static IPAddress ParseListenAddress(string? address)
    {
        return TryNormalizeListenAddress(address, out var normalized)
            ? IPAddress.Parse(normalized)
            : IPAddress.Loopback;
    }

    private static string NormalizeListenAddress(string? address) => ParseListenAddress(address).ToString();

    private static string FormatHostForUrl(string host) => host.Contains(':') ? $"[{host}]" : host;

    private void EnsureToken()
    {
        if (!string.IsNullOrWhiteSpace(configuration.Token)) return;
        configuration.Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        configuration.Save();
    }

    private async Task AcceptLoopAsync(TcpListener activeListener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var client = await activeListener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, token), token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                log.Warning($"[XivLocalBridge] Accept failed: {ex.Message}");
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var request = await ReadHandshakeAsync(stream, token).ConfigureAwait(false);
                if (request == null || request.Path != "/v1/events" ||
                    !request.Query.TryGetValue("token", out var tokenValue) ||
                    !CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(tokenValue), Encoding.UTF8.GetBytes(configuration.Token)) ||
                    !request.Headers.TryGetValue("Sec-WebSocket-Key", out var key))
                {
                    await WriteResponseAsync(stream, "401 Unauthorized", token).ConfigureAwait(false);
                    return;
                }

                var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(
                    key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                var response = "HTTP/1.1 101 Switching Protocols\r\n" +
                               "Upgrade: websocket\r\nConnection: Upgrade\r\n" +
                               $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token).ConfigureAwait(false);

                using var socket = WebSocket.CreateFromStream(stream, true, null, TimeSpan.FromSeconds(30));
                using var session = new ClientSession(socket);
                var id = Guid.NewGuid();
                clients[id] = session;
                events.Publish("bridge.client.connected", new { clientCount = clients.Count });
                await ReceiveUntilClosedAsync(session, token).ConfigureAwait(false);
                clients.TryRemove(id, out _);
            }
            catch (Exception ex) when (ex is IOException or WebSocketException or OperationCanceledException)
            {
                log.Debug($"[XivLocalBridge] Client disconnected: {ex.Message}");
            }
        }
    }

    private async Task ReceiveUntilClosedAsync(ClientSession session, CancellationToken token)
    {
        const int maxMessageBytes = 64 * 1024;
        var buffer = new byte[4096];
        while (session.Socket.State == WebSocketState.Open && !token.IsCancellationRequested)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await session.Socket.ReceiveAsync(buffer, token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await session.Socket.CloseOutputAsync(
                        result.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                        result.CloseStatusDescription,
                        token).ConfigureAwait(false);
                    return;
                }
                if (result.MessageType != WebSocketMessageType.Text)
                {
                    await session.Socket.CloseAsync(WebSocketCloseStatus.InvalidMessageType, "Text messages only", token).ConfigureAwait(false);
                    return;
                }
                message.Write(buffer, 0, result.Count);
                if (message.Length > maxMessageBytes)
                {
                    await session.Socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message exceeds 64 KiB", token).ConfigureAwait(false);
                    return;
                }
            } while (!result.EndOfMessage);

            var response = await requests.HandleAsync(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length)).ConfigureAwait(false);
            await SendTextAsync(session, Encoding.UTF8.GetBytes(response), token).ConfigureAwait(false);
        }
    }

    private void Broadcast(string message)
    {
        var bytes = Encoding.UTF8.GetBytes(message);
        foreach (var pair in clients)
            _ = SendAsync(pair.Key, pair.Value, bytes);
    }

    private async Task SendAsync(Guid id, ClientSession session, byte[] bytes)
    {
        try
        {
            await SendTextAsync(session, bytes, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            clients.TryRemove(id, out _);
            session.Dispose();
        }
    }

    private static async Task SendTextAsync(ClientSession session, byte[] bytes, CancellationToken token)
    {
        await session.SendLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (session.Socket.State == WebSocketState.Open)
                await session.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, token).ConfigureAwait(false);
        }
        finally
        {
            session.SendLock.Release();
        }
    }

    private static async Task<HandshakeRequest?> ReadHandshakeAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[8192];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length, buffer.Length - length), token).ConfigureAwait(false);
            if (read == 0) return null;
            length += read;
            var text = Encoding.ASCII.GetString(buffer, 0, length);
            if (!text.Contains("\r\n\r\n", StringComparison.Ordinal)) continue;

            var lines = text.Split("\r\n", StringSplitOptions.None);
            var requestParts = lines[0].Split(' ');
            if (requestParts.Length < 2) return null;
            var uri = new Uri("http://localhost" + requestParts[1]);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines[1..])
            {
                var separator = line.IndexOf(':');
                if (separator > 0) headers[line[..separator].Trim()] = line[(separator + 1)..].Trim();
            }
            var query = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = item.Split('=', 2);
                if (parts.Length == 2) query[Uri.UnescapeDataString(parts[0])] = Uri.UnescapeDataString(parts[1]);
            }
            return new HandshakeRequest(uri.AbsolutePath, headers, query);
        }
        return null;
    }

    private static async Task WriteResponseAsync(Stream stream, string status, CancellationToken token)
    {
        var bytes = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(bytes, token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        events.EventPublished -= Broadcast;
        Stop();
        try { acceptTask?.Wait(TimeSpan.FromSeconds(1)); } catch { }
    }

    private sealed record HandshakeRequest(
        string Path,
        IReadOnlyDictionary<string, string> Headers,
        IReadOnlyDictionary<string, string> Query);

    private sealed class ClientSession : IDisposable
    {
        public ClientSession(WebSocket socket) => Socket = socket;

        public WebSocket Socket { get; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);

        public void Dispose()
        {
            Socket.Dispose();
            SendLock.Dispose();
        }
    }
}
