# Validation Summary

See [TEST-RESULTS.md](./TEST-RESULTS.md) for full command outputs, host GPU probe diagnostics, and per-OS/per-feature matrices, and [PARITY-AUDIT.md](./PARITY-AUDIT.md) for the complete legacy parity & next-gen upgrade audit.

| Check | Result |
|---|---|
| Original `Isuru-s-VC` full audit (`MainWindow.xaml.vb`, `MainWindow.xaml`, `Isuru VC.vbproj`, `README.md`) | PASS — documented in `docs/PARITY-AUDIT.md` (untouched) |
| .NET 10 restore, vulnerability audit, Release build | PASS — Avalonia `11.3.24`, 0 CVEs, 0 warnings, 0 errors |
| `Isuru.VC.Checks` (unit, GPU scenario matrix, subtitle parser/hash/matcher/ZIP/sync, mpv config & plugin rollback) | PASS |
| `Isuru.VC.Checks -- --media` (CPU encoders, real GPU probe, verified VAAPI, all containers, MP3, UTF-16 SRT, instant MKV multi-track + chapters, instant MP4 `mov_text`, live pause/resume, cancel, local HTTP `yt-dlp`, live headless `mpv` JSON IPC) | PASS on Ubuntu 24.04 X11 |
| Linux X11 6-tab GUI launch, stale encoder fallback, & Dark/Light theme visual verification | PASS — verified via screenshots |
| Self-contained publish (`linux-x64` & `win-x64`) | PASS — `linux-x64` runtime-verified on X11; `win-x64` cross-published only |
| Git repository hygiene (`.gitignore`, untracked 1,150 generated `artifacts/`/`bin/`/`obj/` files, CI workflow) | PASS |
| Linux shell script syntax (`setup-linux.sh`, `check-tools.sh`) & `check-tools.sh` runtime | PASS |
| Windows 10/11 GUI, `NtSuspendProcess`, DPAPI `SecretStore`, Named Pipe `mpv` IPC, Win32 dialogs, `setup-windows.ps1` | NOT TESTED (requires Windows host) |
| Vendor GPU encoders (`*_nvenc`, `*_amf`, `*_qsv`, `libvvenc`), live OpenSubtitles/SubDL API, `ffsubsync`, & native Wayland | NOT TESTED (hardware/API key/OS required) |

