#define COBJMACROS
#define INITGUID
#include <windows.h>
#include <d3d11_3.h>
#include <dlfcn.h>
#include <stdint.h>
#include <stdio.h>
#include "protocol.h"
#define CHECK(x)                                                                                        \
    do {                                                                                                \
        if (!(x)) {                                                                                     \
            fprintf(stderr, "failed %s:%d %s\n", __FILE__, __LINE__, #x);                               \
            exit(1);                                                                                    \
        }                                                                                               \
    } while (0)
#define HR(x)                                                                                           \
    do {                                                                                                \
        HRESULT result = (x);                                                                           \
        if (FAILED(result)) {                                                                           \
            fprintf(stderr, "failed %s: %08x\n", #x, (unsigned)result);                                 \
            exit(1);                                                                                    \
        }                                                                                               \
    } while (0)
#define LOAD(name)                                                                                      \
    __typeof__(&name) name##Fn = dlsym(module, #name);                                                  \
    CHECK(name##Fn)
extern uint64_t importImage(unsigned, unsigned);
extern void recordTransfers(unsigned);
extern void acquireImage(void), releaseImage(void), completeFrame(void), closeImage(void);

// IDXGIVkInteropDevice1 and IDXGIVkInteropSurface from DXVK dxgi_interfaces.h.
typedef struct {
    IUnknownVtbl base;
    void(STDMETHODCALLTYPE *handles)(void *, void *, void *, void *);
    void(STDMETHODCALLTYPE *queue)(void *, void *, void *);
    void(STDMETHODCALLTYPE *transition)(void *, void *, void *, int, int);
    void(STDMETHODCALLTYPE *flush)(void *);
    void(STDMETHODCALLTYPE *lock)(void *);
    void(STDMETHODCALLTYPE *unlock)(void *);
    void(STDMETHODCALLTYPE *getQueue)(void *, void **, uint32_t *, uint32_t *);
    HRESULT(STDMETHODCALLTYPE *wrap)(void *, const D3D11_TEXTURE2D_DESC1 *, uint64_t,
                                     ID3D11Texture2D **);
} Interop;
typedef struct {
    IUnknownVtbl base;
    HRESULT(STDMETHODCALLTYPE *device)(void *, void **);
    HRESULT(STDMETHODCALLTYPE *info)(void *, uint64_t *, uint32_t *, void *);
} Surface;
static const GUID iidDevice = {
    0xe2ef5fa5, 0xdc21, 0x4af7, {0x90, 0xc4, 0xf6, 0x7e, 0xf6, 0xa0, 0x93, 0x24}};
static const GUID iidSurface = {
    0x5546cf8c, 0x77e7, 0x4341, {0xb0, 0x5d, 0x8d, 0x4d, 0x50, 0x00, 0xe7, 0x7d}};
int main(int argc, char **argv) {
    setbuf(stdout, NULL);
    ID3D11Device *d = NULL;
    ID3D11DeviceContext *ctx = NULL;
    const int present = argc == 2, verify = !present || !strcmp(argv[1], "--window");
    HWND window = NULL;
    IDXGISwapChain *swap = NULL;
    if (present) {
        window = CreateWindowExA(WS_EX_NOACTIVATE, "STATIC", "RenderLab GPU sharing test",
                                 WS_OVERLAPPEDWINDOW, CW_USEDEFAULT, CW_USEDEFAULT, 900, 390, NULL, NULL,
                                 NULL, NULL);
        CHECK(window);
        ShowWindow(window, SW_SHOWNOACTIVATE);
        DXGI_SWAP_CHAIN_DESC sc = {0};
        sc.BufferDesc.Width = WIDTH;
        sc.BufferDesc.Height = HEIGHT;
        sc.BufferDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        sc.SampleDesc.Count = 1;
        sc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        sc.BufferCount = 2;
        sc.OutputWindow = window;
        sc.Windowed = TRUE;
        sc.SwapEffect = DXGI_SWAP_EFFECT_DISCARD;
        HR(D3D11CreateDeviceAndSwapChain(NULL, D3D_DRIVER_TYPE_HARDWARE, NULL, 0, NULL, 0,
                                         D3D11_SDK_VERSION, &sc, &swap, &d, NULL, &ctx));
    } else
        HR(D3D11CreateDevice(NULL, D3D_DRIVER_TYPE_HARDWARE, NULL, 0, NULL, 0, D3D11_SDK_VERSION, &d,
                             NULL, &ctx));
    Interop **api = NULL;
    HR(ID3D11Device_QueryInterface(d, &iidDevice, (void **)&api));
    void *module = dlopen(getenv("RENDERLAB_LAYER"), RTLD_NOW | RTLD_NOLOAD);
    if (!module) {
        fprintf(stderr, "No native Vulkan layer: %s\n", dlerror());
        return 1;
    }
    LOAD(importImage);
    LOAD(recordTransfers);
    LOAD(acquireImage);
    LOAD(releaseImage);
    LOAD(completeFrame);
    LOAD(closeImage);
    uint32_t index = 0, family = 0;
    void *queue = NULL;
    (*api)->getQueue(api, &queue, &index, &family);
    printf("DXVK queue family %u index %u\n", family, index);
    uint64_t image = importImageFn(family, index);
    ID3D11Texture2D *texture = NULL, *target = NULL, *staging = NULL;
    D3D11_TEXTURE2D_DESC1 desc = {WIDTH,
                                  HEIGHT,
                                  1,
                                  1,
                                  DXGI_FORMAT_R8G8B8A8_UNORM,
                                  {1, 0},
                                  D3D11_USAGE_DEFAULT,
                                  D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE,
                                  0,
                                  0,
                                  D3D11_TEXTURE_LAYOUT_UNDEFINED};
    HR((*api)->wrap(api, &desc, image, &texture));
    Surface **surface = NULL;
    HR(ID3D11Texture2D_QueryInterface(texture, &iidSurface, (void **)&surface));
    uint32_t layout = 0;
    uint64_t wrapped = 0;
    HR((*surface)->info(surface, &wrapped, &layout, NULL));
    CHECK(wrapped == image);
    printf("wrapped VkImage, layout=%u\n", layout);
    recordTransfersFn(layout);
    D3D11_TEXTURE2D_DESC td;
    ID3D11Texture2D_GetDesc(texture, &td);
    if (swap)
        HR(IDXGISwapChain_GetBuffer(swap, 0, &IID_ID3D11Texture2D, (void **)&target));
    else
        HR(ID3D11Device_CreateTexture2D(d, &td, NULL, &target));
    td.Usage = D3D11_USAGE_STAGING;
    td.BindFlags = 0;
    td.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    if (verify)
        HR(ID3D11Device_CreateTexture2D(d, &td, NULL, &staging));
    (*api)->flush(api);
    for (unsigned frame = 1; frame <= FRAMES; frame++) {
        (*api)->lock(api);
        acquireImageFn();
        (*api)->unlock(api);
        ID3D11DeviceContext_CopyResource(ctx, (ID3D11Resource *)target, (ID3D11Resource *)texture);
        (*api)->flush(api);
        (*api)->lock(api);
        releaseImageFn();
        (*api)->unlock(api);
        completeFrameFn();
        if (verify) {
            // Check the D3D11 destination, before Present when using a swap chain.
            ID3D11DeviceContext_CopyResource(ctx, (ID3D11Resource *)staging, (ID3D11Resource *)target);
            D3D11_MAPPED_SUBRESOURCE m;
            HR(ID3D11DeviceContext_Map(ctx, (ID3D11Resource *)staging, 0, D3D11_MAP_READ, 0, &m));
            unsigned bad = 0;
            for (unsigned y = 0; y < HEIGHT; y++) {
                const uint32_t *row = (const uint32_t *)((const char *)m.pData + y * m.RowPitch);
                for (unsigned x = 0; x < WIDTH; x++) {
                    uint32_t expected = (x >= BAND_X(frame) && x < BAND_X(frame) + BAND)
                                            ? FOREGROUND(frame)
                                            : BACKGROUND(frame);
                    if (row[x] != expected) {
                        if (!bad)
                            fprintf(stderr, "frame %u (%u,%u) got %08x expected %08x\n", frame, x, y,
                                    row[x], expected);
                        bad++;
                    }
                }
            }
            ID3D11DeviceContext_Unmap(ctx, (ID3D11Resource *)staging, 0);
            if (bad || frame == 1 || frame % 16 == 0)
                printf("frame=%u checked=%d mismatches=%u\n", frame, WIDTH * HEIGHT, bad);
            CHECK(!bad);
        }
        if (swap) {
            MSG msg;
            while (PeekMessageA(&msg, NULL, 0, 0, PM_REMOVE)) {
                TranslateMessage(&msg);
                DispatchMessageA(&msg);
            }
            CHECK(IDXGISwapChain_Present(swap, 1, 0) == S_OK);
        }
    }
    printf("frames=%d presented=%d verified=%d\n", FRAMES, present ? FRAMES : 0, verify ? FRAMES : 0);
    if (staging)
        ID3D11Texture2D_Release(staging);
    ID3D11Texture2D_Release(target);
    if (swap)
        IDXGISwapChain_Release(swap);
    if (window)
        DestroyWindow(window);
    (*surface)->base.Release((IUnknown *)surface);
    ID3D11Texture2D_Release(texture);
    (*api)->flush(api);
    closeImageFn();
    (*api)->base.Release((IUnknown *)api);
    ID3D11DeviceContext_Release(ctx);
    ID3D11Device_Release(d);
    dlclose(module);
    return 0;
}
