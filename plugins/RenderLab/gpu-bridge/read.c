#define COBJMACROS
#define INITGUID
#include <windows.h>
#include <d3d11.h>
#include <dxgi.h>
#include <stdio.h>
#include <stdint.h>
#include <stdlib.h>
#define CHECK(x)                                                                                           \
    do {                                                                                                   \
        HRESULT hr = (x);                                                                                  \
        if (FAILED(hr)) {                                                                                  \
            fprintf(stderr, "D3D11 line %d HRESULT %08x\n", __LINE__, (unsigned)hr);                       \
            return 1;                                                                                      \
        }                                                                                                  \
    } while (0)
int main(int argc, char **argv) {
    if (argc != 2)
        return 2;
    ID3D11Device *d = NULL;
    ID3D11DeviceContext *c = NULL;
    CHECK(D3D11CreateDevice(NULL, D3D_DRIVER_TYPE_HARDWARE, NULL, 0, NULL, 0, D3D11_SDK_VERSION, &d, NULL,
                            &c));
    ID3D11Texture2D *src = NULL, *dst = NULL;
    CHECK(ID3D11Device_OpenSharedResource(d, (HANDLE)(uintptr_t)strtoull(argv[1], NULL, 16),
                                          &IID_ID3D11Texture2D, (void **)&src));
    D3D11_TEXTURE2D_DESC desc;
    ID3D11Texture2D_GetDesc(src, &desc);
    if (desc.Format != DXGI_FORMAT_R8G8B8A8_UNORM || desc.Width > 8192 || desc.Height > 8192 ||
        desc.MipLevels != 1 || desc.ArraySize != 1)
        return 3;
    desc.Usage = D3D11_USAGE_STAGING;
    desc.BindFlags = desc.MiscFlags = 0;
    desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    CHECK(ID3D11Device_CreateTexture2D(d, &desc, NULL, &dst));
    ID3D11DeviceContext_CopyResource(c, (ID3D11Resource *)dst, (ID3D11Resource *)src);
    D3D11_MAPPED_SUBRESOURCE m;
    CHECK(ID3D11DeviceContext_Map(c, (ID3D11Resource *)dst, 0, D3D11_MAP_READ, 0, &m));
    for (unsigned y = 0; y < desc.Height; y++)
        if (fwrite((char *)m.pData + y * m.RowPitch, 4, desc.Width, stdout) != desc.Width)
            return 4;
    ID3D11DeviceContext_Unmap(c, (ID3D11Resource *)dst, 0);
    ID3D11Texture2D_Release(src);
    ID3D11Texture2D_Release(dst);
    ID3D11DeviceContext_Release(c);
    ID3D11Device_Release(d);
    return 0;
}
