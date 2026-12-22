# FFmpeg Compatibility & Smart Updates

Website: [https://isuruhub.us](https://isuruhub.us)

## Why Latest FFmpeg Is Not Always Most Compatible
Newer FFmpeg releases compile against newer NVIDIA `nv-codec-headers` (requiring newer NVIDIA drivers, e.g. driver `570+` for Video Codec SDK 13.0 / FFmpeg 9.x, `550.54+` for 8.x, `530.41+` for 7.x), newer Intel oneVPL runtimes, or newer glibc / Mesa VA-API shared libraries on Linux. Blindly installing the newest release can break working GPU encoding on stable machines.

## Unified Paired Resolution (`FfmpegInstallationService`)
Isuru's VC never resolves `ffmpeg` and `ffprobe` independently across `PATH`. Instead, it resolves and validates a **strongly typed, paired `FfmpegInstallation`**:
1. **Custom Installation** (when selected in `05 Tools & Plugins`)
2. **Active Application-Managed Installation** (`IsuruVC/tools/ffmpeg/installations/<build-id>/`)
3. **Bundled `tools/`** next to the application executable (never searches untrusted current working directory)
4. **System / `PATH`** installation

Both executables must exist in the same directory, have execute permissions, return exit code `0` for `-version`, and report matching version tokens. Each active conversion, download, or subtitle merge job pins its validated `FfmpegInstallation` for the full duration of the operation under `DependencyOperationLock`.

## Trusted Official Build Sources (`https://ffmpeg.org/download.html`)
Isuru's VC only queries approved HTTPS sources listed on the official FFmpeg download page:
- **Linux**: System distribution packages (APT/dpkg, RPM, Pacman) preferred when matching host Mesa/VA-API libraries; official **BtbN FFmpeg-Builds** (`github.com/BtbN/FFmpeg-Builds/releases`) with published `checksums.sha256` (`linux64` / `linuxarm64`).
- **Windows**: Official **Gyan.dev** (`www.gyan.dev/ffmpeg/builds/`, with published `.sha256`) and **BtbN FFmpeg-Builds** (`win64` / `winarm64`).

Arbitrary download sites are rejected, and redirects are verified against an explicit HTTPS host allowlist.

## Multi-Factor Ranking Algorithm (`FfmpegCompatibilityService.RankCandidates`)
Candidates are never ranked solely by version number:
1. **Trusted Source & Integrity**: Untrusted hosts rejected; published SHA-256 checksums weighted highest.
2. **OS & CPU Architecture Match**: Strict match across Windows/Linux and `x64`/`arm64`.
3. **Security / Support Status**: End-of-life branches are rejected unless the user explicitly chooses *Legacy Compatibility* mode (with security warnings).
4. **Hardware & Driver Compatibility**: Compares installed NVIDIA driver versions against known `nv-codec-headers` requirements; prefers distro-managed Linux builds where system VA-API libraries match.
5. **Baseline Capability Preservation**: Compares staged validation results against the existing working installation baseline (`CompareAgainstBaseline`). Any candidate that loses a previously working GPU or CPU encoder is rejected unless explicitly overridden.
6. **Update Mode Weighting**:
   - `Smart Compatible` (default)
   - `Latest Stable` (still requires full runtime validation)
   - `Maximum Hardware Support`
   - `System Managed`
   - `Custom Installation`
   - `Legacy Compatibility` (advanced, security warning shown)

## Staged Testing, Atomic Activation & Rollback
1. Downloads stream with strict byte ceilings into `IsuruVC/tools/ffmpeg/staging/`.
2. Verifies published SHA-256 checksum and extracts safely (blocks zip-slip, tar traversal, symlinks, and zip bombs).
3. Runs real synthetic media tests directly against the staged `ffmpeg` and `ffprobe` binaries (never global `PATH`): version pair check, required muxers/encoders/filters (`libass`), H.264, H.265, MP3 extraction, UTF-8/Sinhala subtitle burn-in, instant MKV & MP4 subtitle muxing, progress parsing, FFprobe JSON inspection, and GPU encoder probing.
4. Atomically switches `active-installation.json` and records `installation-history.json`, keeping the previous working managed installation for instant one-click rollback (`Restore Previous Version`).
5. Startup crash recovery (`RecoverInterruptedInstallations`) automatically removes leftover staging folders and restores the previous working installation if an update was interrupted.
6. System files (`/usr/bin/ffmpeg`, package-manager files) are **never** modified.
