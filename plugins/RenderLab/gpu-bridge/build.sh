#!/bin/sh
set -eu
cp layer.json "$RUN/"
winegcc -m64 -o "$RUN/owner.exe" owner.c -ld3d11 -ldxgi -ldxguid
winegcc -m64 -o "$RUN/read.exe" read.c -ld3d11 -ldxgi -ldxguid
g++ -I"$VKINC" -std=c++17 -O2 -pthread -fPIC -shared -Wl,-Bsymbolic layer.cpp -o "$RUN/layer.new"
mv "$RUN/layer.new" "$RUN/layer.so"
