#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DEFAULT_GAME_DIR="/home/litiansuo/Data-SSD/SteamLibrary/steamapps/common/Lifeslide"
GAME_DIR="${1:-${LIFESLIDE_DIR:-$DEFAULT_GAME_DIR}}"
MANAGED_DIR="${LIFESLIDE_MANAGED_DIR:-$GAME_DIR/Lifeslide_Data/Managed}"
BEPINEX_CORE="${BEPINEX_CORE_DIR:-$ROOT_DIR/third_party/bepinex_win_x64/BepInEx/core}"
OUT_DIR="$ROOT_DIR/dist/BepInEx/plugins/LifeslideGPWS"
SOUNDS_DIR="$OUT_DIR/sounds"

if ! command -v mcs >/dev/null 2>&1; then
  echo "ERROR: 'mcs' (Mono C# compiler) not found. Run ./install_deps_arch_linux.sh first." >&2
  exit 1
fi

if [[ ! -d "$MANAGED_DIR" ]]; then
  echo "ERROR: Lifeslide Managed directory not found at: $MANAGED_DIR" >&2
  echo "Pass your Lifeslide path as the first argument or set LIFESLIDE_DIR." >&2
  exit 1
fi

if [[ ! -f "$BEPINEX_CORE/BepInEx.dll" ]]; then
  echo "ERROR: BepInEx.dll not found at: $BEPINEX_CORE" >&2
  echo "Download BepInEx 5 win_x64 into third_party/bepinex_win_x64/ first." >&2
  exit 1
fi

if [[ ! -d "$SOUNDS_DIR/airbus_a220" && ! -f "$SOUNDS_DIR/pull_up.wav" ]]; then
  echo "Building GPWS audio packs..."
  if [[ -d "$ROOT_DIR/third_party/real_gpws" ]]; then
    python3 "$ROOT_DIR/build_sound_packs.py"
  else
    python3 "$ROOT_DIR/generate_sounds.py"
  fi
fi

mkdir -p "$OUT_DIR"

echo "Compiling LifeslideGPWS.dll..."
# Compile against the game's own mscorlib/System/UnityEngine/Assembly-CSharp DLLs
# so runtime assembly versions match Unity 2020.3.36f1 exactly.
mcs \
  -target:library \
  -optimize+ \
  -langversion:latest \
  -nostdlib \
  -out:"$OUT_DIR/LifeslideGPWS.dll" \
  -r:"$MANAGED_DIR/mscorlib.dll" \
  -r:"$MANAGED_DIR/System.dll" \
  -r:"$MANAGED_DIR/System.Core.dll" \
  -r:"$MANAGED_DIR/Assembly-CSharp.dll" \
  -r:"$MANAGED_DIR/Dreamteck.Splines.dll" \
  -r:"$MANAGED_DIR/Dreamteck.Utilities.dll" \
  -r:"$MANAGED_DIR/UnityEngine.dll" \
  -r:"$MANAGED_DIR/UnityEngine.CoreModule.dll" \
  -r:"$MANAGED_DIR/UnityEngine.AudioModule.dll" \
  -r:"$MANAGED_DIR/UnityEngine.PhysicsModule.dll" \
  -r:"$MANAGED_DIR/UnityEngine.IMGUIModule.dll" \
  -r:"$MANAGED_DIR/UnityEngine.InputLegacyModule.dll" \
  -r:"$MANAGED_DIR/UnityEngine.TextRenderingModule.dll" \
  -r:"$BEPINEX_CORE/BepInEx.dll" \
  "$ROOT_DIR"/src/*.cs

echo "Build complete:"
ls -lh "$OUT_DIR/LifeslideGPWS.dll"
echo "Sound packs: $(find "$SOUNDS_DIR" -mindepth 1 -maxdepth 1 -type d | sort | xargs -r -n1 basename | paste -sd ', ')"
echo "Total WAV files: $(find "$SOUNDS_DIR" -name '*.wav' | wc -l)"
