using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using RenderLab;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static Program;

// Optional integration fixture. No game process, window, D3D hooks or desktop capture.
internal static unsafe class Offscreen
{
    private const uint Width = 96, Height = 64;

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(nint adapter, D3D_DRIVER_TYPE type, nint software, uint flags,
        nint levels, uint count, uint sdk, ID3D11Device** device, nint level, ID3D11DeviceContext** context);

    public static void Run()
    {
        ID3D11Device* dev = null;
        ID3D11DeviceContext* ctx = null;
        Marshal.ThrowExceptionForHR(D3D11CreateDevice(0, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE, 0, 0,
            0, 0, 7, &dev, 0, &ctx));
        var device = (Device*)NativeMemory.AllocZeroed((nuint)sizeof(Device));
        ID3D11Texture2D* output = null, source = null, read = null;
        ID3D11RenderTargetView* target = null, other = null;
        try
        {
            var api = D3D11Clear.Resolve((nint)dev);
            Check(api.Context == (nint)ctx);
            var original = Marshal.GetDelegateForFunctionPointer<D3D11Clear.ClearRenderTargetView>(api.Method);
            D3D11_TEXTURE2D_DESC desc = new() { Width = Width, Height = Height, MipLevels = 1,
                ArraySize = 1, SampleDesc = new() { Count = 1 }, Format = DXGI_FORMAT_R8G8B8A8_UNORM,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET };
            Marshal.ThrowExceptionForHR(dev->CreateTexture2D(&desc, null, &output));
            Marshal.ThrowExceptionForHR(dev->CreateTexture2D(&desc, null, &source));
            desc.Usage = D3D11_USAGE_STAGING;
            desc.BindFlags = 0;
            desc.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
            Marshal.ThrowExceptionForHR(dev->CreateTexture2D(&desc, null, &read));
            Marshal.ThrowExceptionForHR(dev->CreateRenderTargetView((ID3D11Resource*)output, null, &target));
            Marshal.ThrowExceptionForHR(dev->CreateRenderTargetView((ID3D11Resource*)source, null, &other));
            Exercise(device, ctx, output, target, source, other, read, original);
        }
        finally
        {
            if (other != null) other->Release();
            if (target != null) target->Release();
            if (read != null) read->Release();
            if (source != null) source->Release();
            if (output != null) output->Release();
            NativeMemory.Free(device);
            ctx->Release();
            dev->Release();
        }
    }

    private static void Exercise(Device* device, ID3D11DeviceContext* ctx, ID3D11Texture2D* output,
        ID3D11RenderTargetView* target, ID3D11Texture2D* source, ID3D11RenderTargetView* other,
        ID3D11Texture2D* read, D3D11Clear.ClearRenderTargetView original)
    {
        ImmediateContext kernel = new() { D3D11DeviceContext = ctx };
        Texture buffer = new() { D3D11Texture2D = output };
        SwapChain chain = new() { BackBuffer = &buffer, Width = Width, Height = Height };
        device->SwapChain = &chain;
        device->ImmediateContext = &kernel;
        RenderCommandBufferGroup command = default;
        var commands = new RenderCommands();
        var request = new RenderRequest(RenderMode.Gpu, true);
        float* background = stackalloc float[] { 0, 0, 0, 1 };
        float* pixels = stackalloc float[] { 1, 0, 0, 1 };
        for (uint frame = 0; frame < 32; frame++)
        {
            pixels[0] = 1 - (frame & 1);
            pixels[1] = frame & 1;
            commands.Process((_, _, _) =>
            {
                Check(commands.Clear(original, ctx, other, pixels, (nint)ctx) == null);
                Check(commands.Clear(original, ctx, target, background, (nint)ctx) != null);
                Check(commands.TrySubmit());
                D3D11Interop.CopySubresourceRegion((nint)ctx, (nint)output, 0, 0, (nint)source, Width, Height);

                // Simulate a UI layer that writes one blue pixel after the backdrop.
                D3D11_BOX pixel = new() { right = 1, bottom = 1, back = 1 };
                uint blue = 0xffff0000;
                ctx->UpdateSubresource((ID3D11Resource*)output, 0, &pixel, &blue, 4, 4);
            }, &kernel, &command, 1, request, device, (nint)output, frame);

            ctx->CopyResource((ID3D11Resource*)read, (ID3D11Resource*)output);
            D3D11_MAPPED_SUBRESOURCE data;
            Marshal.ThrowExceptionForHR(ctx->Map((ID3D11Resource*)read, 0, D3D11_MAP.D3D11_MAP_READ, 0, &data));
            try
            {
                for (int y = 0; y < Height; ++y)
                {
                    var row = (uint*)((byte*)data.pData + y * data.RowPitch);
                    for (int x = 0; x < Width; ++x)
                        Check(row[x] == (x + y == 0 ? 0xffff0000 : frame % 2 == 0 ? 0xff0000ff : 0xff00ff00));
                }
            }
            finally { ctx->Unmap((ID3D11Resource*)read, 0); }
        }
        Check(commands.Matches == 32 && commands.Frames == 32 && commands.Dispatches == 64);
        Console.WriteLine("D3D11: 32 full readbacks, 32 rejected offscreen views, 32 matching views with UI marker intact.");
    }
}
