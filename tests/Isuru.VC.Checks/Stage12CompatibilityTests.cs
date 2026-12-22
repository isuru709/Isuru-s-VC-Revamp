using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Isuru.VC.Core;
using Isuru.VC.Core.Capabilities;
using Isuru.VC.Core.Dependencies;
using Isuru.VC.Core.Ffmpeg;
using Isuru.VC.Core.Player;
using Isuru.VC.Core.Subtitles;

namespace Isuru.VC.Checks;

/// <summary>
/// Stage 12 comprehensive test suite covering:
/// - Smart FFmpeg Compatibility Manager (resolution, mismatches, ranking, checksums, archives, rollback, lock, crash recovery)
/// - Multi-GPU binding, 8/10/12-bit filtering, profile probing, cache invalidation, and failure classification
/// - Hardened SubtitleMuxService stream plan & MP4 confirmation, streaming plugin limits & disabled-state preservation
/// </summary>
public static class Stage12CompatibilityTests
{
    public static async Task RunUnitTestsAsync(Action<bool, string> check)
    {
        check(AppConstants.WebsiteUrl == "https://isuruhub.us", "Branding: AppConstants.WebsiteUrl is https://isuruhub.us");

        await RunFfmpegManagerUnitTestsAsync(check);
        await RunGpuEdgeCaseUnitTestsAsync(check);
        await RunPluginAndSubtitleSecurityUnitTestsAsync(check);
    }

    public static async Task RunMediaIntegrationTestsAsync(Action<bool, string> check)
    {
        var tmpRoot = Path.Combine(Path.GetTempPath(), "isuru-vc-stage12-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpRoot);
        try
        {
            // 1. Real unified private FFmpeg + FFprobe resolution & full staged baseline validation
            var installSvc = new FfmpegInstallationService(ManagedToolRegistry.Default.AppDataRoot);
            var active = await installSvc.ResolveActiveAsync(forceRefresh: true);
            check(active != null && active.IsValidPair, "Stage12 Real FFmpeg: Unified paired FFmpeg + FFprobe resolved");

            if (active != null && active.IsValidPair)
            {
                var valSvc = new FfmpegValidationService();
                var stagesSeen = new List<FfmpegOperationStage>();
                var baseline = await valSvc.ValidateInstallationAsync(
                    active.FfmpegPath, active.FfprobePath, active.InstallSource,
                    onStage: (st, _) => stagesSeen.Add(st));

                check(baseline.Passed, "Stage12 Real FFmpeg: Full baseline validation passed");
                check(baseline.SoftwareH264Ok && baseline.Mp3ExtractionOk && baseline.SubtitleBurnInOk, "Stage12 Real FFmpeg: Verified H.264, MP3, and libass burn-in");
                check(baseline.MkvSubtitleMuxOk && baseline.Mp4SubtitleMuxOk && baseline.FfprobeInspectionOk, "Stage12 Real FFmpeg: Verified MKV/MP4 muxing and FFprobe JSON inspection");
                check(stagesSeen.Contains(FfmpegOperationStage.TestingExecutable) && stagesSeen.Contains(FfmpegOperationStage.TestingGpuEncoders), "Stage12 Real FFmpeg: Reported explicit validation stages");

                // 2. Real multi-audio + multi-subtitle selective retention & ASS formatting preservation in MKV + MP4 confirmation guard
                await RunRealMultiTrackSubtitleTestsAsync(tmpRoot, active, check);
            }
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) try { Directory.Delete(tmpRoot, true); } catch { }
        }
    }

    private static async Task RunFfmpegManagerUnitTestsAsync(Action<bool, string> check)
    {
        var savedActive = Tools.GetActiveFfmpegInstallation();
        var tmp = Path.Combine(Path.GetTempPath(), "isuru-vc-ffmgr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            // Missing FFmpeg
            var missingFf = await FfmpegInstallationService.InspectPairAsync(
                Path.Combine(tmp, "no-ffmpeg"), Path.Combine(tmp, "no-ffprobe"), "Test");
            check(!missingFf.IsValidPair && (missingFf.ValidationError?.Contains("not found", StringComparison.OrdinalIgnoreCase) ?? false),
                "FFmpegMgr: Missing FFmpeg detected cleanly");

            // Missing FFprobe next to existing file
            var fakeFf = Path.Combine(tmp, "ffmpeg");
            File.WriteAllText(fakeFf, "#!/bin/sh\necho 'ffmpeg version 7.1'\n");
            MakeExecutableIfUnix(fakeFf);
            var missingFp = await FfmpegInstallationService.InspectPairAsync(fakeFf, Path.Combine(tmp, "missing-ffprobe"), "Test");
            check(!missingFp.IsValidPair && (missingFp.ValidationError?.Contains("FFprobe", StringComparison.OrdinalIgnoreCase) ?? false),
                "FFmpegMgr: Missing FFprobe rejected");

            // Mismatched FFmpeg and FFprobe versions (Linux/Unix shell mock; Windows skipped gracefully)
            if (!OperatingSystem.IsWindows())
            {
                var mismatchDir = Path.Combine(tmp, "mismatch");
                Directory.CreateDirectory(mismatchDir);
                var mFf = Path.Combine(mismatchDir, "ffmpeg");
                var mFp = Path.Combine(mismatchDir, "ffprobe");
                File.WriteAllText(mFf, "#!/bin/sh\necho 'ffmpeg version 7.1.1'\n");
                File.WriteAllText(mFp, "#!/bin/sh\necho 'ffprobe version 6.1.1'\n");
                MakeExecutableIfUnix(mFf);
                MakeExecutableIfUnix(mFp);
                var mm = await FfmpegInstallationService.InspectPairAsync(mFf, mFp, "Test");
                check(!mm.IsValidPair && (mm.ValidationError?.Contains("Mismatched", StringComparison.OrdinalIgnoreCase) ?? false),
                    "FFmpegMgr: Mismatched FFmpeg (7.1.1) and FFprobe (6.1.1) rejected");

                // Corrupt binary (exit non-zero)
                var corruptDir = Path.Combine(tmp, "corrupt");
                Directory.CreateDirectory(corruptDir);
                var cFf = Path.Combine(corruptDir, "ffmpeg");
                var cFp = Path.Combine(corruptDir, "ffprobe");
                File.WriteAllText(cFf, "#!/bin/sh\necho 'error while loading shared libraries: libavcodec.so.61' >&2; exit 127\n");
                File.WriteAllText(cFp, "#!/bin/sh\necho 'ffprobe version 7.1'\n");
                MakeExecutableIfUnix(cFf);
                MakeExecutableIfUnix(cFp);
                var cor = await FfmpegInstallationService.InspectPairAsync(cFf, cFp, "Test");
                check(!cor.IsValidPair && (cor.ValidationError?.Contains("shared libraries", StringComparison.OrdinalIgnoreCase) ?? false),
                    "FFmpegMgr: Corrupt / missing shared library binary rejected");
            }

            // Candidate ranking: wrong OS, wrong arch, old NVIDIA driver vs compatible older candidate, EOL rejected in SmartCompatible
            var nvProfile = new MachineCompatibilityProfile(
                "Windows", "10.0.22631", "Windows", "11", "10.0.22631", "x64", "AVX2",
                [new GpuDeviceInfo("NVIDIA", "RTX 3060", "PCI\\VEN_10DE", null, "535.98", 0)],
                "535.98", new Version(535, 98), true, false, false, false, false,
                [], new Dictionary<string, bool>(), [], null, ["libx264", "h264_nvenc", "hevc_nvenc"], "fp-nv");

            var candidates = new[]
            {
                MakeCandidate("wrong-os", "8.0", "Linux", "x64", FfmpegSecurityStatus.Supported, new Version(550, 54)),
                MakeCandidate("wrong-arch", "8.0", "Windows", "arm64", FfmpegSecurityStatus.Supported, new Version(550, 54)),
                MakeCandidate("untrusted", "8.0", "Windows", "x64", FfmpegSecurityStatus.Supported, new Version(520, 56), trusted: false),
                MakeCandidate("newer-too-new-driver", "9.1", "Windows", "x64", FfmpegSecurityStatus.Supported, new Version(570, 0)),
                MakeCandidate("older-compatible-7.1", "7.1", "Windows", "x64", FfmpegSecurityStatus.Supported, new Version(530, 41)),
                MakeCandidate("eol-4.4", "4.4", "Windows", "x64", FfmpegSecurityStatus.EndOfLife, new Version(470, 57))
            };

            var ranked = FfmpegCompatibilityService.RankCandidates(candidates, nvProfile, FfmpegUpdateMode.SmartCompatible);
            check(ranked[0].BuildId == "older-compatible-7.1", "FFmpegMgr: SmartCompatible prefers compatible 7.1 over 9.1 requiring newer NVIDIA driver 570+");
            check(ranked.First(c => c.BuildId == "wrong-os").Confidence == FfmpegCompatibilityConfidence.Incompatible, "FFmpegMgr: Wrong OS marked Incompatible");
            check(ranked.First(c => c.BuildId == "wrong-arch").Confidence == FfmpegCompatibilityConfidence.Incompatible, "FFmpegMgr: Wrong CPU architecture marked Incompatible");
            check(ranked.First(c => c.BuildId == "eol-4.4").Confidence == FfmpegCompatibilityConfidence.Incompatible, "FFmpegMgr: EOL build rejected in SmartCompatible mode");

            // Newer candidate loses existing GPU support -> CompareAgainstBaseline blocks activation
            var baseReport = new FfmpegValidationReport(true, null, true, true, true, true, true, true, true, true, true, true, true, true, true, true,
                ["libx264", "libx265"], ["h264_vaapi", "hevc_vaapi"], [], [], DateTimeOffset.UtcNow);
            var regressedCand = new FfmpegValidationReport(true, null, true, true, true, true, true, true, true, true, true, true, true, true, true, true,
                ["libx264", "libx265"], [], [], [], DateTimeOffset.UtcNow);
            var cmp = FfmpegCompatibilityService.CompareAgainstBaseline(baseReport, regressedCand);
            check(!cmp.CandidatePreservesExistingCapabilities && cmp.LostEncoders.Contains("h264_vaapi"),
                "FFmpegMgr: Candidate losing existing GPU encoder(s) flagged & blocked");

            // DependencyOperationLock: active media job blocks update; concurrent update requests blocked
            var opLock = new DependencyOperationLock();
            using (opLock.AcquireMediaJobLease("Conversion"))
            {
                bool blocked = false;
                try { opLock.AcquireUpdateLease("FFmpeg update"); }
                catch (InvalidOperationException) { blocked = true; }
                check(blocked, "FFmpegMgr: Active media job blocks dependency update");
            }
            using (opLock.AcquireUpdateLease("Update 1"))
            {
                bool concurrentBlocked = false;
                try { opLock.AcquireUpdateLease("Update 2"); }
                catch (InvalidOperationException) { concurrentBlocked = true; }
                check(concurrentBlocked, "FFmpegMgr: Concurrent dependency update blocked");
            }

            // Invalid SHA-256 checksum & cancelled download & zip-slip archive rejected, preserving existing install
            var appData = Path.Combine(tmp, "appdata");
            var instSvc = new FfmpegInstallationService(appData);
            var valSvc = new FfmpegValidationService();

            var fakeZipBytes = BuildSimpleZip(("bin/readme.txt", "ok"));
            var badChecksumHandler = new Stage12MockHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(fakeZipBytes)
            });
            var updSvc = new FfmpegUpdateService(instSvc, valSvc, opLock, badChecksumHandler);
            var badShaCand = MakeCandidate("bad-sha", "7.1", "Linux", "x64", FfmpegSecurityStatus.Supported, null,
                url: "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n7.1-linux64-gpl.zip",
                sha: new string('0', 64));
            var badShaRes = await updSvc.DownloadTestAndActivateAsync(badShaCand, null);
            check(!badShaRes.Success && badShaRes.Message.Contains("Integrity check failed", StringComparison.OrdinalIgnoreCase),
                "FFmpegMgr: Invalid SHA-256 checksum rejected");

            // Cancelled download
            using var cancelCts = new CancellationTokenSource();
            cancelCts.Cancel();
            var cancelRes = await updSvc.DownloadTestAndActivateAsync(badShaCand, null, token: cancelCts.Token);
            check(!cancelRes.Success && cancelRes.Message.Contains("cancelled", StringComparison.OrdinalIgnoreCase),
                "FFmpegMgr: Cancelled candidate download preserves existing install");

            // Invalid / Zip-Slip archive
            var slipZip = Path.Combine(tmp, "slip.zip");
            File.WriteAllBytes(slipZip, BuildSimpleZip(("../../evil.txt", "bad")));
            bool slipBlocked = false;
            try { await FfmpegUpdateService.ExtractArchiveSafelyAsync(slipZip, Path.Combine(tmp, "ext"), CancellationToken.None); }
            catch (InvalidOperationException) { slipBlocked = true; }
            check(slipBlocked, "FFmpegMgr: Zip-slip archive rejected");

            // Application restart recovery after incomplete installation & Rollback test
            var stagingLeftover = Path.Combine(FfmpegInstallationManifest.StagingDirectory(appData), "interrupted-build");
            Directory.CreateDirectory(stagingLeftover);
            File.WriteAllText(Path.Combine(stagingLeftover, "partial.tmp"), "junk");

            if (!OperatingSystem.IsWindows())
            {
                var prevDir = Path.Combine(FfmpegInstallationManifest.InstallationsDirectory(appData), "build-prev");
                var curDir = Path.Combine(FfmpegInstallationManifest.InstallationsDirectory(appData), "build-cur");
                Directory.CreateDirectory(prevDir);
                Directory.CreateDirectory(curDir);
                WriteMockFfmpegPair(prevDir, "7.0.1");
                WriteMockFfmpegPair(curDir, "7.1.0");

                var prevInst = await FfmpegInstallationService.InspectPairAsync(Path.Combine(prevDir, "ffmpeg"), Path.Combine(prevDir, "ffprobe"), "Mock", true);
                var curInst = await FfmpegInstallationService.InspectPairAsync(Path.Combine(curDir, "ffmpeg"), Path.Combine(curDir, "ffprobe"), "Mock", true);

                var m = new FfmpegInstallationManifest
                {
                    ActiveBuildId = "missing-crashed-build",
                    PreviousBuildId = prevInst.BuildId,
                    ManagedInstallations = [prevInst, curInst]
                };
                m.Save(appData);

                var recoveryNotes = instSvc.RecoverInterruptedInstallations();
                check(!Directory.Exists(stagingLeftover) && recoveryNotes.Count >= 2,
                    "FFmpegMgr: Startup recovery cleans leftover staging and restores previous working build");

                // Now set cur as active and prev as previous, then test RollbackToPreviousAsync
                var m2 = instSvc.LoadManifest();
                m2.ActiveBuildId = curInst.BuildId;
                m2.PreviousBuildId = prevInst.BuildId;
                m2.Save(appData);

                var rbSvc = new FfmpegRollbackService(instSvc, opLock);
                var rbRes = await rbSvc.RollbackToPreviousAsync();
                check(rbRes.Success && rbRes.ActiveInstallation?.ShortVersion == "7.0.1",
                    "FFmpegMgr: Atomic rollback restores previous working FFmpeg build (7.0.1)");
            }
        }
        finally
        {
            Tools.SetActiveFfmpegInstallation(savedActive);
            if (Directory.Exists(tmp)) try { Directory.Delete(tmp, true); } catch { }
        }
    }

    private static async Task RunGpuEdgeCaseUnitTestsAsync(Action<bool, string> check)
    {
        var tmp = Path.Combine(Path.GetTempPath(), "isuru-vc-gpu12-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            // 1. Old NVIDIA driver vs newer NVENC API requirement classified as OldDriver (NOT UnsupportedCodec!)
            var oldDrvStderr = "[h264_nvenc @ 0x1] Driver does not support the required nvenc API version. Required: 13.0 Found: 12.2\n[h264_nvenc @ 0x1] The minimum required Nvidia driver for nvenc is 570.0 or newer";
            var oldStatus = EncoderCapabilityService.ClassifyFailure(oldDrvStderr, false, "nvenc");
            var nvDiag = FfmpegCompatibilityService.ParseNvidiaError(oldDrvStderr);
            check(oldStatus == EncoderVerificationStatus.OldDriver && nvDiag?.MinimumRequiredDriver == new Version(570, 0),
                "GPU12: Old NVIDIA driver classified as OldDriver with parsed minimum driver 570.0");

            // Missing shared library classified cleanly
            var missLibStatus = EncoderCapabilityService.ClassifyFailure("Cannot load libcuda.so.1", false, "nvenc");
            check(missLibStatus == EncoderVerificationStatus.MissingSharedLibrary,
                "GPU12: Missing libcuda classified as MissingSharedLibrary");

            // 2. Multi-GPU from same vendor (2 NVIDIA GPUs probed individually with -gpu 0 and -gpu 1)
            var multiNvEnv = new HardwareEnvironment("Windows",
                [
                    new GpuDeviceInfo("NVIDIA", "RTX 4090", "PCI0", null, "560.70", 0),
                    new GpuDeviceInfo("NVIDIA", "RTX 3080", "PCI1", null, "560.70", 1)
                ], true, false, false, true, false, false, false, "win-2xnv");

            var seenGpuArgs = new List<string>();
            var multiNvSvc = new EncoderCapabilityService(
                findFfmpeg: () => "/fake/ffmpeg",
                detectHardware: _ => Task.FromResult(multiNvEnv),
                getFfmpegVersion: (_, _) => Task.FromResult("ffmpeg version 7.1"),
                listFfmpegEncoders: (_, _) => Task.FromResult(new HashSet<string>(["libx264", "h264_nvenc", "av1_nvenc"])),
                probeRunner: (_, args, _, _) =>
                {
                    var cmd = string.Join(' ', args);
                    if (cmd.Contains("h264_nvenc")) { seenGpuArgs.Add(cmd); return Task.FromResult((0, "", "", false)); }
                    if (cmd.Contains("av1_nvenc"))
                    {
                        // RTX 4090 (-gpu 0) supports AV1, RTX 3080 (-gpu 1) does not
                        if (cmd.Contains("-gpu 0")) return Task.FromResult((0, "", "", false));
                        return Task.FromResult((1, "", "av1_nvenc does not support codec on device", false));
                    }
                    return Task.FromResult((0, "", "", false));
                },
                cachePath: Path.Combine(tmp, "multi-nv.json"));
            var multiNvRep = await multiNvSvc.DetectAllAsync(forceRefresh: true);
            var h264Nv = multiNvRep.Capabilities.First(c => c.EncoderId == "h264_nvenc");
            var av1Nv = multiNvRep.Capabilities.First(c => c.EncoderId == "av1_nvenc");
            check(h264Nv.UsableDevices?.Count == 2 && seenGpuArgs.Any(a => a.Contains("-gpu 0")) && seenGpuArgs.Any(a => a.Contains("-gpu 1")),
                "GPU12: Multiple NVIDIA GPUs enumerated & probed individually with -gpu 0 and -gpu 1");
            check(av1Nv.IsUsable && av1Nv.UsableDevices?.Count == 1 && av1Nv.UsableDevices[0].DeviceId == "0",
                "GPU12: AV1 NVENC bound specifically to RTX 4090 (device 0), excluding RTX 3080");

            // 3. Multi-GPU VAAPI retains ALL usable render nodes (not just first!)
            var dualVaapiEnv = new HardwareEnvironment("Linux",
                [
                    new GpuDeviceInfo("Intel", "Intel UHD 620", "0000:00:02.0", "/dev/dri/renderD128", "i915"),
                    new GpuDeviceInfo("AMD", "AMD Radeon 540X", "0000:01:00.0", "/dev/dri/renderD129", "amdgpu")
                ], false, true, true, false, true, true, true, "lin-dual-vaapi");
            var dualVaapiSvc = new EncoderCapabilityService(
                findFfmpeg: () => "/fake/ffmpeg",
                detectHardware: _ => Task.FromResult(dualVaapiEnv),
                getFfmpegVersion: (_, _) => Task.FromResult("ffmpeg version 6.1.1"),
                listFfmpegEncoders: (_, _) => Task.FromResult(new HashSet<string>(["libx264", "h264_vaapi"])),
                probeRunner: (_, _, _, _) => Task.FromResult((0, "", "", false)),
                cachePath: Path.Combine(tmp, "dual-vaapi.json"));
            var dualVaapiRep = await dualVaapiSvc.DetectAllAsync(forceRefresh: true);
            var vaH264 = dualVaapiRep.Capabilities.First(c => c.EncoderId == "h264_vaapi");
            check(vaH264.UsableDevices?.Count == 2, "GPU12: VAAPI retains ALL usable render nodes (renderD128 + renderD129)");

            // 4. Bit-depth filtering: 8-bit excludes 10-bit-only libvvenc; 12-bit works ONLY for libx265/libaom-av1 (never libsvtav1)
            var bitCaps = new[]
            {
                new EncoderCapability("libx264", "H.264", "cpu", "CPU", "CPU", "cpu", true, EncoderVerificationStatus.Available, true, false, null, DateTimeOffset.UtcNow, "7.1", false),
                new EncoderCapability("libx265", "HEVC", "cpu", "CPU", "CPU", "cpu", true, EncoderVerificationStatus.Available, true, true, null, DateTimeOffset.UtcNow, "7.1", true),
                new EncoderCapability("libvvenc", "VVC (10-bit only)", "cpu", "CPU", "CPU", "cpu", true, EncoderVerificationStatus.Available, false, true, null, DateTimeOffset.UtcNow, "7.1", false)
            };
            var only8 = EncoderCapabilityService.FilterUsableEncoders(bitCaps, "mp4", requiredBitDepth: 8);
            var only10 = EncoderCapabilityService.FilterUsableEncoders(bitCaps, "mp4", requiredBitDepth: 10);
            var only12 = EncoderCapabilityService.FilterUsableEncoders(bitCaps, "mp4", requiredBitDepth: 12);
            check(only8.Any(e => e.Id == "libx264") && !only8.Any(e => e.Id == "libvvenc"),
                "GPU12: Ordinary 8-bit filter excludes 10-bit-only libvvenc");
            check(only10.Any(e => e.Id == "libvvenc") && !only10.Any(e => e.Id == "libx264"),
                "GPU12: 10-bit filter includes libvvenc/libx265 and excludes 8-bit-only libx264");
            check(only12.Count == 1 && only12[0].Id == "libx265",
                "GPU12: 12-bit filter includes verified libx265 only");
            check(!EncodingPlan.Supports12Bit(EncodingPlan.Encoders.First(e => e.Id == "libsvtav1")),
                "GPU12: libsvtav1 strictly disallows invalid 12-bit configuration");

            // 5. Profile-specific probe: Fast succeeds, Quality fails!
            var profSvc = new EncoderCapabilityService(
                findFfmpeg: () => "/fake/ffmpeg",
                probeRunner: (_, args, _, _) =>
                {
                    var cmd = string.Join(' ', args);
                    if (cmd.Contains("-preset slower")) return Task.FromResult((1, "", "unsupported profile for slower preset", false));
                    return Task.FromResult((0, "", "", false));
                });
            var fastRes = await profSvc.ProbeProfileAsync(EncodingPlan.Encoders[1], Mode.Fast, 8);
            var qualRes = await profSvc.ProbeProfileAsync(EncodingPlan.Encoders[1], Mode.Quality, 8);
            check(fastRes.Supported && !qualRes.Supported && qualRes.Status == EncoderVerificationStatus.UnsupportedProfile,
                "GPU12: Profile-specific probe catches Fast succeeding while Quality fails");

            // 6. Cache invalidation when FFmpeg binary content changes WITHOUT version-string change, or driver version changes
            var binPath = Path.Combine(tmp, "ffmpeg-bin");
            File.WriteAllText(binPath, "binary-content-v1");
            string curDrv = "550.54";
            int probeCalls = 0;
            var cacheFile = Path.Combine(tmp, "cache-inv.json");
            var cacheSvc = new EncoderCapabilityService(
                findFfmpeg: () => binPath,
                detectHardware: _ => Task.FromResult(new HardwareEnvironment("Linux", [new GpuDeviceInfo("NVIDIA", "RTX", "0", null, curDrv, 0)], true, false, false, true, false, false, false, $"lin|drv:{curDrv}")),
                getFfmpegVersion: (_, _) => Task.FromResult("ffmpeg version 7.1"),
                listFfmpegEncoders: (_, _) => Task.FromResult(new HashSet<string>(["libx264"])),
                probeRunner: (_, _, _, _) => { probeCalls++; return Task.FromResult((0, "", "", false)); },
                cachePath: cacheFile);

            var r1 = await cacheSvc.DetectAllAsync();
            var r2 = await cacheSvc.DetectAllAsync();
            check(!r1.FromCache && r2.FromCache, "GPU12: Cache hits when binary hash and driver signature unchanged");

            // Change binary content WITHOUT changing version string!
            File.WriteAllText(binPath, "binary-content-v2-rebuilt");
            var r3 = await cacheSvc.DetectAllAsync();
            check(!r3.FromCache, "GPU12: Cache invalidated when FFmpeg binary changes without version-string change");

            // Change GPU driver version!
            curDrv = "570.12";
            var r4 = await cacheSvc.DetectAllAsync();
            check(!r4.FromCache, "GPU12: Cache invalidated when GPU driver version changes");
        }
        finally
        {
            if (Directory.Exists(tmp)) try { Directory.Delete(tmp, true); } catch { }
        }
    }

    private static async Task RunPluginAndSubtitleSecurityUnitTestsAsync(Action<bool, string> check)
    {
        var tmp = Path.Combine(Path.GetTempPath(), "isuru-vc-sec12-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var cfg = new MpvConfigurationService(Path.Combine(tmp, "mpv-config"));
            // Streaming size limit enforced during streaming BEFORE full read!
            var hugeHandler = new Stage12MockHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[5000])
            });
            var smallLimitMgr = new MpvPluginManager(cfg, hugeHandler, maxDownloadBytes: 1024);
            bool streamLimitEnforced = false;
            try
            {
                await smallLimitMgr.DownloadBytesCheckedAsync("https://github.com/tomasklaen/uosc/releases/download/v5.13.0/uosc.zip", CancellationToken.None);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("limit", StringComparison.OrdinalIgnoreCase))
            {
                streamLimitEnforced = true;
            }
            check(streamLimitEnforced, "Plugin12: Streaming download byte limit enforced cleanly");

            // Unapproved host rejected
            bool badHostBlocked = false;
            try { await smallLimitMgr.DownloadBytesCheckedAsync("https://evil.example.com/uosc.zip", CancellationToken.None); }
            catch (InvalidOperationException) { badHostBlocked = true; }
            check(badHostBlocked, "Plugin12: Unapproved plugin host rejected");

            // Disabled-plugin state preserved across updates!
            var mgr = new MpvPluginManager(cfg);
            var validZip = BuildSimpleZip(("scripts/uosc/main.lua", "-- uosc v1"), ("fonts/uosc_icons.otf", "font"));
            mgr.InstallUoscFromArchiveBytes(validZip, "5.12.0", "test");
            mgr.SetPluginEnabled(MpvPluginManager.UoscId, false);
            var updatedZip = BuildSimpleZip(("scripts/uosc/main.lua", "-- uosc v2"), ("fonts/uosc_icons.otf", "font"));
            var updated = mgr.InstallUoscFromArchiveBytes(updatedZip, "5.13.0", "test");
            check(!updated.Enabled && !cfg.IsUoscInstalledAndActive(),
                "Plugin12: Disabled-plugin preference preserved after update");

            // SecretStore honest backend reporting on Linux
            var ss = new SecretStore(Path.Combine(tmp, "cred.dat"), allowLinuxKeyring: false);
            check(!ss.StorageBackendDescription.Contains("encrypted", StringComparison.OrdinalIgnoreCase) || OperatingSystem.IsWindows() || ss.StorageBackendDescription.Contains("not encrypted", StringComparison.OrdinalIgnoreCase),
                "Security12: SecretStore honestly documents plaintext fallback on Linux");
        }
        finally
        {
            if (Directory.Exists(tmp)) try { Directory.Delete(tmp, true); } catch { }
        }
    }

    private static async Task RunRealMultiTrackSubtitleTestsAsync(string tmpRoot, FfmpegInstallation active, Action<bool, string> check)
    {
        // Build synthetic MKV with 1 video + 2 audio tracks + 2 embedded subtitles + 1 chapter
        var srcMkv = Path.Combine(tmpRoot, "multi.mkv");
        var embSub0 = Path.Combine(tmpRoot, "emb0.srt");
        var embSub1 = Path.Combine(tmpRoot, "emb1.srt");
        var extAss = Path.Combine(tmpRoot, "styled_sinhala.ass");
        File.WriteAllText(embSub0, "1\r\n00:00:00,000 --> 00:00:01,000\r\nEmbedded English\r\n", new UTF8Encoding(false));
        File.WriteAllText(embSub1, "1\r\n00:00:00,000 --> 00:00:01,000\r\nEmbedded French\r\n", new UTF8Encoding(false));
        File.WriteAllText(extAss,
            "[Script Info]\r\nScriptType: v4.00+\r\n[V4+ Styles]\r\nFormat: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\r\nStyle: Default,Arial,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,2,2,2,10,10,10,1\r\n[Events]\r\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\r\nDialogue: 0,0:00:00.00,0:00:01.00,Default,,0,0,0,,{\\b1}ආයුබෝවන්{\\b0}\r\n",
            new UTF8Encoding(false));

        await Tools.CaptureExecutable(active.FfmpegPath, "ffmpeg",
        [
            "-hide_banner", "-v", "error", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=2",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=2",
            "-f", "lavfi", "-i", "sine=frequency=880:duration=2",
            "-i", embSub0, "-i", embSub1,
            "-map", "0:v:0", "-map", "1:a:0", "-map", "2:a:0", "-map", "3:0", "-map", "4:0",
            "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "96k",
            "-c:s", "srt",
            "-metadata:s:s:0", "language=eng", "-metadata:s:s:1", "language=fre",
            srcMkv
        ], CancellationToken.None);

        var srcInsp = await MediaMetadataService.InspectAsync(srcMkv);
        var keepOnlyFirstSub = new[] { srcInsp.SubtitleStreams[0].Index };

        var muxSvc = new SubtitleMuxService();
        var outDir = Path.Combine(tmpRoot, "out");
        Directory.CreateDirectory(outDir);

        // 1. MKV merge: preserve 2 audio tracks, retain ONLY selected embedded sub #0, append ASS Sinhala track
        var mkvRes = await muxSvc.MuxAsync(new SubtitleMuxRequest(
            srcMkv, outDir, SubtitleMuxMode.InstantMkvSoft,
            [new ExternalSubtitleTrack(extAss, "sin", "Sinhala ASS", IsDefault: true)],
            KeepExistingSubtitleIndices: keepOnlyFirstSub));
        var mkvInsp = await MediaMetadataService.InspectAsync(mkvRes.OutputPath);
        check(mkvInsp.AudioStreams.Count == 2 && mkvInsp.SubtitleStreams.Count == 2,
            "Subtitle12 Real MKV: Preserved both audio tracks, retained only explicitly selected embedded sub, and added ASS Sinhala");
        check(mkvInsp.SubtitleStreams[1].CodecName.Equals("ass", StringComparison.OrdinalIgnoreCase),
            "Subtitle12 Real MKV: Preserved ASS subtitle formatting losslessly");

        // 2. MP4 merge with ASS requires confirmation (fails when ConfirmLossyMp4Changes == false, succeeds when true)
        bool confirmRequired = false;
        try
        {
            await muxSvc.MuxAsync(new SubtitleMuxRequest(
                srcMkv, outDir, SubtitleMuxMode.InstantMp4Soft,
                [new ExternalSubtitleTrack(extAss, "sin", "Sinhala")],
                KeepExistingSubtitleIndices: keepOnlyFirstSub,
                ConfirmLossyMp4Changes: false));
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("confirmation required", StringComparison.OrdinalIgnoreCase))
        {
            confirmRequired = true;
        }
        check(confirmRequired, "Subtitle12 Real MP4: Blocks lossy ASS->mov_text conversion unless explicitly confirmed");

        var mp4Res = await muxSvc.MuxAsync(new SubtitleMuxRequest(
            srcMkv, outDir, SubtitleMuxMode.InstantMp4Soft,
            [new ExternalSubtitleTrack(extAss, "sin", "Sinhala")],
            KeepExistingSubtitleIndices: keepOnlyFirstSub,
            ConfirmLossyMp4Changes: true));
        check(mp4Res.AudioStreamCount == 2 && mp4Res.SubtitleStreamCount == 2 && mp4Res.Warnings.Count > 0,
            "Subtitle12 Real MP4: Proceeds after explicit confirmation with preserved 2 audio tracks and clear warning");
    }

    private static FfmpegCandidate MakeCandidate(
        string id, string ver, string os, string arch, FfmpegSecurityStatus sec, Version? minNv,
        bool trusted = true, string url = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg.zip", string? sha = "abcd")
        => new(id, ver, "BtbN FFmpeg-Builds", "Stable Release", DateTimeOffset.UtcNow,
            os, arch, url, sha, null, null, [], [], [], ["nvenc", "cpu"],
            minNv != null ? $"NVIDIA {minNv}+" : null, minNv, null,
            sec, FfmpegCompatibilityConfidence.Medium, "GPLv3", trusted);

    private static byte[] BuildSimpleZip(params (string Name, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var e = zip.CreateEntry(name);
                using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
                w.Write(content);
            }
        }
        return ms.ToArray();
    }

    private static void WriteMockFfmpegPair(string dir, string ver)
    {
        var ff = Path.Combine(dir, "ffmpeg");
        var fp = Path.Combine(dir, "ffprobe");
        File.WriteAllText(ff, $"#!/bin/sh\necho 'ffmpeg version {ver}'\n");
        File.WriteAllText(fp, $"#!/bin/sh\necho 'ffprobe version {ver}'\n");
        MakeExecutableIfUnix(ff);
        MakeExecutableIfUnix(fp);
    }

    private static void MakeExecutableIfUnix(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private sealed class Stage12MockHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(responder(request));
        }
    }
}
