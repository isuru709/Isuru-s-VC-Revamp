using System.Net;
using System.Security.Cryptography;
using System.Text;
using Isuru.VC.Core;
using Isuru.VC.Core.Capabilities;
using Isuru.VC.Core.Dependencies;
using Isuru.VC.Core.Ffmpeg;
using Isuru.VC.Core.Player;

namespace Isuru.VC.Checks;

/// <summary>
/// Stage 15 automated regression suite covering all 19 required Hybrid Automatic,
/// Legacy Original execution, 10-layer GPU probing, Intel/AMD render-node selection,
/// live reload, and Update All + ffsubsync invariants.
/// </summary>
public static class Stage15HybridAndHardwareTests
{
    public static async Task RunUnitTestsAsync(Action<bool, string> check)
    {
        var savedRegistry = ManagedToolRegistry.Default;
        var savedActiveFf = Tools.GetActiveFfmpegInstallation();
        var tmp = Path.Combine(Path.GetTempPath(), "isuru-vc-stage15-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);

        try
        {
            if (!OperatingSystem.IsWindows())
            {
                var appData = Path.Combine(tmp, "appdata");
                var fakeSysDir = Path.Combine(tmp, "sysbin");
                Directory.CreateDirectory(appData);
                Directory.CreateDirectory(fakeSysDir);

                // Create verified fake system binaries in fakeSysDir
                var sysYtdlp = WriteExecScript(Path.Combine(fakeSysDir, "yt-dlp"), "#!/bin/sh\necho '2026.12.22'\n");
                var sysFfmpeg = WriteExecScript(Path.Combine(fakeSysDir, "ffmpeg"), "#!/bin/sh\necho 'ffmpeg version 6.1.1-system'\n");
                var sysFfprobe = WriteExecScript(Path.Combine(fakeSysDir, "ffprobe"), "#!/bin/sh\necho 'ffprobe version 6.1.1-system'\n");
                var sysMpv = WriteExecScript(Path.Combine(fakeSysDir, "mpv"), "#!/bin/sh\necho 'mpv 0.37.0-system'\n");

                var hybridReg = new ManagedToolRegistry(appData, DependencyResolutionMode.HybridAutomatic, [fakeSysDir]);
                hybridReg.EnsureDirectoryStructure();
                ManagedToolRegistry.SetDefault(hybridReg);
                Tools.SetActiveFfmpegInstallation(null);

                // 1. Private executable missing, system executable works
                var res1 = await hybridReg.ResolveAndValidateAsync(ManagedMediaTool.YtDlp);
                check(res1.Status == ManagedToolStatus.Installed &&
                      res1.ActiveSource == ToolInstallSource.System &&
                      string.Equals(res1.ExecutablePath, sysYtdlp, StringComparison.Ordinal) &&
                      !string.IsNullOrWhiteSpace(res1.FallbackReason),
                    "Stage15-1: Private missing -> Hybrid Automatic uses verified system yt-dlp with fallback reason");

                // 2. Private executable broken, system executable works
                var brokenPrivDir = hybridReg.ActiveDir(ManagedMediaTool.YtDlp);
                Directory.CreateDirectory(brokenPrivDir);
                WriteExecScript(Path.Combine(brokenPrivDir, "yt-dlp"), "#!/bin/sh\necho 'broken lib' >&2; exit 127\n");
                var res2 = await hybridReg.ResolveAndValidateAsync(ManagedMediaTool.YtDlp);
                check(res2.Status == ManagedToolStatus.Installed &&
                      res2.ActiveSource == ToolInstallSource.System &&
                      (res2.FallbackReason?.Contains("broken", StringComparison.OrdinalIgnoreCase) ?? false),
                    "Stage15-2: Private broken -> Hybrid Automatic falls back to verified system yt-dlp");
                Directory.Delete(brokenPrivDir, true);

                // 3. Private FFmpeg lacks GPU support, system FFmpeg supports it
                var ffSvc = new FfmpegInstallationService(appData);
                var privFfDir = Path.Combine(FfmpegInstallationManifest.InstallationsDirectory(appData), "priv-cpu-only");
                Directory.CreateDirectory(privFfDir);
                var privFf = WriteExecScript(Path.Combine(privFfDir, "ffmpeg"), "#!/bin/sh\necho 'ffmpeg version 9.1-private'\n");
                var privFp = WriteExecScript(Path.Combine(privFfDir, "ffprobe"), "#!/bin/sh\necho 'ffprobe version 9.1-private'\n");
                var m = ffSvc.LoadManifest();
                var privInst = await FfmpegInstallationService.InspectPairAsync(privFf, privFp, "Application managed (private)", true, false);
                m.ManagedInstallations.Add(privInst with { BuildId = "priv-cpu-only", VerifiedWorkingEncoders = ["libx264"] });
                m.ActiveBuildId = "priv-cpu-only";
                m.Save(appData);

                var sysInst = await ffSvc.ResolveSystemPairAsync();
                check(sysInst != null && sysInst.IsValidPair && string.Equals(sysInst.FfmpegPath, sysFfmpeg, StringComparison.Ordinal),
                    "Stage15-3a: System FFmpeg + FFprobe pair resolved cleanly alongside private pair");

                var fakePrivCand = new FfmpegCandidate(
                    "priv-9.1", "9.1", "Private Static", "Release", DateTimeOffset.UtcNow, "Linux", "x64",
                    "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/x.tar.xz", "abc", null, null,
                    ["libx264"], [], ["scale", "subtitles"], [], null, null, null,
                    FfmpegSecurityStatus.Supported, FfmpegCompatibilityConfidence.High, "GPL", true);
                var baselineWithGpu = new FfmpegValidationReport(
                    true, sysInst! with { VerifiedWorkingEncoders = ["libx264", "h264_vaapi", "hevc_vaapi", "h264_qsv", "hevc_qsv"] },
                    true, true, true, true, true, true, true, true, true, true, true, true, true, true,
                    ["libx264"], ["h264_vaapi", "hevc_vaapi", "h264_qsv", "hevc_qsv"], [], [], DateTimeOffset.UtcNow);
                var candidateCpuOnly = new FfmpegValidationReport(
                    true, privInst with { VerifiedWorkingEncoders = ["libx264"] },
                    true, true, true, true, true, true, true, true, true, true, true, true, true, true,
                    ["libx264"], [], [], [], DateTimeOffset.UtcNow);
                var cmp = FfmpegCompatibilityService.CompareAgainstBaseline(baselineWithGpu, candidateCpuOnly);
                check(!cmp.CandidatePreservesExistingCapabilities && cmp.LostEncoders.Contains("h264_vaapi") && cmp.LostEncoders.Contains("hevc_qsv"),
                    "Stage15-3b: Private FFmpeg lacking GPU encoders flagged against GPU-capable system FFmpeg");

                // 16. System tool installation adapter installs missing tool & refreshes active resolution
                var fakeSysDir2 = Path.Combine(tmp, "sysbin-install");
                Directory.CreateDirectory(fakeSysDir2);
                var regSysInstall = new ManagedToolRegistry(Path.Combine(tmp, "appdata-sysinst"), DependencyResolutionMode.HybridAutomatic, [fakeSysDir2]);
                regSysInstall.EnsureDirectoryStructure();
                ManagedToolRegistry.SetDefault(regSysInstall);
                check(regSysInstall.FindExecutable(ManagedMediaTool.Mpv) == null, "Stage15-16a: mpv absent before system adapter install");

                var pkgAdapter = new SystemPackageManagerService(
                    findUtility: u => u is "apt-get" or "pkexec" ? "/usr/bin/" + u : null,
                    runCommand: (exe, cmdArgs, _) =>
                    {
                        if (cmdArgs.Contains("mpv"))
                            WriteExecScript(Path.Combine(fakeSysDir2, "mpv"), "#!/bin/sh\necho 'mpv 0.37.0-apt'\n");
                        return Task.FromResult((0, "ok", ""));
                    });
                var mpvCfg = new MpvConfigurationService(regSysInstall.AppDataRoot);
                var opLock = new DependencyOperationLock();
                var installer = new ManagedDependencyInstaller(
                    regSysInstall, mpvCfg, new MpvPluginManager(mpvCfg), opLock,
                    customAssetResolver: (_, _) => Task.FromResult<ManagedToolAsset?>(null),
                    systemPkgManager: pkgAdapter);
                var instMpvRes = await installer.InstallOrUpdateAsync(ManagedMediaTool.Mpv);
                var afterMpv = await regSysInstall.ResolveAndValidateAsync(ManagedMediaTool.Mpv);
                check(instMpvRes.Success && afterMpv.Status == ManagedToolStatus.Installed && afterMpv.ActiveSource == ToolInstallSource.System,
                    "Stage15-16b: System package adapter installs mpv and refreshes active resolution immediately");

                // 14 & 15. Default Update All includes ffsubsync AND strictly excludes FFmpeg & FFprobe (private + system)
                ManagedToolRegistry.SetDefault(hybridReg);
                var ffBeforePath = Tools.Find("ffmpeg");
                var fpBeforePath = Tools.Find("ffprobe");
                var attemptedTools = new List<ManagedMediaTool>();
                var mockUpdater = new ManagedDependencyInstaller(
                    hybridReg, new MpvConfigurationService(appData), new MpvPluginManager(new MpvConfigurationService(appData)), new DependencyOperationLock(),
                    customAssetResolver: (t, _) =>
                    {
                        attemptedTools.Add(t);
                        return Task.FromResult<ManagedToolAsset?>(null);
                    },
                    systemPkgManager: new SystemPackageManagerService(findUtility: _ => null));
                var updSummary = await mockUpdater.UpdateAllNonFfmpegToolsAsync(); // default includeOptionalFfsubsync = true!
                check(updSummary.Results.Any(r => r.ToolId == "ffsubsync"),
                    "Stage15-14: Default Update All includes ffsubsync when missing");
                check(!attemptedTools.Contains(ManagedMediaTool.Ffmpeg) && !attemptedTools.Contains(ManagedMediaTool.Ffprobe) &&
                      updSummary.Results.Any(r => r.ToolId == "ffmpeg" && r.Outcome == "Excluded") &&
                      updSummary.Results.Any(r => r.ToolId == "ffprobe" && r.Outcome == "Excluded") &&
                      string.Equals(ffBeforePath, Tools.Find("ffmpeg"), StringComparison.Ordinal) &&
                      string.Equals(fpBeforePath, Tools.Find("ffprobe"), StringComparison.Ordinal),
                    "Stage15-15: FFmpeg and FFprobe remain strictly excluded & unchanged during Update All");

                // 9. Tools.Probe respects ConversionOptions.ProfileMode (Confirmed Bug B regression!)
                var probeCaptureLog = Path.Combine(tmp, "probe-args.log");
                var captureFfmpeg = WriteExecScript(Path.Combine(tmp, "capture-ffmpeg"),
                    $"#!/bin/sh\necho \"$*\" >> \"{probeCaptureLog}\"\nexit 0\n");
                var captureFfprobe = WriteExecScript(Path.Combine(tmp, "capture-ffprobe"), "#!/bin/sh\necho 'ffprobe version 6.1.1'\n");
                var captureInst = new FfmpegInstallation("cap", captureFfmpeg, captureFfprobe, "ffmpeg version 6.1.1", "ffprobe version 6.1.1", "", "test", "stable", "Linux", "x64", "a", "b", false, true, false, true, null, DateTimeOffset.UtcNow);
                var nvEnc = EncodingPlan.Encoders.First(e => e.Id == "hevc_nvenc");
                await Tools.Probe(new ConversionOptions("mp4", nvEnc, Mode.Compress, EncodingPlan.Resolutions[0], null, ProfileMode: EncodingProfileMode.LegacyOriginal), CancellationToken.None, captureInst);
                await Tools.Probe(new ConversionOptions("mp4", nvEnc, Mode.Compress, EncodingPlan.Resolutions[0], null, ProfileMode: EncodingProfileMode.LegacyCompatible), CancellationToken.None, captureInst);
                var capturedLines = File.ReadAllLines(probeCaptureLog);
                check(capturedLines.Length == 2 && capturedLines[0].Contains("vbr_hq") && capturedLines[1].Contains("-rc vbr"),
                    "Stage15-9: Tools.Probe respects ConversionOptions.ProfileMode (LegacyOriginal vs LegacyCompatible)");

                // 10. Preflight (ProbeAndResolveOptionsAsync) and actual conversion (EncodingPlan.Build) use the exact same verified parameters
                var fallbackFfmpeg = WriteExecScript(Path.Combine(tmp, "fallback-ffmpeg"),
                    "#!/bin/sh\necho \"$*\" | grep -q 'vbr_hq' && { echo 'Error setting option rc to value vbr_hq' >&2; exit 1; }\nexit 0\n");
                var fallbackInst = captureInst with { FfmpegPath = fallbackFfmpeg };
                var resolvedPlan = await Tools.ProbeAndResolveOptionsAsync(
                    new ConversionOptions("mp4", nvEnc, Mode.Compress, EncodingPlan.Resolutions[0], null, ProfileMode: EncodingProfileMode.LegacyOriginal),
                    CancellationToken.None, fallbackInst);
                var buildArgs = EncodingPlan.Build("/tmp/in.mp4", "/tmp/out.mp4", resolvedPlan.ResolvedOptions);
                check(resolvedPlan.UsedCompatibilityFallback &&
                      resolvedPlan.ResolvedOptions.ProfileMode == EncodingProfileMode.LegacyCompatible &&
                      !buildArgs.Contains("vbr_hq") && buildArgs.Contains("vbr"),
                    "Stage15-10: Preflight fallback returns verified options used identically by EncodingPlan.Build");
            }

            // 4, 5, 6, 7, 8: Real LegacyOriginal vs LegacyCompatible execution & 10-layer GPU probing!
            var nvEnv = new HardwareEnvironment("Linux",
                [new GpuDeviceInfo("NVIDIA", "RTX 4070", "10de:2786", null, "560.35", 0)],
                true, false, false, true, false, false, false, "nv-stage15");

            // Test 4: Legacy profile works, compatible fails -> LegacyProfileVerified = true, Preferred = LegacyOriginal
            var svcLegacyWins = new EncoderCapabilityService(
                findFfmpeg: () => "/mock/ffmpeg",
                detectHardware: _ => Task.FromResult(nvEnv),
                getFfmpegVersion: (_, _) => Task.FromResult("ffmpeg version 7.1"),
                listFfmpegEncoders: (_, _) => Task.FromResult(new HashSet<string>(["hevc_nvenc"])),
                probeRunner: (_, a, _, _) =>
                {
                    var joined = string.Join(' ', a);
                    if (joined.Contains("-rc vbr -cq"))
                        return Task.FromResult((1, "", "Error: compatible mode rejected in mock", false));
                    return Task.FromResult((0, "", "", false));
                },
                cachePath: Path.Combine(tmp, "cache-4.json"));
            var capLegacyWins = await svcLegacyWins.ProbeSingleAsync(EncodingPlan.Encoders.First(e => e.Id == "hevc_nvenc"));
            check(capLegacyWins.IsUsable && capLegacyWins.LegacyProfileVerified && !capLegacyWins.CompatibleProfileVerified &&
                  capLegacyWins.PreferredVerifiedProfile == EncodingProfileMode.LegacyOriginal,
                "Stage15-4: LegacyOriginal passes while LegacyCompatible fails -> LegacyOriginal verified & preferred");

            // Test 5 & 8: Compatible profile works, legacy fails -> LegacyProfileVerified MUST BE FALSE! (Confirmed Bug A!)
            var legacyCommandsExecuted = 0;
            var svcCompatWins = new EncoderCapabilityService(
                findFfmpeg: () => "/mock/ffmpeg",
                detectHardware: _ => Task.FromResult(nvEnv),
                getFfmpegVersion: (_, _) => Task.FromResult("ffmpeg version 8.0"),
                listFfmpegEncoders: (_, _) => Task.FromResult(new HashSet<string>(["hevc_nvenc"])),
                probeRunner: (_, a, _, _) =>
                {
                    var joined = string.Join(' ', a);
                    if (joined.Contains("vbr_hq") || joined.Contains("-rc:v vbr"))
                    {
                        legacyCommandsExecuted++;
                        return Task.FromResult((1, "", "vbr_hq invalid option", false));
                    }
                    return Task.FromResult((0, "", "", false));
                },
                cachePath: Path.Combine(tmp, "cache-5.json"));
            var capCompatWins = await svcCompatWins.ProbeSingleAsync(EncodingPlan.Encoders.First(e => e.Id == "hevc_nvenc"));
            check(legacyCommandsExecuted >= 3 && capCompatWins.IsUsable && !capCompatWins.LegacyProfileVerified &&
                  capCompatWins.CompatibleProfileVerified && capCompatWins.PreferredVerifiedProfile == EncodingProfileMode.LegacyCompatible,
                "Stage15-5 & 8: LegacyOriginal executed & failed -> LegacyProfileVerified is FALSE while LegacyCompatible verified");

            // Test 6: Minimal hardware init succeeds, all presets fail -> MinimalInitVerified = true, NOT HardwareNotFound
            var svcMinOnly = new EncoderCapabilityService(
                findFfmpeg: () => "/mock/ffmpeg",
                detectHardware: _ => Task.FromResult(nvEnv),
                getFfmpegVersion: (_, _) => Task.FromResult("ffmpeg version 8.0"),
                listFfmpegEncoders: (_, _) => Task.FromResult(new HashSet<string>(["hevc_nvenc"])),
                probeRunner: (_, a, _, _) =>
                {
                    var joined = string.Join(' ', a);
                    if (joined.Contains("-preset"))
                        return Task.FromResult((1, "", "Invalid preset p7", false));
                    return Task.FromResult((0, "", "", false));
                },
                cachePath: Path.Combine(tmp, "cache-6.json"));
            var capMinOnly = await svcMinOnly.ProbeSingleAsync(EncodingPlan.Encoders.First(e => e.Id == "hevc_nvenc"));
            check(capMinOnly.MinimalInitVerified && !capMinOnly.IsUsable &&
                  capMinOnly.Status != EncoderVerificationStatus.HardwareNotFound,
                "Stage15-6: Minimal init passes while presets fail -> MinimalInitVerified=true and never HardwareNotFound");

            // Test 7: Failed Fast preset does NOT hide working High Compress mode!
            var svcFastFails = new EncoderCapabilityService(
                findFfmpeg: () => "/mock/ffmpeg",
                detectHardware: _ => Task.FromResult(nvEnv),
                getFfmpegVersion: (_, _) => Task.FromResult("ffmpeg version 7.1"),
                listFfmpegEncoders: (_, _) => Task.FromResult(new HashSet<string>(["hevc_nvenc"])),
                probeRunner: (_, a, _, _) =>
                {
                    var joined = string.Join(' ', a);
                    if (joined.Contains("-preset p3")) // Fast mode uses p3!
                        return Task.FromResult((1, "", "preset p3 unsupported", false));
                    return Task.FromResult((0, "", "", false));
                },
                cachePath: Path.Combine(tmp, "cache-7.json"));
            var capFastFails = await svcFastFails.ProbeSingleAsync(EncodingPlan.Encoders.First(e => e.Id == "hevc_nvenc"));
            check(capFastFails.IsUsable && capFastFails.Status == EncoderVerificationStatus.Available &&
                  !string.IsNullOrWhiteSpace(capFastFails.ProfileCompatibilityWarning),
                "Stage15-7: Failed Fast preset does NOT hide working High Compress/Quality encoder");

            // Test 11 & 18: Intel + AMD render nodes mapped accurately (Intel QSV uses Intel renderD128, NEVER AMD renderD129; AV1 unsupported not advertised)
            var hybridGpuEnv = new HardwareEnvironment("Linux",
            [
                new GpuDeviceInfo("Intel", "UHD Graphics 620", "8086:3ea0", "/dev/dri/renderD128", "i915"),
                new GpuDeviceInfo("AMD", "Radeon 540X", "1002:699f", "/dev/dri/renderD129", "amdgpu")
            ], false, true, true, false, true, true, true, "intel-amd-stage15");

            var qsvSawAmdNode = false;
            var qsvSawIntelNode = false;
            var svcHybrid = new EncoderCapabilityService(
                findFfmpeg: () => "/mock/ffmpeg",
                detectHardware: _ => Task.FromResult(hybridGpuEnv),
                getFfmpegVersion: (_, _) => Task.FromResult("ffmpeg version 6.1.1-3ubuntu5"),
                listFfmpegEncoders: (_, _) => Task.FromResult(new HashSet<string>(["libx264", "libvvenc", "h264_qsv", "hevc_qsv", "av1_qsv", "h264_vaapi", "hevc_vaapi", "av1_vaapi"])),
                probeRunner: (_, a, _, _) =>
                {
                    var joined = string.Join(' ', a);
                    if (joined.Contains("_qsv"))
                    {
                        if (joined.Contains("/dev/dri/renderD129")) qsvSawAmdNode = true;
                        if (joined.Contains("/dev/dri/renderD128")) qsvSawIntelNode = true;
                        if (joined.Contains("av1_qsv")) return Task.FromResult((171, "", "This version of runtime doesn't support AV1 encoding", false));
                        return Task.FromResult((0, "", "", false));
                    }
                    if (joined.Contains("av1_vaapi"))
                        return Task.FromResult((218, "", "No usable encoding profile found.", false));
                    if (joined.Contains("hevc_vaapi") && joined.Contains("/dev/dri/renderD129") && joined.Contains("p010"))
                        return Task.FromResult((218, "", "No usable encoding entrypoint found for profile VAProfileHEVCMain10", false));
                    return Task.FromResult((0, "", "", false));
                },
                cachePath: Path.Combine(tmp, "cache-11.json"));
            var hybridReport = await svcHybrid.DetectAllAsync(forceRefresh: true);
            var hevcQsvCap = hybridReport.Capabilities.First(c => c.EncoderId == "hevc_qsv");
            var hevcVaapiCap = hybridReport.Capabilities.First(c => c.EncoderId == "hevc_vaapi");
            var av1QsvCap = hybridReport.Capabilities.First(c => c.EncoderId == "av1_qsv");
            var av1VaapiCap = hybridReport.Capabilities.First(c => c.EncoderId == "av1_vaapi");
            check(!qsvSawAmdNode && (!OperatingSystem.IsLinux() || qsvSawIntelNode) &&
                  hevcQsvCap.IsUsable && hevcVaapiCap.UsableDevices?.Count == 2 &&
                  hevcVaapiCap.UsableDevices.First(d => d.DeviceId == "/dev/dri/renderD128").Supports10Bit &&
                  !hevcVaapiCap.UsableDevices.First(d => d.DeviceId == "/dev/dri/renderD129").Supports10Bit,
                "Stage15-11: Intel QSV bound to Intel renderD128 (never AMD) & VAAPI tracks Intel 10-bit vs AMD 8-bit accurately");
            check(!av1QsvCap.IsUsable && !av1VaapiCap.IsUsable,
                "Stage15-18: Physically unsupported AV1 hardware encoders are NOT falsely advertised");

            // Test 19: Mandatory 10-bit VVC selectable in 8-bit MP4 dropdown (when includeMandatory10BitIn8BitMode: true)
            var mp4Dropdown8 = EncoderCapabilityService.FilterUsableEncoders(hybridReport.Capabilities, "mp4", requiredBitDepth: 8, includeMandatory10BitIn8BitMode: true);
            check(mp4Dropdown8.Any(e => e.Id == "libvvenc") && mp4Dropdown8.Any(e => e.Id == "libx264") && mp4Dropdown8.Any(e => e.Id == "hevc_vaapi"),
                "Stage15-19: Existing encoders + mandatory 10-bit libvvenc available cleanly in MP4 dropdown");

            // Test 12, 13, 17: DependencyStateCoordinator triggers live reload, invalidates cache, and updates dropdown without restart!
            var coord = new DependencyStateCoordinator();
            var reloaded = false;
            var cacheFile = Path.Combine(tmp, "cache-reload.json");
            var hasGpuNow = false;
            var liveSvc = new EncoderCapabilityService(
                findFfmpeg: () => "/mock/ffmpeg",
                detectHardware: _ => Task.FromResult(hybridGpuEnv),
                getFfmpegVersion: (_, _) => Task.FromResult(hasGpuNow ? "ffmpeg version 6.1.1-system" : "ffmpeg version 9.1-static"),
                listFfmpegEncoders: (_, _) => Task.FromResult(new HashSet<string>(["libx264", "h264_vaapi"])),
                probeRunner: (_, a, _, _) =>
                {
                    if (!hasGpuNow && string.Join(' ', a).Contains("vaapi"))
                        return Task.FromResult((1, "", "Failed to initialise VAAPI connection", false));
                    return Task.FromResult((0, "", "", false));
                },
                cachePath: cacheFile);

            var beforeReport = await liveSvc.DetectAllAsync(forceRefresh: true);
            var beforeDropdown = EncoderCapabilityService.FilterUsableEncoders(beforeReport.Capabilities, "mp4", requiredBitDepth: 8);
            IReadOnlyList<Isuru.VC.Core.Encoder> afterDropdown = beforeDropdown;
            coord.DependencyChanged += _ =>
            {
                reloaded = true;
                liveSvc.InvalidateCache();
            };

            // Simulate installing/switching to GPU-capable system FFmpeg
            hasGpuNow = true;
            var evt = coord.NotifyChanged("Switched to GPU-capable FFmpeg", requiresHardwareReload: true, "ffmpeg");
            var afterReport = await liveSvc.DetectAllAsync(forceRefresh: false); // cache was invalidated by coordinator!
            afterDropdown = EncoderCapabilityService.FilterUsableEncoders(afterReport.Capabilities, "mp4", requiredBitDepth: 8);

            check(reloaded && coord.IsCurrent(evt.Sequence) && !afterReport.FromCache,
                "Stage15-12 & 17: DependencyStateCoordinator invalidates cache and refreshes capabilities on change");
            check(!beforeDropdown.Any(e => e.Id == "h264_vaapi") && afterDropdown.Any(e => e.Id == "h264_vaapi"),
                "Stage15-13: Converter encoder dropdown updates immediately with newly available hardware encoder without restart");

            // Regression: Linux symlink to ELF binary (e.g. python3 -> python3.12 where link length = 10 < 20!)
            if (!OperatingSystem.IsWindows())
            {
                var symDir = Path.Combine(tmp, "symlink-elf");
                Directory.CreateDirectory(symDir);
                var realElf = Path.Combine(symDir, "python3.12");
                var elfBytes = new byte[64];
                elfBytes[0] = 0x7F; elfBytes[1] = (byte)'E'; elfBytes[2] = (byte)'L'; elfBytes[3] = (byte)'F';
                elfBytes[18] = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? (byte)183 : (byte)62;
                File.WriteAllBytes(realElf, elfBytes);
                var symLink = Path.Combine(symDir, "python3");
                File.CreateSymbolicLink(symLink, "python3.12");
                var (symOk, symErr) = ManagedToolRegistry.ValidateBinaryArchitecture(symLink);
                check(symOk, $"Stage15-SymlinkELF: Linux symlinked ELF (python3 -> python3.12) validates cleanly ({symErr})");
            }

            // Regression: Installed plugin shows "Update" (and "Repair" if files missing), never "Install"!
            var plugCfg = new MpvConfigurationService(Path.Combine(tmp, "plug-check"));
            var plugDep = new DependencyUpdateService(plugCfg, new MpvPluginManager(plugCfg));
            var emptyManifest = new PluginManifest();
            var missingUosc = plugDep.InspectPlugin(emptyManifest, MpvPluginManager.UoscId, "uosc", false);
            var installedManifest = new PluginManifest
            {
                Plugins = [new ManagedPluginEntry(MpvPluginManager.UoscId, "uosc Modern UI", "5.12.0", "https://github.com/tomasklaen/uosc", plugCfg.ManagedConfigDir, true, DateTimeOffset.UtcNow, "abc")]
            };
            var activeUosc = plugDep.InspectPlugin(installedManifest, MpvPluginManager.UoscId, "uosc", true);
            var brokenUosc = plugDep.InspectPlugin(installedManifest, MpvPluginManager.UoscId, "uosc", false);
            check(missingUosc.PrimaryActionLabel == "Install" &&
                  activeUosc.PrimaryActionLabel == "Update" && activeUosc.ToolStatus == ManagedToolStatus.Installed &&
                  brokenUosc.PrimaryActionLabel == "Repair" && brokenUosc.ToolStatus == ManagedToolStatus.Broken,
                "Stage15-PluginButtons: Uninstalled->Install, Installed->Update, Missing files->Repair");

            // Regression: av1_vaapi uses -global_quality (NEVER invalid -qp!) & VAAPI DeviceName/StatusDisplay shows BOTH Intel and AMD!
            var av1Vaapi = EncodingPlan.VaapiEncoders.First(e => e.Id == "av1_vaapi");
            foreach (var m in new[] { Mode.Compress, Mode.Fast, Mode.Quality })
            {
                var pArgs = EncodingPlan.Preset(av1Vaapi, m, 8, EncodingProfileMode.LegacyCompatible);
                check(!pArgs.Contains("-qp") && pArgs.Contains("-global_quality") && pArgs.Contains("CQP"),
                    $"Stage15-AV1VAAPI: av1_vaapi {m} uses -rc_mode CQP -global_quality (never invalid -qp)");
            }
            check(hevcVaapiCap.DeviceName.Contains("Intel") && hevcVaapiCap.DeviceName.Contains("AMD") &&
                  hevcVaapiCap.StatusDisplay.Contains("renderD128") && hevcVaapiCap.StatusDisplay.Contains("renderD129"),
                "Stage15-MultiGpuDisplay: VAAPI capability exposes BOTH Intel renderD128 and AMD renderD129 clearly");

            // Regression: Detect Best Build ranks strictly according to all 5 FfmpegUpdateMode values!
            var savedMode = ManagedToolRegistry.Default.ResolutionMode;
            ManagedToolRegistry.Default.ResolutionMode = DependencyResolutionMode.HybridAutomatic;
            try
            {
                var linuxHybridProfile = new MachineCompatibilityProfile(
                    "Linux", "Ubuntu 24.04", "Ubuntu", "24.04", "7.0", "x64", "AVX2",
                    hybridGpuEnv.Gpus, null, null, false, false, true, true, true,
                    ["/dev/dri/renderD128", "/dev/dri/renderD129"],
                    new Dictionary<string, bool> { ["/dev/dri/renderD128"] = true, ["/dev/dri/renderD129"] = true },
                    ["libva.so.2", "iHD_drv_video.so", "radeonsi_drv_video.so"], null, [], "fp-mode-test");

                var modeCandidates = new[]
                {
                    new FfmpegCandidate("sys-6.1.1", "6.1.1", "System Package (Ubuntu / OS)", "System Verified", DateTimeOffset.UtcNow, "Linux", "x64",
                        "", "sha1", null, null, [], [], [], ["cpu", "vaapi", "qsv"], null, null, null,
                        FfmpegSecurityStatus.Supported, FfmpegCompatibilityConfidence.High, "GPL", true, IsPackageManaged: true),
                    new FfmpegCandidate("btbn-9.1", "9.1", "BtbN FFmpeg-Builds (Official)", "Stable 9.1", DateTimeOffset.UtcNow, "Linux", "x64",
                        "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n9.1-linux64-gpl.tar.xz", "sha2", null, null, [], [], [], ["nvenc", "vaapi", "qsv", "cpu"], null, new Version(570, 0), null,
                        FfmpegSecurityStatus.Supported, FfmpegCompatibilityConfidence.Medium, "GPL", true, IsPackageManaged: false),
                    new FfmpegCandidate("btbn-master", "master-git", "BtbN FFmpeg-Builds (Official)", "Git Master", DateTimeOffset.UtcNow, "Linux", "x64",
                        "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-linux64-gpl.tar.xz", "sha3", null, null, [], [], [], ["nvenc", "vaapi", "qsv", "cpu"], null, null, null,
                        FfmpegSecurityStatus.Supported, FfmpegCompatibilityConfidence.Medium, "GPL", true, IsPackageManaged: false),
                    new FfmpegCandidate("btbn-6.1-legacy", "6.1", "BtbN FFmpeg-Builds (Official)", "Stable 6.1", DateTimeOffset.UtcNow, "Linux", "x64",
                        "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n6.1-linux64-gpl.tar.xz", "sha4", null, null, [], [], [], ["nvenc", "vaapi", "qsv", "cpu"], null, new Version(520, 56), null,
                        FfmpegSecurityStatus.Maintenance, FfmpegCompatibilityConfidence.Medium, "GPL", true, IsPackageManaged: false),
                    new FfmpegCandidate("private-import-custom", "7.1-custom", "Custom Private Import", "Custom", DateTimeOffset.UtcNow, "Linux", "x64",
                        "", "sha5", null, null, [], [], [], ["cpu", "vaapi", "qsv"], null, null, null,
                        FfmpegSecurityStatus.Supported, FfmpegCompatibilityConfidence.High, "User", true, IsPackageManaged: false)
                };

                var topSmart = FfmpegCompatibilityService.RankCandidates(modeCandidates, linuxHybridProfile, FfmpegUpdateMode.SmartCompatible)[0];
                var topLatest = FfmpegCompatibilityService.RankCandidates(modeCandidates, linuxHybridProfile, FfmpegUpdateMode.LatestStable)[0];
                var topMaxHw = FfmpegCompatibilityService.RankCandidates(modeCandidates, linuxHybridProfile, FfmpegUpdateMode.MaximumHardwareSupport)[0];
                var topCustom = FfmpegCompatibilityService.RankCandidates(modeCandidates, linuxHybridProfile, FfmpegUpdateMode.CustomPrivateImport)[0];
                var topLegacy = FfmpegCompatibilityService.RankCandidates(modeCandidates, linuxHybridProfile, FfmpegUpdateMode.LegacyCompatibility)[0];

                check(topSmart.BuildId == "sys-6.1.1", $"Stage15-UpdateModes: SmartCompatible chooses GPU-compatible System FFmpeg (got {topSmart.BuildId})");
                check(topLatest.BuildId == "btbn-9.1", $"Stage15-UpdateModes: LatestStable chooses newest official Stable 9.1 (got {topLatest.BuildId})");
                check(topMaxHw.BuildId == "sys-6.1.1", $"Stage15-UpdateModes: MaximumHardwareSupport chooses dynamic Linux VAAPI+QSV build (got {topMaxHw.BuildId})");
                check(topCustom.BuildId == "private-import-custom", $"Stage15-UpdateModes: CustomPrivateImport chooses imported custom build (got {topCustom.BuildId})");
                check(topLegacy.BuildId is "sys-6.1.1" or "btbn-6.1-legacy", $"Stage15-UpdateModes: LegacyCompatibility chooses 6.x legacy branch over 9.1/master (got {topLegacy.BuildId})");
            }
            finally
            {
                ManagedToolRegistry.Default.ResolutionMode = savedMode;
            }
        }
        finally
        {
            ManagedToolRegistry.SetDefault(savedRegistry);
            Tools.SetActiveFfmpegInstallation(savedActiveFf);
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    private static string WriteExecScript(string path, string content)
    {
        File.WriteAllText(path, content, new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        return Path.GetFullPath(path);
    }
}
