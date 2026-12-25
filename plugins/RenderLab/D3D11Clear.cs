using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D11_RTV_DIMENSION;

namespace RenderLab;

// The API clears the entire view, even when no render target is currently bound.
// A view into an offscreen texture or a different subresource is not our destination.
internal static unsafe class D3D11Clear
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void ClearRenderTargetView(ID3D11DeviceContext* context,
        ID3D11RenderTargetView* view, float* rgba);

    // Use the device supplied by Dalamud, not an assumed COM slot or a game signature.
    // The context value is an identity token. Only use the live context passed to Clear.
    internal static (nint Method, nint Context) Resolve(nint device)
    {
        if (device == 0 || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new NotSupportedException("RenderLab requires an x64 D3D11 device.");
        ID3D11DeviceContext* context = null;
        ((ID3D11Device*)device)->GetImmediateContext(&context);
        if (context == null) throw new InvalidOperationException("D3D11 immediate context unavailable.");
        try
        {
            var table = (ID3D11DeviceContext.Vtbl<ID3D11DeviceContext>*)context->lpVtbl;
            if (table == null || table->ClearRenderTargetView == null)
                throw new InvalidOperationException("ClearRenderTargetView unavailable.");
            return ((nint)table->ClearRenderTargetView, (nint)context);
        }
        finally { context->Release(); }
    }

    internal static bool CoversBuffer(ID3D11RenderTargetView* view, nint texture, uint width, uint height)
    {
        if (view == null || texture == 0 || width == 0 || height == 0) return false;
        ID3D11Resource* resource = null;
        view->GetResource(&resource);
        if (resource == null) return false;
        try
        {
            if ((nint)resource != texture) return false;
            D3D11_RENDER_TARGET_VIEW_DESC target;
            view->GetDesc(&target);
            var full = target.ViewDimension switch
            {
                D3D11_RTV_DIMENSION_TEXTURE2D => target.Texture2D.MipSlice == 0,
                D3D11_RTV_DIMENSION_TEXTURE2DARRAY => target.Texture2DArray is
                    { MipSlice: 0, FirstArraySlice: 0, ArraySize: 1 },
                _ => false,
            };
            if (!full) return false;
            D3D11_TEXTURE2D_DESC desc;
            ((ID3D11Texture2D*)texture)->GetDesc(&desc);
            return desc.Width == width && desc.Height == height && desc.SampleDesc.Count == 1 &&
                desc.MipLevels == 1 && desc.ArraySize == 1 && D3D11Interop.IsSupported8BitFormat((uint)desc.Format);
        }
        finally { resource->Release(); }
    }
}
