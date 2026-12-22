#!/usr/bin/env bash
# Ubuntu/Debian build-prerequisite & OS-library setup for Isuru's VC (https://isuruhub.us).
# Isuru's VC manages its own PRIVATE copies of FFmpeg, FFprobe, yt-dlp, Deno, mpv, Python,
# ffsubsync, uosc, and thumbfast inside ~/.config/IsuruVC/tools/ — you do NOT need to install
# system media applications manually!
# This script only checks/installs minimal Linux GUI/graphics libraries and .NET 10 SDK (for building from source).
set -euo pipefail

export PATH="$HOME/.dotnet:$PATH"
has_cmd() { command -v "$1" >/dev/null 2>&1; }

echo "=== Inspecting Linux OS libraries & .NET 10 SDK (source builds) ==="
missing_os=()
has_cmd curl || missing_os+=(curl)
has_cmd tar || missing_os+=(tar)
has_cmd lspci || missing_os+=(pciutils)
has_cmd notify-send || missing_os+=(libnotify-bin)

if (( ${#missing_os[@]} > 0 )); then
  command -v apt-get >/dev/null || {
    echo "Install missing OS utilities with your distro package manager: ${missing_os[*]}"
    exit 1
  }
  echo "Installing minimal Linux OS utilities/libraries: ${missing_os[*]}"
  sudo apt-get update
  sudo apt-get install -y "${missing_os[@]}" ca-certificates libx11-6 libice6 libsm6 libfontconfig1 libgl1
else
  echo "OK: Required Linux OS utilities are already present (no sudo required)."
fi

if ! dotnet --list-sdks 2>/dev/null | grep -q '^10\.'; then
  if has_cmd apt-cache && apt-cache show dotnet-sdk-10.0 >/dev/null 2>&1; then
    echo "Installing .NET 10 SDK (only required when building from source)..."
    sudo apt-get install -y dotnet-sdk-10.0
  else
    echo "NOTICE: .NET 10 SDK not found (only required to build from source; published artifacts are self-contained)."
    echo "        Install from https://dotnet.microsoft.com/download/dotnet/10.0"
  fi
else
  echo "OK: .NET 10 SDK already installed."
fi

cat <<'MSG'

=== Clean-Machine Private Media Setup ===
You do NOT need to install system ffmpeg, yt-dlp, deno, mpv, python, or ffsubsync!
Launch Isuru's VC and open '05 Tools & Plugins':
  Step 1: FFmpeg Compatibility -> Click 'Install Compatible FFmpeg' (private verified build)
  Step 2: Click 'Update All Tools' in the top-right header to install private yt-dlp, Deno, mpv & plugins.
Optional Linux GPU hardware drivers (OS-level drivers only):
  Intel: sudo apt install intel-media-va-driver
  AMD  : sudo apt install mesa-va-drivers
MSG


