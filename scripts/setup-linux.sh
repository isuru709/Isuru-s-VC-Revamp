#!/usr/bin/env bash
# Ubuntu/Debian source-build prerequisites. Published apps do not need the SDK.
# Hybrid Automatic may use private or verified system media tools.
set -euo pipefail
export PATH="$HOME/.dotnet:$PATH"
has_cmd() { command -v "$1" >/dev/null 2>&1; }
if ! has_cmd apt-get || ! has_cmd dpkg-query; then
  echo "This setup script is for APT-based Ubuntu/Debian systems. Install native desktop libraries and .NET 10 using your distro instructions."
  exit 1
fi
packages=(ca-certificates curl tar pciutils libnotify-bin libx11-6 libice6 libsm6 libfontconfig1 libgl1 libxkbcommon0 libxrandr2 libxcursor1 libxi6 libxext6)
missing=()
for package in "${packages[@]}"; do
  if ! dpkg-query -W -f='${Status}' "$package" 2>/dev/null | grep -qx 'install ok installed'; then
    missing+=("$package")
  fi
done
if (( ${#missing[@]} > 0 )); then
  echo "Installing missing OS packages: ${missing[*]}"
  sudo apt-get update
  sudo apt-get install -y "${missing[@]}"
fi
if ! dotnet --list-sdks 2>/dev/null | grep -q '^10\.'; then
  sudo apt-get update
  if apt-cache show dotnet-sdk-10.0 >/dev/null 2>&1; then
    sudo apt-get install -y dotnet-sdk-10.0
  else
    echo "ERROR: .NET 10 SDK is unavailable in the configured APT repositories."
    echo "Follow https://learn.microsoft.com/dotnet/core/install/linux for your distro, then rerun this script."
    exit 1
  fi
fi
if ! dotnet --list-sdks 2>/dev/null | grep -q '^10\.'; then
  echo "ERROR: .NET 10 SDK is not visible. Check PATH and rerun."
  exit 1
fi
cat <<'MSG'
=== Build prerequisites ready ===
In your terminal, run: export PATH="$HOME/.dotnet:$PATH"
Then follow README.md to restore, build and run.
Launch the GUI as a normal desktop user (never sudo).
05 Tools & Plugins -> Dependencies: select Hybrid Automatic and Check Status.
FFmpeg Compatibility: Detect Best Build / Auto-Search & Test Best / Install Compatible FFmpeg.
Dependencies: Install All Required Tools or Update All Tools (excludes FFmpeg/FFprobe).
mpv Plugins: install and enable uosc for key-free subtitle search.
GPU drivers are OS-specific; see the README and docs/GPU-TROUBLESHOOTING.md.
MSG
