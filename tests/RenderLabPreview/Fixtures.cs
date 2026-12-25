// No game, external process, socket, mapping or graphics device in this executable.
using System.Numerics;
using Dalamud.Bindings.ImGui;
using RenderLab.Scene;

namespace Dalamud.Interface.Windowing
{
    internal abstract class Window(string title)
    {
        public record struct Limits(Vector2 MinimumSize, Vector2 MaximumSize);
        public string Title => title;
        public Vector2 Size;
        public ImGuiCond SizeCondition;
        public Limits SizeConstraints;
        public bool IsOpen;
        public abstract void Draw();
    }
}

namespace RenderLab.Scene
{
    internal class SceneSync
    {
        public int Port => 47162;
        public int CrowdPort => 47166;
        public int VfxPort => 47167;
        public int MaxCrowdBodies { get; set; } = CrowdScheduler.DefaultMaxBodies;
        public int MaxActiveVfx { get; set; } = LiveVfxTracker.DefaultMaxActive;
        public CrowdTierCounts CrowdCounts => new(50, 10, 20, 20, 25);
        public VfxTrackerStats VfxStats => new(12, 12, 0, 0, 0, 0, 0);
        public int LayoutVfxCount => 8;
        public string VfxRuntimeStatus => "verified";
        public long PoseFallbackCount => 0;
        public int MovingBgPartsCount => 0;
        public long LayoutHashCollisions => 0;
        public bool LastSkip3D => false;
        public object? RecentCamera => null;
        public bool LivePoseEnabled => true;
        public bool CrowdWrinklesEnabled => false;
        public bool DiagnosticSamples => false;
        public ChannelSample State = new() { Port = 47162, Connections = 1, Connected = 1 };
        public ChannelSample Layout = new() { Port = 47163, Connections = 1, Connected = 1 };
        public ChannelSample Crowd = new() { Port = 47166, Connections = 1, Connected = 1 };
        public ChannelSample Vfx = new() { Port = 47167, Connections = 1, Connected = 1 };
        public (ChannelSample State, ChannelSample Layout) Snapshot() => (State, Layout);
        public ChannelSample CrowdSnapshot() => Crowd;
        public ChannelSample VfxSnapshot() => Vfx;
    }
}

namespace RenderLab
{
    internal class LocalRuntime
    {
        public bool Busy => true;
        public bool Stopping => false;
        public string Status => "GPU ready";
        public int Fps { get; set; }
    }

    internal class UeRenderSettings
    {
        public void Draw(object? frame) => throw new NotSupportedException();
        public void Dispose() { }
    }

    internal static class D3D11Interop
    {
        public static string FormatName(uint fmt) => "RGBA8";
    }

    internal class RenderLabController
    {
        public RenderRequest Request = new(RenderMode.Gpu, true);
        public void SetRequest(RenderRequest value) => Request = value;
        public bool Compatible => true;
        public bool ActualIs3DRenderingDisabled => Request.Skip;
        public bool GpuFresh => !Lost;
        public bool GpuPaused { get; private set; }
        public void PauseGpu(bool paused) => GpuPaused = paused;
        public RenderMode Submitted => MissingClear ? RenderMode.Off : Request.Resolve(Compatible, !Lost && !GpuPaused);
        public bool Lost, MissingClear;
        public bool ExternalReady => !Lost;
        public string LastInjectError => null;
        public nint LastRenderManagerPtr => 1;
        public bool ClearUnavailable => false;
        public bool HookEnabled => true;
        public bool LastCameraValid => false;
        public Vector3 LastCamPos => default;
        public Vector3 LastCamLook => default;
        public uint BackBufferFormat => 28;
        public int BackBufferHeight => 0;
        public int BackBufferWidth => 0;
        public int BackBufferSampleCount => 0;
        public int BackBufferD3D11Ptr => 0;
        public int LastTerritory => 0;
        public int LastVerticalFovDeg => 0;
        public int LastAspect => 0;
        public int TotalProcessCalls => 42;
        public int BackBufferClearHits => 0;
        public int HitsPerSec => MissingClear ? 0 : 60;
        public int SubmissionAttempts => 0;
        public int BatchClears => 0;
        public int ClearDispatches => 0;
        public int InjectedFrames => 0;
        public int InjectedPerSec => 0;
        public int LastUploadMs => 0;
        public int ExternalFramesUploaded => 0;
        public int LastEchoLagFrames => 0;
        public RenderLabController Bridge => this;
        public string CurrentPath => "";
        public string LastError => null;
        public void Open(string path) => throw new NotSupportedException();
        public void ReadDiagnostics(out bool online, out int seq, out int w, out int h, out uint fmt,
            out int echo, out int age) => throw new NotSupportedException();

        public readonly GpuStats GpuStats = new(1);
        public ulong GpuSequence => (ulong)GpuStats.Acks;
        public ulong FrameworkSequence => (ulong)GpuStats.Blits;
        public long[] Data = new long[48];
        public bool ReadProfile(Span<long> data, Span<long> marker, out long transitions)
        {
            Data.CopyTo(data);
            marker[4] = transitions = Data[3];
            marker[5] = Data[1];
            return true;
        }

        public bool TryGetGpuFrame(out ulong session, out nint handle, out ulong seq, out ulong ack,
            out GpuStamp stamp, out long age)
        {
            session = 1;
            handle = 1;
            age = Lost ? 3520 : 15;
            seq = ack = GpuSequence;
            stamp = new(1,seq,Data[1]-18,7000,1,1,0,0,0,200,5400);
            return !Lost;
        }

        public void Advance(SceneSync sync, int i, long now)
        {
            var n = i is > 40 and < 60 ? 4 : 7 + i%2;
            var g = GpuStats;
            if (Lost) return;
            g.Blits += 15;
            g.Unique += n;
            g.Copies += n;
            g.Acks += n;
            g.AckUs = now-3000;
            g.CopyUs = now-12000;
            g.Request.Add(7000 + i%9*400);
            g.Wait.Add(4500 + i%7*500);
            g.Query.Add(16200 + i%13*70);
            g.Copy.Add(170);
            g.Submit.Add(210);
            g.PublishToCopy.Add(i%16*1000);
            g.Blit.Add(38);
            ref var s = ref sync.State;
            s.Lines += 7;
            s.Bytes += 45000;
            s.Captures += 7;
            s.LastCapture = s.LastSend = now-8500;
            ref var l = ref sync.Layout;
            l.Captures += i%2;
            l.LastCapture = now-250000;
            if (i == 68) s.Drops += 3;
            if (i == 73) Data[11]++;
            if (i%40 == 1)
            {
                l.Lines += 6;
                l.Bytes += 24500;
                l.LastSend = now;

            }
            Data[19] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()-((i+39)%40)*250-25;
            Data[1] = Data[13] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()-33;
            Data[2] = 47162;
            Data[3] += n;
            Data[8] = Data[14] = 1;
            Data[9] = s.Bytes;
            Data[10] = s.Lines;
            Data[15] = l.Bytes;
            Data[16] = l.Lines;
            Data[21] = 300;
            Data[22] = 220;
            Data[23] = 78;
            Data[24] = 2;
            Data[30] = -1;
            Data[40] = 1520;
            Data[41] = 3520;
            Data[46] = 500;
            Data[47] = 1200;
        }
    }
}
