#!/bin/bash
set -eu
CACHE_DIR="${XIV_ASSET_CACHE_DIR:-/home/azurice/Files/_ffxiv/.xiv-ue-cache}"
VK_PSO_DIR="${CACHE_DIR}/vk-pso"
mkdir -p "$CACHE_DIR" "$VK_PSO_DIR"
export XIV_ASSET_CACHE_DIR="$CACHE_DIR"
export __GL_SHADER_DISK_CACHE=1
export __GL_SHADER_DISK_CACHE_SKIP_CLEANUP=1
export __GL_SHADER_DISK_CACHE_PATH="$VK_PSO_DIR"
export MESA_SHADER_CACHE_DIR="$VK_PSO_DIR"
export MESA_DISK_CACHE_SINGLE_FILE=0
exec ue-runtime "$RL_UE_EXE" /Game/XivBridge/DynamicPier \
    -XivBridge "-XivBridgePort=${RL_PORT:-47162}" "-XivSettingsPort=${RL_SETTINGS_PORT:-47164}" "-XivCacheDir=$CACHE_DIR" "-XivProfile=$RL_PROFILE" "-XivGameDir=$GAME" "-AbsLog=$RUN/ue.log" \
    -RenderOffscreen -windowed -ForceRes -ResX="$RL_WIDTH" -ResY="$RL_HEIGHT" \
    -vulkan -Unattended -NoSound -DDC=FiendwaterLocalDDC -NoZenAutoLaunch \
    "-XivInitialFPS=${RL_FPS:-120}" "-ExecCmds=DisableAllScreenMessages"
