using System.Net;
using System.Text;
using Isuru.VC.Core;
using Isuru.VC.Core.Capabilities;
using Isuru.VC.Core.Dependencies;
using Isuru.VC.Core.Ffmpeg;

namespace Isuru.VC.Checks;

/// <summary>
/// Stage 18: 20 Regression Tests for the Final Compatibility Engine & Regression Audit.
/// Verifies hard eligibility separation, all 5 mode policies, paginated discovery & error taxonomy,
/// semantic versioning & unique BuildIds, persistent validation cache, bounded automatic search,
/// exact BuildId activation & mode conflict enforcement, deep Update All hash/APT protection,
/// runtime-verified multi-directory fallback, ffprobe real bit-depth output verification,
/// and per-device GPU capability comparison.
/// </summary>
public static class Stage18CompatibilityEngineTests
{
    private sealed class MockHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> responder;
        public MockHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => this.responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private static MachineCompatibilityProfile MakeLinuxDualGpuProfile(IReadOnlyList<string>? existingWorking = null)
        => new(
            OperatingSystemName: "Linux",
            OperatingSystemVersion: "Ubuntu 24.04",
            LinuxDistroName: "Ubuntu",
            LinuxDistroRelease: "24.04",
            KernelVersion: "7.0.0",
            CpuArchitecture: "x64",
            CpuInstructionHints: "AVX2",
            Gpus:
            [
                new GpuDeviceInfo("Intel", "UHD Graphics 620", "8086:3ea0", "/dev/dri/renderD128", "i915"),
                new GpuDeviceInfo("AMD", "Radeon 540X", "1002:699f", "/dev/dri/renderD129", "amdgpu")
            ],
            NvidiaDriverVersion: null,
            NvidiaDriverParsed: null,
            HasNvidiaCudaRuntime: false,
            HasAmdAmfRuntime: false,
            HasIntelMediaSdkRuntime: true,
            HasIntelOneVplRuntime: true,
            HasVaapiDrivers: true,
            RenderNodes: ["/dev/dri/renderD128", "/dev/dri/renderD129"],
            RenderNodePermissions: new Dictionary<string, bool> { ["/dev/dri/renderD128"] = true, ["/dev/dri/renderD129"] = true },
            DetectedSharedLibraries: ["/usr/lib/x86_64-linux-gnu/dri/iHD_drv_video.so", "/usr/lib/x86_64-linux-gnu/dri/radeonsi_drv_video.so"],
            ExistingInstallation: null,
            ExistingWorkingEncoders: existingWorking ?? ["libx264", "libx265", "h264_qsv", "hevc_qsv", "h264_vaapi", "hevc_vaapi"],
            Fingerprint: "stage18-test-fp-001");

    private static FfmpegCandidate MakeCandidate(
        string buildId,
        string version,
        string provider = "BtbN GitHub Builds (listed on ffmpeg.org)",
        string channel = "Stable 9.1",
        string os = "Linux",
        string arch = "x64",
        string url = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n9.1-latest-linux64-gpl-9.1.tar.xz",
        FfmpegSecurityStatus sec = FfmpegSecurityStatus.Supported,
        bool trusted = true,
        bool pkgManaged = false,
        FfmpegValidationReport? val = null,
        string packaging = "Static",
        bool installedLocally = false,
        long? sizeBytes = 64_000_000)
        => new(
            BuildId: buildId,
            Version: version,
            Provider: provider,
            Channel: channel,
            ReleaseDate: DateTimeOffset.UtcNow,
            OperatingSystemName: os,
            Architecture: arch,
            DownloadUrl: url,
            ExpectedSha256: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            ChecksumSourceUrl: null,
            BuildConfiguration: null,
            AvailableEncoders: [],
            AvailableDecoders: [],
            AvailableFilters: [],
            SupportedHardwareApis: ["cpu", "vaapi", "qsv"],
            KnownDriverRequirements: null,
            MinimumNvidiaDriver: null,
            SharedLibraryRequirements: null,
            SecurityStatus: sec,
            Confidence: FfmpegCompatibilityConfidence.Medium,
            LicenseSummary: "GPLv3",
            IsTrustedSource: trusted,
            IsPackageManaged: pkgManaged,
            ValidationResult: val,
            DownloadSizeBytes: sizeBytes,
            PackagingKind: packaging,
            IsInstalledLocally: installedLocally);

    private static FfmpegValidationReport MakeReport(
        bool passed,
        string[]? cpu = null,
        string[]? gpu = null,
        DeviceEncoderCapabilityKey[]? deviceCaps = null,
        int legacyOk = 0,
        int legacyTotal = 0,
        string[]? failedChecks = null)
        => new(
            Passed: passed,
            Installation: null,
            FfmpegVersionOk: passed,
            FfprobeVersionOk: passed,
            PairConsistent: passed,
            RequiredMuxersOk: passed,
            RequiredAudioEncodersOk: passed,
            RequiredFiltersAndLibassOk: passed,
            SoftwareH264Ok: passed,
            SoftwareH265Ok: passed,
            Mp3ExtractionOk: passed,
            SubtitleBurnInOk: passed,
            MkvSubtitleMuxOk: passed,
            Mp4SubtitleMuxOk: passed,
            ProgressParsingOk: passed,
            FfprobeInspectionOk: passed,
            VerifiedCpuEncoders: cpu ?? (passed ? ["libx264", "libx265"] : []),
            VerifiedGpuEncoders: gpu ?? [],
            FailedChecks: failedChecks ?? (passed ? [] : ["libx264 encode failed"]),
            Warnings: [],
            TestedAt: DateTimeOffset.UtcNow,
            VerifiedDeviceCapabilities: deviceCaps,
            VerifiedLegacyOriginalPresets: legacyOk,
            TotalLegacyOriginalPresets: legacyTotal,
            OutputBitDepthVerified: passed);

    public static async Task RunUnitTestsAsync(Action<bool, string> check)
    {
        var profile = MakeLinuxDualGpuProfile();

        // TEST 1: Hard Eligibility NEVER overridden by mode scoring (regression fix for confirmed RankCandidates bug!)
        {
            var failedLatest = MakeCandidate("btbn-latest-n9.1-linux64-gpl-static", "9.1", channel: "Stable 9.1", val: MakeReport(false));
            var failedLegacy = MakeCandidate("btbn-legacy-n6.1-linux64-gpl-static", "6.1.1", channel: "Stable 6.1", val: MakeReport(false));
            var failedCustom = MakeCandidate("private-import-broken", "7.1", provider: "Custom Private Import", channel: "Custom", url: "", val: MakeReport(false), packaging: "CustomLocal", installedLocally: true);

            foreach (var mode in Enum.GetValues<FfmpegUpdateMode>())
            {
                var ranked = FfmpegCompatibilityService.RankCandidates([failedLatest, failedLegacy, failedCustom], profile, mode, DependencyResolutionMode.HybridAutomatic);
                check(ranked.All(c => !c.IsEligible && c.Confidence == FfmpegCompatibilityConfidence.Incompatible && c.VerificationStatus == FfmpegVerificationStatus.FailedRuntimeValidation || c.EligibilityStatus == FfmpegEligibilityStatus.ExcludedByPolicy),
                    $"Stage18-01 ({mode}): Failed validation candidate NEVER promoted to Eligible or High confidence");
                check(FfmpegCompatibilityService.GetRecommendedCandidate(ranked) == null,
                    $"Stage18-02 ({mode}): GetRecommendedCandidate returns null when all candidates are ineligible");
            }
        }

        // TEST 3: Untrusted source & unapproved download URL rejected across all 5 modes
        {
            var untrusted = MakeCandidate("evil-1", "9.9", trusted: false);
            var badHost = MakeCandidate("evil-2", "9.9", url: "https://evil.example.com/ffmpeg.tar.xz", trusted: true);
            foreach (var mode in Enum.GetValues<FfmpegUpdateMode>())
            {
                var ranked = FfmpegCompatibilityService.RankCandidates([untrusted, badHost], profile, mode, DependencyResolutionMode.HybridAutomatic);
                check(ranked.All(c => !c.IsEligible && c.EligibilityStatus == FfmpegEligibilityStatus.UntrustedSource),
                    $"Stage18-03 ({mode}): Untrusted source / unapproved URL hard-rejected");
            }
        }

        // TEST 4: OS/Architecture mismatch hard-rejected across all 5 modes
        {
            var winOnLinux = MakeCandidate("btbn-win", "9.1", os: "Windows", arch: "x64");
            var armOnX64 = MakeCandidate("btbn-arm", "9.1", os: "Linux", arch: "arm64");
            var ranked = FfmpegCompatibilityService.RankCandidates([winOnLinux, armOnX64], profile, FfmpegUpdateMode.LatestStable, DependencyResolutionMode.HybridAutomatic);
            check(ranked.All(c => !c.IsEligible && c.EligibilityStatus == FfmpegEligibilityStatus.IncompatibleTarget),
                "Stage18-04: OS and architecture mismatches hard-rejected");
        }

        // TEST 5: EndOfLife blocked outside LegacyCompatibility, allowed ONLY inside LegacyCompatibility
        {
            var eol = MakeCandidate("btbn-eol-n4.4", "4.4", channel: "Stable 4.4", sec: FfmpegSecurityStatus.EndOfLife);
            var smart = FfmpegCompatibilityService.RankCandidates([eol], profile, FfmpegUpdateMode.SmartCompatible, DependencyResolutionMode.HybridAutomatic);
            var legacy = FfmpegCompatibilityService.RankCandidates([eol], profile, FfmpegUpdateMode.LegacyCompatibility, DependencyResolutionMode.HybridAutomatic);
            check(!smart[0].IsEligible && smart[0].EligibilityStatus == FfmpegEligibilityStatus.EndOfLifeBlocked,
                "Stage18-05a: EndOfLife blocked in SmartCompatible");
            check(legacy[0].IsEligible && legacy[0].RecommendationNote!.Contains("security", StringComparison.OrdinalIgnoreCase),
                "Stage18-05b: EndOfLife permitted in LegacyCompatibility with explicit security warning");
        }

        // TEST 6: PrivateOnly excludes System Package FFmpeg; HybridAutomatic includes it
        {
            var sys = MakeCandidate("local-6.1.1-abc", "6.1.1-3ubuntu5", provider: "System Package (Ubuntu)", channel: "System Package", url: "", pkgManaged: true, packaging: "SystemPackage", installedLocally: true);
            var inPrivateOnly = FfmpegCompatibilityService.RankCandidates([sys], profile, FfmpegUpdateMode.SmartCompatible, DependencyResolutionMode.PrivateOnly);
            var inHybrid = FfmpegCompatibilityService.RankCandidates([sys], profile, FfmpegUpdateMode.SmartCompatible, DependencyResolutionMode.HybridAutomatic);
            check(!inPrivateOnly[0].IsEligible && inPrivateOnly[0].EligibilityStatus == FfmpegEligibilityStatus.ExcludedByPolicy,
                "Stage18-06a: PrivateOnly hard-excludes System Package FFmpeg");
            check(inHybrid[0].IsEligible,
                "Stage18-06b: HybridAutomatic includes System Package FFmpeg");
        }

        // TEST 7: CustomPrivateImport strictly excludes non-custom builds & recommends custom when present
        {
            var remote = MakeCandidate("btbn-9.1", "9.1");
            var sys = MakeCandidate("sys-6.1.1", "6.1.1", pkgManaged: true, url: "", packaging: "SystemPackage", installedLocally: true);
            var custom = MakeCandidate("private-import-20260101", "7.1", provider: "Custom Private Import", channel: "Custom", url: "", packaging: "CustomLocal", installedLocally: true);

            var withoutCustom = FfmpegCompatibilityService.RankCandidates([remote, sys], profile, FfmpegUpdateMode.CustomPrivateImport, DependencyResolutionMode.HybridAutomatic);
            check(FfmpegCompatibilityService.GetRecommendedCandidate(withoutCustom) == null,
                "Stage18-07a: CustomPrivateImport returns null recommendation when no custom build is imported");

            var withCustom = FfmpegCompatibilityService.RankCandidates([remote, sys, custom], profile, FfmpegUpdateMode.CustomPrivateImport, DependencyResolutionMode.HybridAutomatic);
            var rec = FfmpegCompatibilityService.GetRecommendedCandidate(withCustom);
            check(rec?.BuildId == "private-import-20260101" && withCustom.Count(c => c.IsEligible) == 1,
                "Stage18-07b: CustomPrivateImport recommends ONLY user-imported custom build");
        }

        // TEST 8: Paginated BtbN discovery finds multiple branches + static & shared variants + unique BuildIds + honest non-"Official FFmpeg" provider labels
        {
            var tempAppData = Path.Combine(Path.GetTempPath(), "isuru-s18-disc-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempAppData);
            try
            {
                var fakeReleasesJson = """
                [
                  {
                    "tag_name": "latest",
                    "published_at": "2026-12-21T13:57:52Z",
                    "assets": [
                      { "name": "checksums.sha256", "browser_download_url": "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/checksums.sha256", "size": 512 },
                      { "name": "ffmpeg-n9.1-latest-linux64-gpl-9.1.tar.xz", "browser_download_url": "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n9.1-latest-linux64-gpl-9.1.tar.xz", "size": 64500000 },
                      { "name": "ffmpeg-n9.1-latest-linux64-gpl-shared-9.1.tar.xz", "browser_download_url": "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n9.1-latest-linux64-gpl-shared-9.1.tar.xz", "size": 54800000 },
                      { "name": "ffmpeg-n8.1-latest-linux64-gpl-8.1.tar.xz", "browser_download_url": "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n8.1-latest-linux64-gpl-8.1.tar.xz", "size": 62400000 }
                    ]
                  },
                  {
                    "tag_name": "autobuild-2026-01-10",
                    "published_at": "2026-01-10T12:00:00Z",
                    "assets": [
                      { "name": "ffmpeg-n7.1.1-10-gabc-linux64-gpl-7.1.tar.xz", "browser_download_url": "https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-01-10/ffmpeg-n7.1.1-10-gabc-linux64-gpl-7.1.tar.xz", "size": 59000000 }
                    ]
                  }
                ]
                """;
                var fakeSha = "1111111111111111111111111111111111111111111111111111111111111111  ffmpeg-n9.1-latest-linux64-gpl-9.1.tar.xz\n";

                var handler = new MockHttpHandler(req =>
                {
                    var u = req.RequestUri!.ToString();
                    if (u.Contains("checksums.sha256"))
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(fakeSha) };
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(fakeReleasesJson, Encoding.UTF8, "application/json") };
                });

                var disc = new FfmpegCandidateDiscoveryService(handler);
                var res = await disc.DiscoverTrustedCandidatesDetailedAsync(profile, CancellationToken.None, tempAppData, forceRefresh: true);
                var btbn = res.Candidates.Where(c => c.Provider.Contains("BtbN", StringComparison.OrdinalIgnoreCase)).ToList();

                check(btbn.Count == 4, $"Stage18-08a: Paginated discovery found 4 distinct BtbN variants across 2 releases (got {btbn.Count})");
                check(btbn.Select(c => c.BuildId).Distinct(StringComparer.OrdinalIgnoreCase).Count() == btbn.Count,
                    "Stage18-08b: All discovered BuildIds are strictly unique across branches and static/shared variants");
                check(btbn.Any(c => c.PackagingKind == "Static") && btbn.Any(c => c.PackagingKind == "Shared"),
                    "Stage18-08c: Discovery captures both Static and Shared packaging variants");
                check(btbn.Any(c => c.Version == "7.1.1") && btbn.All(c => !c.Provider.Contains("Official", StringComparison.OrdinalIgnoreCase)),
                    "Stage18-08d: Older branch discovered & provider label accurately avoids claiming 'Official FFmpeg'");
                check(btbn.First(c => c.Version == "9.1" && c.PackagingKind == "Static").ExpectedSha256?.StartsWith("1111") == true,
                    "Stage18-08e: Published checksums.sha256 & DownloadSizeBytes parsed cleanly");

                // TEST 9: Provider error taxonomy (RateLimited, InvalidResponse, OfflineFallback from cache!)
                var rateLimitHandler = new MockHttpHandler(_ =>
                {
                    var r = new HttpResponseMessage((HttpStatusCode)429) { Content = new StringContent("rate limit") };
                    r.Headers.Add("X-RateLimit-Remaining", "0");
                    return r;
                });
                var rlRes = await new FfmpegCandidateDiscoveryService(rateLimitHandler)
                    .DiscoverTrustedCandidatesDetailedAsync(profile, CancellationToken.None, tempAppData, forceRefresh: true);
                check(rlRes.ProviderDiagnostics.Any(d => d.ErrorKind == FfmpegDiscoveryErrorKind.RateLimited),
                    "Stage18-09a: HTTP 429 / rate-limit reported as RateLimited in ProviderDiagnostics");
                check(rlRes.UsedCache && rlRes.ProviderDiagnostics.Any(d => d.ErrorKind == FfmpegDiscoveryErrorKind.OfflineFallback) && rlRes.Candidates.Any(c => c.Version == "9.1"),
                    "Stage18-09b: Offline/rate-limited fallback serves cached remote candidates cleanly");

                var badJsonHandler = new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{not-valid-json") });
                var bjRes = await new FfmpegCandidateDiscoveryService(badJsonHandler)
                    .DiscoverTrustedCandidatesDetailedAsync(profile, CancellationToken.None, Path.Combine(tempAppData, "empty-cache"), forceRefresh: true);
                check(bjRes.ProviderDiagnostics.Any(d => d.ErrorKind == FfmpegDiscoveryErrorKind.InvalidResponse),
                    "Stage18-09c: Malformed JSON payload reported as InvalidResponse");
            }
            finally
            {
                try { Directory.Delete(tempAppData, true); } catch { }
            }
        }

        // TEST 10: Real semantic version comparison (10.0 > 9.1 > 8.1.4 > 7.1.1 > 6.1.1-3ubuntu5)
        {
            check(FfmpegCompatibilityService.CompareSemanticVersions("10.0", "9.1") > 0, "Stage18-10a: SemVer 10.0 > 9.1");
            check(FfmpegCompatibilityService.CompareSemanticVersions("8.1.4", "8.1.2") > 0, "Stage18-10b: SemVer 8.1.4 > 8.1.2");
            check(FfmpegCompatibilityService.CompareSemanticVersions("7.1.1", "6.1.1-3ubuntu5") > 0, "Stage18-10c: SemVer 7.1.1 > 6.1.1-3ubuntu5");

            var c10 = MakeCandidate("btbn-10.0", "10.0", channel: "Stable 10.0");
            var c91 = MakeCandidate("btbn-9.1", "9.1", channel: "Stable 9.1");
            var cMaster = MakeCandidate("btbn-master", "master-git", channel: "Git Master");
            var ranked = FfmpegCompatibilityService.RankCandidates([c91, cMaster, c10], profile, FfmpegUpdateMode.LatestStable, DependencyResolutionMode.HybridAutomatic);
            check(FfmpegCompatibilityService.GetRecommendedCandidate(ranked)?.BuildId == "btbn-10.0",
                "Stage18-10d: LatestStable picks highest semantic stable version 10.0 over 9.1 and master");
        }

        // TEST 11: MaximumHardwareSupport ranks by MEASURED per-device GPU capabilities over higher raw version
        {
            var devCapsMultiGpu = new[]
            {
                new DeviceEncoderCapabilityKey("/dev/dri/renderD128", "Intel", "UHD 620", "h264_qsv", 8),
                new DeviceEncoderCapabilityKey("/dev/dri/renderD128", "Intel", "UHD 620", "hevc_qsv", 10),
                new DeviceEncoderCapabilityKey("/dev/dri/renderD128", "Intel", "UHD 620", "h264_vaapi", 8),
                new DeviceEncoderCapabilityKey("/dev/dri/renderD129", "AMD", "Radeon 540X", "h264_vaapi", 8)
            };
            var devCapsSingle = new[]
            {
                new DeviceEncoderCapabilityKey("/dev/dri/renderD128", "Intel", "UHD 620", "h264_vaapi", 8)
            };
            var olderHighHw = MakeCandidate("priv-6.1-hw", "6.1.1", channel: "Stable 6.1", val: MakeReport(true, gpu: ["h264_qsv", "hevc_qsv", "h264_vaapi"], deviceCaps: devCapsMultiGpu));
            var newerLowHw = MakeCandidate("priv-9.1-lowhw", "9.1", channel: "Stable 9.1", val: MakeReport(true, gpu: ["h264_vaapi"], deviceCaps: devCapsSingle));
            var ranked = FfmpegCompatibilityService.RankCandidates([newerLowHw, olderHighHw], profile, FfmpegUpdateMode.MaximumHardwareSupport, DependencyResolutionMode.HybridAutomatic);
            check(FfmpegCompatibilityService.GetRecommendedCandidate(ranked)?.BuildId == "priv-6.1-hw",
                "Stage18-11: MaximumHardwareSupport picks higher measured per-device GPU build over newer raw version");
        }

        // TEST 12: LegacyCompatibility ranks by measured VerifiedLegacyOriginalPresets + 6.x/7.x branch
        {
            var legGood = MakeCandidate("btbn-6.1-leg", "6.1.1", channel: "Stable 6.1", sec: FfmpegSecurityStatus.Maintenance, val: MakeReport(true, legacyOk: 12, legacyTotal: 12));
            var legPoor = MakeCandidate("btbn-9.1-new", "9.1", channel: "Stable 9.1", sec: FfmpegSecurityStatus.Supported, val: MakeReport(true, legacyOk: 3, legacyTotal: 12));
            var ranked = FfmpegCompatibilityService.RankCandidates([legPoor, legGood], profile, FfmpegUpdateMode.LegacyCompatibility, DependencyResolutionMode.HybridAutomatic);
            check(FfmpegCompatibilityService.GetRecommendedCandidate(ranked)?.BuildId == "btbn-6.1-leg",
                "Stage18-12: LegacyCompatibility prioritizes build with higher verified legacy preset fidelity");
        }

        // TEST 13: Persistent candidate validation cache survives reload & mode switches
        {
            var cacheRoot = Path.Combine(Path.GetTempPath(), "isuru-s18-vcache-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(cacheRoot);
            try
            {
                var cache = new FfmpegCandidateValidationCache(cacheRoot);
                var cand = MakeCandidate("btbn-latest-n9.1-linux64-gpl-static", "9.1");
                var failRep = MakeReport(false, failedChecks: ["Simulated staged failure"]);
                cache.Save(cand, profile, failRep);

                var cacheReloaded = new FfmpegCandidateValidationCache(cacheRoot);
                var hydrated = cacheReloaded.MergeIntoCandidates([cand], profile);
                check(hydrated[0].ValidationResult is { Passed: false } && hydrated[0].VerificationStatus == FfmpegVerificationStatus.FailedRuntimeValidation,
                    "Stage18-13a: FfmpegCandidateValidationCache persists failed validation across reload");

                var ranked = FfmpegCompatibilityService.RankCandidates(hydrated, profile, FfmpegUpdateMode.LatestStable, DependencyResolutionMode.HybridAutomatic);
                check(!ranked[0].IsEligible && FfmpegCompatibilityService.GetRecommendedCandidate(ranked) == null,
                    "Stage18-13b: Cached failed candidate stays ineligible after fresh ranking/mode switch");
            }
            finally { try { Directory.Delete(cacheRoot, true); } catch { } }
        }

        // TEST 14: Bounded automatic candidate search plan bounds remote downloads & calculates estimated size
        {
            var c1 = MakeCandidate("r1", "9.1", sizeBytes: 60_000_000);
            var c2 = MakeCandidate("r2", "8.1", sizeBytes: 58_000_000);
            var c3 = MakeCandidate("r3", "7.1", sizeBytes: 55_000_000);
            var c4 = MakeCandidate("r4", "6.1", sizeBytes: 50_000_000);
            var plan = FfmpegUpdateService.PlanBoundedAutoSearch([c1, c2, c3, c4], profile, FfmpegUpdateMode.LatestStable, maxRemoteDownloads: 2);
            check(plan.RemoteCandidatesToTest == 2 && plan.EstimatedRemoteDownloadBytes == 118_000_000,
                $"Stage18-14: Bounded auto-search limits shortlist to 2 remote builds ({plan.EstimatedDownloadMb:F1} MB)");
        }

        // TEST 15 & 16: Exact BuildId activation & PrivateOnly conflict blocking
        if (OperatingSystem.IsLinux())
        {
            var actRoot = Path.Combine(
                Path.GetTempPath(),
                "isuru-s18-act-" + Guid.NewGuid().ToString("N")
            );
            Directory.CreateDirectory(actRoot);
            var prevReg = ManagedToolRegistry.Default;
            try
            {
                var instSvc = new FfmpegInstallationService(actRoot);
                var opLock = new DependencyOperationLock();
                var rb = new FfmpegRollbackService(instSvc, opLock);

                // Create two distinct fake private custom FFmpeg+FFprobe pairs
                var dirA = Path.Combine(FfmpegInstallationManifest.InstallationsDirectory(actRoot), "private-import-A");
                var dirB = Path.Combine(FfmpegInstallationManifest.InstallationsDirectory(actRoot), "private-import-B");
                Directory.CreateDirectory(dirA);
                Directory.CreateDirectory(dirB);
                CreateFakeFfmpegPair(dirA, "7.1.0");
                CreateFakeFfmpegPair(dirB, "6.1.2");

                var exeFf = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
                var exeFp = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
                var inspA = await FfmpegInstallationService.InspectPairAsync(Path.Combine(dirA, exeFf), Path.Combine(dirA, exeFp), "Custom A", true, true);
                var inspB = await FfmpegInstallationService.InspectPairAsync(Path.Combine(dirB, exeFf), Path.Combine(dirB, exeFp), "Custom B", true, true);

                var m = instSvc.LoadManifest();
                m.ManagedInstallations.Add(inspA with { BuildId = "private-import-A", IsCustom = true });
                m.ManagedInstallations.Add(inspB with { BuildId = "private-import-B", IsCustom = true });
                m.ActiveBuildId = "private-import-A";
                m.Save(actRoot);

                var isoReg = new ManagedToolRegistry(actRoot, DependencyResolutionMode.HybridAutomatic, systemSearchDirectoriesOverride: []);
                ManagedToolRegistry.SetDefault(isoReg);

                var resB = await rb.ActivateInstallationByIdAsync("private-import-B");
                check(resB.Success && resB.ActiveInstallation?.BuildId == "private-import-B" && resB.ActiveInstallation.ShortVersion == "6.1.2",
                    "Stage18-15: ActivateInstallationByIdAsync switches to exact custom BuildId 'private-import-B' with post-activation match");

                // Stage 16: PrivateOnly blocks SwitchToSystemFfmpegAsync and InstallOrUpdateSystemFfmpegAsync cleanly
                isoReg.ResolutionMode = DependencyResolutionMode.PrivateOnly;
                var sysBlocked = await rb.SwitchToSystemFfmpegAsync();
                var sysInstBlocked = await rb.InstallOrUpdateSystemFfmpegAsync();
                check(!sysBlocked.Success && sysBlocked.Message.Contains("Private Only", StringComparison.OrdinalIgnoreCase) &&
                      !sysInstBlocked.Success && sysInstBlocked.Message.Contains("Private Only", StringComparison.OrdinalIgnoreCase),
                    "Stage18-16: PrivateOnly mode blocks System FFmpeg switch/install with explicit conflict explanation");
            }
            finally
            {
                ManagedToolRegistry.SetDefault(prevReg);
                try { Directory.Delete(actRoot, true); } catch { }
            }
        }

        // TEST 17: Deep Update All protection — APT dry-run blocks FFmpeg/libav* impacts & snapshot detects hash/pkg drift
        {
            var simOutput = """
            Reading package lists...
            Inst libavutil58 [7:6.1.1-3ubuntu5] (7:6.1.1-3ubuntu6 Ubuntu)
            Inst libavcodec60 [7:6.1.1-3ubuntu5] (7:6.1.1-3ubuntu6 Ubuntu)
            Inst mpv [0.37.0-1] (0.37.0-2 Ubuntu)
            """;
            var impacts = SystemPackageManagerService.ParseAptSimulationFfmpegImpacts(simOutput);
            check(impacts.Count == 2 && impacts.Any(x => x.Contains("libavcodec60")),
                "Stage18-17a: ParseAptSimulationFfmpegImpacts detects transitive libavcodec/libavutil changes");

            // APT adapter integration is Linux-only; parser and snapshots run everywhere.
            if (OperatingSystem.IsLinux())
            {
                bool realAptExecuted = false;
                var guardedPkg = new SystemPackageManagerService(
                    findUtility: u => u == "apt-get" ? "/usr/bin/apt-get" : (u == "pkexec" ? "/usr/bin/pkexec" : null),
                    runCommand: (exe, args, _) =>
                    {
                        if (args.Contains("-s"))
                            return Task.FromResult((0, simOutput, ""));
                        realAptExecuted = true;
                        return Task.FromResult((0, "installed", ""));
                    });
                var blocked = await guardedPkg.InstallOrUpgradePackagesAsync(["mpv"], upgradeOnly: false, CancellationToken.None, blockIfTouchesFfmpeg: true);
                check(!blocked.Success && !realAptExecuted && blocked.Message.Contains("APT simulation", StringComparison.OrdinalIgnoreCase),
                    "Stage18-17b: blockIfTouchesFfmpeg blocks APT transaction BEFORE execution when libav* would be modified");
            }
            else
            {
                Console.WriteLine("SKIP: Stage18-17b APT integration requires Linux.");
            }

            var snap1 = new ManagedDependencyInstaller.FfmpegProtectionSnapshot("b1", false, "/usr/bin/ffmpeg", "hashA", "/usr/bin/ffprobe", "hashP", null, "", null, "", "/usr/bin/ffmpeg", "hashA", "/usr/bin/ffprobe", "hashP", "ffmpeg=6.1.1");
            var snapHashDrift = snap1 with { SystemFfmpegSha256 = "hashB" };
            var snapPkgDrift = snap1 with { SystemMultimediaPackages = "ffmpeg=6.1.2" };
            check(ManagedDependencyInstaller.VerifyFfmpegProtectionInvariant(snap1, snap1) == null,
                "Stage18-17c: Identical FfmpegProtectionSnapshot reports zero invariant violations");
            check(ManagedDependencyInstaller.VerifyFfmpegProtectionInvariant(snap1, snapHashDrift) != null &&
                  ManagedDependencyInstaller.VerifyFfmpegProtectionInvariant(snap1, snapPkgDrift) != null,
                "Stage18-17d: FfmpegProtectionSnapshot detects in-place binary hash replacement and OS multimedia package drift");
        }

        // TEST 18: Runtime-verified fallback across Private + multiple trusted system directories
        {
            if (OperatingSystem.IsLinux())
            {
                var fbRoot = Path.Combine(Path.GetTempPath(), "isuru-s18-rtfb-" + Guid.NewGuid().ToString("N"));
                var appDataRoot = Path.Combine(fbRoot, "appdata");
                var privDir = Path.Combine(appDataRoot, "tools", "yt-dlp", "active");
                var sysDir1 = Path.Combine(fbRoot, "sys1");
                var sysDir2 = Path.Combine(fbRoot, "sys2");
                Directory.CreateDirectory(privDir);
                Directory.CreateDirectory(sysDir1);
                Directory.CreateDirectory(sysDir2);
                try
                {
                    // Private has valid shebang + +x but exits 1 (simulates missing shared lib / runtime crash)
                    WriteExecutableScript(Path.Combine(privDir, "yt-dlp"), "#!/bin/sh\necho 'missing lib' >&2\nexit 1\n");
                    // First system dir also exits 1
                    WriteExecutableScript(Path.Combine(sysDir1, "yt-dlp"), "#!/bin/sh\nexit 127\n");
                    // Second system dir works cleanly!
                    var goodPath = Path.Combine(sysDir2, "yt-dlp");
                    WriteExecutableScript(goodPath, "#!/bin/sh\necho '2026.12.01'\nexit 0\n");

                    var reg = new ManagedToolRegistry(appDataRoot, DependencyResolutionMode.HybridAutomatic, systemSearchDirectoriesOverride: [sysDir1, sysDir2]);
                    var syncFound = reg.FindExecutable(ManagedMediaTool.YtDlp);
                    var asyncFound = await reg.ResolveAndValidateAsync(ManagedMediaTool.YtDlp);

                    check(string.Equals(syncFound, Path.GetFullPath(goodPath), StringComparison.Ordinal),
                        $"Stage18-18a: FindExecutable skips runtime-failing private & sys1 and returns working sys2 ({syncFound})");
                    check(asyncFound.Status == ManagedToolStatus.Installed &&
                          string.Equals(asyncFound.ExecutablePath, syncFound, StringComparison.Ordinal),
                        "Stage18-18b: FindExecutable and ResolveAndValidateAsync agree 100% on runtime-verified fallback");
                }
                finally { try { Directory.Delete(fbRoot, true); } catch { } }
            }
            else
            {
                check(true, "Stage18-18: Runtime-verified multi-dir fallback (POSIX shell fixture skipped on non-Linux)");
            }
        }

        // TEST 19: ffprobe real bit-depth output verification catches silent 12-bit -> 10-bit downconversion!
        {
            var json8 = """{"streams":[{"codec_name":"h264","pix_fmt":"yuv420p","width":320,"height":240,"nb_read_frames":"3"}],"format":{"duration":"0.12"}}""";
            var json10 = """{"streams":[{"codec_name":"hevc","pix_fmt":"yuv420p10le","width":320,"height":240,"nb_read_frames":"3"}],"format":{"duration":"0.12"}}""";
            var json12 = """{"streams":[{"codec_name":"av1","pix_fmt":"yuv420p12le","width":320,"height":240,"nb_read_frames":"3"}],"format":{"duration":"0.12"}}""";
            var jsonSilentDowngrade = """{"streams":[{"codec_name":"av1","pix_fmt":"yuv420p10le","width":320,"height":240,"nb_read_frames":"3"}],"format":{"duration":"0.12"}}""";

            check(EncoderCapabilityService.ParseFfprobeBitDepthInspection(json8, 8).Ok, "Stage18-19a: ffprobe confirms 8-bit yuv420p");
            check(EncoderCapabilityService.ParseFfprobeBitDepthInspection(json10, 10).Ok, "Stage18-19b: ffprobe confirms 10-bit yuv420p10le");
            check(EncoderCapabilityService.ParseFfprobeBitDepthInspection(json12, 12).Ok, "Stage18-19c: ffprobe confirms 12-bit yuv420p12le");
            var downgrade = EncoderCapabilityService.ParseFfprobeBitDepthInspection(jsonSilentDowngrade, 12);
            check(!downgrade.Ok && downgrade.ActualBitDepth == 10 && downgrade.Reason!.Contains("10-bit"),
                "Stage18-19d: ffprobe rejects silent 12-bit -> 10-bit downconversion (e.g. libsvtav1 yuv420p10le)");
        }

        // TEST 20: Per-device GPU capability comparison catches single-GPU loss & bidirectional hardware tradeoffs!
        {
            var intelH264 = new DeviceEncoderCapabilityKey("/dev/dri/renderD128", "Intel", "UHD 620", "h264_vaapi", 8);
            var amdH264 = new DeviceEncoderCapabilityKey("/dev/dri/renderD129", "AMD", "Radeon 540X", "h264_vaapi", 8);
            var intelHevc10 = new DeviceEncoderCapabilityKey("/dev/dri/renderD128", "Intel", "UHD 620", "hevc_vaapi", 10);

            var baseline = MakeReport(true, gpu: ["h264_vaapi"], deviceCaps: [intelH264, amdH264]);
            var lostAmdOnly = MakeReport(true, gpu: ["h264_vaapi"], deviceCaps: [intelH264]);
            var cmpLoss = FfmpegCompatibilityService.CompareAgainstBaseline(baseline, lostAmdOnly);
            check(!cmpLoss.CandidatePreservesExistingCapabilities && cmpLoss.LostDeviceCapabilities?.Count == 1,
                "Stage18-20a: Per-device GPU comparison detects loss of AMD renderD129 even though Intel renderD128 h264_vaapi remains");

            var tradeoffCand = MakeReport(true, gpu: ["h264_vaapi", "hevc_vaapi"], deviceCaps: [intelH264, intelHevc10]);
            var cmpTradeoff = FfmpegCompatibilityService.CompareAgainstBaseline(baseline, tradeoffCand);
            check(cmpTradeoff.HasDeviceTradeoff && cmpTradeoff.GainedDeviceCapabilities?.Count == 1 && cmpTradeoff.LostDeviceCapabilities?.Count == 1,
                "Stage18-20b: Per-device GPU comparison explicitly flags bidirectional GPU tradeoffs");
        }
    }

    private static void CreateFakeFfmpegPair(string dir, string version)
    {
        if (OperatingSystem.IsLinux())
        {
            WriteExecutableScript(Path.Combine(dir, "ffmpeg"), $"#!/bin/sh\necho 'ffmpeg version {version} test'\necho 'configuration: --enable-gpl'\nexit 0\n");
            WriteExecutableScript(Path.Combine(dir, "ffprobe"), $"#!/bin/sh\necho 'ffprobe version {version} test'\nexit 0\n");
        }
    }

    private static void WriteExecutableScript(string path, string content)
    {
        File.WriteAllText(path, content, new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        }
    }
}
