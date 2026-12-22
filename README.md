# Isuru's VC — Media Studio (Revamp)

Cross-platform desktop toolkit for converting, downloading, playing, finding, synchronizing and merging media subtitles. Built with C#/.NET 10, Avalonia 11 and CommunityToolkit.Mvvm. This is the independent successor to the original VB.NET/WPF application; it does not change the legacy repository.

**Website:** [isuruhub.us](https://isuruhub.us) · **License:** [LICENSE](LICENSE) · **Builds:** [GitHub Actions](https://github.com/isuru709/Isuru-s-VC-Revamp/actions)

## Contents

- [Choose your installation](#choose-your-installation)
- [Windows](#windows)
- [Linux (Ubuntu/Debian)](#linux-ubuntudebian)
- [First launch: configure the application](#first-launch-configure-the-application)
- [Using the six tabs](#using-the-six-tabs)
- [FFmpeg selection and dependency modes](#ffmpeg-selection-and-dependency-modes)
- [Testing, publishing and troubleshooting](#testing-publishing-and-troubleshooting)

## Choose your installation

| Installation | Requirements |
| --- | --- |
| Published self-contained x64 build | Windows or Linux desktop, working graphics/audio drivers, internet for initial tools and online features. No separate .NET SDK/runtime required. |
| Run or build from source | Git (or source ZIP), .NET 10 SDK and OS libraries. |

Published archives are folder deployments: keep the executable, DLLs and other files together. GitHub Actions builds Windows x64 and Linux x64; the workflow's artifacts are retained for 14 days and may require GitHub sign-in. Do not assume a Windows or Linux artifact works on ARM64. Build for the appropriate architecture only if the runtime and external tools support it.

The app manages private tools and can use verified system installations, depending on the selected dependency resolution mode. On Linux, some tools or GPU drivers require the OS package manager. An internet connection is required for downloads; installed local conversion, playback and merge features can work offline.

## Windows

### A. Run a published build (recommended for ordinary users)

1. Open [Actions](https://github.com/isuru709/Isuru-s-VC-Revamp/actions), select a successful **Build, Test, and Package Desktop** run, and download `isuru-vc-windows-latest` from Artifacts.
2. Extract the ZIP and locate `win-x64/Isuru.VC.Desktop.exe` (the folder may be nested). Keep the entire folder together.
3. Double-click the executable. The current Windows manifest requests administrator elevation; review the UAC prompt. No UAC bypass is required.
4. Follow the [first launch setup](#first-launch-configure-the-application).

From PowerShell, if the extracted `win-x64` folder is in the current directory:

```powershell
Set-Location .\win-x64
.\Isuru.VC.Desktop.exe
```

### B. Build and run from source (PowerShell)

Install Git if needed, using WinGet or the [Git installer](https://git-scm.com/download/win). Install the .NET 10 SDK if it is missing:

```powershell
winget install --exact --id Git.Git
winget install --exact --id Microsoft.DotNet.SDK.10
```

Run those install commands only for missing software. Open a fresh PowerShell window after installation. Alternatively, download the SDK from [Microsoft](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
git --version
dotnet --list-sdks
git clone https://github.com/isuru709/Isuru-s-VC-Revamp.git
Set-Location .\Isuru-s-VC-Revamp
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\setup-windows.ps1
dotnet restore Isuru.VC.slnx
dotnet build Isuru.VC.slnx -c Release --no-restore
dotnet run --project src/Isuru.VC.Desktop -c Release --no-build
```

Use an elevated PowerShell window if launching the desktop project encounters the current administrator manifest. The `-ExecutionPolicy Bypass` argument applies to the setup script's PowerShell process only; it is not a UAC bypass or a permanent system policy change. Inspect the script before executing it. If the repository is already cloned, skip the clone step and enter its root instead.

### C. Windows optional system tools

Prefer the app's **05 Tools & Plugins** controls. If you intentionally want system tools, use their official downloads or an approved package manager. Check availability with `Get-Command ffmpeg,ffprobe,yt-dlp,mpv,deno -ErrorAction SilentlyContinue`. A tool on PATH is not necessarily the tool the application selected. Check the active paths in the app. Install GPU drivers from the GPU manufacturer or laptop vendor; the presence of an encoder in `ffmpeg -encoders` alone does not prove that it works.

## Linux (Ubuntu/Debian)

Run the application as your normal desktop user, not `sudo` or root. Only authorize specific OS package installation operations when needed. The commands below are for APT-based distributions; do not use APT commands on Fedora, Arch or other distributions.

### A. Run a published build

1. Open [Actions](https://github.com/isuru709/Isuru-s-VC-Revamp/actions), select a successful build and download `isuru-vc-ubuntu-latest` from Artifacts.
2. Extract the archive and locate its `linux-x64` directory. GitHub artifact ZIP extraction may lose executable permission bits.
3. From the extracted archive's parent directory, launch:

```bash
cd linux-x64
chmod +x Isuru.VC.Desktop
./Isuru.VC.Desktop
```

If a clean Ubuntu/Debian desktop lacks native libraries or utility programs, install them with APT (these are OS packages, not private app media binaries):

```bash
sudo apt update
sudo apt install -y ca-certificates curl tar pciutils libnotify-bin \
  libx11-6 libice6 libsm6 libfontconfig1 libgl1 libxkbcommon0 \
  libxrandr2 libxcursor1 libxi6 libxext6
```

A graphical desktop session is required for the GUI. A published build does not require the .NET SDK. If a missing shared-library error persists, run `ldd ./Isuru.VC.Desktop` and inspect any `not found` entries; consult the distro's documentation for the correct package rather than copying libraries from another OS.

### B. Build and run from source

```bash
sudo apt update
sudo apt install -y git
git --version
git clone https://github.com/isuru709/Isuru-s-VC-Revamp.git
cd Isuru-s-VC-Revamp
bash scripts/setup-linux.sh
export PATH="$HOME/.dotnet:$PATH"
dotnet --list-sdks
dotnet restore Isuru.VC.slnx
dotnet build Isuru.VC.slnx -c Release --no-restore
dotnet run --project src/Isuru.VC.Desktop -c Release --no-build
```

If the setup script reports that `dotnet-sdk-10.0` is unavailable in your configured repositories, follow Microsoft's [Linux .NET installation instructions](https://learn.microsoft.com/dotnet/core/install/linux) for your distribution and version. Then rerun the script and the remaining build commands. Do not add arbitrary repositories or mix distro releases. An existing clone only needs `cd` into its root instead of cloning again.

### C. Optional Linux system media tools and GPU drivers

The default Hybrid Automatic mode can use private or verified system tools. If needed on Ubuntu/Debian, use the app's installer or manually install the distro-supported FFmpeg pair and mpv:

```bash
sudo apt update
sudo apt install -y ffmpeg mpv
ffmpeg -version
ffprobe -version
mpv --version
```

The distro version of yt-dlp may be older than an app-managed release. Use **Install / Update yt-dlp** in the Dependencies tab for the appropriate application-managed version. Deno and optional ffsubsync can be managed there as well. The ffsubsync workflow uses an isolated Python environment when supported; if venv creation is unavailable, install the distro's `python3-venv` package. Avoid system-wide `sudo pip install`.

For Intel/AMD graphics, inspect the hardware and render nodes first:

```bash
lspci -nnk | grep -EA3 'VGA|3D|Display'
ls -l /dev/dri/
id
sudo apt install -y vainfo
```

On a compatible Ubuntu/Debian GPU, install the appropriate distro driver if missing (not both blindly):

```bash
# Intel generations supported by the Intel media driver:
sudo apt install -y intel-media-va-driver
# AMD Mesa VA-API driver:
sudo apt install -y mesa-va-drivers
```

Older Intel generations may require a different VA-API driver. NVIDIA users should use the supported NVIDIA driver for their distro and GPU. After driver installation, restart the session if required. Inspect each existing render node:

```bash
for device in /dev/dri/renderD*; do
  [ -e "$device" ] || continue
  vainfo --display drm --device "$device"
done
```

Check the app's **GPU Diagnostics** after updating drivers or FFmpeg. QSV, AMF, VAAPI and NVENC have different driver and codec requirements. A machine with both Intel and AMD graphics may expose different codecs/bit depths on each device. See [GPU troubleshooting](docs/GPU-TROUBLESHOOTING.md) before changing render-node permissions; never make devices world-writable or run the GUI as root.

## First launch: configure the application

1. **05 Tools & Plugins → Dependencies.** Leave **Dependency resolution mode** at **Hybrid Automatic** for most systems. Click **Check Status**. Inspect missing tools and their resolved paths.
2. **05 Tools & Plugins → FFmpeg Compatibility.** Start with **Smart Compatible**. Click **Detect Best Build** to discover/rank candidates, then **Auto-Search & Test Best** to test a bounded shortlist. Testing may download large archives. Use **Install Compatible FFmpeg** on a missing installation, or **Update to Recommended** once the recommendation is appropriate. You can instead select **Install / Activate Selected**, import a trusted paired folder, or use a verified system pair. Do not install a failed candidate.
3. **Dependencies → Step 2: Install All Required Tools** (when displayed), or **Update All Tools (Excludes FFmpeg)**. Install/update yt-dlp, Deno, mpv and optional Python/ffsubsync. Read the results; Linux tools may require authorized OS packages. **FFmpeg and FFprobe are intentionally excluded** from Update All and must be managed from their dedicated tab.
4. **05 Tools & Plugins → mpv Plugins.** Install/enable **uosc** for modern controls and online subtitle search. Install/enable **thumbfast** only if you want thumbnail previews. Close any active player before plugin changes; restart playback to load new scripts.
5. **03 Player.** Enable **Use app-managed mpv config** and **Enable modern uosc UI (when installed)**. Play a short local video to check audio and picture.
6. **05 Tools & Plugins → GPU Diagnostics**, or header **Check tools & GPUs**. Wait for probing to finish. Verify the active FFmpeg path, device, encoder, profile and bit-depth results. If a hardware preset fails, try a verified compatible profile or CPU encoder. Do not assume every advertised GPU encoder is usable.
7. **01 Convert.** Add a short test video, choose an output folder, MP4, a verified H.264 encoder and a supported preset/bit depth. Start conversion and inspect the output before processing important files.

## Using the six tabs

| Tab | Main workflow |
| --- | --- |
| **01 Convert** | Add files or drag and drop → choose output folder, format, encoder, device when applicable, resolution, mode and bit depth → Start conversion. Pause/resume/stop as needed. Use Find subtitle online or Instant soft merge to open subtitle workflows. |
| **02 Download** | Paste an authorized supported URL → choose video/audio, quality, playlist/subtitles if needed and destination → download. Use Play URL or open completed downloads in Player/Subtitles. Optional cookies must belong to your own authorized session. |
| **03 Player** | Browse a local file or paste a supported HTTP(S) URL → Play media. Control playback, tracks and subtitle delay from the desktop or mpv. Close player before changing plugins. |
| **04 Subtitles & Merge** | Add videos → search local or online subtitles → preview/download/import → sync or merge. See the dedicated workflow below. |
| **05 Tools & Plugins** | Dependencies, FFmpeg Compatibility, GPU Diagnostics, mpv Plugins, Activity & Logs. Repair/update tools, inspect paths, copy diagnostics. |
| **06 Help** | Built-in help, website and Open README.md. Use the theme button to switch dark/light. |

### Subtitle search without entering a personal API key

This uses the installed **uosc** client inside mpv; it is not a separate anonymous C# search API. Online availability, language coverage and download quotas depend on the upstream subtitle service.

1. Complete the mpv/uosc setup in the first-launch steps.
2. Open **04 Subtitles & Merge → Add videos** and select a local video (or start playback from **03 Player**).
3. Click **Search in mpv (no API key)**. With no direct-provider keys, ordinary Search also falls back to mpv if local search produces no results for a selected local video. If needed, press **Alt+S** inside mpv to open the configured uosc search binding. If mpv is playing a different file, stop it or select the matching video first.
4. Search and choose an available subtitle in the mpv menu. Select the downloaded external subtitle track.
5. Return to the workspace and click **Import selected mpv subtitle**. The import requires an accessible local subtitle file. Review its language and filename; the app retains a copy in the chosen destination when needed.
6. Choose the merge mode, review the output folder and merge. An imported subtitle is not automatically approved for batch merging: explicitly approve it when appropriate.

### Direct title-only search and offline search

For a title-only results list inside the C# workspace, enable OpenSubtitles.com or SubDL under **Advanced search & provider credentials**, enter your own API key from the relevant provider, and optionally save it. Use **Test API keys** to verify. Credentials are not necessary for local subtitle discovery or the uosc path. Search using title, year, IMDb/TMDB ID or episode where supported; disable Exact match only if you are looking for broader matches. Check the provider status and read error messages. Do not share API keys or cookies in issues, screenshots or logs.

Local subtitle search scans supported sidecar files for a selected local video. Preview and validate the subtitle before merging. For streaming media, uosc may be able to search, but permanent merging requires a local video and an accessible subtitle file.

### Merge and sync

- **Instant MKV:** stream-copy compatible video/audio and add subtitle tracks without re-encoding; original input remains untouched.
- **Instant MP4:** stream-copy compatible streams and convert supported text subtitles to `mov_text`; some source stream types cannot be carried into MP4.
- **Permanent burn-in:** re-encodes video with subtitles rendered into frames, so it takes longer. Install a suitable font for Sinhala text and verify the output.
- **Sync:** use offset, FPS or two-point correction; optional audio alignment requires ffsubsync. Keep the source subtitle and review the corrected result.

## FFmpeg selection and dependency modes

Dependency resolution mode selects where executables come from; FFmpeg update mode selects how candidates are ranked. They are independent settings.

| Dependency mode | Behaviour |
| --- | --- |
| Hybrid Automatic (default) | Prefer the configured valid private or system pair, falling back to a verified alternative when needed. |
| Private Only | Restrict media tool resolution to app-managed tools; system-only installations may be unavailable. |
| System Preferred | Prefer verified system tools; private activation may require changing the mode if a valid system pair is installed. |

| FFmpeg update mode | Intended goal |
| --- | --- |
| Smart Compatible | Balance stability, security and measured compatibility; preserve existing working features. |
| Latest Stable | Prioritize stable, newer compatible builds, not a development/master build by default. |
| Maximum Hardware Support | Prioritize measured device-specific encoder capabilities. |
| Custom Private Import | Import a trusted local paired FFmpeg/FFprobe build; verify it before activation. |
| Legacy Compatibility | Prefer verified original profile fidelity; review older build security warnings. |

**Detect Best Build** is a discovery/ranking step, not proof of runtime compatibility. **Auto-Search & Test Best** tests a bounded selection (not every build on the internet). Two different modes may legitimately recommend the same build. Compare measured results, not just the version string. The app uses third-party portable distributions such as BtbN/Gyan and OS packages; these are not official FFmpeg project binaries. Review source trust and hashes where available. System package updates cannot guarantee rollback of OS libraries; private builds provide a separate recovery route.

## Testing, publishing and troubleshooting

### Windows PowerShell

```powershell
dotnet build Isuru.VC.slnx -c Release
dotnet run --project tests/Isuru.VC.Checks -c Release --no-build
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\check-tools.ps1
dotnet publish src/Isuru.VC.Desktop -c Release -r win-x64 --self-contained true -o artifacts/win-x64
```

### Linux terminal

```bash
bash -n scripts/setup-linux.sh
bash -n scripts/check-tools.sh
dotnet build Isuru.VC.slnx -c Release
dotnet run --project tests/Isuru.VC.Checks -c Release --no-build
bash scripts/check-tools.sh
# Real media integration requires available FFmpeg/FFprobe and mpv:
dotnet run --project tests/Isuru.VC.Checks -c Release --no-build -- --media
dotnet publish src/Isuru.VC.Desktop -c Release -r linux-x64 --self-contained true -o artifacts/linux-x64
```

The CI matrix builds and runs unit checks on both platforms and runs the real media suite on Ubuntu. Windows publishing is not a live Windows GUI or GPU test. Mock provider tests do not establish live service availability. Test both GUI environments, actual GPU conversions, authorized downloads and subtitle search/import/merge before distributing a release.

To inspect NuGet vulnerabilities on either platform:

```text
dotnet list Isuru.VC.slnx package --vulnerable --include-transitive
```

### Common problems

| Problem | Action |
| --- | --- |
| App does not open | Check OS/CPU architecture, extract all files, install native libraries if missing, restore executable permission on Linux. Run from a terminal for errors. |
| dotnet not found | Install .NET 10 SDK for source builds; reopen PowerShell or export `$HOME/.dotnet` on Linux. Published builds do not need it. |
| Missing media tool | Open Dependencies → Check Status → install/repair the missing tool; confirm the resolved path. |
| FFmpeg/FFprobe mismatch | Use FFmpeg Compatibility to test, select or restore a verified matching pair. Do not mix binaries from different builds. |
| GPU not listed | Run GPU Diagnostics, check device/driver permissions, actual codec/bit depth, and compare private/system builds. Use verified CPU fallback if needed. |
| Search returns no online subtitles | Check uosc installation/enabling and playback, or configured direct API credentials; try broader title/language and review quotas and provider status. |
| Subtitle won't merge | Select the matching local video and accessible text subtitle, verify the language/format, try MKV for incompatible MP4 streams. |
| Downloads fail | Update yt-dlp and Deno, inspect the error and verify supported URL/authentication; only download media you are authorized to access. |

### User data and diagnostics

- Windows app data: `%APPDATA%\IsuruVC` (current user's roaming app-data directory).
- Linux app data: normally `$XDG_CONFIG_HOME/IsuruVC` or `~/.config/IsuruVC`.
- Private tools and managed mpv configuration are stored below this directory. The app-managed mpv configuration is separate from the user's own mpv configuration.
- Non-sensitive preferences live in `settings.json`; credentials are stored separately (Windows DPAPI, Linux Secret Service or restricted file fallback). The Linux fallback is not encrypted.
- Before reporting a problem, use **05 Tools & Plugins → Activity & Logs**, copy relevant diagnostics and redact credentials, private URLs and personal paths.

### Developer documentation

- [FFmpeg compatibility](docs/FFMPEG-COMPATIBILITY.md)
- [GPU troubleshooting](docs/GPU-TROUBLESHOOTING.md)
- [Dependency updates](docs/DEPENDENCY-UPDATES.md)
- [Legacy parity audit](docs/PARITY-AUDIT.md)
- [Test results](docs/TEST-RESULTS.md) and [validation checklist](docs/VALIDATION.md)
- [Migration notes](docs/MIGRATION.md)

For developers, keep build artifacts, local patch installers and `.isuru-vc-fix-backups/` out of Git. Review `git diff --check`, run tests and push only intended source/documentation changes. The license and original legacy repository remain unchanged.
