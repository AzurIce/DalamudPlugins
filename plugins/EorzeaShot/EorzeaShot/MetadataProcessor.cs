using System.Collections.Concurrent;
using Dalamud.Plugin.Services;

namespace EorzeaShot;

internal sealed class MetadataProcessor : IDisposable
{
    private readonly IPluginLog log;
    private readonly ConcurrentDictionary<string, byte> pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> suppressedUntil = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource cancellation = new();

    public MetadataProcessor(IPluginLog log) => this.log = log;

    public bool IsSuppressed(string path)
    {
        if (!suppressedUntil.TryGetValue(path, out var until))
            return false;
        if (until > DateTimeOffset.Now)
            return true;
        suppressedUntil.TryRemove(path, out _);
        return false;
    }

    public bool IsPending(string path) => pending.ContainsKey(path);

    public void Queue(string path, GameSnapshot snapshot)
    {
        if (!IsSupportedImage(path) || !pending.TryAdd(path, 0))
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (!await WaitUntilStable(path, cancellation.Token))
                {
                    log.Warning($"[EorzeaShot] Screenshot did not become readable: {path}");
                    return;
                }
                suppressedUntil[path] = DateTimeOffset.Now.AddSeconds(5);
                MetadataWriter.Write(path, snapshot);
                log.Information($"[EorzeaShot] Embedded {snapshot.Correlation} metadata in {Path.GetFileName(path)}");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                log.Error(exception, $"[EorzeaShot] Failed to process {path}");
            }
            finally
            {
                pending.TryRemove(path, out _);
            }
        }, cancellation.Token);
    }

    public void Dispose()
    {
        cancellation.Cancel();
        cancellation.Dispose();
    }

    public static bool IsSupportedImage(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> WaitUntilStable(string path, CancellationToken token)
    {
        long previousLength = -1;
        var stableChecks = 0;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 0 && info.Length == previousLength)
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (++stableChecks >= 2)
                        return true;
                }
                else
                {
                    stableChecks = 0;
                    previousLength = info.Exists ? info.Length : -1;
                }
            }
            catch (IOException)
            {
                stableChecks = 0;
            }
            await Task.Delay(100, token);
        }
        return false;
    }
}
