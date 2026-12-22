#!/usr/bin/env bash
# Ubuntu/Debian idempotent dependency setup for Isuru's VC (https://isuruhub.us).
# Inspects existing working tools first, avoids blindly replacing working FFmpeg installations,
# skips sudo when all required binaries are already present (supports offline use),
# and checks for mismatched FFmpeg / FFprobe pairs.
set -euo pipefail

export PATH="$HOME/.dotnet:$HOME/.local/bin:$HOME/.deno/bin:$PATH"

echo "=== Inspecting existing media & build tools ==="
has_cmd() { command -v "$1" >/dev/null 2>&1; }

check_ffmpeg_pair() {
  if has_cmd ffmpeg && has_cmd ffprobe; then
    local ff_dir fp_dir ff_ver fp_ver
    ff_dir="$(dirname "$(readlink -f "$(command -v ffmpeg)")")"
    fp_dir="$(dirname "$(readlink -f "$(command -v ffprobe)")")"
    ff_ver="$(ffmpeg -version 2>/dev/null | head -n1 | awk '{print $3}')"
    fp_ver="$(ffprobe -version 2>/dev/null | head -n1 | awk '{print $3}')"
    if [[ "$ff_dir" != "$fp_dir" || "$ff_ver" != "$fp_ver" ]]; then
      echo "WARNING: Mismatched FFmpeg ($ff_ver in $ff_dir) and FFprobe ($fp_ver in $fp_dir)!"
      echo "         Repair via 'sudo apt-get install --reinstall ffmpeg' or select a paired build in Tools & Plugins."
      return 1
    fi
    echo "OK: Existing paired FFmpeg + FFprobe ($ff_ver) found at $ff_dir — preserving working installation."
    return 0
  fi
  return 1
}

missing_apt=()
if ! check_ffmpeg_pair; then missing_apt+=(ffmpeg); fi
has_cmd mpv || missing_apt+=(mpv)
has_cmd curl || missing_apt+=(curl)
has_cmd unzip || missing_apt+=(unzip)
has_cmd pipx || missing_apt+=(pipx)
has_cmd python3 || missing_apt+=(python3)
has_cmd lspci || missing_apt+=(pciutils)
has_cmd notify-send || missing_apt+=(libnotify-bin)

if (( ${#missing_apt[@]} > 0 )); then
  command -v apt-get >/dev/null || {
    echo "Missing system packages (${missing_apt[*]}), and apt-get is unavailable. Install them with your distro package manager."
    exit 1
  }
  echo "Installing missing system packages via apt-get: ${missing_apt[*]}"
  sudo apt-get update
  sudo apt-get install -y "${missing_apt[@]}" ca-certificates libx11-6 libice6 libsm6 libfontconfig1 libgl1
  if apt-cache show vainfo >/dev/null 2>&1 && ! has_cmd vainfo; then
    sudo apt-get install -y vainfo || true
  fi
else
  echo "OK: All required system packages are already installed (no sudo needed)."
fi

if ! dotnet --list-sdks 2>/dev/null | grep -q '^10\.'; then
  if has_cmd apt-cache && apt-cache show dotnet-sdk-10.0 >/dev/null 2>&1; then
    echo "Installing .NET 10 SDK from apt..."
    sudo apt-get install -y dotnet-sdk-10.0
  else
    echo "NOTICE: .NET 10 SDK not found. Install from https://dotnet.microsoft.com/download/dotnet/10.0"
    echo "        or via Microsoft's official dotnet-install.sh script."
  fi
else
  echo "OK: .NET 10 SDK already installed."
fi

if ! has_cmd yt-dlp; then
  if has_cmd pipx; then
    echo "Installing yt-dlp via pipx (user-local, no sudo)..."
    pipx install 'yt-dlp[default]'
  else
    echo "NOTICE: Install yt-dlp via pipx ('pipx install yt-dlp[default]')."
  fi
else
  echo "OK: yt-dlp already installed ($(yt-dlp --version 2>/dev/null || echo 'present')). To upgrade later: pipx upgrade yt-dlp"
fi

if ! has_cmd deno; then
  echo "NOTICE: Deno not found (recommended for modern YouTube support)."
  echo "        Install from https://deno.com or your package manager."
else
  echo "OK: Deno already installed ($(deno --version 2>/dev/null | head -n1))."
fi

cat <<'MSG'

=== Setup Check Summary ===
Export user tool paths if needed:
  export PATH="$HOME/.dotnet:$HOME/.local/bin:$HOME/.deno/bin:$PATH"
Verify all tools:
  bash scripts/check-tools.sh
Manage smart compatible FFmpeg builds & mpv plugins (uosc / thumbfast) safely inside the app under:
  05 Tools & Plugins -> FFmpeg Compatibility & Smart Updates
Optional Linux VAAPI drivers:
  Intel: sudo apt install intel-media-va-driver
  AMD  : sudo apt install mesa-va-drivers
MSG

