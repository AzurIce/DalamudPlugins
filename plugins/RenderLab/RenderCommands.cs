using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using TerraFX.Interop.DirectX;

namespace RenderLab;

// Scope the D3D callback to the game's actual render thread and command batch.
// The original batch stays intact, including all UI commands and inline clears.
internal sealed unsafe class RenderCommands
{
    private struct Batch
    {
        public RenderCommands? Owner;
        public RenderRequest? Request;
        public Device* Device;
        public ImmediateContext* Context;
        public nint Texture;
        public ulong Frame;
    }

    [ThreadStatic] private static Batch active;
    private long diagnosticErrors;
    private long observed, dispatches, inBatch, onContext, matches, frames;
    private ulong lastFrame = ulong.MaxValue;

    public long DiagnosticErrors => Volatile.Read(ref diagnosticErrors);
    public long Observed => Volatile.Read(ref observed);
    public long Dispatches => Volatile.Read(ref dispatches);
    public long InBatch => Volatile.Read(ref inBatch);
    public long OnContext => Volatile.Read(ref onContext);
    public long Matches => Volatile.Read(ref matches);
    public long Frames => Volatile.Read(ref frames);
    public RenderRequest? ActiveRequest => active.Owner == this ? active.Request : null;

    public void Process(ImmediateContext.Delegates.ProcessCommands original, ImmediateContext* self,
        RenderCommandBufferGroup* entries, uint count, RenderRequest? request, Device* device, nint texture, ulong frame)
    {
        var previous = active;
        active = default;
        try
        {
            if (request != null && self != null && device != null && device->ImmediateContext == self &&
                entries != null && count != 0 && texture != 0)
            {
                active = new Batch { Owner = this, Request = request, Device = device,
                    Context = self, Texture = texture, Frame = frame };
                Interlocked.Increment(ref observed);
            }
            original(self, entries, count);
        }
        finally { active = previous; }
    }

    private static Texture* Buffer(in Batch batch)
    {
        var device = batch.Device;
        if (device->RequestResolutionChange != 0 || device->ImmediateContext != batch.Context ||
            device->SwapChain == null) return null;
        var buffer = device->SwapChain->BackBuffer;
        return buffer != null && (nint)buffer->D3D11Texture2D == batch.Texture ? buffer : null;
    }

    public Texture* Clear(D3D11Clear.ClearRenderTargetView original, ID3D11DeviceContext* context,
        ID3D11RenderTargetView* view, float* rgba, nint immediate)
    {
        Interlocked.Increment(ref dispatches);
        // Forward every clear exactly once, including other devices and calls outside the game batch.
        original(context, view, rgba);
        if (active.Owner != this) return null;
        Interlocked.Increment(ref inBatch);
        try { return Match(context, view, rgba, immediate); }
        catch (Exception)
        {
            Interlocked.Increment(ref diagnosticErrors);
            return null;
        }
    }

    private Texture* Match(ID3D11DeviceContext* context, ID3D11RenderTargetView* view, float* rgba, nint immediate)
    {
        if (context == null || (nint)context != immediate || view == null || rgba == null ||
            (context != active.Context->D3D11DeviceContext && context != active.Context->D3D11DeviceContext_2))
            return null;
        Interlocked.Increment(ref onContext);
        var buffer = Buffer(active);
        if (buffer == null || !D3D11Clear.CoversBuffer(view, active.Texture,
            active.Device->SwapChain->Width, active.Device->SwapChain->Height) || Buffer(active) != buffer)
            return null;
        Interlocked.Increment(ref matches);
        return buffer;
    }

    public static bool Eligible(RenderRequest current, RenderRequest latest, RenderMode output,
        bool capture, bool failed) =>
        ReferenceEquals(current, latest) && current.Source != RenderMode.Off &&
        current.Source == output && !current.ReceiveOnly && !capture && !failed;

    public bool TrySubmit()
    {
        if (active.Owner != this || Interlocked.Exchange(ref lastFrame, active.Frame) == active.Frame)
            return false;
        Interlocked.Increment(ref frames);
        return true;
    }
}
