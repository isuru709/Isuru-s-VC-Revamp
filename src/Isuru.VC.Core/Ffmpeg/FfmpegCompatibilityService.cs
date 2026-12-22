using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Isuru.VC.Core.Capabilities;

namespace Isuru.VC.Core.Ffmpeg;

public sealed record NvidiaDiagnosticDetail(
    string Category,
    string Summary,
    string? RequiredNvencApi,
    string? InstalledNvencApi,
    Version? MinimumRequiredDriver,
    string CorrectiveAction);

/// <summary>
/// Builds a full machine compatibility profile, discovers trusted FFmpeg candidates
/// (official Gyan, BtbN, and Linux distribution packages), analyzes NVIDIA/Intel/AMD
/// compatibility, and ranks builds by verified compatibility rather than raw version number.
/// </summary>
public sealed class FfmpegCompatibilityService
{
    public static readonly IReadOnlySet<string> ApprovedDownloadHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "www.gyan.dev",
        "gyan.dev",
        "ffmpeg.org"
    };

    // Known FFmpeg major release -> official nv-codec-headers minimum NVIDIA driver guidance.
    // Source: https://code.ffmpeg.org/FFmpeg/nv-codec-headers/
    public static Version? KnownMinimumNvidiaDriverForFfmpeg(string ffmpegVersion)
    {
        var major = ParseFfmpegMajorVersion(ffmpegVersion);
        return major switch
        {
            >= 9 => new Version(570, 0),
            8 => new Version(550, 54),
            7 => new Version(530, 41),
            6 => new Version(520, 56),
            5 => new Version(470, 57),
            _ => null
        };
    }

    public static async Task<MachineCompatibilityProfile> CollectMachineProfileAsync(
        FfmpegInstallation? existingInstallation,
        IReadOnlyList<string>? existingWorkingEncoders = null,
        CancellationToken token = default)
    {
        var hw = await HardwareDetector.DetectAsync(token);
        var osName = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : hw.OperatingSystemName;
        var osVer = Environment.OSVersion.VersionString;
        var arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        var (distroName, distroRelease) = ReadLinuxOsRelease();
        var kernel = ReadKernelVersion();
        var cpuHints = DetectCpuInstructionHints();

        var renderNodes = hw.Gpus.Select(g => g.RenderNode).Where(n => !string.IsNullOrWhiteSpace(n)).Cast<string>()
            .Concat(Tools.VaapiRenderNodes())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        var renderPerms = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var node in renderNodes)
            renderPerms[node] = CanAccessRenderNode(node);

        var libs = DiscoverGpuRuntimeLibraries();
        bool hasCuda = libs.Any(l => l.Contains("cuda", StringComparison.OrdinalIgnoreCase) || l.Contains("nvencode", StringComparison.OrdinalIgnoreCase)) || hw.HasNvidiaSmi;
        bool hasAmf = libs.Any(l => l.Contains("amfrt", StringComparison.OrdinalIgnoreCase)) || (OperatingSystem.IsWindows() && hw.HasAmdGpu);
        bool hasMsdk = libs.Any(l => l.Contains("libmfx", StringComparison.OrdinalIgnoreCase));
        bool hasOneVpl = libs.Any(l => l.Contains("libvpl", StringComparison.OrdinalIgnoreCase));
        bool hasVaapi = libs.Any(l => l.Contains("_drv_video.so", StringComparison.OrdinalIgnoreCase) || l.Contains("libva", StringComparison.OrdinalIgnoreCase)) || hw.HasVainfo;

        var nvDriverRaw = hw.Gpus.FirstOrDefault(g => g.Vendor.Equals("NVIDIA", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(g.DriverHint))?.DriverHint;
        var nvParsed = ParseDriverVersion(nvDriverRaw);

        var working = existingWorkingEncoders ?? existingInstallation?.VerifiedWorkingEncoders ?? [];
        var rawFp = string.Join('|',
            osName, osVer, distroName, distroRelease, kernel, arch, cpuHints,
            hw.Signature, nvDriverRaw ?? "",
            string.Join(',', renderPerms.Select(kv => $"{kv.Key}:{kv.Value}")),
            string.Join(',', libs.OrderBy(x => x, StringComparer.Ordinal)),
            existingInstallation?.IdentityFingerprint ?? "none",
            $"schema:{AppConstants.EncoderPresetSchemaVersion}");
        var fp = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawFp))).ToLowerInvariant()[..24];

        return new MachineCompatibilityProfile(
            osName, osVer, distroName, distroRelease, kernel, arch, cpuHints,
            hw.Gpus, nvDriverRaw, nvParsed,
            hasCuda, hasAmf, hasMsdk, hasOneVpl, hasVaapi,
            renderNodes, renderPerms, libs,
            existingInstallation, working, fp);
    }

    public static NvidiaDiagnosticDetail? ParseNvidiaError(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return null;
        var lower = stderr.ToLowerInvariant();

        string? reqApi = null;
        string? instApi = null;
        Version? minDrv = null;

        var apiMatch = Regex.Match(stderr, @"required nvenc api version\s*([0-9\.]+)", RegexOptions.IgnoreCase);
        if (apiMatch.Success) reqApi = apiMatch.Groups[1].Value;
        var instMatch = Regex.Match(stderr, @"supported nvenc api version\s*([0-9\.]+)|maximum supported nvenc api version\s*([0-9\.]+)", RegexOptions.IgnoreCase);
        if (instMatch.Success) instApi = !string.IsNullOrWhiteSpace(instMatch.Groups[1].Value) ? instMatch.Groups[1].Value : instMatch.Groups[2].Value;
        var drvMatch = Regex.Match(stderr, @"minimum required nvidia driver[^\d]*(\d+\.\d+)", RegexOptions.IgnoreCase);
        if (drvMatch.Success) minDrv = ParseDriverVersion(drvMatch.Groups[1].Value);

        if (lower.Contains("driver does not support the required nvenc api version") ||
            lower.Contains("minimum required nvidia driver") ||
            minDrv != null || reqApi != null)
        {
            return new NvidiaDiagnosticDetail(
                "OldDriverOrSdkMismatch",
                $"Installed NVIDIA driver is older than required by this FFmpeg build's NVENC SDK{(minDrv != null ? $" (requires driver {minDrv}+)" : "")}.",
                reqApi, instApi, minDrv,
                "Update your NVIDIA graphics driver, or choose an older supported compatible FFmpeg build.");
        }

        if (lower.Contains("cannot load libcuda") || lower.Contains("cannot load nvcuda") ||
            lower.Contains("cannot load libnvidia-encode") || lower.Contains("cannot load nvencodeapi"))
        {
            return new NvidiaDiagnosticDetail(
                "MissingRuntimeLibrary",
                "Required NVIDIA CUDA/NVENC runtime library could not be loaded.",
                null, null, null,
                "Install or repair the official NVIDIA graphics driver and video codec runtime.");
        }

        if (lower.Contains("no capable devices"))
        {
            return new NvidiaDiagnosticDetail(
                "NoCapableDevice",
                "No NVIDIA GPU capable of this codec was found.",
                null, null, null,
                "Your GPU hardware may not support this codec (for example AV1 NVENC requires RTX 40-series or newer).");
        }

        if (lower.Contains("does not support") && (lower.Contains("av1") || lower.Contains("hevc") || lower.Contains("codec")))
        {
            return new NvidiaDiagnosticDetail(
                "UnsupportedHardwareCodec",
                "Physical NVIDIA GPU does not support this codec.",
                null, null, null,
                "An older FFmpeg build cannot enable a codec the GPU hardware does not support.");
        }

        if (lower.Contains("unsupported pixel format") || lower.Contains("10 bit encode not supported") || lower.Contains("10-bit"))
        {
            return new NvidiaDiagnosticDetail(
                "UnsupportedBitDepthOrPixelFormat",
                "Selected NVIDIA GPU or profile does not support this pixel format / bit depth.",
                null, null, null,
                "Disable 10-bit encoding or use an 8-bit profile.");
        }

        if (lower.Contains("openencodesessionex failed") || lower.Contains("incompatible client key") || lower.Contains("out of memory"))
        {
            return new NvidiaDiagnosticDetail(
                "SessionInitializationFailed",
                "NVIDIA NVENC encoding session failed to initialize (session limit, wrong device, or driver state).",
                null, null, null,
                "Close other GPU-encoding apps or check the selected GPU device.");
        }

        return null;
    }

    public static FfmpegEligibilityResult EvaluateHardEligibility(
        FfmpegCandidate c,
        MachineCompatibilityProfile profile,
        FfmpegUpdateMode mode,
        Isuru.VC.Core.Dependencies.DependencyResolutionMode? dependencyModeOverride = null)
    {
        var depMode = dependencyModeOverride ?? Isuru.VC.Core.Dependencies.ManagedToolRegistry.Default.ResolutionMode;

        // 1. Trusted source & approved download URL (when remote download)
        if (!c.IsTrustedSource)
            return new FfmpegEligibilityResult(false, FfmpegEligibilityStatus.UntrustedSource, "Rejected: untrusted source.");

        if (!c.IsPackageManaged && !c.IsInstalledLocally && !string.IsNullOrWhiteSpace(c.DownloadUrl) && !IsApprovedDownloadUrl(c.DownloadUrl))
            return new FfmpegEligibilityResult(false, FfmpegEligibilityStatus.UntrustedSource, "Rejected: download URL is not on an approved HTTPS host.");

        // 2. OS & Architecture strict match
        bool osMatch = c.OperatingSystemName.Equals(profile.OperatingSystemName, StringComparison.OrdinalIgnoreCase);
        bool archMatch = NormalizeArch(c.Architecture) == NormalizeArch(profile.CpuArchitecture);
        if (!osMatch || !archMatch)
            return new FfmpegEligibilityResult(false, FfmpegEligibilityStatus.IncompatibleTarget,
                $"Incompatible target ({c.OperatingSystemName}/{c.Architecture} vs host {profile.OperatingSystemName}/{profile.CpuArchitecture}).");

        // 3. Dependency resolution policy conflict
        if (c.IsPackageManaged && depMode == Isuru.VC.Core.Dependencies.DependencyResolutionMode.PrivateOnly)
            return new FfmpegEligibilityResult(false, FfmpegEligibilityStatus.ExcludedByPolicy,
                "Excluded while Private Only dependency mode is active (switch to Hybrid Automatic or System Preferred to allow system FFmpeg).");

        // 4. End-of-life security policy
        if (c.SecurityStatus == FfmpegSecurityStatus.EndOfLife && mode != FfmpegUpdateMode.LegacyCompatibility)
            return new FfmpegEligibilityResult(false, FfmpegEligibilityStatus.EndOfLifeBlocked,
                "Rejected: End-of-life FFmpeg branch (only permitted in Legacy Compatibility mode with explicit security warning).");

        // 5. Hard runtime validation failure — NEVER overridable by any mode weighting!
        if (c.ValidationResult is { Passed: false } failedVr)
        {
            var reason = failedVr.FailedChecks.Count > 0
                ? $"Failed staged runtime validation: {string.Join("; ", failedVr.FailedChecks.Take(2))}"
                : "Failed staged runtime validation.";
            return new FfmpegEligibilityResult(false, FfmpegEligibilityStatus.FailedValidation, reason);
        }

        if (c.VerificationStatus == FfmpegVerificationStatus.Rejected)
            return new FfmpegEligibilityResult(false, FfmpegEligibilityStatus.Rejected, c.EligibilityReason ?? "Rejected candidate.");

        // 6. CustomPrivateImport strictly permits only user-imported custom builds
        bool isCustomCandidate = IsCustomCandidate(c);
        if (mode == FfmpegUpdateMode.CustomPrivateImport && !isCustomCandidate)
            return new FfmpegEligibilityResult(false, FfmpegEligibilityStatus.ExcludedByPolicy,
                "Custom Private Import mode only recommends user-imported custom FFmpeg builds. Click 'Import Custom FFmpeg Folder' to add one.");

        return new FfmpegEligibilityResult(true, FfmpegEligibilityStatus.Eligible, null);
    }

    public static bool IsCustomCandidate(FfmpegCandidate c)
        => c.Channel.Equals("Custom", StringComparison.OrdinalIgnoreCase) ||
           c.PackagingKind.Equals("CustomLocal", StringComparison.OrdinalIgnoreCase) ||
           c.BuildId.StartsWith("private-import-", StringComparison.OrdinalIgnoreCase);

    public static FfmpegCandidate? GetRecommendedCandidate(IEnumerable<FfmpegCandidate> rankedCandidates)
        => rankedCandidates.FirstOrDefault(c => c.IsEligible && c.Confidence != FfmpegCompatibilityConfidence.Incompatible);

    public static IReadOnlyList<FfmpegCandidate> RankCandidates(
        IEnumerable<FfmpegCandidate> candidates,
        MachineCompatibilityProfile profile,
        FfmpegUpdateMode mode,
        Isuru.VC.Core.Dependencies.DependencyResolutionMode? dependencyModeOverride = null)
    {
        var eligibleRanked = new List<FfmpegCandidate>();
        var ineligibleRanked = new List<FfmpegCandidate>();

        foreach (var c in candidates)
        {
            // PHASE 1: HARD ELIGIBILITY GATE (strictly separated from ranking!)
            var elig = EvaluateHardEligibility(c, profile, mode, dependencyModeOverride);
            if (!elig.IsEligible)
            {
                var verStatus = elig.Status == FfmpegEligibilityStatus.FailedValidation
                    ? FfmpegVerificationStatus.FailedRuntimeValidation
                    : FfmpegVerificationStatus.Rejected;
                var penalty = elig.Status switch
                {
                    FfmpegEligibilityStatus.UntrustedSource => -5000,
                    FfmpegEligibilityStatus.IncompatibleTarget => -4000,
                    FfmpegEligibilityStatus.FailedValidation => -3000,
                    FfmpegEligibilityStatus.EndOfLifeBlocked => -2000,
                    FfmpegEligibilityStatus.ExcludedByPolicy => -1500,
                    _ => -1000
                };
                ineligibleRanked.Add(c with
                {
                    RankScore = penalty,
                    Confidence = FfmpegCompatibilityConfidence.Incompatible,
                    EligibilityStatus = elig.Status,
                    EligibilityReason = elig.Reason,
                    VerificationStatus = verStatus,
                    ModePolicyReason = elig.Reason,
                    RecommendationNote = elig.Reason
                });
                continue;
            }

            // PHASE 2: MODE-SPECIFIC RANKING (ONLY eligible candidates enter here!)
            double score = 380; // base score for trusted + OS/arch matched eligible build
            var notes = new List<string>();
            string modeReason;
            bool isCustom = IsCustomCandidate(c);
            bool isShared = c.PackagingKind.Equals("Shared", StringComparison.OrdinalIgnoreCase);
            bool isMaster = IsMasterBranch(c.Version, c.Channel);
            bool isStable = !isMaster && (c.Channel.Contains("Stable", StringComparison.OrdinalIgnoreCase) ||
                                          c.Channel.Contains("Release", StringComparison.OrdinalIgnoreCase) ||
                                          c.IsPackageManaged ||
                                          ParseSemanticVersion(c.Version).Major > 0);
            var semver = ParseSemanticVersion(c.Version);

            // Integrity signals
            if (!string.IsNullOrWhiteSpace(c.ExpectedSha256)) score += 45;
            else if (!string.IsNullOrWhiteSpace(c.ChecksumSourceUrl)) score += 30;
            else if (c.IsInstalledLocally) score += 25;
            else notes.Add("No published checksum metadata upstream.");

            // Verification status (honest: never mark unvalidated remote downloads as Verified!)
            FfmpegVerificationStatus verStatusOut;
            FfmpegCompatibilityConfidence confidence;
            if (c.ValidationResult is { Passed: true } vr)
            {
                verStatusOut = vr.VerifiedGpuEncoders.Count > 0
                    ? FfmpegVerificationStatus.VerifiedHardwareCompatible
                    : FfmpegVerificationStatus.VerifiedCompatible;
                confidence = FfmpegCompatibilityConfidence.High;
            }
            else if (c.IsInstalledLocally && c.AvailableEncoders.Count > 0)
            {
                verStatusOut = FfmpegVerificationStatus.EstimatedCompatible;
                confidence = FfmpegCompatibilityConfidence.Medium;
            }
            else
            {
                verStatusOut = FfmpegVerificationStatus.Unverified;
                confidence = FfmpegCompatibilityConfidence.Medium;
            }

            // Security / support weighting
            if (c.SecurityStatus == FfmpegSecurityStatus.EndOfLife)
            {
                // Only reaches here in LegacyCompatibility mode
                score += 60;
                notes.Add("Legacy Compatibility mode: older EOL branch permitted with explicit security warning.");
            }
            else if (c.SecurityStatus == FfmpegSecurityStatus.LegacySecurityWarning)
            {
                if (mode == FfmpegUpdateMode.LegacyCompatibility)
                {
                    score += 140;
                    notes.Add("Legacy compatibility branch preferred for older drivers/flags (review security notice).");
                }
                else
                {
                    score -= 90;
                    notes.Add("Older legacy security maintenance window.");
                }
            }
            else if (c.SecurityStatus == FfmpegSecurityStatus.Supported)
            {
                score += mode == FfmpegUpdateMode.LegacyCompatibility ? 35 : 120;
            }
            else if (c.SecurityStatus == FfmpegSecurityStatus.Maintenance)
            {
                score += mode == FfmpegUpdateMode.LegacyCompatibility ? 140 : 80;
            }

            // NVIDIA driver floor compatibility check
            bool nvidiaDriverTooOld = false;
            if (profile.HasNvidiaGpu && c.MinimumNvidiaDriver != null && profile.NvidiaDriverParsed != null)
            {
                if (profile.NvidiaDriverParsed < c.MinimumNvidiaDriver)
                {
                    nvidiaDriverTooOld = true;
                    score -= mode == FfmpegUpdateMode.LatestStable ? 80 : 220;
                    confidence = FfmpegCompatibilityConfidence.Low;
                    notes.Add($"Requires NVIDIA driver {c.MinimumNvidiaDriver}+ (installed {profile.NvidiaDriverVersion}); NVENC likely fails.");
                }
                else
                {
                    score += 75;
                }
            }

            // Linux host driver linkage heuristics (only when hardware exists; measured validation always overrides!)
            bool isLinux = profile.OperatingSystemName.Equals("Linux", StringComparison.OrdinalIgnoreCase);
            bool linuxHasHw = isLinux && (profile.HasVaapiDrivers || profile.HasIntelGpu || profile.HasAmdGpu);
            if (isLinux)
            {
                if (c.IsPackageManaged && linuxHasHw)
                {
                    if (mode == FfmpegUpdateMode.MaximumHardwareSupport)
                    {
                        score += 260;
                        notes.Add("System FFmpeg dynamically links host Intel/AMD VA-API & QSV drivers (maximum Linux GPU support).");
                    }
                    else if (mode == FfmpegUpdateMode.SmartCompatible)
                    {
                        score += 170;
                        notes.Add("System FFmpeg dynamically links host Intel/AMD VA-API & QSV drivers.");
                    }
                    else if (mode == FfmpegUpdateMode.LegacyCompatibility)
                    {
                        score += 130;
                        notes.Add("System FFmpeg preserves older compatible ABI, flags, and hardware drivers.");
                    }
                    else if (mode == FfmpegUpdateMode.LatestStable)
                    {
                        score -= 60;
                        notes.Add("Older distro package — Latest Stable prefers newest validated upstream stable release.");
                    }
                }
                else if (!c.IsPackageManaged && !isCustom)
                {
                    if (linuxHasHw && !isShared && c.Provider.Contains("BtbN", StringComparison.OrdinalIgnoreCase))
                    {
                        score -= mode == FfmpegUpdateMode.MaximumHardwareSupport ? 150 : 45;
                        notes.Add("Static Linux build typically lacks dynamic host Mesa/Intel VA-API & QSV driver loading.");
                    }
                    else if (linuxHasHw && isShared)
                    {
                        score += mode == FfmpegUpdateMode.MaximumHardwareSupport ? 10 : -15;
                        notes.Add("Shared build requires matching host shared libraries — verified during staged test.");
                    }
                }
            }

            // Measured runtime validation adjustments (real evidence always beats heuristics!)
            int measuredGpuDeviceCount = 0;
            int measuredGpuEncoderCount = 0;
            int lostHwCount = 0;
            int gainedHwCount = 0;
            if (c.ValidationResult is { Passed: true } valReport)
            {
                score += 140; // Verified runtime pass bonus
                measuredGpuEncoderCount = valReport.VerifiedGpuEncoders.Count;
                measuredGpuDeviceCount = valReport.VerifiedDeviceCapabilities is { Count: > 0 }
                    ? valReport.VerifiedDeviceCapabilities.Count(d => IsHardwareEncoderId(d.EncoderId))
                    : measuredGpuEncoderCount;

                var existingHw = profile.ExistingWorkingEncoders.Where(IsHardwareEncoderId).ToHashSet(StringComparer.Ordinal);
                var candidateHw = valReport.VerifiedGpuEncoders.ToHashSet(StringComparer.Ordinal);
                var lost = existingHw.Except(candidateHw).ToList();
                var gained = candidateHw.Except(existingHw).ToList();
                lostHwCount = lost.Count;
                gainedHwCount = gained.Count;

                if (lostHwCount > 0)
                {
                    score -= mode == FfmpegUpdateMode.LatestStable ? 90 * lostHwCount : 280 * lostHwCount;
                    confidence = FfmpegCompatibilityConfidence.Low;
                    notes.Add($"Regresses {lostHwCount} working GPU encoder(s): {string.Join(", ", lost)}.");
                }
                if (gainedHwCount > 0)
                {
                    score += (mode == FfmpegUpdateMode.MaximumHardwareSupport ? 160 : 65) * gainedHwCount;
                    notes.Add($"Unlocks {gainedHwCount} additional GPU encoder(s): {string.Join(", ", gained)}.");
                }
                if (lostHwCount == 0 && !nvidiaDriverTooOld)
                    confidence = FfmpegCompatibilityConfidence.High;
            }
            else if (c.IsInstalledLocally && c.AvailableEncoders.Count > 0)
            {
                measuredGpuEncoderCount = c.AvailableEncoders.Count(IsHardwareEncoderId);
                measuredGpuDeviceCount = measuredGpuEncoderCount;
            }

            // Distinct mode-specific policy scoring
            double versionWeight = semver.Major * 50d + semver.Minor * 5d + semver.Patch * 0.5d;
            switch (mode)
            {
                case FfmpegUpdateMode.LatestStable:
                    if (isMaster)
                    {
                        score -= 220;
                        modeReason = "Git Master build deprioritized in Latest Stable mode.";
                    }
                    else if (isStable)
                    {
                        score += 160 + versionWeight;
                        if (c.IsPackageManaged) score -= 50;
                        if (isShared) score -= 70; // prefer self-contained static archive for portable Latest Stable
                        modeReason = $"Latest Stable policy: favors newest stable release ({c.Version}) that passes validation.";
                    }
                    else
                    {
                        score += versionWeight * 0.4;
                        modeReason = "Non-stable channel receives reduced weight in Latest Stable mode.";
                    }
                    break;

                case FfmpegUpdateMode.MaximumHardwareSupport:
                    if (c.ValidationResult is { Passed: true })
                    {
                        // Real measured per-device GPU capabilities strictly dominate raw version!
                        score += measuredGpuDeviceCount * 140 + measuredGpuEncoderCount * 80;
                        if (measuredGpuDeviceCount == 0) score -= 180;
                        modeReason = $"Maximum Hardware policy: ranked by {measuredGpuDeviceCount} verified GPU device/bit-depth capability tuple(s) across {measuredGpuEncoderCount} GPU encoder(s).";
                    }
                    else
                    {
                        score += c.SupportedHardwareApis.Count * 35 + measuredGpuEncoderCount * 75;
                        if (!c.IsPackageManaged && profile.OperatingSystemName.Equals("Windows", StringComparison.OrdinalIgnoreCase))
                            score += 65;
                        modeReason = $"Maximum Hardware policy: estimated by GPU APIs ({string.Join(", ", c.SupportedHardwareApis)}); run validation to confirm exact device capabilities.";
                    }
                    score += isStable ? 25 : 10;
                    break;

                case FfmpegUpdateMode.CustomPrivateImport:
                    // Only custom builds pass hard eligibility here!
                    score += 500 + (c.ValidationResult is { Passed: true } ? 150 : 0);
                    modeReason = $"Custom Private Import policy: user-imported build '{c.BuildId}' ({c.Version}).";
                    break;

                case FfmpegUpdateMode.LegacyCompatibility:
                    if (isMaster || semver.Major >= 9)
                    {
                        score -= 220;
                        modeReason = $"Legacy Compatibility policy: newer bleeding-edge branch ({c.Version}) deprioritized.";
                    }
                    else if (semver.Major is >= 5 and <= 7)
                    {
                        score += 200 - (semver.Major - 5) * 15;
                        if (c.ValidationResult is { Passed: true } lvr && lvr.TotalLegacyOriginalPresets > 0)
                        {
                            double ratio = (double)lvr.VerifiedLegacyOriginalPresets / lvr.TotalLegacyOriginalPresets;
                            score += ratio * 180;
                            modeReason = $"Legacy Compatibility policy: {lvr.VerifiedLegacyOriginalPresets}/{lvr.TotalLegacyOriginalPresets} original legacy presets verified on {c.Version}.";
                        }
                        else
                        {
                            modeReason = $"Legacy Compatibility policy: older branch ({c.Version}) preferred for aging drivers & unchanged legacy encoder flags.";
                        }
                    }
                    else
                    {
                        score += 50;
                        if (c.ValidationResult is { Passed: true } lvr && lvr.TotalLegacyOriginalPresets > 0)
                            score += ((double)lvr.VerifiedLegacyOriginalPresets / lvr.TotalLegacyOriginalPresets) * 140;
                        modeReason = $"Legacy Compatibility policy: moderate branch ({c.Version}); test legacy presets to confirm.";
                    }
                    break;

                case FfmpegUpdateMode.SmartCompatible:
                default:
                    score += isStable ? 80 : 10;
                    if (isShared && !c.IsPackageManaged) score -= 20;
                    score += Math.Min(semver.Major, 12) * 8 + semver.Minor;
                    if (c.ValidationResult is { Passed: true })
                        score += measuredGpuDeviceCount * 45;
                    modeReason = "Smart Compatible policy: balances verified hardware preservation, stability, security, and driver compatibility.";
                    break;
            }

            notes.Add(modeReason);
            var note = string.Join(" ", notes.Distinct(StringComparer.Ordinal));
            eligibleRanked.Add(c with
            {
                RankScore = Math.Round(score, 2),
                Confidence = confidence,
                EligibilityStatus = FfmpegEligibilityStatus.Eligible,
                EligibilityReason = null,
                VerificationStatus = verStatusOut,
                ModePolicyReason = modeReason,
                RecommendationNote = note
            });
        }

        // Eligible candidates ALWAYS precede ineligible candidates!
        var orderedEligible = eligibleRanked
            .OrderByDescending(x => x.RankScore)
            .ThenByDescending(x => x.ValidationResult?.Passed == true ? 1 : 0)
            .ThenByDescending(x => x.Version, FfmpegSemanticVersionComparer.Instance)
            .ToList();

        var orderedIneligible = ineligibleRanked
            .OrderByDescending(x => x.RankScore)
            .ToList();

        orderedEligible.AddRange(orderedIneligible);
        return orderedEligible;
    }

    public static string ExplainModeSelection(
        FfmpegUpdateMode mode,
        FfmpegCandidate? recommended,
        IReadOnlyList<FfmpegCandidate> ranked,
        MachineCompatibilityProfile profile)
    {
        if (recommended == null)
        {
            if (mode == FfmpegUpdateMode.CustomPrivateImport)
                return "No custom FFmpeg build is imported yet. Click 'Import Custom FFmpeg Folder' to add and activate your own FFmpeg + FFprobe pair.";
            var firstRejected = ranked.FirstOrDefault();
            return firstRejected != null
                ? $"No eligible candidate available for {mode}. Top blocked candidate: {firstRejected.Provider} {firstRejected.Version} ({firstRejected.EligibilityReason})."
                : $"No eligible candidate found for {mode}; current working installation retained.";
        }

        var altModesNote = "";
        if (recommended.IsPackageManaged && profile.OperatingSystemName.Equals("Linux", StringComparison.OrdinalIgnoreCase) &&
            (mode is FfmpegUpdateMode.SmartCompatible or FfmpegUpdateMode.MaximumHardwareSupport or FfmpegUpdateMode.LegacyCompatibility))
        {
            altModesNote = " (Note: Smart Compatible, Maximum Hardware Support, and Legacy Compatibility can legitimately recommend the same host-linked System FFmpeg on Linux when it provides verified multi-GPU VA-API/QSV + 6.x legacy flag compatibility while static Linux builds lack host GPU drivers.)";
        }

        return $"Recommended for {mode}: {recommended.Provider} • {recommended.Version} ({recommended.Channel}, {recommended.PackagingKind}) — {recommended.VerificationStatusLabel} • {recommended.ModePolicyReason ?? recommended.RecommendationNote}{altModesNote}";
    }

    public static FfmpegCompatibilityComparison CompareAgainstBaseline(
        FfmpegValidationReport? baseline,
        FfmpegValidationReport candidate)
    {
        var baseEncs = baseline != null
            ? baseline.VerifiedCpuEncoders.Concat(baseline.VerifiedGpuEncoders).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var candEncs = candidate.VerifiedCpuEncoders.Concat(candidate.VerifiedGpuEncoders).ToHashSet(StringComparer.Ordinal);

        var preserved = baseEncs.Intersect(candEncs).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var newlyEnabled = candEncs.Except(baseEncs).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var lost = baseEncs.Except(candEncs).OrderBy(x => x, StringComparer.Ordinal).ToList();

        // Stage 14: Per-device GPU capability tuple comparison (DeviceKey + EncoderId + BitDepth)
        var baseDevMap = (baseline?.VerifiedDeviceCapabilities ?? [])
            .Where(d => IsHardwareEncoderId(d.EncoderId))
            .GroupBy(d => d.TupleKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var candDevMap = (candidate.VerifiedDeviceCapabilities ?? [])
            .Where(d => IsHardwareEncoderId(d.EncoderId))
            .GroupBy(d => d.TupleKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var preservedDevs = baseDevMap.Keys.Intersect(candDevMap.Keys, StringComparer.Ordinal)
            .Select(k => candDevMap[k]).OrderBy(d => d.TupleKey, StringComparer.Ordinal).ToList();
        var gainedDevs = candDevMap.Keys.Except(baseDevMap.Keys, StringComparer.Ordinal)
            .Select(k => candDevMap[k]).OrderBy(d => d.TupleKey, StringComparer.Ordinal).ToList();
        var lostDevs = baseDevMap.Keys.Except(candDevMap.Keys, StringComparer.Ordinal)
            .Select(k => baseDevMap[k]).OrderBy(d => d.TupleKey, StringComparer.Ordinal).ToList();

        bool hasDeviceTradeoff = gainedDevs.Count > 0 && lostDevs.Count > 0;
        var warnings = new List<string>(candidate.Warnings);
        if (lost.Count > 0)
            warnings.Add($"Candidate would lose previously working encoder(s): {string.Join(", ", lost)}.");
        if (lostDevs.Count > 0)
            warnings.Add($"Per-device GPU regression — loses {lostDevs.Count} device capability tuple(s): {string.Join(", ", lostDevs.Select(d => d.DisplayLabel))}.");
        if (hasDeviceTradeoff)
            warnings.Add($"Hardware tradeoff detected: gains [{string.Join(", ", gainedDevs.Select(d => d.DisplayLabel))}] but loses [{string.Join(", ", lostDevs.Select(d => d.DisplayLabel))}].");

        bool preserves = lost.Count == 0 && lostDevs.Count == 0 && candidate.Passed;
        bool improvesHw = newlyEnabled.Any(IsHardwareEncoderId) || gainedDevs.Count > 0;

        string summary;
        if (!candidate.Passed)
            summary = $"Candidate failed validation ({string.Join("; ", candidate.FailedChecks.Take(3))}).";
        else if (hasDeviceTradeoff)
            summary = $"Hardware tradeoff: gains {gainedDevs.Count} GPU device capability(s) but loses {lostDevs.Count} ({string.Join(", ", lostDevs.Select(d => d.DisplayLabel))}) — blocked unless explicitly approved.";
        else if (lost.Count > 0 || lostDevs.Count > 0)
        {
            var lostDesc = lostDevs.Count > 0
                ? string.Join(", ", lostDevs.Select(d => d.DisplayLabel))
                : string.Join(", ", lost);
            summary = $"Candidate loses {Math.Max(lost.Count, lostDevs.Count)} working capability(s) ({lostDesc}) — blocked unless explicitly approved.";
        }
        else if (gainedDevs.Count > 0 || newlyEnabled.Count > 0)
            summary = $"Candidate preserves all {preserved.Count} baseline encoder(s) and adds {Math.Max(newlyEnabled.Count, gainedDevs.Count)} new capability(s) ({string.Join(", ", gainedDevs.Count > 0 ? gainedDevs.Select(d => d.DisplayLabel) : newlyEnabled)}).";
        else
            summary = $"Candidate verified and preserves all {preserved.Count} working encoder(s){(preservedDevs.Count > 0 ? $" across {preservedDevs.Count} GPU device capability tuple(s)" : "")}.";

        return new FfmpegCompatibilityComparison(
            preserves, improvesHw, preserved, newlyEnabled, lost, warnings, summary,
            preservedDevs, gainedDevs, lostDevs, hasDeviceTradeoff);
    }

    public static bool IsHardwareEncoderId(string encoderId)
        => encoderId.EndsWith("_nvenc", StringComparison.Ordinal) ||
           encoderId.EndsWith("_amf", StringComparison.Ordinal) ||
           encoderId.EndsWith("_qsv", StringComparison.Ordinal) ||
           encoderId.EndsWith("_vaapi", StringComparison.Ordinal);

    public static bool IsMasterBranch(string version, string channel)
        => (channel ?? "").Contains("Master", StringComparison.OrdinalIgnoreCase) ||
           (version ?? "").Contains("master", StringComparison.OrdinalIgnoreCase) ||
           Regex.IsMatch(version ?? "", @"^N-\d+", RegexOptions.IgnoreCase);

    public static int ParseFfmpegMajorVersion(string version)
        => ParseSemanticVersion(version).Major;

    public static (int Major, int Minor) ParseFfmpegVersionPair(string version)
    {
        var sv = ParseSemanticVersion(version);
        return (sv.Major, sv.Minor);
    }

    public static (int Major, int Minor, int Patch, bool IsMaster) ParseSemanticVersion(string? version)
    {
        var raw = (version ?? "").Trim();
        if (string.IsNullOrEmpty(raw)) return (0, 0, 0, false);
        bool isMaster = raw.Contains("master", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(raw, @"^N-\d+", RegexOptions.IgnoreCase);
        var m = Regex.Match(raw, @"(?:^|[^0-9])(\d+)\.(\d+)(?:\.(\d+))?");
        if (!m.Success) return (0, 0, 0, isMaster);
        int maj = int.TryParse(m.Groups[1].Value, out var a) ? a : 0;
        int min = int.TryParse(m.Groups[2].Value, out var b) ? b : 0;
        int pat = m.Groups[3].Success && int.TryParse(m.Groups[3].Value, out var c) ? c : 0;
        return (maj, min, pat, isMaster);
    }

    public static int CompareSemanticVersions(string? a, string? b)
    {
        var va = ParseSemanticVersion(a);
        var vb = ParseSemanticVersion(b);
        int cmp = va.Major.CompareTo(vb.Major);
        if (cmp != 0) return cmp;
        cmp = va.Minor.CompareTo(vb.Minor);
        if (cmp != 0) return cmp;
        cmp = va.Patch.CompareTo(vb.Patch);
        if (cmp != 0) return cmp;
        // Stable beats master when numeric tuple is equal
        if (va.IsMaster != vb.IsMaster) return va.IsMaster ? -1 : 1;
        return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    }

    public sealed class FfmpegSemanticVersionComparer : IComparer<string?>
    {
        public static readonly FfmpegSemanticVersionComparer Instance = new();
        public int Compare(string? x, string? y) => CompareSemanticVersions(x, y);
    }

    public static Version? ParseDriverVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var m = Regex.Match(raw, @"(\d+)\.(\d+)(?:\.(\d+))?");
        if (!m.Success) return null;
        int maj = int.Parse(m.Groups[1].Value);
        int min = int.Parse(m.Groups[2].Value);
        return m.Groups[3].Success ? new Version(maj, min, int.Parse(m.Groups[3].Value)) : new Version(maj, min);
    }

    public static string NormalizeArch(string arch) => (arch ?? "").Trim().ToLowerInvariant() switch
    {
        "x64" or "amd64" or "x86_64" or "win64" or "linux64" => "x64",
        "arm64" or "aarch64" or "linuxarm64" or "winarm64" => "arm64",
        "x86" or "i686" => "x86",
        var other => other
    };

    public static bool IsApprovedDownloadUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return false;
        return ApprovedDownloadHosts.Contains(uri.Host);
    }

    public static IReadOnlyList<string> DiscoverGpuRuntimeLibraries()
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (OperatingSystem.IsLinux())
        {
            var multiArch = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => "aarch64-linux-gnu",
                Architecture.X64 => "x86_64-linux-gnu",
                _ => ""
            };
            var searchRoots = new List<string>
            {
                "/usr/lib64",
                "/usr/lib",
                "/lib64",
                "/lib"
            };
            if (!string.IsNullOrEmpty(multiArch))
            {
                searchRoots.Insert(0, $"/usr/lib/{multiArch}");
                searchRoots.Insert(1, $"/lib/{multiArch}");
            }

            string[] libTargets =
            [
                "dri/iHD_drv_video.so",
                "dri/i965_drv_video.so",
                "dri/radeonsi_drv_video.so",
                "dri/nouveau_drv_video.so",
                "libva.so.2",
                "libva-drm.so.2",
                "libmfxhw64.so.1",
                "libvpl.so.2",
                "libamfrt64.so.1",
                "libcuda.so.1",
                "libnvidia-encode.so.1"
            ];

            foreach (var root in searchRoots.Distinct(StringComparer.Ordinal))
            {
                if (!Directory.Exists(root)) continue;
                foreach (var rel in libTargets)
                {
                    var p = Path.Combine(root, rel);
                    if (File.Exists(p)) found.Add(p);
                }
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            var sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
            if (!string.IsNullOrWhiteSpace(sys32) && Directory.Exists(sys32))
            {
                foreach (var dll in new[] { "nvcuda.dll", "nvEncodeAPI64.dll", "nvEncodeAPI.dll", "amfrt64.dll", "libmfx64-1.dll", "libvpl.dll" })
                {
                    var p = Path.Combine(sys32, dll);
                    if (File.Exists(p)) found.Add(p);
                }
            }
        }

        return found.OrderBy(x => x, StringComparer.Ordinal).ToArray();
    }

    private static (string Name, string Release) ReadLinuxOsRelease()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/etc/os-release"))
            return (OperatingSystem.IsWindows() ? "Windows" : "Unknown", Environment.OSVersion.Version.ToString());
        try
        {
            string name = "Linux", release = "";
            foreach (var line in File.ReadAllLines("/etc/os-release"))
            {
                if (line.StartsWith("NAME=", StringComparison.Ordinal)) name = line[5..].Trim().Trim('"');
                else if (line.StartsWith("VERSION_ID=", StringComparison.Ordinal)) release = line[11..].Trim().Trim('"');
            }
            return (name, release);
        }
        catch { return ("Linux", ""); }
    }

    private static string ReadKernelVersion()
    {
        if (OperatingSystem.IsLinux() && File.Exists("/proc/sys/kernel/osrelease"))
        {
            try { return File.ReadAllText("/proc/sys/kernel/osrelease").Trim(); }
            catch { }
        }
        return Environment.OSVersion.Version.ToString();
    }

    private static string DetectCpuInstructionHints()
    {
        var hints = new List<string>();
        if (Avx2.IsSupported) hints.Add("AVX2");
        else if (Avx.IsSupported) hints.Add("AVX");
        if (Sse42.IsSupported) hints.Add("SSE4.2");
        if (AdvSimd.IsSupported) hints.Add("NEON");
        return hints.Count > 0 ? string.Join(", ", hints) : RuntimeInformation.ProcessArchitecture.ToString();
    }

    private static bool CanAccessRenderNode(string path)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(path)) return false;
        try
        {
            using var fs = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Discovers trusted FFmpeg builds from approved sources listed on https://ffmpeg.org/download.html
/// (BtbN GitHub Releases with published checksums.sha256, Gyan.dev Windows releases, local private/custom builds,
/// and OS distribution packages). Supports paginated releases, static + shared packaging, unique BuildIds,
/// explicit provider error diagnostics, short-TTL discovery caching, and persistent validation merging.
/// </summary>
public sealed class FfmpegCandidateDiscoveryService
{
    private static readonly TimeSpan DiscoveryCacheTtl = TimeSpan.FromMinutes(15);
    private readonly HttpClient http;

    public FfmpegCandidateDiscoveryService(HttpMessageHandler? handler = null)
    {
        http = handler != null ? new HttpClient(handler) : new HttpClient(new HttpClientHandler { AllowAutoRedirect = true });
        http.Timeout = TimeSpan.FromSeconds(25);
        http.DefaultRequestHeaders.Add("User-Agent", AppConstants.UserAgent);
    }

    public async Task<IReadOnlyList<FfmpegCandidate>> DiscoverTrustedCandidatesAsync(
        MachineCompatibilityProfile profile,
        CancellationToken token = default,
        string? appDataDir = null)
    {
        var detailed = await DiscoverTrustedCandidatesDetailedAsync(profile, token, appDataDir, forceRefresh: false);
        return detailed.Candidates;
    }

    public async Task<FfmpegDiscoveryResult> DiscoverTrustedCandidatesDetailedAsync(
        MachineCompatibilityProfile profile,
        CancellationToken token = default,
        string? appDataDir = null,
        bool forceRefresh = false)
    {
        var localCandidates = new List<FfmpegCandidate>();
        var remoteCandidates = new List<FfmpegCandidate>();
        var diagnostics = new List<FfmpegProviderDiagnostic>();
        var arch = FfmpegCompatibilityService.NormalizeArch(profile.CpuArchitecture);
        var now = DateTimeOffset.UtcNow;

        // 0a. Verified System FFmpeg + FFprobe pair (always discovered; PrivateOnly policy excludes it transparently in RankCandidates)
        try
        {
            var installSvc = new FfmpegInstallationService(appDataDir);
            var sysPair = await installSvc.ResolveSystemPairAsync(token);
            if (sysPair is { IsValidPair: true })
            {
                var sysMajor = FfmpegCompatibilityService.ParseFfmpegMajorVersion(sysPair.ShortVersion);
                var hwApis = new List<string> { "cpu" };
                if (profile.HasIntelGpu || profile.HasAmdGpu || profile.HasVaapiDrivers) hwApis.Add("vaapi");
                if (profile.HasIntelGpu && (profile.HasIntelMediaSdkRuntime || profile.HasIntelOneVplRuntime)) hwApis.Add("qsv");
                if (profile.HasNvidiaGpu) hwApis.Add("nvenc");

                var sysEncs = sysPair.VerifiedWorkingEncoders ?? [];
                localCandidates.Add(new FfmpegCandidate(
                    BuildId: sysPair.BuildId,
                    Version: sysPair.ShortVersion,
                    Provider: $"System Package ({profile.LinuxDistroName} / OS)",
                    Channel: "System Package",
                    ReleaseDate: sysPair.VerifiedAt,
                    OperatingSystemName: profile.OperatingSystemName,
                    Architecture: arch,
                    DownloadUrl: "",
                    ExpectedSha256: sysPair.FfmpegSha256,
                    ChecksumSourceUrl: null,
                    BuildConfiguration: sysPair.BuildConfiguration,
                    AvailableEncoders: sysEncs,
                    AvailableDecoders: [],
                    AvailableFilters: [],
                    SupportedHardwareApis: hwApis,
                    KnownDriverRequirements: "Dynamically linked with host OS graphics & VA-API/QSV drivers",
                    MinimumNvidiaDriver: FfmpegCompatibilityService.KnownMinimumNvidiaDriverForFfmpeg(sysPair.ShortVersion),
                    SharedLibraryRequirements: "Managed by OS package manager",
                    SecurityStatus: sysMajor >= 6 ? FfmpegSecurityStatus.Supported : FfmpegSecurityStatus.Maintenance,
                    Confidence: FfmpegCompatibilityConfidence.Medium,
                    LicenseSummary: "Distribution package (GPL/LGPL)",
                    IsTrustedSource: true,
                    IsPackageManaged: true,
                    PackagingKind: "SystemPackage",
                    VerificationStatus: sysEncs.Count > 0 ? FfmpegVerificationStatus.EstimatedCompatible : FfmpegVerificationStatus.Unverified,
                    IsInstalledLocally: true,
                    LocalFfmpegPath: sysPair.FfmpegPath,
                    LocalFfprobePath: sysPair.FfprobePath));

                diagnostics.Add(new FfmpegProviderDiagnostic("System Package", true, FfmpegDiscoveryErrorKind.None, null,
                    $"Detected paired system FFmpeg {sysPair.ShortVersion} ({sysPair.FfmpegPath}).", 1, false, now));
            }
            else
            {
                diagnostics.Add(new FfmpegProviderDiagnostic("System Package", true, FfmpegDiscoveryErrorKind.NoMatchingAssets, null,
                    "No paired system FFmpeg + FFprobe found in trusted system directories.", 0, false, now));
            }
        }
        catch (Exception ex)
        {
            diagnostics.Add(new FfmpegProviderDiagnostic("System Package", false, FfmpegDiscoveryErrorKind.InvalidResponse, null,
                $"System FFmpeg inspection warning: {ex.Message}", 0, false, now));
        }

        // 0b. Existing Private Managed & Custom Imported FFmpeg installations (each with unique BuildId)
        try
        {
            var manifest = FfmpegInstallationManifest.Load(appDataDir);
            int localManagedCount = 0;
            foreach (var inst in manifest.ManagedInstallations.Where(m => File.Exists(m.FfmpegPath) && File.Exists(m.FfprobePath)))
            {
                localManagedCount++;
                bool isCustom = inst.IsCustom || inst.BuildId.StartsWith("private-import-", StringComparison.OrdinalIgnoreCase);
                var maj = FfmpegCompatibilityService.ParseFfmpegMajorVersion(inst.ShortVersion);
                localCandidates.Add(new FfmpegCandidate(
                    BuildId: inst.BuildId,
                    Version: inst.ShortVersion,
                    Provider: isCustom ? "Custom Private Import" : $"Private Managed ({inst.InstallSource})",
                    Channel: isCustom ? "Custom" : (string.IsNullOrWhiteSpace(inst.Channel) ? "Private Installed" : inst.Channel),
                    ReleaseDate: inst.VerifiedAt,
                    OperatingSystemName: profile.OperatingSystemName,
                    Architecture: arch,
                    DownloadUrl: "",
                    ExpectedSha256: inst.FfmpegSha256,
                    ChecksumSourceUrl: null,
                    BuildConfiguration: inst.BuildConfiguration,
                    AvailableEncoders: inst.VerifiedWorkingEncoders ?? [],
                    AvailableDecoders: [],
                    AvailableFilters: [],
                    SupportedHardwareApis: ["cpu", "vaapi", "qsv", "nvenc", "amf"],
                    KnownDriverRequirements: isCustom ? "User-imported custom FFmpeg build" : "Already installed in private managed store",
                    MinimumNvidiaDriver: FfmpegCompatibilityService.KnownMinimumNvidiaDriverForFfmpeg(inst.ShortVersion),
                    SharedLibraryRequirements: "Local private installation",
                    SecurityStatus: maj >= 6 || maj == 0 ? FfmpegSecurityStatus.Supported : FfmpegSecurityStatus.Maintenance,
                    Confidence: FfmpegCompatibilityConfidence.Medium,
                    LicenseSummary: isCustom ? "User-supplied build" : "Private managed build",
                    IsTrustedSource: true,
                    IsPackageManaged: false,
                    PackagingKind: isCustom ? "CustomLocal" : "PrivateInstalled",
                    VerificationStatus: (inst.VerifiedWorkingEncoders?.Count ?? 0) > 0 ? FfmpegVerificationStatus.EstimatedCompatible : FfmpegVerificationStatus.Unverified,
                    IsInstalledLocally: true,
                    LocalFfmpegPath: inst.FfmpegPath,
                    LocalFfprobePath: inst.FfprobePath));
            }
            if (localManagedCount > 0)
                diagnostics.Add(new FfmpegProviderDiagnostic("Local Private Store", true, FfmpegDiscoveryErrorKind.None, null,
                    $"Found {localManagedCount} private/custom FFmpeg installation(s).", localManagedCount, false, now));
        }
        catch (Exception ex)
        {
            diagnostics.Add(new FfmpegProviderDiagnostic("Local Private Store", false, FfmpegDiscoveryErrorKind.InvalidResponse, null,
                $"Private manifest inspection warning: {ex.Message}", 0, false, now));
        }

        // 1. Remote discovery (with short-TTL cache and offline/rate-limit fallback!)
        var discCache = new FfmpegDiscoveryCache(appDataDir);
        bool usedCache = false;
        var freshCache = !forceRefresh ? discCache.TryLoad(profile.OperatingSystemName, arch, DiscoveryCacheTtl) : null;
        if (freshCache is { RemoteCandidates.Count: > 0 })
        {
            remoteCandidates.AddRange(freshCache.RemoteCandidates);
            usedCache = true;
            diagnostics.Add(new FfmpegProviderDiagnostic("Remote Cache", true, FfmpegDiscoveryErrorKind.None, null,
                $"Loaded {freshCache.RemoteCandidates.Count} cached remote candidate(s) from {freshCache.SavedAt.ToLocalTime():HH:mm:ss}.",
                freshCache.RemoteCandidates.Count, true, now));
        }
        else
        {
            // BtbN GitHub Releases (paginated releases + latest fallback)
            var (btbnList, btbnDiag) = await FetchBtbnCandidatesAsync(profile.OperatingSystemName, arch, token);
            diagnostics.Add(btbnDiag);
            remoteCandidates.AddRange(btbnList);

            // Gyan.dev Windows x64 releases (essentials + full)
            if (profile.OperatingSystemName.Equals("Windows", StringComparison.OrdinalIgnoreCase) && arch == "x64")
            {
                var (gyanList, gyanDiag) = await FetchGyanReleaseCandidatesAsync(token);
                diagnostics.Add(gyanDiag);
                remoteCandidates.AddRange(gyanList);
            }

            if (remoteCandidates.Count > 0)
            {
                discCache.Save(profile.OperatingSystemName, arch, remoteCandidates, diagnostics);
            }
            else
            {
                // Offline / rate-limit graceful fallback to last known cached remote metadata (any age)
                var staleCache = discCache.TryLoad(profile.OperatingSystemName, arch, maxAge: null);
                if (staleCache is { RemoteCandidates.Count: > 0 })
                {
                    remoteCandidates.AddRange(staleCache.RemoteCandidates);
                    usedCache = true;
                    diagnostics.Add(new FfmpegProviderDiagnostic("Offline Cache Fallback", true, FfmpegDiscoveryErrorKind.OfflineFallback, null,
                        $"Remote providers unavailable — using {staleCache.RemoteCandidates.Count} cached candidate(s) from {staleCache.SavedAt.ToLocalTime():yyyy-MM-dd HH:mm}.",
                        staleCache.RemoteCandidates.Count, true, now));
                }
            }
        }

        // Deduplicate strictly by unique BuildId (local entries win over remote if identical)
        var deduped = new Dictionary<string, FfmpegCandidate>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in localCandidates.Concat(remoteCandidates))
        {
            if (!deduped.ContainsKey(c.BuildId))
                deduped[c.BuildId] = c;
        }

        // Merge persisted validation results from FfmpegCandidateValidationCache!
        var valCache = new FfmpegCandidateValidationCache(appDataDir);
        var merged = valCache.MergeIntoCandidates(deduped.Values, profile);

        var failedProvs = diagnostics.Where(d => !d.Success).Select(d => $"{d.Provider}: {d.ErrorKind}").ToList();
        var summary = failedProvs.Count > 0
            ? $"Discovered {merged.Count} candidate(s){(usedCache ? " (with cache fallback)" : "")}. Provider notices: {string.Join("; ", failedProvs)}."
            : $"Discovered {merged.Count} trusted candidate(s){(usedCache ? " (cached)" : "")}.";

        return new FfmpegDiscoveryResult(merged, diagnostics, usedCache, summary);
    }

    private async Task<(List<FfmpegCandidate> Candidates, FfmpegProviderDiagnostic Diagnostic)> FetchBtbnCandidatesAsync(
        string osName, string arch, CancellationToken token)
    {
        var result = new List<FfmpegCandidate>();
        var now = DateTimeOffset.UtcNow;
        const string providerName = "BtbN GitHub Builds (listed on ffmpeg.org)";

        try
        {
            // Query paginated releases first so we discover maintained branches, older stable builds, and shared/static variants!
            using var resp = await http.GetAsync("https://api.github.com/repos/BtbN/FFmpeg-Builds/releases?per_page=8", token);
            int statusCode = (int)resp.StatusCode;

            if (statusCode == 429 || (statusCode == 403 && IsRateLimitResponse(resp)))
            {
                return (result, new FfmpegProviderDiagnostic(providerName, false, FfmpegDiscoveryErrorKind.RateLimited, statusCode,
                    "GitHub API rate limit reached while querying BtbN releases. Cached/local builds remain available.", 0, false, now));
            }

            string json;
            if (!resp.IsSuccessStatusCode)
            {
                // Fallback to /releases/latest in case paginated query was mocked or unavailable
                using var latestResp = await http.GetAsync("https://api.github.com/repos/BtbN/FFmpeg-Builds/releases/latest", token);
                statusCode = (int)latestResp.StatusCode;
                if (statusCode == 429 || (statusCode == 403 && IsRateLimitResponse(latestResp)))
                {
                    return (result, new FfmpegProviderDiagnostic(providerName, false, FfmpegDiscoveryErrorKind.RateLimited, statusCode,
                        "GitHub API rate limit reached on BtbN releases.", 0, false, now));
                }
                if (!latestResp.IsSuccessStatusCode)
                {
                    return (result, new FfmpegProviderDiagnostic(providerName, false, FfmpegDiscoveryErrorKind.NetworkError, statusCode,
                        $"GitHub returned HTTP {statusCode} for BtbN FFmpeg-Builds.", 0, false, now));
                }
                json = await latestResp.Content.ReadAsStringAsync(token);
            }
            else
            {
                json = await resp.Content.ReadAsStringAsync(token);
            }

            using var doc = JsonDocument.Parse(json);
            var releaseElements = new List<JsonElement>();
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in doc.RootElement.EnumerateArray())
                    releaseElements.Add(el);
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                releaseElements.Add(doc.RootElement);
            }
            else
            {
                return (result, new FfmpegProviderDiagnostic(providerName, false, FfmpegDiscoveryErrorKind.InvalidResponse, statusCode,
                    "Unexpected JSON structure returned by BtbN GitHub API.", 0, false, now));
            }

            var osToken = osName.Equals("Windows", StringComparison.OrdinalIgnoreCase)
                ? (arch == "arm64" ? "winarm64" : "win64")
                : (arch == "arm64" ? "linuxarm64" : "linux64");

            // Track distinct (branchKey, packagingKind) so we get latest + distinct older branches without spamming 8 identical autobuilds
            var seenBranchVariant = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenBuildIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var rel in releaseElements)
            {
                if (!rel.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                    continue;

                var tag = rel.TryGetProperty("tag_name", out var tagProp) ? (tagProp.GetString() ?? "latest") : "latest";
                DateTimeOffset? publishedAt = rel.TryGetProperty("published_at", out var pubProp) &&
                                              DateTimeOffset.TryParse(pubProp.GetString(), out var parsedDate)
                    ? parsedDate
                    : null;

                // Parse checksums.sha256 only for releases we actually emit assets from (fetch lazily per release)
                Dictionary<string, string>? checksums = null;
                string? checksumUrl = null;
                foreach (var a in assets.EnumerateArray())
                {
                    var n = a.TryGetProperty("name", out var np) ? (np.GetString() ?? "") : "";
                    if (n.Equals("checksums.sha256", StringComparison.OrdinalIgnoreCase))
                    {
                        checksumUrl = a.TryGetProperty("browser_download_url", out var up) ? up.GetString() : null;
                        break;
                    }
                }

                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.TryGetProperty("name", out var np) ? (np.GetString() ?? "") : "";
                    var url = a.TryGetProperty("browser_download_url", out var up) ? (up.GetString() ?? "") : "";
                    long? assetSize = a.TryGetProperty("size", out var sp) && sp.TryGetInt64(out var sz) ? sz : null;

                    if (!name.Contains(osToken, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!name.Contains("-gpl", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!FfmpegCompatibilityService.IsApprovedDownloadUrl(url)) continue;

                    bool isShared = name.Contains("-shared", StringComparison.OrdinalIgnoreCase);
                    var packaging = isShared ? "Shared" : "Static";
                    var license = name.Contains("-lgpl", StringComparison.OrdinalIgnoreCase) ? "lgpl" : "gpl";

                    var exactVerMatch = Regex.Match(name, @"ffmpeg-n(\d+\.\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
                    var isMaster = name.Contains("master", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(name, @"ffmpeg-N-\d+", RegexOptions.IgnoreCase);
                    var version = exactVerMatch.Success
                        ? exactVerMatch.Groups[1].Value
                        : (isMaster ? "master-git" : "latest");
                    var semver = FfmpegCompatibilityService.ParseSemanticVersion(version);
                    var branchKey = exactVerMatch.Success ? $"{semver.Major}.{semver.Minor}" : (isMaster ? "master" : version);

                    // Keep one representative per (branch, packaging) — preferring the newest release (first seen)
                    var variantDedupeKey = $"{branchKey}|{packaging}|{license}";
                    if (!seenBranchVariant.Add(variantDedupeKey))
                        continue;

                    // Fetch checksums lazily for this release
                    if (checksums == null)
                    {
                        checksums = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        if (!string.IsNullOrWhiteSpace(checksumUrl) && FfmpegCompatibilityService.IsApprovedDownloadUrl(checksumUrl))
                        {
                            try
                            {
                                var csText = await http.GetStringAsync(checksumUrl, token);
                                foreach (var line in csText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                                {
                                    var parts = Regex.Split(line.Trim(), @"\s+");
                                    if (parts.Length >= 2 && parts[0].Length == 64)
                                        checksums[parts[1].TrimStart('*')] = parts[0].ToLowerInvariant();
                                }
                            }
                            catch { }
                        }
                    }

                    checksums.TryGetValue(name, out var expectedSha);
                    if (string.IsNullOrWhiteSpace(expectedSha) && a.TryGetProperty("digest", out var digProp))
                    {
                        var dig = digProp.GetString();
                        if (!string.IsNullOrWhiteSpace(dig) && dig.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                            expectedSha = dig["sha256:".Length..].ToLowerInvariant();
                    }

                    var tagSlug = Regex.Replace(tag, @"[^a-zA-Z0-9._-]+", "-").Trim('-').ToLowerInvariant();
                    var buildId = $"btbn-{tagSlug}-n{version}-{osToken}-{license}-{packaging.ToLowerInvariant()}";
                    if (!seenBuildIds.Add(buildId)) continue;

                    var channel = exactVerMatch.Success
                        ? $"Stable {branchKey}"
                        : (isMaster ? "Git Master" : "Release");

                    var minNv = FfmpegCompatibilityService.KnownMinimumNvidiaDriverForFfmpeg(version);
                    string[] hwApis = osName.Equals("Windows", StringComparison.OrdinalIgnoreCase)
                        ? (arch == "x64" ? ["nvenc", "qsv", "amf", "cpu"] : ["cpu"])
                        : ["nvenc", "vaapi", "qsv", "cpu"];

                    var secStatus = isMaster
                        ? FfmpegSecurityStatus.Supported
                        : semver.Major >= 7
                            ? FfmpegSecurityStatus.Supported
                            : semver.Major == 6
                                ? FfmpegSecurityStatus.Maintenance
                                : semver.Major == 5
                                    ? FfmpegSecurityStatus.LegacySecurityWarning
                                    : FfmpegSecurityStatus.EndOfLife;

                    result.Add(new FfmpegCandidate(
                        BuildId: buildId,
                        Version: version,
                        Provider: providerName,
                        Channel: channel,
                        ReleaseDate: publishedAt,
                        OperatingSystemName: osName,
                        Architecture: arch,
                        DownloadUrl: url,
                        ExpectedSha256: expectedSha,
                        ChecksumSourceUrl: checksumUrl,
                        BuildConfiguration: null,
                        AvailableEncoders: [],
                        AvailableDecoders: [],
                        AvailableFilters: [],
                        SupportedHardwareApis: hwApis,
                        KnownDriverRequirements: minNv != null ? $"NVENC may require NVIDIA driver {minNv}+" : "Verify via staged runtime test",
                        MinimumNvidiaDriver: minNv,
                        SharedLibraryRequirements: osName.Equals("Linux", StringComparison.OrdinalIgnoreCase)
                            ? (isShared ? "Linux shared FFmpeg libs (verify host glibc/VA-API)" : "glibc 2.28+ static build (verify VA-API on host)")
                            : (isShared ? "Windows 10/11 shared DLL build" : "Windows 10/11 self-contained static build"),
                        SecurityStatus: secStatus,
                        Confidence: FfmpegCompatibilityConfidence.Medium,
                        LicenseSummary: "GPLv3 (third-party BtbN build listed on ffmpeg.org)",
                        IsTrustedSource: true,
                        IsPackageManaged: false,
                        DownloadSizeBytes: assetSize,
                        PackagingKind: packaging,
                        VerificationStatus: FfmpegVerificationStatus.Unverified));
                }
            }

            if (result.Count == 0)
            {
                return (result, new FfmpegProviderDiagnostic(providerName, true, FfmpegDiscoveryErrorKind.NoMatchingAssets, statusCode,
                    $"No BtbN FFmpeg assets matched {osName}/{arch}.", 0, false, now));
            }

            return (result, new FfmpegProviderDiagnostic(providerName, true, FfmpegDiscoveryErrorKind.None, statusCode,
                $"Discovered {result.Count} BtbN candidate(s) across {releaseElements.Count} release(s).", result.Count, false, now));
        }
        catch (JsonException jex)
        {
            return (result, new FfmpegProviderDiagnostic(providerName, false, FfmpegDiscoveryErrorKind.InvalidResponse, null,
                $"Invalid JSON response from BtbN GitHub API: {jex.Message}", 0, false, now));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return (result, new FfmpegProviderDiagnostic(providerName, false, FfmpegDiscoveryErrorKind.NetworkError, null,
                $"Network error querying BtbN GitHub API: {ex.Message}", 0, false, now));
        }
    }

    private async Task<(List<FfmpegCandidate> Candidates, FfmpegProviderDiagnostic Diagnostic)> FetchGyanReleaseCandidatesAsync(CancellationToken token)
    {
        var list = new List<FfmpegCandidate>();
        var now = DateTimeOffset.UtcNow;
        const string providerName = "Gyan.dev Windows Builds (listed on ffmpeg.org)";
        try
        {
            using var verResp = await http.GetAsync("https://www.gyan.dev/ffmpeg/builds/release-version", token);
            int statusCode = (int)verResp.StatusCode;
            if (statusCode == 429)
            {
                return (list, new FfmpegProviderDiagnostic(providerName, false, FfmpegDiscoveryErrorKind.RateLimited, statusCode,
                    "Gyan.dev rate limited request.", 0, false, now));
            }
            if (!verResp.IsSuccessStatusCode)
            {
                return (list, new FfmpegProviderDiagnostic(providerName, false, FfmpegDiscoveryErrorKind.NetworkError, statusCode,
                    $"Gyan.dev returned HTTP {statusCode}.", 0, false, now));
            }

            var ver = (await verResp.Content.ReadAsStringAsync(token)).Trim();
            if (string.IsNullOrWhiteSpace(ver) || ver.Length > 32 || !Regex.IsMatch(ver, @"^\d+\.\d+"))
            {
                return (list, new FfmpegProviderDiagnostic(providerName, false, FfmpegDiscoveryErrorKind.InvalidResponse, statusCode,
                    $"Unexpected release-version payload from Gyan.dev: '{ver}'.", 0, false, now));
            }

            var variants = new[]
            {
                ("essentials", "Stable Release (Essentials)", "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip", "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip.sha256", "Static"),
                ("full", "Stable Release (Full)", "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-full.zip", "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-full.zip.sha256", "Static")
            };

            var minNv = FfmpegCompatibilityService.KnownMinimumNvidiaDriverForFfmpeg(ver);
            foreach (var (slug, chan, dlUrl, shaUrl, packaging) in variants)
            {
                string? sha = null;
                try
                {
                    var raw = (await http.GetStringAsync(shaUrl, token)).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                    if (raw is { Length: 64 }) sha = raw.ToLowerInvariant();
                }
                catch { }

                list.Add(new FfmpegCandidate(
                    BuildId: $"gyan-release-{ver}-win64-gpl-{slug}-{packaging.ToLowerInvariant()}",
                    Version: ver,
                    Provider: providerName,
                    Channel: chan,
                    ReleaseDate: null,
                    OperatingSystemName: "Windows",
                    Architecture: "x64",
                    DownloadUrl: dlUrl,
                    ExpectedSha256: sha,
                    ChecksumSourceUrl: shaUrl,
                    BuildConfiguration: null,
                    AvailableEncoders: [],
                    AvailableDecoders: [],
                    AvailableFilters: [],
                    SupportedHardwareApis: ["nvenc", "qsv", "amf", "cpu"],
                    KnownDriverRequirements: minNv != null ? $"NVENC may require NVIDIA driver {minNv}+" : "Verify via staged runtime test",
                    MinimumNvidiaDriver: minNv,
                    SharedLibraryRequirements: "Windows 10/11 x64 self-contained static build",
                    SecurityStatus: FfmpegSecurityStatus.Supported,
                    Confidence: FfmpegCompatibilityConfidence.Medium,
                    LicenseSummary: "GPLv3 (third-party Gyan.dev build listed on ffmpeg.org)",
                    IsTrustedSource: true,
                    IsPackageManaged: false,
                    PackagingKind: packaging,
                    VerificationStatus: FfmpegVerificationStatus.Unverified));
            }

            return (list, new FfmpegProviderDiagnostic(providerName, true, FfmpegDiscoveryErrorKind.None, statusCode,
                $"Discovered {list.Count} Gyan.dev Windows release candidate(s) (v{ver}).", list.Count, false, now));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return (list, new FfmpegProviderDiagnostic(providerName, false, FfmpegDiscoveryErrorKind.NetworkError, null,
                $"Network error querying Gyan.dev: {ex.Message}", 0, false, now));
        }
    }

    private static bool IsRateLimitResponse(HttpResponseMessage resp)
    {
        if (resp.Headers.TryGetValues("X-RateLimit-Remaining", out var vals) &&
            vals.Any(v => v.Trim() == "0"))
            return true;
        return resp.Headers.Contains("Retry-After");
    }
}
