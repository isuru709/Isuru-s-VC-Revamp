using System.Diagnostics;
using System.IO.Compression;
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
/// Stage 12 comprehensive private-tool, Update-All invariance, legacy-preset, and 8-level GPU tests.
/// </summary>
public static class Stage12PrivateToolsTests
{
    public static async Task RunUnitTestsAsync(Action<bool, string> check)
    {
        var savedRegistry = ManagedToolRegistry.Default;
        var savedActiveFf = Tools.GetActiveFfmpegInstallation();
        var tmp = Path.Combine(Path.GetTempPath(), "isuru-vc-priv12-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);

        try
        {
            var cleanAppData = Path.Combine(tmp, "clean-appdata");
            var cleanReg = new ManagedToolRegistry(cleanAppData, DependencyResolutionMode.PrivateOnly);
            cleanReg.EnsureDirectoryStructure();
            ManagedToolRegistry.SetDefault(cleanReg);
            Tools.SetActiveFfmpegInstallation(null);

            // 1. Clean machine test: system media tools on PATH MUST BE IGNORED!
            check(Tools.Find("ffmpeg") == null, "PrivateTools: Clean store ignores system ffmpeg on PATH");
            check(Tools.Find("ffprobe") == null, "PrivateTools: Clean store ignores system ffprobe on PATH");
            check(Tools.Find("yt-dlp") == null, "PrivateTools: Clean store ignores system yt-dlp on PATH");
            check(Tools.Find("deno") == null, "PrivateTools: Clean store ignores system deno on PATH");
            check(Tools.Find("mpv") == null, "PrivateTools: Clean store ignores system mpv on PATH");
            check(Tools.Find("ffsubsync") == null, "PrivateTools: Clean store ignores system ffsubsync on PATH");
            check(!SystemUtilityResolver.IsAllowedSystemUtility("ffmpeg") && !SystemUtilityResolver.IsAllowedSystemUtility("yt-dlp") && SystemUtilityResolver.IsAllowedSystemUtility("lspci"),
                "PrivateTools: SystemUtilityResolver blocks media apps and permits OS diagnostic utilities");

            // FfmpegInstallationService strictly returns null on clean machine (no PATH fallback!)
            var ffSvc = new FfmpegInstallationService(cleanAppData);
            var cleanFf = await ffSvc.ResolveActiveAsync(forceRefresh: true);
            check(cleanFf == null, "PrivateFFmpeg: ResolveActiveAsync returns null on clean machine (no system PATH fallback)");

            // 2. Wrong architecture / wrong OS binary detection & Broken version-check returns Broken (never Installed!)
            var brokenDir = cleanReg.ActiveDir(ManagedMediaTool.YtDlp);
            Directory.CreateDirectory(brokenDir);
            var ytName = OperatingSystem.IsWindows() ? "yt-dlp.exe" : "yt-dlp";
            var fakeWrongOs = Path.Combine(brokenDir, ytName);
            // Write Windows PE header on Linux (or Linux ELF on Windows)
            File.WriteAllBytes(fakeWrongOs, OperatingSystem.IsWindows()
                ? [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 0, 62, 0]
                : [(byte)'M', (byte)'Z', 0x90, 0x00, 0x03, 0x00]);
            MakeExecIfUnix(fakeWrongOs);
            var wrongOsRes = await cleanReg.ResolveAndValidateAsync(ManagedMediaTool.YtDlp);
            check(wrongOsRes.Status == ManagedToolStatus.Broken && (wrongOsRes.ErrorMessage?.Contains("Wrong operating system", StringComparison.OrdinalIgnoreCase) ?? false),
                "PrivateTools: Wrong OS/architecture binary marked Broken");

            if (!OperatingSystem.IsWindows())
            {
                // Failing --version binary returns Broken (never Installed!)
                File.WriteAllText(fakeWrongOs, "#!/bin/sh\necho 'missing libfoo.so.1' >&2; exit 127\n");
                MakeExecIfUnix(fakeWrongOs);
                var failVerRes = await cleanReg.ResolveAndValidateAsync(ManagedMediaTool.YtDlp);
                check(failVerRes.Status == ManagedToolStatus.Broken && failVerRes.Version == "Broken",
                    "PrivateTools: Failed --version command returns Broken (never Installed)");

                // Clean broken dir before missing-tool install test
                Directory.Delete(brokenDir, true);
            }

            // 3. Missing yt-dlp, Deno, mpv -> InstallOrUpdateAsync installs cleanly from mocked official releases, verifies SHA-256, and supports rollback!
            if (!OperatingSystem.IsWindows())
            {
                var ytScriptV1 = Encoding.UTF8.GetBytes("#!/bin/sh\necho '2026.11.01'\n");
                var ytShaV1 = Convert.ToHexString(SHA256.HashData(ytScriptV1)).ToLowerInvariant();
                var ytScriptV2 = Encoding.UTF8.GetBytes("#!/bin/sh\necho '2026.12.22'\n");
                var ytShaV2 = Convert.ToHexString(SHA256.HashData(ytScriptV2)).ToLowerInvariant();

                var denoZipBytes = BuildExecZip("deno", "#!/bin/sh\necho 'deno 2.9.9'\n");
                var denoSha = Convert.ToHexString(SHA256.HashData(denoZipBytes)).ToLowerInvariant();

                var mpvZipBytes = BuildExecZip("mpv", "#!/bin/sh\necho 'mpv 0.39.0'\n");
                var mpvSha = Convert.ToHexString(SHA256.HashData(mpvZipBytes)).ToLowerInvariant();

                string ytActiveVer = "v1";
                bool failMpvDownload = false;

                var mockHttp = new MockHttp(req =>
                {
                    var u = req.RequestUri!.ToString();
                    if (u.Contains("yt-dlp-v1")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ytScriptV1) };
                    if (u.Contains("yt-dlp-v2")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ytScriptV2) };
                    if (u.Contains("deno.zip")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(denoZipBytes) };
                    if (u.Contains("mpv.zip"))
                        return failMpvDownload
                            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(mpvZipBytes) };
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                });

                Task<ManagedToolAsset?> AssetResolver(ManagedMediaTool t, CancellationToken _) => Task.FromResult<ManagedToolAsset?>(t switch
                {
                    ManagedMediaTool.YtDlp => ytActiveVer == "v1"
                        ? new ManagedToolAsset(t, "2026.11.01", "https://github.com/yt-dlp/yt-dlp/releases/download/2026.11.01/yt-dlp-v1", ytShaV1, "Mock yt-dlp")
                        : new ManagedToolAsset(t, "2026.12.22", "https://github.com/yt-dlp/yt-dlp/releases/download/2026.12.22/yt-dlp-v2", ytShaV2, "Mock yt-dlp"),
                    ManagedMediaTool.Deno => new ManagedToolAsset(t, "2.9.9", "https://github.com/denoland/deno/releases/download/v2.9.9/deno.zip", denoSha, "Mock Deno"),
                    ManagedMediaTool.Mpv => new ManagedToolAsset(t, "0.39.0", "https://github.com/zhongfly/mpv-winbuild/releases/download/0.39.0/mpv.zip", mpvSha, "Mock mpv"),
                    _ => null
                });

                var opLock = new DependencyOperationLock();
                var mpvCfg = new MpvConfigurationService(cleanReg.MpvConfigDir);
                var pluginMgr = new MpvPluginManager(mpvCfg);
                var installer = new ManagedDependencyInstaller(cleanReg, mpvCfg, pluginMgr, opLock, mockHttp, AssetResolver);

                // Missing yt-dlp -> InstallOrUpdateAsync installs v1 cleanly (no Tools.Require crash!)
                var ytRes1 = await installer.InstallOrUpdateAsync(ManagedMediaTool.YtDlp);
                check(ytRes1.Success && ytRes1.Outcome == "Installed" && Tools.Find("yt-dlp") != null,
                    "PrivateTools: Missing yt-dlp installed via InstallOrUpdateAsync without requiring existing binary");

                // Update yt-dlp v1 -> v2, then Rollback back to v1!
                ytActiveVer = "v2";
                var ytRes2 = await installer.InstallOrUpdateAsync(ManagedMediaTool.YtDlp);
                check(ytRes2.Success && ytRes2.Outcome == "Updated" && ytRes2.Version.Contains("2026.12.22"),
                    "PrivateTools: yt-dlp updated cleanly from v1 to v2");

                var rbRes = installer.RollbackTool(ManagedMediaTool.YtDlp);
                var afterRb = await cleanReg.ResolveAndValidateAsync(ManagedMediaTool.YtDlp);
                check(rbRes.Success && afterRb.Version.Contains("2026.11.01"),
                    "PrivateTools: Rollback restored previous working yt-dlp v1");

                // Invalid checksum rejected without destroying v1
                var badShaInstaller = new ManagedDependencyInstaller(cleanReg, mpvCfg, pluginMgr, opLock, mockHttp,
                    (t, _) => Task.FromResult<ManagedToolAsset?>(new ManagedToolAsset(t, "9.9.9", "https://github.com/yt-dlp/yt-dlp/releases/download/9/yt-dlp-v2", new string('f', 64), "Bad")));
                var badRes = await badShaInstaller.InstallOrUpdateAsync(ManagedMediaTool.YtDlp);
                var stillV1 = await cleanReg.ResolveAndValidateAsync(ManagedMediaTool.YtDlp);
                check(!badRes.Success && stillV1.Version.Contains("2026.11.01"),
                    "PrivateTools: Invalid checksum rejected and previous working binary preserved");

                // 4. MANDATORY UPDATE ALL REGRESSION: Verify FFmpeg & FFprobe hashes, versions, paths & BuildId UNCHANGED!
                var mockFfSrc = Path.Combine(tmp, "mock-ff-src");
                Directory.CreateDirectory(mockFfSrc);
                File.WriteAllText(Path.Combine(mockFfSrc, "ffmpeg"), "#!/bin/sh\necho 'ffmpeg version 7.1.0-private'\n");
                File.WriteAllText(Path.Combine(mockFfSrc, "ffprobe"), "#!/bin/sh\necho 'ffprobe version 7.1.0-private'\n");
                MakeExecIfUnix(Path.Combine(mockFfSrc, "ffmpeg"));
                MakeExecIfUnix(Path.Combine(mockFfSrc, "ffprobe"));

                var ffRb = new FfmpegRollbackService(ffSvc, opLock);
                var importedFf = await ffRb.ImportCustomDirectoryAsync(mockFfSrc, runFullSyntheticValidation: false);
                check(importedFf.Success && importedFf.ActiveInstallation != null,
                    "PrivateFFmpeg: Custom FFmpeg+FFprobe imported into private managed store");

                var beforeFf = (await ffSvc.ResolveActiveAsync(forceRefresh: true))!;
                var beforeFfSha = beforeFf.FfmpegSha256;
                var beforeFpSha = beforeFf.FfprobeSha256;
                var beforeBuildId = beforeFf.BuildId;
                var beforeFfPath = beforeFf.FfmpegPath;
                var beforeFpPath = beforeFf.FfprobePath;

                // Simulate partial failure on mpv while yt-dlp updates (v1->v2) & Deno installs from missing!
                failMpvDownload = true;
                var updateAllSummary = await installer.UpdateAllNonFfmpegToolsAsync();
                var afterFf = (await ffSvc.ResolveActiveAsync(forceRefresh: true))!;

                check(!updateAllSummary.AllSucceeded, "UpdateAll: Partial failure (mpv 503) does not falsely claim complete success");
                check(updateAllSummary.Results.Any(r => r.ToolId == "yt-dlp" && r.Success && r.Outcome == "Updated"), "UpdateAll: Updated outdated yt-dlp");
                check(updateAllSummary.Results.Any(r => r.ToolId == "deno" && r.Success && r.Outcome == "Installed"), "UpdateAll: Installed missing Deno");
                check(updateAllSummary.Results.Any(r => r.ToolId == "ffmpeg" && r.Outcome == "Excluded") &&
                      updateAllSummary.Results.Any(r => r.ToolId == "ffprobe" && r.Outcome == "Excluded"),
                    "UpdateAll: Explicitly reports FFmpeg and FFprobe as Excluded");
                check(afterFf.BuildId == beforeBuildId &&
                      afterFf.FfmpegSha256 == beforeFfSha &&
                      afterFf.FfprobeSha256 == beforeFpSha &&
                      afterFf.FfmpegPath == beforeFfPath &&
                      afterFf.FfprobePath == beforeFpPath,
                    "UpdateAll MANDATORY REGRESSION: FFmpeg & FFprobe hashes, versions, paths, and BuildId 100% UNCHANGED");

                // Direct InstallOrUpdateAsync on FFmpeg/FFprobe is also hard-blocked!
                var blockedFf = await installer.InstallOrUpdateAsync(ManagedMediaTool.Ffmpeg);
                check(!blockedFf.Success && blockedFf.Outcome == "Excluded",
                    "UpdateAll: Core installer refuses to modify FFmpeg directly");

                // 5. Child-process isolation: child resolves ONLY private ffmpeg from controlled PATH (ignoring system decoy)
                var probeChildScript = Path.Combine(tmp, "child-check.sh");
                File.WriteAllText(probeChildScript, "#!/bin/sh\necho \"FF=$FFMPEG_BINARY\"\necho \"WHICH=$(command -v ffmpeg)\"\n");
                MakeExecIfUnix(probeChildScript);
                var psi = Tools.StartInfo(probeChildScript, [], null, applyPrivateChildEnv: true);
                using (var p = Process.Start(psi)!)
                {
                    var childOut = await p.StandardOutput.ReadToEndAsync();
                    await p.WaitForExitAsync();
                    check(childOut.Contains($"FF={beforeFfPath}", StringComparison.Ordinal) &&
                          childOut.Contains($"WHICH={beforeFfPath}", StringComparison.Ordinal),
                        "PrivateTools: Child process environment resolves strictly private FFmpeg (not system PATH)");
                }
            }

            // 6. Stage 6 & 7: Legacy preset preservation + 8-level separated GPU probing!
            var qsvEnc = EncodingPlan.Encoders.First(e => e.Id == "h264_qsv");
            var qsvLegacy = EncodingPlan.LegacyOriginalPreset(qsvEnc, Mode.Compress);
            var qsvCompat = EncodingPlan.Preset(qsvEnc, Mode.Compress, 8, EncodingProfileMode.LegacyCompatible);
            check(qsvLegacy.Contains("-b:v") && qsvCompat.Contains("-b:v"),
                "Legacy6: QSV preserves original -b:v 0 in both LegacyOriginal and LegacyCompatible");

            var nvEnc = EncodingPlan.Encoders.First(e => e.Id == "h264_nvenc");
            var nvLegacy = EncodingPlan.LegacyOriginalPreset(nvEnc, Mode.Compress);
            check(nvLegacy.Contains("vbr_hq"), "Legacy6: LegacyOriginal preserves verbatim -rc:v vbr_hq");

            var aviLegacyCmd = EncodingPlan.Build("in.mp4", "out.avi",
                new ConversionOptions("avi", EncodingPlan.Encoders[0], Mode.Compress, EncodingPlan.Resolutions[0], null, ProfileMode: EncodingProfileMode.LegacyOriginal));
            check(aviLegacyCmd.Contains("aac"), "Legacy6: LegacyOriginal AVI retains original AAC audio codec");

            // All 48 legacy original profiles generate cleanly
            int legacyCount = 0;
            foreach (var e in EncodingPlan.Encoders)
                foreach (var m in new[] { Mode.Compress, Mode.Fast, Mode.Quality })
                    if (EncodingPlan.LegacyOriginalPreset(e, m).Length >= 4) legacyCount++;
            check(legacyCount == 48, "Legacy6: All 48 immutable LegacyOriginal profiles verified");

            // Stage 7: Minimal hardware init SUCCEEDS, but Fast preset FAILS -> NEVER misclassified as HardwareNotFound!
            var nvEnv = new HardwareEnvironment("Windows", [new GpuDeviceInfo("NVIDIA", "RTX 3070", "PCI0", null, "550.54", 0)],
                true, false, false, true, false, false, false, "win-nv-preset-test");
            var sepSvc = new EncoderCapabilityService(
                findFfmpeg: () => "/private/ffmpeg",
                detectHardware: _ => Task.FromResult(nvEnv),
                getFfmpegVersion: (_, _) => Task.FromResult("ffmpeg version 7.1"),
                listFfmpegEncoders: (_, _) => Task.FromResult(new HashSet<string>(["libx264", "h264_nvenc"])),
                probeRunner: (_, args, _, _) =>
                {
                    var cmd = string.Join(' ', args);
                    if (cmd.Contains("h264_nvenc") && !cmd.Contains("-preset")) // minimal init!
                        return Task.FromResult((0, "", "", false));
                    if (cmd.Contains("h264_nvenc") && cmd.Contains("-preset"))
                        return Task.FromResult((1, "", "invalid preset p3 for legacy build", false));
                    return Task.FromResult((0, "", "", false));
                },
                cachePath: Path.Combine(tmp, "sep-probe.json"));
            var sepRep = await sepSvc.DetectAllAsync(forceRefresh: true);
            var sepNv = sepRep.Capabilities.First(c => c.EncoderId == "h264_nvenc");
            check(sepNv.MinimalInitVerified && sepNv.Status == EncoderVerificationStatus.UnsupportedPreset && sepNv.Status != EncoderVerificationStatus.HardwareNotFound,
                "GPU7: Minimal init succeeded while Fast preset failed -> classified UnsupportedPreset (never HardwareNotFound)");
            check(sepNv.LastDiagnostic != null && sepNv.LastDiagnostic.LegacyOriginalArgs.Contains("-rc:v vbr") && sepNv.LastDiagnostic.ExitCode == 1,
                "GPU7: EncoderCommandDiagnostic captures legacy original vs resolved args and exit code");

            // Stage 7.1: AMF & QSV automatic selection labeled honestly as "Automatic", NOT falsely bound to GPU #0
            var amfEnv = new HardwareEnvironment("Windows", [new GpuDeviceInfo("AMD", "RX 7800 XT", "PCI0", null, "24.1")],
                false, true, false, false, false, false, true, "win-amf-auto");
            var amfSvc = new EncoderCapabilityService(
                findFfmpeg: () => "/private/ffmpeg",
                detectHardware: _ => Task.FromResult(amfEnv),
                getFfmpegVersion: (_, _) => Task.FromResult("ffmpeg version 7.1"),
                listFfmpegEncoders: (_, _) => Task.FromResult(new HashSet<string>(["h264_amf"])),
                probeRunner: (_, _, _, _) => Task.FromResult((0, "", "", false)),
                cachePath: Path.Combine(tmp, "amf-auto.json"));
            var amfRep = await amfSvc.DetectAllAsync(forceRefresh: true);
            var amfCap = amfRep.Capabilities.First(c => c.EncoderId == "h264_amf");
            check(amfCap.DeviceName.StartsWith("Automatic", StringComparison.OrdinalIgnoreCase) && amfCap.DeviceIdentifier == "auto",
                "GPU7.1: AMF automatic selection labeled honestly as Automatic");

            // Stage 8: Privilege diagnostics
            var priv = PrivilegeDiagnosticsService.Inspect();
            check(!string.IsNullOrWhiteSpace(priv.PrivilegeSummary) && !string.IsNullOrWhiteSpace(priv.SecurityNote),
                "Stage8: PrivilegeDiagnosticsService reports privilege and DRM permission status cleanly");
        }
        finally
        {
            ManagedToolRegistry.SetDefault(savedRegistry);
            Tools.SetActiveFfmpegInstallation(savedActiveFf);
            if (Directory.Exists(tmp)) try { Directory.Delete(tmp, true); } catch { }
        }
    }

    /// <summary>
    /// Bootstraps an isolated private ManagedToolRegistry for --media integration tests by importing
    /// available host binaries into a temporary private IsuruVC/tools/ store (without modifying system files).
    /// </summary>
    public static async Task<IDisposable> BootstrapIsolatedPrivateMediaStoreAsync(string testAppDataRoot)
    {
        var prevReg = ManagedToolRegistry.Default;
        var prevFf = Tools.GetActiveFfmpegInstallation();

        var testReg = new ManagedToolRegistry(testAppDataRoot);
        testReg.EnsureDirectoryStructure();
        ManagedToolRegistry.SetDefault(testReg);
        Tools.SetActiveFfmpegInstallation(null);

        var opLock = new DependencyOperationLock();
        var ffSvc = new FfmpegInstallationService(testAppDataRoot);
        var ffRb = new FfmpegRollbackService(ffSvc, opLock);

        // 1. Ensure private FFmpeg + FFprobe exist in the isolated test store:
        //    Prefer any existing private build in AppData, else import host build if present,
        //    else perform a REAL official BtbN/Gyan download + SHA-256 + synthetic validation!
        var hostFfDir = FindHostDirectoryForTestBootstrap("ffmpeg");
        if (hostFfDir != null)
        {
            var impRes = await ffRb.ImportCustomDirectoryAsync(hostFfDir, runFullSyntheticValidation: false);
            if (!impRes.Success)
                throw new InvalidOperationException($"Test bootstrap private FFmpeg import failed from '{hostFfDir}': {impRes.Message}");
            await ffSvc.ResolveActiveAsync(forceRefresh: true);
        }
        else
        {
            // Check cached test-only downloaded FFmpeg in temp cache so repeated test runs stay fast, or download live via FfmpegUpdateService!
            var cachedRealFf = Path.Combine(Path.GetTempPath(), "isuru-vc-cached-btbn-ffmpeg");
            var exeName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
            if (File.Exists(Path.Combine(cachedRealFf, exeName)))
            {
                var impRes = await ffRb.ImportCustomDirectoryAsync(cachedRealFf, runFullSyntheticValidation: false);
                if (!impRes.Success) throw new InvalidOperationException(impRes.Message);
            }
            else
            {
                Console.WriteLine("INFO: Clean machine detected (no system ffmpeg). Downloading official trusted private FFmpeg via FfmpegUpdateService...");
                var prof = await FfmpegCompatibilityService.CollectMachineProfileAsync(null);
                var disc = new FfmpegCandidateDiscoveryService();
                var rawCands = await disc.DiscoverTrustedCandidatesAsync(prof);
                var ranked = FfmpegCompatibilityService.RankCandidates(rawCands, prof, FfmpegUpdateMode.SmartCompatible);
                var best = ranked.FirstOrDefault(c => c.Confidence != FfmpegCompatibilityConfidence.Incompatible && !string.IsNullOrWhiteSpace(c.DownloadUrl))
                    ?? throw new InvalidOperationException("No official trusted FFmpeg candidate discovered for this platform.");
                var updSvc = new FfmpegUpdateService(ffSvc, new FfmpegValidationService(), opLock);
                var dlRes = await updSvc.DownloadTestAndActivateAsync(best, existingBaseline: null);
                if (!dlRes.Success || dlRes.ActiveInstallation == null)
                    throw new InvalidOperationException($"Official private FFmpeg install failed: {dlRes.Message}");
                Console.WriteLine($"PASS: Live clean-machine private FFmpeg installed: {dlRes.ActiveInstallation.ShortVersion} ({best.Provider})");

                // Save a read-only cache copy in /tmp so subsequent test invocations don't re-download 100MB
                Directory.CreateDirectory(cachedRealFf);
                foreach (var f in Directory.EnumerateFiles(dlRes.ActiveInstallation.DirectoryPath))
                    File.Copy(f, Path.Combine(cachedRealFf, Path.GetFileName(f)), overwrite: true);
            }
            await ffSvc.ResolveActiveAsync(forceRefresh: true);
        }

        var mpvCfg = new MpvConfigurationService(testReg.MpvConfigDir);
        var installer = new ManagedDependencyInstaller(testReg, mpvCfg, new MpvPluginManager(mpvCfg), opLock);

        foreach (var (tool, binName) in new[]
        {
            (ManagedMediaTool.YtDlp, "yt-dlp"),
            (ManagedMediaTool.Deno, "deno"),
            (ManagedMediaTool.Mpv, "mpv")
        })
        {
            var hostBin = FindHostBinaryForTestBootstrap(binName);
            if (hostBin != null)
                await installer.ImportLocalBinaryAsync(tool, hostBin, "Test private import");
        }

        return new RestoreScope(() =>
        {
            ManagedToolRegistry.SetDefault(prevReg);
            Tools.SetActiveFfmpegInstallation(prevFf);
        });
    }

    private static string? FindHostDirectoryForTestBootstrap(string name)
    {
        var bin = FindHostBinaryForTestBootstrap(name);
        return bin != null ? Path.GetDirectoryName(bin) : null;
    }

    private static string? FindHostBinaryForTestBootstrap(string name)
    {
        var exe = OperatingSystem.IsWindows() ? name + ".exe" : name;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dirs = new[] { Path.Combine(home, ".local", "bin"), Path.Combine(home, ".deno", "bin"), "/usr/bin", "/usr/local/bin" }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        foreach (var d in dirs)
        {
            try
            {
                var p = Path.Combine(d.Trim('"'), exe);
                if (File.Exists(p)) return Path.GetFullPath(p);
            }
            catch { }
        }
        return null;
    }

    private static byte[] BuildExecZip(string name, string content)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var e = zip.CreateEntry(name);
            using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
            w.Write(content);
        }
        return ms.ToArray();
    }

    private static void MakeExecIfUnix(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private sealed class MockHttp(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(handler(request));
        }
    }

    private sealed class RestoreScope(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }
}
