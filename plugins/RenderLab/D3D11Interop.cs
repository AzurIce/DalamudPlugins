using System.Runtime.InteropServices;

namespace RenderLab;

/// <summary>
/// Minimal, zero-dependency Direct3D 11 COM vtable interop for uploading frames
/// into FF14's BackBuffer via CopySubresourceRegion without disturbing any D3D11 pipeline state.
/// </summary>
internal static unsafe class D3D11Interop
{
    public const uint DxgiFormatR8G8B8A8Unorm = 28;
    public const uint DxgiFormatR8G8B8A8UnormSrgb = 29;
    public const uint DxgiFormatB8G8R8A8Unorm = 87;
    public const uint DxgiFormatB8G8R8A8UnormSrgb = 91;
    public const uint DxgiFormatR10G10B10A2Unorm = 24;

    private const uint D3D11UsageDynamic = 2;
    private const uint D3D11BindShaderResource = 0x8;
    private const uint D3D11CpuAccessWrite = 0x10000;
    private const uint D3D11MapWriteDiscard = 4;

    [StructLayout(LayoutKind.Sequential)]
    public struct SampleDesc
    {
        public uint Count;
        public uint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Texture2DDesc
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public SampleDesc SampleDesc;
        public uint Usage;
        public uint BindFlags;
        public uint CpuAccessFlags;
        public uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MappedSubresource
    {
        public void* Data;
        public uint RowPitch;
        public uint DepthPitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Box
    {
        public uint Left;
        public uint Top;
        public uint Front;
        public uint Right;
        public uint Bottom;
        public uint Back;
    }

    public static string FormatName(uint dxgiFormat) => dxgiFormat switch
    {
        DxgiFormatR8G8B8A8Unorm => "R8G8B8A8_UNORM (28)",
        DxgiFormatR8G8B8A8UnormSrgb => "R8G8B8A8_UNORM_SRGB (29)",
        DxgiFormatB8G8R8A8Unorm => "B8G8R8A8_UNORM (87)",
        DxgiFormatB8G8R8A8UnormSrgb => "B8G8R8A8_UNORM_SRGB (91)",
        DxgiFormatR10G10B10A2Unorm => "R10G10B10A2_UNORM (24)",
        _ => $"DXGI_FORMAT({dxgiFormat})",
    };

    public static bool IsBgraFormat(uint dxgiFormat) =>
        dxgiFormat is DxgiFormatB8G8R8A8Unorm or DxgiFormatB8G8R8A8UnormSrgb;

    public static bool IsSupported8BitFormat(uint dxgiFormat) =>
        dxgiFormat is DxgiFormatR8G8B8A8Unorm or DxgiFormatR8G8B8A8UnormSrgb
            or DxgiFormatB8G8R8A8Unorm or DxgiFormatB8G8R8A8UnormSrgb;

    public static uint Release(nint comPtr)
    {
        if (comPtr == 0) return 0;
        var vtbl = *(nint**)comPtr;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2];
        return fn(comPtr);
    }

    public static void GetTexture2DDesc(nint texture2D, out Texture2DDesc desc)
    {
        desc = default;
        if (texture2D == 0) return;
        var vtbl = *(nint**)texture2D;
        var fn = (delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void>)vtbl[10];
        fixed (Texture2DDesc* ptr = &desc)
            fn(texture2D, ptr);
    }

    public static int CreateDynamicTexture2D(nint device, uint width, uint height, uint dxgiFormat, out nint texture)
    {
        texture = 0;
        if (device == 0 || width == 0 || height == 0) return -1;
        var desc = new Texture2DDesc
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = dxgiFormat,
            SampleDesc = new SampleDesc { Count = 1, Quality = 0 },
            Usage = D3D11UsageDynamic,
            BindFlags = D3D11BindShaderResource,
            CpuAccessFlags = D3D11CpuAccessWrite,
            MiscFlags = 0,
        };
        var vtbl = *(nint**)device;
        var fn = (delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, nint, nint*, int>)vtbl[5];
        nint created = 0;
        var hr = fn(device, &desc, 0, &created);
        if (hr >= 0) texture = created;
        return hr;
    }

    public static int MapWriteDiscard(nint deviceContext, nint resource, out MappedSubresource mapped)
    {
        mapped = default;
        var vtbl = *(nint**)deviceContext;
        var fn = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedSubresource*, int>)vtbl[14];
        fixed (MappedSubresource* ptr = &mapped)
            return fn(deviceContext, resource, 0, D3D11MapWriteDiscard, 0, ptr);
    }

    public static void Unmap(nint deviceContext, nint resource)
    {
        var vtbl = *(nint**)deviceContext;
        var fn = (delegate* unmanaged[Stdcall]<nint, nint, uint, void>)vtbl[15];
        fn(deviceContext, resource, 0);
    }

    public static void CopySubresourceRegion(
        nint deviceContext,
        nint dstResource,
        uint dstX,
        uint dstY,
        nint srcResource,
        uint copyWidth,
        uint copyHeight)
    {
        var box = new Box
        {
            Left = 0,
            Top = 0,
            Front = 0,
            Right = copyWidth,
            Bottom = copyHeight,
            Back = 1,
        };
        var vtbl = *(nint**)deviceContext;
        var fn = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, Box*, void>)vtbl[46];
        fn(deviceContext, dstResource, 0, dstX, dstY, 0, srcResource, 0, &box);
    }

    /// <summary>
    /// Manages a single dynamic D3D11 texture for render-thread uploads.
    /// </summary>
    public sealed class DynamicUploader : IDisposable
    {
        private nint texture;
        private uint width;
        private uint height;
        private uint format;

        public bool EnsureTexture(nint device, uint targetWidth, uint targetHeight, uint dxgiFormat, out string? error)
        {
            error = null;
            if (texture != 0 && width == targetWidth && height == targetHeight && format == dxgiFormat)
                return true;

            ReleaseTexture();
            var hr = CreateDynamicTexture2D(device, targetWidth, targetHeight, dxgiFormat, out var created);
            if (hr < 0 || created == 0)
            {
                error = $"CreateTexture2D failed: HR=0x{hr:X8} ({targetWidth}x{targetHeight}, {FormatName(dxgiFormat)})";
                return false;
            }

            texture = created;
            width = targetWidth;
            height = targetHeight;
            format = dxgiFormat;
            return true;
        }

        public bool UploadPixelsAndBlit(
            nint device,
            nint deviceContext,
            nint backBuffer,
            uint backBufferWidth,
            uint backBufferHeight,
            uint backBufferFormat,
            byte* srcPixels,
            uint srcWidth,
            uint srcHeight,
            uint srcStrideBytes,
            uint srcFormat,
            out string? error)
        {
            error = null;
            if (!IsSupported8BitFormat(backBufferFormat))
            {
                error = $"Unsupported BackBuffer format: {FormatName(backBufferFormat)}";
                return false;
            }

            var copyW = Math.Min(srcWidth, backBufferWidth);
            var copyH = Math.Min(srcHeight, backBufferHeight);
            if (copyW == 0 || copyH == 0)
                return false;

            if (!EnsureTexture(device, copyW, copyH, backBufferFormat, out error))
                return false;

            var hr = MapWriteDiscard(deviceContext, texture, out var mapped);
            if (hr < 0 || mapped.Data == null)
            {
                error = $"ID3D11DeviceContext::Map failed: HR=0x{hr:X8}";
                return false;
            }

            try
            {
                var dstBase = (byte*)mapped.Data;
                var rowBytes = copyW * 4;
                var swapRB = IsBgraFormat(srcFormat) != IsBgraFormat(backBufferFormat);

                if (!swapRB)
                {
                    for (uint y = 0; y < copyH; y++)
                    {
                        var srcRow = srcPixels + (nuint)y * srcStrideBytes;
                        var dstRow = dstBase + (nuint)y * mapped.RowPitch;
                        Buffer.MemoryCopy(srcRow, dstRow, mapped.RowPitch, rowBytes);
                    }
                }
                else
                {
                    for (uint y = 0; y < copyH; y++)
                    {
                        var srcRow = (uint*)(srcPixels + (nuint)y * srcStrideBytes);
                        var dstRow = (uint*)(dstBase + (nuint)y * mapped.RowPitch);
                        for (uint x = 0; x < copyW; x++)
                        {
                            var px = srcRow[x];
                            dstRow[x] = (px & 0xFF00FF00u) | ((px & 0x00FF0000u) >> 16) | ((px & 0x000000FFu) << 16);
                        }
                    }
                }
            }
            finally
            {
                Unmap(deviceContext, texture);
            }

            CopySubresourceRegion(deviceContext, backBuffer, 0, 0, texture, copyW, copyH);
            return true;
        }

        public bool UploadTestPatternAndBlit(
            nint device,
            nint deviceContext,
            nint backBuffer,
            uint backBufferWidth,
            uint backBufferHeight,
            uint backBufferFormat,
            uint frameTick,
            out string? error)
        {
            error = null;
            if (!IsSupported8BitFormat(backBufferFormat))
            {
                error = $"Unsupported BackBuffer format: {FormatName(backBufferFormat)}";
                return false;
            }

            if (!EnsureTexture(device, backBufferWidth, backBufferHeight, backBufferFormat, out error))
                return false;

            var hr = MapWriteDiscard(deviceContext, texture, out var mapped);
            if (hr < 0 || mapped.Data == null)
            {
                error = $"ID3D11DeviceContext::Map failed: HR=0x{hr:X8}";
                return false;
            }

            try
            {
                var bgra = IsBgraFormat(backBufferFormat);
                var dstBase = (byte*)mapped.Data;
                var barX = (frameTick * 6) % Math.Max(1u, backBufferWidth);
                var stepY = Math.Max(1u, backBufferHeight);
                var stepX = Math.Max(1u, backBufferWidth);

                for (uint y = 0; y < backBufferHeight; y++)
                {
                    var row = (uint*)(dstBase + (nuint)y * mapped.RowPitch);
                    var gBase = (byte)((y * 180) / stepY + 24);
                    var isGridY = (y & 63) == 0;

                    for (uint x = 0; x < backBufferWidth; x++)
                    {
                        byte r, g, b;
                        if (x >= barX && x < barX + 16)
                        {
                            r = 255;
                            g = 220;
                            b = 64;
                        }
                        else if (isGridY || (x & 63) == 0)
                        {
                            r = 90;
                            g = 175;
                            b = 225;
                        }
                        else
                        {
                            r = (byte)((x * 160) / stepX + 18);
                            g = gBase;
                            b = (byte)(95 + ((x + y + frameTick * 2) & 63));
                        }

                        row[x] = bgra
                            ? (0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b)
                            : (0xFF000000u | ((uint)b << 16) | ((uint)g << 8) | r);
                    }
                }
            }
            finally
            {
                Unmap(deviceContext, texture);
            }

            CopySubresourceRegion(deviceContext, backBuffer, 0, 0, texture, backBufferWidth, backBufferHeight);
            return true;
        }

        public void ReleaseTexture()
        {
            if (texture != 0)
            {
                Release(texture);
                texture = 0;
            }
            width = 0;
            height = 0;
            format = 0;
        }

        public void Dispose() => ReleaseTexture();
    }
}
