using Dalamud.Plugin.Services;
using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace ApiBridge;

internal sealed class FishingDiagnosticLog : IDisposable
{
    private const long MaximumFileLength = 1024 * 1024;

    private readonly object writeGate = new();
    private readonly IPluginLog log;
    private StreamWriter? writer;
    private bool failureLogged;

    internal FishingDiagnosticLog(string path, IPluginLog log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        this.log = log;
        Path = path;

        try
        {
            var directory = System.IO.Path.GetDirectoryName(path);
            if (directory is not null)
                Directory.CreateDirectory(directory);

            writer = new StreamWriter(path, append: false, new UTF8Encoding(false))
            {
                AutoFlush = true,
            };
            Write("session.started", new { formatVersion = 1 });
            log.Information($"[FishingDiagnostics] Writing validation data to: {path}");
        }
        catch (Exception ex)
        {
            writer?.Dispose();
            writer = null;
            LogFailure(ex);
        }
    }

    internal string Path { get; }

    internal bool IsAvailable => writer is not null;

    internal void Write(string kind, object data)
    {
        lock (writeGate)
        {
            if (writer is null)
                return;

            try
            {
                if (writer.BaseStream.Length >= MaximumFileLength)
                {
                    writer.WriteLine(JsonSerializer.Serialize(new
                    {
                        utc = DateTimeOffset.UtcNow,
                        kind = "session.limitReached",
                        data = new { maximumBytes = MaximumFileLength },
                    }));
                    writer.Dispose();
                    writer = null;
                    log.Warning("[FishingDiagnostics] Diagnostic log reached its 1 MiB limit and was closed.");
                    return;
                }

                writer.WriteLine(JsonSerializer.Serialize(new
                {
                    utc = DateTimeOffset.UtcNow,
                    kind,
                    data,
                }));
            }
            catch (Exception ex)
            {
                writer?.Dispose();
                writer = null;
                LogFailure(ex);
            }
        }
    }

    public void Dispose()
    {
        lock (writeGate)
        {
            writer?.Dispose();
            writer = null;
        }
    }

    private void LogFailure(Exception ex)
    {
        if (failureLogged)
            return;

        failureLogged = true;
        log.Warning(ex, $"[FishingDiagnostics] Could not write diagnostic log '{Path}'.");
    }
}
