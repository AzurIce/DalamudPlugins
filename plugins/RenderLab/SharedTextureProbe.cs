using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Dalamud.Plugin.Services;

namespace RenderLab;

/// <summary>One-shot D3D11 handle test. Never binds a resource or touches the immediate context.</summary>
internal static unsafe class SharedTextureProbe
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetModuleFileNameW(nint module, char* path, uint capacity);

    private static void LogModule(IPluginLog log, string name)
    {
        var module = GetModuleHandleW(name);
        if (module == 0) return;
        const int capacity = 1024;
        char* path = stackalloc char[capacity];
        var length = GetModuleFileNameW(module, path, capacity);
        if (length is 0 or >= capacity) return;
        var file = new string(path, 0, (int)length);
        try
        {
            using var stream = File.OpenRead(file);
            log.Information($"[GPU probe] {file} SHA256={Convert.ToHexString(SHA256.HashData(stream))}");
        }
        catch (Exception e)
        {
            log.Warning($"[GPU probe] {file}: {e.Message}");
        }
    }

    public static string Run(IPluginLog log, nint device, nint backBuffer)
    {
        if (device == 0 || backBuffer == 0) return "D3D11 尚未就绪";
        LogModule(log, "d3d11.dll");
        LogModule(log, "dxgi.dll");
        D3D11Interop.GetTexture2DDesc(backBuffer, out var bb);
        log.Information($"[GPU probe] BackBuffer {bb.Width}x{bb.Height} format={bb.Format} misc=0x{bb.MiscFlags:X}");
        var desc = new D3D11Interop.Texture2DDesc
        {
            Width = 64, Height = 64, MipLevels = 1, ArraySize = 1, Format = bb.Format,
            SampleDesc = new() { Count = 1 },
            BindFlags = 0x28, // RENDER_TARGET | SHADER_RESOURCE
            MiscFlags = 2, // SHARED, legacy handle owned by the resource
        };
        nint texture = 0, resource = 0, opened = 0;
        try
        {
            var dev = *(nint**)device;
            var create = (delegate* unmanaged[Stdcall]<nint, D3D11Interop.Texture2DDesc*, nint, nint*, int>)dev[5];
            var hr = create(device, &desc, 0, &texture);
            if (hr < 0 || texture == 0) return $"CreateTexture2D 0x{hr:X8}";

            var iidResource = new Guid("035f3ab4-482e-4e50-b41f-8a7f8bd8960b");
            var query = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)texture)[0];
            hr = query(texture, &iidResource, &resource);
            if (hr < 0 || resource == 0) return $"IDXGIResource 0x{hr:X8}";

            var getHandle = (delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)resource)[8];
            nint handle = 0;
            hr = getHandle(resource, &handle);
            if (hr < 0 || handle == 0 || handle == -1) return $"GetSharedHandle 0x{hr:X8}，无有效句柄";

            var iidTexture = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
            var open = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)dev[28];
            hr = open(device, handle, &iidTexture, &opened);
            if (hr < 0 || opened == 0) return $"OpenSharedResource 0x{hr:X8}";
            D3D11Interop.GetTexture2DDesc(opened, out var actual);
            if (actual.Width != desc.Width || actual.Height != desc.Height || actual.Format != desc.Format)
                return "共享纹理描述不匹配";
            return $"同设备共享句柄重开成功，{actual.Width}x{actual.Height} DXGI {actual.Format}";
        }
        finally
        {
            D3D11Interop.Release(opened);
            D3D11Interop.Release(resource);
            D3D11Interop.Release(texture);
        }
    }

    // Diagnostic readback only. The producer must finish writing and keep the texture alive.
    public static string ReadSharedFrame(nint device, nint context, nint handle, uint width, uint height, uint format)
    {
        if (device == 0 || context == 0 || width == 0 || height == 0 ||
            !D3D11Interop.IsSupported8BitFormat(format) || (ulong)width * height * 4 > SharedFrameBridge.SlotBytes)
            return "无有效的 8-bit 目标";
        nint opened = 0, staging = 0;
        try
        {
            var dev = *(nint**)device;
            var iid = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
            var open = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)dev[28];
            var hr = open(device, handle, &iid, &opened);
            if (hr < 0 || opened == 0) return $"OpenSharedResource 0x{hr:X8}";
            D3D11Interop.GetTexture2DDesc(opened, out var desc);
            if (desc.Width != width || desc.Height != height || desc.Format != format ||
                desc.SampleDesc.Count != 1 || desc.ArraySize != 1 || desc.MipLevels != 1)
                return $"共享纹理与目标不匹配 {desc.Width}x{desc.Height} DXGI {desc.Format}";
            desc.BindFlags = desc.MiscFlags = 0;
            desc.Usage = 3; // STAGING
            desc.CpuAccessFlags = 0x20000; // READ
            var create = (delegate* unmanaged[Stdcall]<nint, D3D11Interop.Texture2DDesc*, nint, nint*, int>)dev[5];
            hr = create(device, &desc, 0, &staging);
            if (hr < 0 || staging == 0) return $"CreateTexture2D(staging) 0x{hr:X8}";
            D3D11Interop.CopySubresourceRegion(context, staging, 0, 0, opened, width, height);
            var map = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, D3D11Interop.MappedSubresource*, int>)(*(nint**)context)[14];
            D3D11Interop.MappedSubresource mapped = default;
            hr = map(context, staging, 0, 1, 0, &mapped);
            if (hr < 0) return $"Map(READ) 0x{hr:X8}";
            try
            {
                if (mapped.Data == null || mapped.RowPitch < width * 4) return "无效行跨度";
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                for (uint y = 0; y < height; y++)
                    hash.AppendData(new ReadOnlySpan<byte>((byte*)mapped.Data + (nuint)y * mapped.RowPitch, (int)width * 4));
                return $"共享帧 {width}x{height} DXGI {format} SHA256={Convert.ToHexString(hash.GetHashAndReset())}";
            }
            finally { D3D11Interop.Unmap(context, staging); }
        }
        finally
        {
            D3D11Interop.Release(staging);
            D3D11Interop.Release(opened);
        }
    }
}
