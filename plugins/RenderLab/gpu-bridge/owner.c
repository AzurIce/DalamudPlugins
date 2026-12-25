#define COBJMACROS
#define INITGUID
#include <windows.h>
#include <d3d11.h>
#include <dxgi.h>
#include <stdio.h>
#include <stdlib.h>
#include <stdint.h>

#define MAX_SLOTS 3

#define CHECK(x)                                                                                           \
    do {                                                                                                   \
        HRESULT hr = (x);                                                                                  \
        if (FAILED(hr)) {                                                                                  \
            fprintf(stderr, "D3D11 line %d HRESULT %08x\n", __LINE__, (unsigned)hr);                       \
            return 1;                                                                                      \
        }                                                                                                  \
    } while (0)

static void release_slots(ID3D11Texture2D **textures, IDXGIResource **resources, HANDLE *handles,
                          unsigned count, ID3D11DeviceContext *c, ID3D11Query *q) {
    for (unsigned i = 0; i < count; i++) {
        if (resources[i]) {
            IDXGIResource_Release(resources[i]);
            resources[i] = NULL;
        }
        if (textures[i]) {
            ID3D11Texture2D_Release(textures[i]);
            textures[i] = NULL;
        }
        handles[i] = NULL;
    }
    if (c && q) {
        ID3D11DeviceContext_End(c, (ID3D11Asynchronous *)q);
        ID3D11DeviceContext_Flush(c);
        while (ID3D11DeviceContext_GetData(c, (ID3D11Asynchronous *)q, NULL, 0, 0) == S_FALSE)
            Sleep(1);
    }
}

static int create_slots(ID3D11Device *d, ID3D11DeviceContext *c, ID3D11Query *q,
                        unsigned w, unsigned h, unsigned count,
                        ID3D11Texture2D **textures, IDXGIResource **resources, HANDLE *handles) {
    release_slots(textures, resources, handles, MAX_SLOTS, c, q);
    D3D11_TEXTURE2D_DESC desc = {w,
                                 h,
                                 1,
                                 1,
                                 DXGI_FORMAT_R8G8B8A8_UNORM,
                                 {1, 0},
                                 D3D11_USAGE_DEFAULT,
                                 D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE,
                                 0,
                                 D3D11_RESOURCE_MISC_SHARED};
    for (unsigned i = 0; i < count; i++) {
        CHECK(ID3D11Device_CreateTexture2D(d, &desc, NULL, &textures[i]));
        CHECK(ID3D11Texture2D_QueryInterface(textures[i], &IID_IDXGIResource, (void **)&resources[i]));
        CHECK(IDXGIResource_GetSharedHandle(resources[i], &handles[i]));
        if (!handles[i] || handles[i] == INVALID_HANDLE_VALUE) {
            release_slots(textures, resources, handles, MAX_SLOTS, c, q);
            return 3;
        }
    }
    ID3D11DeviceContext_End(c, (ID3D11Asynchronous *)q);
    ID3D11DeviceContext_Flush(c);
    HRESULT result;
    while ((result = ID3D11DeviceContext_GetData(c, (ID3D11Asynchronous *)q, NULL, 0, 0)) == S_FALSE)
        Sleep(1);
    CHECK(result);

    printf("ready %u", count);
    for (unsigned i = 0; i < count; i++)
        printf(" %llx", (unsigned long long)(uintptr_t)handles[i]);
    printf("\n");
    fflush(stdout);
    return 0;
}

int main(int argc, char **argv) {
    if (argc < 3 || argc > 4)
        return 2;
    unsigned w = (unsigned)atoi(argv[1]), h = (unsigned)atoi(argv[2]);
    unsigned count = argc == 4 ? (unsigned)atoi(argv[3]) : MAX_SLOTS;
    if (!w || !h || w > 8192 || h > 8192 || count == 0 || count > MAX_SLOTS)
        return 2;

    ID3D11Device *d = NULL;
    ID3D11DeviceContext *c = NULL;
    CHECK(D3D11CreateDevice(NULL, D3D_DRIVER_TYPE_HARDWARE, NULL, 0, NULL, 0, D3D11_SDK_VERSION, &d, NULL,
                            &c));

    ID3D11Query *q = NULL;
    D3D11_QUERY_DESC qd = {D3D11_QUERY_EVENT, 0};
    CHECK(ID3D11Device_CreateQuery(d, &qd, &q));

    ID3D11Texture2D *textures[MAX_SLOTS] = {NULL};
    IDXGIResource *resources[MAX_SLOTS] = {NULL};
    HANDLE handles[MAX_SLOTS] = {NULL};

    int rc = create_slots(d, c, q, w, h, count, textures, resources, handles);
    if (rc != 0) {
        ID3D11Query_Release(q);
        ID3D11DeviceContext_Release(c);
        ID3D11Device_Release(d);
        return rc;
    }

    while (GetFileAttributesA("stop") == INVALID_FILE_ATTRIBUTES) {
        if (GetFileAttributesA("resize") != INVALID_FILE_ATTRIBUTES) {
            FILE *rf = fopen("resize", "r");
            unsigned nw = 0, nh = 0;
            if (rf) {
                if (fscanf(rf, "%u %u", &nw, &nh) != 2) {
                    nw = nh = 0;
                }
                fclose(rf);
            }
            DeleteFileA("resize");
            if (nw > 0 && nh > 0 && nw <= 8192 && nh <= 8192) {
                rc = create_slots(d, c, q, nw, nh, count, textures, resources, handles);
                if (rc != 0)
                    break;
            }
        }
        Sleep(50);
    }

    release_slots(textures, resources, handles, MAX_SLOTS, c, q);
    ID3D11Query_Release(q);
    ID3D11DeviceContext_Release(c);
    ID3D11Device_Release(d);
    return rc;
}
