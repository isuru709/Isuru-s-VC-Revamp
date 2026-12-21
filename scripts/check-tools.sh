#!/usr/bin/env bash
set -u
export PATH="$HOME/.dotnet:$HOME/.local/bin:$HOME/.deno/bin:$PATH"
missing=0
for name in dotnet ffmpeg ffprobe yt-dlp deno mpv; do
  if command -v "$name" >/dev/null; then
    printf 'FOUND %s: %s\n' "$name" "$(command -v "$name")"
    if [[ "$name" == ffmpeg || "$name" == ffprobe ]]; then "$name" -version | head -n 1; else "$name" --version | head -n 1; fi
  else echo "MISSING $name"; missing=1; fi
done
exit "$missing"
