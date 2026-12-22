# Migration notes and parity matrix
Source: https://github.com/isuru709/Isuru-s-VC, main branch.
MainWindow.xaml.vb blob 01c6a8cb57ee9a884e4b0657f4de84c2892de0c3; MainWindow.xaml blob adf1069fa84ed7789cb4ff1dfc20814d6ce9cb6f. Original is VB.NET WPF .NET Framework 4.7.2. Read the live clone to detect later changes.

| Legacy implementation | Replacement | Status |
|---|---|---|
| 49–84, 325–428 input list, browse, move and save | MainViewModel.Files + Avalonia storage pickers, drag/drop, optional single filename | Implemented, GUI not tested |
| 234–324 16 encoders and 13 resolutions | EncodingPlan catalog, FFmpeg listing | Implemented; per-mode probe before conversion |
| 486–782 modes and encoder settings | EncodingPlan.Preset and Build | Original CRF/QP/preset/bitrate values mostly retained; deliberately adjusted incompatible settings |
| 457–485 subtitle copy to Program Files | unique per-job private temporary directory, filter uses relative path | Implemented |
| 429–456, 486–865 conversion control | RunningJob, cancellation and safe output move | Implemented; native pause requires OS test |
| 902–1012 online play and video download | mpv process and yt-dlp arguments | Implemented; video downloads default to MKV when merge needed, video quality selector added |
| 1094–1167 MP3 download | same downloader with 192K MP3 | Implemented |
| 1168–1363 pause and stop download | cancel process tree and resume via yt-dlp partial files | Semantics changed: not an exact process suspension, postprocessing/live downloads may not resume |
| 1364–1441 updater | yt-dlp -U; package manager fallback instructions | Implemented |
| 1477–1526 local playback | separate Player tab with local file/URL, fullscreen and shared cookies | Implemented |
| 1527–1628 theme and cookies | Fluent light/dark, local cookie path not persisted | Implemented |
| 85–113 toast and completion dialogs | in-app status and log | Native desktop toast not ported |
| 1059–1080, 1449–1476 tutorial/readme/website | `06 Help`, `AppConstants`, docs, and README | Legacy tutorial video not bundled; historical expired domain `https://isuruhub.site` replaced with active website `https://isuruhub.us` |

## Intentional compatibility changes
* 8-bit is the default except VVC. Explicit optional 10-bit for compatible encoders; do not force 12-bit based on a decoder listing. Test all real GPU combinations, including drivers.
* NVENC modern VBR/CQ replaces legacy vbr_hq; QSV uses global_quality without explicit zero bitrate; AMF uses CQP and excludes AV1 B-frame QP. VP9 uses cpu-used rather than speed. VVC build/container support varies (MP4 attempted); test exact binary. Container combinations are conservative; improve via tested muxer capability rather than accepting every combination.
* Audio bitrate 96/128/256 kbps preserved for Compress/Fast/Quality. MP3 conversion is an actual audio-only command instead of a video filter/encoder command. Downloaded MP3 remains 192 kbps.
* Preserve aspect ratio with padding by default; turn off for old stretch behavior. Even dimensions are enforced in same-input mode for subsampled output. Extra WebM option; use Opus audio. First video and first audio stream (optional) selected; advanced multi-track support not implemented.
* Output never overwrites source/existing files; unique temp output on same volume, move on success. Batch continues after per-item error. If app crashes, hidden temporary files can remain; inspect manually.
* No silent CPU fallback: hardware failure is shown clearly and user chooses another encoder. Probe only validates a small sample; real file can still fail. Native VAAPI not implemented in this build.
* Download uses explicit best separate streams with fallback; merges to MKV when needed. No arbitrary DRM bypass. No automatic cookie acquisition. Cookies shared with mpv, only locally selected; cookie names/URLs masked in app log best-effort, avoid sharing raw logs.
* This is a source-level first migration, not a fully validated release. Build and runtime validation must be done with SDK and actual desktop on both OSes. Settings, queue persistence, installer and native toast remain future work. No original repository modification.
