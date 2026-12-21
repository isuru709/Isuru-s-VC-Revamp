# Validation Summary

See [TEST-RESULTS.md](./TEST-RESULTS.md) for full command outputs and per-OS/per-feature matrices, and [PARITY-AUDIT.md](./PARITY-AUDIT.md) for the complete legacy feature audit.

| Check | Result |
|---|---|
| Original `Isuru-s-VC` full audit (`MainWindow.xaml.vb`, `MainWindow.xaml`, `Isuru VC.vbproj`, `README.md`) | PASS — documented in `docs/PARITY-AUDIT.md` |
| .NET 10 restore, vulnerability audit, Release build | PASS — Avalonia `11.3.24`, 0 CVEs, 0 warnings, 0 errors |
| `Isuru.VC.Checks` (unit + regression tests) | PASS |
| `Isuru.VC.Checks -- --media` (CPU encoders, all containers, MP3, UTF-16 SRT, odd dims, rotation, Linux VAAPI, live pause/resume, cancel, local HTTP `yt-dlp` video/MP3/cookies, `mpv` playback) | PASS on Ubuntu 24.04 X11 |
| Linux X11 GUI launch & Dark/Light theme visual verification | PASS — verified via screenshots; fixed invisible button label contrast bug |
| Self-contained publish (`linux-x64` & `win-x64`) | PASS — `linux-x64` runtime-verified on X11; `win-x64` cross-published only |
| Linux shell script syntax (`setup-linux.sh`, `check-tools.sh`) & `check-tools.sh` runtime | PASS |
| Windows 10/11 GUI, `NtSuspendProcess`, Win32 dialogs, `setup-windows.ps1` | NOT TESTED (requires Windows host) |
| Vendor GPU encoders (`*_nvenc`, `*_amf`, `*_qsv`, `libvvenc`) & native Wayland | NOT TESTED (hardware/OS required) |

