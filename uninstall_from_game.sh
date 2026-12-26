#!/usr/bin/env bash
set -euo pipefail

DEFAULT_GAME_DIR="/home/litiansuo/Data-SSD/SteamLibrary/steamapps/common/Lifeslide"
REMOVE_ALL=false

if [[ "${1:-}" == "--all" ]]; then
  REMOVE_ALL=true
  shift
fi

GAME_DIR="${1:-${LIFESLIDE_DIR:-$DEFAULT_GAME_DIR}}"

if [[ ! -f "$GAME_DIR/Lifeslide.exe" ]]; then
  echo "ERROR: Lifeslide.exe not found at: $GAME_DIR" >&2
  exit 1
fi

rm -rf "$GAME_DIR/BepInEx/plugins/LifeslideGPWS"
rm -f "$GAME_DIR/BepInEx/config/com.lifeslide.gpws.cfg"
echo "Removed LifeslideGPWS plugin and config."

if [[ "$REMOVE_ALL" == true ]]; then
  rm -rf "$GAME_DIR/BepInEx"
  rm -f "$GAME_DIR/winhttp.dll" "$GAME_DIR/doorstop_config.ini" "$GAME_DIR/.doorstop_version" "$GAME_DIR/changelog.txt"
  echo "Removed BepInEx loader files as well."
  echo "You can also clear WINEDLLOVERRIDES=\"winhttp=n,b\" from Steam launch options."
fi
