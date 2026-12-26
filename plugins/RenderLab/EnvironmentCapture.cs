using System.Diagnostics;
using System.Text.Json;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using RenderLab.Scene;
using static RenderLab.D3D11Interop;

namespace RenderLab;

// One local request, no network listener. Never fall back to the HUD/back buffer.
internal sealed class EnvironmentCapture(string directory, IPluginLog log)
{
    private sealed record Pending(string Id, ulong Start, Frame Camera, PierSnapshot Scene, bool Ready);
    private readonly string trigger = Path.Combine(directory, "environment.request");
    private Pending? pending;
    private long lastPoll;
    private volatile Task? writer;
    public bool Ready => Volatile.Read(ref pending) is { Ready: true };
    public bool Active => Volatile.Read(ref pending) != null;

    public void Update(ulong seq, SceneSync sync)
    {
        if (Volatile.Read(ref pending) is { } current)
        {
            try
            {
                if (seq - current.Start > 30) throw new TimeoutException();
                if (!current.Ready && seq - current.Start >= 5)
                {
                    // Refresh after native warm-up, on the framework thread only.
                    if (sync.Environment() is not { } fresh ||
                        fresh.Camera.territoryId != current.Camera.territoryId ||
                        fresh.Camera.sceneEpoch != current.Camera.sceneEpoch)
                        throw new InvalidOperationException("Scene changed during warm-up");
                    Interlocked.CompareExchange(ref pending,
                        new(current.Id, current.Start, fresh.Camera, fresh.Scene, true), current);
                }
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref pending, null, current), current))
                    log.Warning(ex, "[RenderLab] Environment capture cancelled");
            }
            return;
        }
        if (writer is { IsCompleted: false } || Stopwatch.GetElapsedTime(lastPoll).TotalMilliseconds < 250) return;
        lastPoll = Stopwatch.GetTimestamp();
        try
        {
            if (!File.Exists(trigger)) return;
            var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(trigger);
            var id = new FileInfo(trigger).Length == 32 ? File.ReadAllText(trigger) : "";
            File.Delete(trigger);
            if (!Guid.TryParseExact(id, "N", out _) || age.TotalSeconds is < -1 or > 5 ||
                sync.Environment() is not { } sample)
            {
                log.Warning("[RenderLab] Expired environment request or no fresh scene");
                return;
            }
            Volatile.Write(ref pending, new(id, seq, sample.Camera, sample.Scene, false));
        }
        catch (Exception ex) { log.Error(ex, "[RenderLab] Environment request failed"); }
    }

    // Called from Dalamud UI draw after a completed batch, with normal 3D enabled for several frames.
    public unsafe void Read(ulong seq, uint territory, nint device, nint context, nint backBuffer,
        GpuFrameBridge gpu, RenderRequest request, bool skip3D = false)
    {
        var shot = Volatile.Read(ref pending);
        if (shot is not { Ready: true } || seq - shot.Start is < 5 or > 30 ||
            !ReferenceEquals(Interlocked.CompareExchange(ref pending, null, shot), shot)) return;
        try
        {
            var manager = Manager.Instance();
            if (territory != shot.Camera.territoryId || device == 0 || context == 0 ||
                skip3D || manager == null || manager->Is3DRenderingDisabled)
                throw new InvalidOperationException("Scene or D3D context changed");
            var targets = RenderTargetManager.Instance();
            var texture = targets == null ? null : targets->ToneAdjustSource;
            var source = texture == null ? 0 : (nint)texture->D3D11Texture2D;
            if (source == 0 || source == backBuffer || texture == targets->SwapChainBackBuffer)
                throw new InvalidOperationException("No distinct ToneAdjustSource");
            var readUs = Samples.NowUs;
            if (readUs - shot.Camera.captureUs is < 0 or > 250_000)
                throw new InvalidOperationException("Stale environment camera");
            var readMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var renderHeight = targets->RenderHeight;
            var upscalerRenderScale = targets->UpscalerRenderScale;
            var frame = gpu.Stats.Frame;
            // While a D3D copy is pending, Stats.Frame may already describe a newer
            // publication than the acknowledged local texture. Never pair those.
            var returned = request.Source == RenderMode.Gpu && gpu.IsOpen && gpu.IsFresh &&
                gpu.LocalTexture != 0 && frame.Session == gpu.Stats.Session &&
                frame.Sequence != 0 && frame.Sequence == gpu.Sequence &&
                frame.Epoch > 0 && frame.Epoch == shot.Camera.sceneEpoch &&
                frame.Camera > 0 && shot.Camera.seq > 0 && frame.CaptureUs > 0 &&
                readUs - frame.CaptureUs is >= 0 and <= 250_000 &&
                readMs - frame.PublishedMs is >= 0 and <= 250;
            var native = ReadTexture(device, context, source);
            Pixels? ue = null;
            if (returned)
            {
                try { ue = ReadTexture(device, context, gpu.LocalTexture); }
                catch (Exception ex) { log.Warning(ex, "[RenderLab] UE texture unavailable"); }
            }
            var stamp = ue != null ? frame : (GpuStamp?)null;
            writer = Task.Run(() =>
            {
                try
                {
                    // Check on the writer thread. A black image with nonzero alpha is valid.
                    var empty = native.Bytes.AsSpan().IndexOfAnyExcept((byte)0) < 0;
                    var meta = new
                    {
                        requestId = shot.Id, shot.Camera, shot.Scene, seq, shot.Start, request, stamp,
                        readUs, readMs, renderHeight, upscalerRenderScale,
                        pairing = empty ? (ue == null ? "unavailable" : "ue-only")
                            : (ue == null ? "native-only" : "nearby-unverified"),
                        nativeStatus = empty ? "unavailable" : "captured",
                        nativeReason = empty ? "all-zero" : null,
                        native = empty ? null : native.Description, ue = ue?.Description
                    };
                    var path = Path.Combine(directory, $"environment-{shot.Id}");
                    Directory.CreateDirectory(path);
                    if (empty) log.Warning("[RenderLab] ToneAdjustSource unavailable (all bytes zero)");
                    else File.WriteAllBytes(Path.Combine(path, "ToneAdjustSource.raw"), native.Bytes);
                    if (ue != null) File.WriteAllBytes(Path.Combine(path, "ue.raw"), ue.Bytes);
                    var temp = Path.Combine(path, "capture.tmp");
                    File.WriteAllText(temp, JsonSerializer.Serialize(meta));
                    File.Move(temp, Path.Combine(path, "capture.json"));
                    log.Information($"[RenderLab] Environment capture {path}");
                }
                catch (Exception ex) { log.Error(ex, "[RenderLab] Environment write failed"); }
            });
        }
        catch (Exception ex) { log.Error(ex, "[RenderLab] Environment read failed"); }
    }

    private sealed record Pixels(object Description, byte[] Bytes);

    private static unsafe Pixels ReadTexture(nint device, nint context, nint source)
    {
        GetTexture2DDesc(source, out var desc);
        var bpp = desc.Format switch
        {
            9 or 10 => 8, // R16G16B16A16 typeless / float
            23 or 24 or 26 or 27 or 28 or 29 or 87 or 91 => 4,
            _ => throw new InvalidOperationException($"Unsupported DXGI {desc.Format}")
        };
        var row = checked((int)desc.Width * bpp);
        if (row == 0 || desc.Height == 0 || row * (long)desc.Height > 2 * SharedFrameBridge.SlotBytes ||
            desc.ArraySize != 1 || desc.SampleDesc.Count != 1)
            throw new InvalidOperationException("Unsupported capture size or sample count");
        desc.MipLevels = 1;
        desc.BindFlags = desc.MiscFlags = 0;
        desc.Usage = 3;
        desc.CpuAccessFlags = 0x20000;
        nint staging = 0;
        var create = (delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, nint, nint*, int>)(*(nint**)device)[5];
        var map = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedSubresource*, int>)(*(nint**)context)[14];
        try
        {
            if (create(device, &desc, 0, &staging) < 0 || staging == 0) throw new IOException("Create staging");
            CopySubresourceRegion(context, staging, 0, 0, source, desc.Width, desc.Height);
            MappedSubresource mapped = default;
            if (map(context, staging, 0, 1, 0, &mapped) < 0) throw new IOException("Map staging");
            try
            {
                if (mapped.Data == null || mapped.RowPitch < row) throw new IOException("Invalid pitch");
                var bytes = new byte[checked(row * (int)desc.Height)];
                for (int y = 0; y < desc.Height; y++)
                    new ReadOnlySpan<byte>((byte*)mapped.Data + y * mapped.RowPitch, row).CopyTo(bytes.AsSpan(y * row));
                return new(new { desc.Width, desc.Height, desc.Format, row }, bytes);
            }
            finally { Unmap(context, staging); }
        }
        finally { Release(staging); }
    }
}
