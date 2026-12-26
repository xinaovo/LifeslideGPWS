#!/usr/bin/env bash
set -euo pipefail

# Dependencies for building and generating audio for LifeslideGPWS on Arch Linux / CachyOS.
# Most of these may already be installed; --needed skips packages already up to date.
#
# Optional: dotnet-sdk is NOT required because build.sh uses Mono's mcs compiler directly.

PACKAGES=(
  mono
  espeak-ng
  ffmpeg
  python
  unzip
  curl
)

echo "Installing required packages via pacman (with --needed):"
echo "  ${PACKAGES[*]}"
sudo pacman -S --needed "${PACKAGES[@]}"
echo "Done."
