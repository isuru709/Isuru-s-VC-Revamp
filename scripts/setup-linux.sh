#!/usr/bin/env bash
# Ubuntu/Debian only; inspect before running. Uses system package manager and user-local official installers.
set -euo pipefail
command -v apt-get >/dev/null || { echo 'This setup script targets Ubuntu/Debian. Install equivalents on other distributions.'; exit 1; }
sudo apt-get update
sudo apt-get install -y ffmpeg mpv curl ca-certificates unzip pipx python3 libx11-6 libice6 libsm6 libfontconfig1 libgl1 libnotify-bin pciutils vainfo
if ! dotnet --list-sdks 2>/dev/null | grep -q '^10\.'; then
  if apt-cache show dotnet-sdk-10.0 >/dev/null 2>&1; then
    sudo apt-get install -y dotnet-sdk-10.0
  else
    temp=$(mktemp); curl -fL https://dot.net/v1/dotnet-install.sh -o "$temp"
    bash "$temp" --channel 10.0 --install-dir "$HOME/.dotnet"; rm -f "$temp"
  fi
fi
pipx install --force 'yt-dlp[default]'
if ! command -v deno >/dev/null && [[ ! -x "$HOME/.deno/bin/deno" ]]; then
  temp=$(mktemp); curl -fL https://deno.land/install.sh -o "$temp"; sh "$temp"; rm -f "$temp"
fi
cat <<'MSG'
For this terminal, run:
export PATH="$HOME/.dotnet:$HOME/.local/bin:$HOME/.deno/bin:$PATH"
Add that line to ~/.bashrc (or your shell's startup file) if needed.
Then run: bash scripts/check-tools.sh
.NET's native ICU/OpenSSL dependencies may need installation for your distro/version.
For optional Linux VAAPI GPU encoding on Intel/AMD GPUs, install your distro's VA-API driver (e.g., intel-media-va-driver or mesa-va-drivers).
MSG
