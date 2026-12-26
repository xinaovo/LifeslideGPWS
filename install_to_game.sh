#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DEFAULT_GAME_DIR="/home/litiansuo/Data-SSD/SteamLibrary/steamapps/common/Lifeslide"
GAME_DIR="${1:-${LIFESLIDE_DIR:-$DEFAULT_GAME_DIR}}"
BEPINEX_SRC="$ROOT_DIR/third_party/bepinex_win_x64"
MOD_SRC="$ROOT_DIR/dist/BepInEx/plugins/LifeslideGPWS"

if [[ ! -f "$GAME_DIR/Lifeslide.exe" ]]; then
  echo "ERROR: Lifeslide.exe not found at: $GAME_DIR" >&2
  echo "Pass your Lifeslide directory as an argument or set LIFESLIDE_DIR." >&2
  exit 1
fi

if [[ ! -f "$MOD_SRC/LifeslideGPWS.dll" ]]; then
  echo "LifeslideGPWS.dll not built yet; running build.sh..."
  "$ROOT_DIR/build.sh" "$GAME_DIR"
fi

if [[ ! -d "$GAME_DIR/BepInEx/core" ]]; then
  echo "Installing BepInEx 5 (win_x64) into $GAME_DIR ..."
  cp -rn "$BEPINEX_SRC"/* "$GAME_DIR/"
else
  echo "BepInEx already present in $GAME_DIR (keeping existing config)."
fi

echo "Installing LifeslideGPWS plugin into $GAME_DIR/BepInEx/plugins/LifeslideGPWS ..."
mkdir -p "$GAME_DIR/BepInEx/plugins/LifeslideGPWS/sounds"
# Remove legacy flat WAV files from v1.0 layout so only pack subfolders exist
rm -f "$GAME_DIR/BepInEx/plugins/LifeslideGPWS/sounds/"*.wav
cp -r "$MOD_SRC"/* "$GAME_DIR/BepInEx/plugins/LifeslideGPWS/"

# Refresh config with new calmer v1.1 defaults if user wants: preserve existing cfg by default
if [[ "${RESET_CONFIG:-0}" == "1" ]]; then
  rm -f "$GAME_DIR/BepInEx/config/com.lifeslide.gpws.cfg"
  echo "Cleared existing com.lifeslide.gpws.cfg (new v1.1 calmer defaults will generate on next launch)."
fi

cat <<'EOF'

Installed successfully!

IMPORTANT (Proton / Steam on CachyOS):
  In Steam -> Right-click Lifeslide -> Properties -> General -> Launch Options:
    WINEDLLOVERRIDES="winhttp=n,b" %command%

In-game hotkeys:
  F5  : Cycle autopilot visualization (Full / Minimal / Always / Off)
  F6  : Toggle smart terrain-navigating autopilot ON / OFF
  F7  : Mute / Unmute GPWS audio
  F8  : Toggle compact cockpit telemetry HUD
  F9  : Play sample callout from active pack and log live telemetry
  F10 : Switch warning audio set (airbus_a220 / modern_boeing / honeywell_mk8 / synth)

Config file (generated after first launch):
  BepInEx/config/com.lifeslide.gpws.cfg
Custom sound packs (add any subfolder with *.wav files):
  BepInEx/plugins/LifeslideGPWS/sounds/<pack_name>/
EOF
