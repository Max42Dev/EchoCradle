#!/usr/bin/env bash
# Quick built-player check (~10 min): is the LLM loaded during play? Chat, travel to a prepared
# neighbour with one model dropped (one generation behind the loading screen), chat twice.
# Usage: run_quick.sh <save-folder (full path)> <out-dir>   (from the repo root; Editor closed)
set -u
slot="$1"; load=(); [ "$slot" != new ] && load=(--scene-asset-smoke-load "$slot"); out="$(cd "$(dirname "$2")" && pwd)/$(basename "$2")"
mkdir -p "$out"
# Resource sampler: GPU memory and free RAM every 10 s while the player runs.
(
  echo "utc,gpu_used_mib,free_ram_mib" > "$out/resources.csv"
  while [ ! -f "$out/.done" ]; do
    gpu=$(nvidia-smi --query-gpu=memory.used --format=csv,noheader,nounits | head -1)
    ram=$(powershell -NoProfile -Command "[int]((Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory/1024)")
    echo "$(date -u +%H:%M:%S),$gpu,$ram" >> "$out/resources.csv"
    sleep 10
  done
) &
sampler=$!
export ECHOCRADLE_TEXT_DEBUG_DIR="$(cygpath -w "$out")"
export ECHOCRADLE_SERVICE_LOG="$(cygpath -w "$out")\service.log"
start=$(date +%s)
# Windowed (1280x720) so the desktop stays visible while it runs.
Unity/Builds/Windows/EchoCradle.exe -screen-fullscreen 0 -screen-width 1280 -screen-height 720 --scene-asset-smoke --scene-asset-smoke-quick \
  "${load[@]}" --scene-asset-smoke-output "$(cygpath -w "$out")" \
  --quit-after-smoke -logFile "$(cygpath -w "$out/player.log")"
echo "player exit=$? after $(( $(date +%s) - start )) s"
touch "$out/.done"; wait $sampler; rm -f "$out/.done"
