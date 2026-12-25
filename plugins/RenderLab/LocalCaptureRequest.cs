using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Dalamud.Plugin.Services;

namespace RenderLab;

// Debug-only, fixed operation. A request must be signed after this instance loaded.
// The tag covers a dedicated domain and a little-endian Unix timestamp, never command text.
internal sealed class LocalCaptureRequest(string directory, IPluginLog log)
{
    private readonly long loaded = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly string path = Path.Combine(directory, "RenderLab.receive");
    private long lastPoll;
    private bool consumed;

    internal bool Take()
    {
        if (consumed || Stopwatch.GetElapsedTime(lastPoll).TotalMilliseconds < 500) return false;
        lastPoll = Stopwatch.GetTimestamp();
        try
        {
            if (!File.Exists(path)) return false;
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 4096,
                FileOptions.DeleteOnClose);
            if (input.Length != 40) return false;
            Span<byte> request = stackalloc byte[40];
            input.ReadExactly(request);
            var issued = BinaryPrimitives.ReadInt64LittleEndian(request);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (issued <= loaded || issued > now || now - issued > 5000) return false;
            var key = File.ReadAllBytes(Path.Combine(directory, "RenderLab.key"));
            try
            {
                if (key.Length != 32) return false;
                using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
                hmac.AppendData("RenderLab.receive.v1"u8);
                hmac.AppendData(request[..8]);
                consumed = CryptographicOperations.FixedTimeEquals(hmac.GetHashAndReset(), request[8..]);
                return consumed;
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        catch (Exception ex) { log.Warning(ex, "[RenderLab] Local receive request rejected"); }
        return false;
    }
}
