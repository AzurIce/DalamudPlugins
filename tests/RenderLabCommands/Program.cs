using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using RenderLab;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D11_RTV_DIMENSION;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

internal static unsafe class Program
{
    private static ID3D11Resource* resource;
    private static ID3D11DeviceContext* immediate;
    private static D3D11_RENDER_TARGET_VIEW_DESC viewDesc;
    private static D3D11_TEXTURE2D_DESC texDesc;
    private static int refs, clears, submitted;
    private static float* lastColor;

    private static void Main(string[] args)
    {
        if (args is ["--d3d11"]) { Offscreen.Run(); return; }
        if (args.Length != 0) throw new ArgumentException("Expected --d3d11 or no arguments.");
        var device = (Device*)NativeMemory.AllocZeroed((nuint)sizeof(Device));
        try { Test(device); }
        finally { NativeMemory.Free(device); }
        WrinklePoseChecks.Run();
        WorldSkipChecks.Run();
    }

    // These COM test doubles use the ABI and named slots from the same SDK as the plugin.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void GetImmediate(ID3D11Device* self, ID3D11DeviceContext** value)
    {
        *value = immediate;
        if (immediate != null) refs++;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static uint ReleaseContext(ID3D11DeviceContext* self) { refs--; return 1; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static uint ReleaseResource(ID3D11Texture2D* self) { refs--; return 1; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void GetResource(ID3D11RenderTargetView* self, ID3D11Resource** result)
    {
        *result = resource;
        if (resource != null) refs++;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void ViewDesc(ID3D11RenderTargetView* self, D3D11_RENDER_TARGET_VIEW_DESC* desc) => *desc = viewDesc;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void TexDesc(ID3D11Texture2D* self, D3D11_TEXTURE2D_DESC* desc) => *desc = texDesc;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
    private static void Original(ID3D11DeviceContext* self, ID3D11RenderTargetView* view, float* color)
    {
        clears++;
        lastColor = color;
    }

    private static void Test(Device* device)
    {
        ID3D11Device.Vtbl<ID3D11Device> d = new() { GetImmediateContext = &GetImmediate };
        ID3D11Device dev = new() { lpVtbl = (void**)&d };
        ID3D11DeviceContext.Vtbl<ID3D11DeviceContext> c = new() { Release = &ReleaseContext };
        ID3D11DeviceContext* contexts = stackalloc ID3D11DeviceContext[2];
        contexts[0].lpVtbl = contexts[1].lpVtbl = (void**)&c;
        ID3D11Texture2D.Vtbl<ID3D11Texture2D> t = new() { Release = &ReleaseResource, GetDesc = &TexDesc };
        ID3D11Texture2D* textures = stackalloc ID3D11Texture2D[2];
        textures[0].lpVtbl = textures[1].lpVtbl = (void**)&t;
        ID3D11RenderTargetView.Vtbl<ID3D11RenderTargetView> v = new() { GetResource = &GetResource, GetDesc = &ViewDesc };
        ID3D11RenderTargetView* view = stackalloc ID3D11RenderTargetView[1];
        view->lpVtbl = (void**)&v;
        float* rgba = stackalloc float[] { 0, 0, 0, 1 };

        RejectDevice((nint)(&dev));
        immediate = contexts;
        RejectDevice((nint)(&dev));
        c.ClearRenderTargetView = &Original;
        var api = D3D11Clear.Resolve((nint)(&dev));
        Check(api.Context == (nint)contexts && refs == 0);
        var original = Marshal.GetDelegateForFunctionPointer<D3D11Clear.ClearRenderTargetView>(api.Method);
        var commands = new RenderCommands();
        var request = new RenderRequest(RenderMode.Gpu, true);
        var off = new RenderRequest();
        Check(RenderCommands.Eligible(request, request, request.Source, false, false));
        Check(!RenderCommands.Eligible(request, request with { }, request.Source, false, false));
        Check(!RenderCommands.Eligible(request, request, RenderMode.Off, false, false));
        Check(!RenderCommands.Eligible(request, request, request.Source, true, false));
        Check(!RenderCommands.Eligible(request, request, request.Source, false, true));
        var receive = request with { ReceiveOnly = true };
        Check(!RenderCommands.Eligible(receive, receive, receive.Source, false, false));
        Check(!RenderCommands.Eligible(off, off, RenderMode.Off, false, false));

        ImmediateContext* kernel = stackalloc ImmediateContext[2];
        kernel[0] = new() { D3D11DeviceContext = contexts };
        Texture* buffer = stackalloc Texture[1];
        *buffer = new() { D3D11Texture2D = textures };
        SwapChain* chain = stackalloc SwapChain[1];
        *chain = new() { Width = 1920, Height = 1080, BackBuffer = buffer };
        device->SwapChain = chain;
        device->ImmediateContext = kernel;
        RenderCommandBufferGroup* entries = stackalloc RenderCommandBufferGroup[2];
        entries[0] = entries[1] = default; // Never scan the command list to infer execution order.
        viewDesc.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
        texDesc = new() { Width = 1920, Height = 1080, ArraySize = 1, MipLevels = 1,
            SampleDesc = new() { Count = 1 }, Format = DXGI_FORMAT_R8G8B8A8_UNORM };

        bool Hit()
        {
            int previous = clears;
            var result = commands.Clear(original, contexts, view, rgba, api.Context);
            Check(clears == previous + 1 && lastColor == rgba && refs == 0);
            Check(result == null || result == buffer);
            return result != null;
        }
        void Process(ImmediateContext.Delegates.ProcessCommands run, ulong frame) =>
            commands.Process(run, kernel, entries, 2, request, device, (nint)textures, frame);
        Check(!Hit() && !commands.TrySubmit());
        int batches = 0;
        Process((self, list, count) =>
        {
            batches++;
            Check(self == kernel && list == entries && count == 2);
            Check(commands.ActiveRequest == request);
            Check(!Hit()); // missing resource
            resource = (ID3D11Resource*)(textures+1);
            Check(!Hit()); // offscreen
            resource = (ID3D11Resource*)textures;
            var threadHit = true;
            var thread = new Thread(() => threadHit = Hit());
            thread.Start();
            thread.Join();
            Check(!threadHit);
            Check(commands.Clear(original, contexts + 1, view, rgba, api.Context) == null);
            Check(commands.Clear(original, contexts, null, rgba, api.Context) == null);
            Check(commands.Clear(original, contexts, view, null, api.Context) == null);
            kernel->D3D11DeviceContext = contexts + 1;
            Check(!Hit());
            kernel->D3D11DeviceContext_2 = contexts;
            device->RequestResolutionChange = 1;
            Check(!Hit());
            device->RequestResolutionChange = 0;
            device->ImmediateContext = kernel + 1;
            Check(!Hit());
            device->ImmediateContext = kernel;
            chain->BackBuffer = null;
            Check(!Hit());
            chain->BackBuffer = buffer;
            buffer->D3D11Texture2D = textures + 1;
            Check(!Hit());
            buffer->D3D11Texture2D = textures;
            viewDesc.Texture2D.MipSlice = 1;
            Check(!Hit());
            viewDesc.Texture2D.MipSlice = 0;
            viewDesc.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2DARRAY;
            Check(!Hit());
            viewDesc.Texture2DArray.ArraySize = 1;
            Check(D3D11Clear.CoversBuffer(view, (nint)textures, 1920, 1080));
            viewDesc.Texture2DArray.FirstArraySlice = 1;
            Check(!Hit());
            viewDesc.Texture2DArray = default;
            viewDesc.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
            var saved = texDesc;
            texDesc.Width = 1919; Check(!Hit()); texDesc = saved;
            texDesc.Height = 1079; Check(!Hit()); texDesc = saved;
            texDesc.SampleDesc.Count = 2; Check(!Hit()); texDesc = saved;
            texDesc.MipLevels = 2; Check(!Hit()); texDesc = saved;
            texDesc.ArraySize = 2; Check(!Hit()); texDesc = saved;
            texDesc.Format = DXGI_FORMAT_UNKNOWN; Check(!Hit()); texDesc = saved;
            commands.Process((_, _, _) => { Check(!Hit() && commands.ActiveRequest == null); },
                kernel, entries, 2, null, device, (nint)textures, 9);
            Check(commands.Matches == 0 && commands.ActiveRequest == request);
            for (int i = 0; i < 2; ++i)
            {
                Check(Hit());
                if (commands.TrySubmit()) submitted++;
            }
        }, 9);
        Check(batches == 1 && submitted == 1 && commands.Frames == 1 && commands.Matches == 2);
        Check(commands.ActiveRequest == null && commands.Observed == 1);
        int thrown = 0;
        try
        {
            Process((_, _, _) => commands.Clear((_, _, _) => { thrown++; throw new InvalidOperationException(); },
                contexts, view, rgba, api.Context), 10);
            throw new Exception("Lost original exception");
        }
        catch (InvalidOperationException) { }
        Check(thrown == 1 && commands.ActiveRequest == null && commands.Matches == 2);

        int frame = 10;
        ImmediateContext.Delegates.ProcessCommands run = (_, _, _) => Check(Hit() && commands.TrySubmit());
        for (int i = 0; i < 200; ++i) Process(run, (ulong)frame++);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; ++i) Process(run, (ulong)frame++);
        Check(GC.GetAllocatedBytesForCurrentThread() == before);
        Check(commands.DiagnosticErrors == 0);
        Check(refs == 0 && commands.Frames == 10201 && commands.Dispatches == clears + thrown);

        // Regression test (Item 650 root cause B): render thread outrunning main thread keeps the same
        // FrameworkSequence across consecutive ProcessCommands batches; every batch must Blit once (0 missed Blits),
        // while multiple TrySubmit() calls inside a single batch remain strictly deduplicated.
        var sameFrame = new RenderCommands();
        var batch1First = false;
        var batch1Second = true;
        var batch2First = false;
        var batch4First = false;
        void ProcessSameFrame(ImmediateContext.Delegates.ProcessCommands action, ulong seq) =>
            sameFrame.Process(action, kernel, entries, 2, request, device, (nint)textures, seq);
        ProcessSameFrame((_, _, _) =>
        {
            Check(sameFrame.Clear(original, contexts, view, rgba, api.Context) == buffer);
            batch1First = sameFrame.TrySubmit();
            batch1Second = sameFrame.TrySubmit();
        }, 42);
        ProcessSameFrame((_, _, _) =>
        {
            Check(sameFrame.Clear(original, contexts, view, rgba, api.Context) == buffer);
            batch2First = sameFrame.TrySubmit();
        }, 42);
        Check(batch1First && !batch1Second && batch2First);
        Check(sameFrame.Matches == 2 && sameFrame.Frames == 2 && sameFrame.ActiveRequest == null);
        try
        {
            ProcessSameFrame((_, _, _) => throw new InvalidOperationException("batch abort"), 42);
            throw new Exception("Lost batch abort exception");
        }
        catch (InvalidOperationException) { }
        Check(sameFrame.ActiveRequest == null);
        ProcessSameFrame((_, _, _) =>
        {
            Check(sameFrame.Clear(original, contexts, view, rgba, api.Context) == buffer);
            batch4First = sameFrame.TrySubmit();
        }, 42);
        Check(batch4First && sameFrame.Matches == 3 && sameFrame.Frames == 3 && sameFrame.ActiveRequest == null && refs == 0);

        Console.WriteLine("10000 batches with no managed allocations, exact pass-through, per-batch TrySubmit regression, and balanced COM references.");
    }

    private static void RejectDevice(nint device)
    {
        try { D3D11Clear.Resolve(device); throw new Exception("Accepted invalid device"); }
        catch (InvalidOperationException) { Check(refs == 0); }
    }

    internal static void Check(bool ok, [CallerLineNumber] int line = 0)
    {
        if (!ok) throw new Exception($"Unexpected behavior at line {line}");
    }
}
