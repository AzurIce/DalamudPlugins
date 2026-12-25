#!/usr/bin/env bash
set -euo pipefail
dxvk=$(realpath "${1:?pass a DXVK x64 directory}")
shift
if (( $# > 1 )) || [[ -n "${1:-}" && $1 != --window && $1 != --present ]]; then
    echo 'Expected DXVK_X64 [--window|--present]' >&2
    exit 2
fi
cd "$(dirname "$0")"
if ! pkg-config --exists vulkan && [[ -d /nix/store ]]; then
    for pc in /nix/store/*-vulkan-loader-*-dev/lib/pkgconfig/vulkan.pc; do
        [[ -f $pc ]] || continue
        export PKG_CONFIG_PATH="${pc%/*}${PKG_CONFIG_PATH:+:$PKG_CONFIG_PATH}"
        break
    done
fi
pkg-config --exists vulkan || { echo "Missing Vulkan SDK (vulkan.pc)" >&2; exit 1; }
if [[ -z ${VK_DRIVER_FILES:-} && -f /run/opengl-driver/share/vulkan/icd.d/nvidia_icd.json ]]; then
    export VK_DRIVER_FILES=/run/opengl-driver/share/vulkan/icd.d/nvidia_icd.json
fi
dir=$(mktemp -d /tmp/renderlab-gpu-XXXXXX)
echo "Test directory: $dir"
export WINEPREFIX="$dir/prefix" WINEDEBUG=-all WINEDLLOVERRIDES='mscoree,mshtml=;dxgi,d3d11=n'
export RENDERLAB_SOCKET="$dir/image.sock" RENDERLAB_LAYER="$dir/libRenderLab.so"
cleanup() {
    if [[ -n ${pid:-} ]]; then
        kill "$pid" 2>/dev/null || true
        wait "$pid" 2>/dev/null || true
    fi
    cd /
    if [[ -d $WINEPREFIX ]]; then
        wineserver -k >/dev/null 2>&1 || true
        wineserver -w || true
    fi
    if [[ $dir == /tmp/renderlab-gpu-?????? ]]; then
        find "$dir" -depth -delete
    fi
}
pid=
trap cleanup EXIT
read -ra vk <<< "$(pkg-config --cflags --libs vulkan)"
read -ra ldflags <<< "${LDFLAGS:-}"
if [[ -d /run/current-system && -x /lib64/ld-linux-x86-64.so.2 && -z ${LDFLAGS:-} ]]; then
    ldflags+=("-Wl,--dynamic-linker=/lib64/ld-linux-x86-64.so.2")
fi
g++ -O2 -std=c++17 producer.cpp "${ldflags[@]}" "${vk[@]}" -o "$dir/producer"
g++ -O2 -std=c++17 -fPIC -shared layer.cpp "${vk[@]}" -o "$RENDERLAB_LAYER"
winegcc -O2 -m64 -o "$dir/consumer.exe" consumer.c -luser32 -ld3d11 -ldxgi -ldxguid -ldl
cd "$dir"
cp "$dxvk"/{dxgi,d3d11}.dll .
cat > layer.json <<JSON
{"file_format_version":"1.2.0","layer":{"name":"VK_LAYER_RENDERLAB_test","type":"GLOBAL","library_path":"$RENDERLAB_LAYER","api_version":"1.3.0","implementation_version":"1","description":"RenderLab external image test"}}
JSON
timeout 60 ./producer &
pid=$!
for i in {1..100}; do [[ -S $RENDERLAB_SOCKET ]] && break; sleep 0.05; done
[[ -S $RENDERLAB_SOCKET ]]
VK_LAYER_PATH="$dir" VK_INSTANCE_LAYERS=VK_LAYER_RENDERLAB_test timeout 45 ./consumer.exe "$@"
wait "$pid"
pid=
