using System.Text.Json;
using System.Text.Json.Serialization;
using Isuru.VC.Core.Capabilities;

namespace Isuru.VC.Core.Ffmpeg;

public enum FfmpegUpdateMode
{
    SmartCompatible,
    LatestStable,
    MaximumHardwareSupport,
    CustomPrivateImport,
    LegacyCompatibility
}

public enum FfmpegOperationStage
{
    Idle,
    DiscoveringCandidates,
    Downloading,
    VerifyingIntegrity,
    TestingExecutable,
    TestingCpuEncoders,
    TestingGpuEncoders,
    TestingAppFunctionality,
    Activating,
    RollingBack,
    Completed,
    Failed
}

public enum FfmpegSecurityStatus
{
    Supported,
    Maintenance,
    LegacySecurityWarning,
    EndOfLife,
    Unknown
}

public enum FfmpegCompatibilityConfidence
{
    High,
    Medium,
    Low,
    Incompatible,
    Unknown
}

public enum FfmpegEligibilityStatus
{
    Eligible,
    UntrustedSource,
    IncompatibleTarget,
    ExcludedByPolicy,
    EndOfLifeBlocked,
    FailedValidation,
    Rejected
}

public enum FfmpegVerificationStatus
{
    Unverified,
    EstimatedCompatible,
    VerifiedCompatible,
    VerifiedHardwareCompatible,
    FailedRuntimeValidation,
    Rejected
}

public enum FfmpegDiscoveryErrorKind
{
    None,
    NetworkError,
    RateLimited,
    InvalidResponse,
    NoMatchingAssets,
    OfflineFallback
}

public sealed record FfmpegEligibilityResult(
    bool IsEligible,
    FfmpegEligibilityStatus Status,
    string? Reason);

public sealed record FfmpegProviderDiagnostic(
    string Provider,
    bool Success,
    FfmpegDiscoveryErrorKind ErrorKind,
    int? StatusCode,
    string Message,
    int CandidatesFound,
    bool FromCache,
    DateTimeOffset QueriedAt);

public sealed record FfmpegDiscoveryResult(
    IReadOnlyList<FfmpegCandidate> Candidates,
    IReadOnlyList<FfmpegProviderDiagnostic> ProviderDiagnostics,
    bool UsedCache,
    string SummaryMessage);

public sealed record DeviceEncoderCapabilityKey(
    string DeviceKey,
    string Vendor,
    string DeviceName,
    string EncoderId,
    int BitDepth,
    EncodingProfileMode ProfileMode = EncodingProfileMode.LegacyCompatible,
    bool OutputBitDepthVerified = false)
{
    public string TupleKey => $"{DeviceKey}|{EncoderId}|{BitDepth}b";

    public string DisplayLabel
    {
        get
        {
            var devShort = DeviceKey.StartsWith("/dev/dri/", StringComparison.Ordinal)
                ? Path.GetFileName(DeviceKey)
                : DeviceKey;
            return $"{Vendor} {devShort}: {EncoderId} ({BitDepth}-bit)";
        }
    }
}

/// <summary>
/// Strongly typed, paired FFmpeg + FFprobe installation pinned for the duration of media jobs.
/// </summary>
public sealed record FfmpegInstallation(
    string BuildId,
    string FfmpegPath,
    string FfprobePath,
    string FfmpegVersion,
    string FfprobeVersion,
    string BuildConfiguration,
    string InstallSource,
    string Channel,
    string OperatingSystemName,
    string Architecture,
    string FfmpegSha256,
    string FfprobeSha256,
    bool IsPackageManaged,
    bool IsApplicationManaged,
    bool IsCustom,
    bool IsValidPair,
    string? ValidationError,
    DateTimeOffset VerifiedAt,
    IReadOnlyList<string>? VerifiedWorkingEncoders = null)
{
    [JsonIgnore]
    public string DirectoryPath => Path.GetDirectoryName(FfmpegPath) ?? "";

    [JsonIgnore]
    public string ShortVersion
    {
        get
        {
            var m = System.Text.RegularExpressions.Regex.Match(FfmpegVersion ?? "", @"ffmpeg version\s+(\S+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : (string.IsNullOrWhiteSpace(FfmpegVersion) ? "unknown" : FfmpegVersion);
        }
    }

    [JsonIgnore]
    public string IdentityFingerprint => $"{FfmpegPath}|{FfmpegSha256}|{FfprobePath}|{FfprobeSha256}|{BuildConfiguration}";
}

public sealed record MachineCompatibilityProfile(
    string OperatingSystemName,
    string OperatingSystemVersion,
    string LinuxDistroName,
    string LinuxDistroRelease,
    string KernelVersion,
    string CpuArchitecture,
    string CpuInstructionHints,
    IReadOnlyList<GpuDeviceInfo> Gpus,
    string? NvidiaDriverVersion,
    Version? NvidiaDriverParsed,
    bool HasNvidiaCudaRuntime,
    bool HasAmdAmfRuntime,
    bool HasIntelMediaSdkRuntime,
    bool HasIntelOneVplRuntime,
    bool HasVaapiDrivers,
    IReadOnlyList<string> RenderNodes,
    IReadOnlyDictionary<string, bool> RenderNodePermissions,
    IReadOnlyList<string> DetectedSharedLibraries,
    FfmpegInstallation? ExistingInstallation,
    IReadOnlyList<string> ExistingWorkingEncoders,
    string Fingerprint)
{
    public bool HasNvidiaGpu => Gpus.Any(g => g.Vendor.Equals("NVIDIA", StringComparison.OrdinalIgnoreCase));
    public bool HasAmdGpu => Gpus.Any(g => g.Vendor.Equals("AMD", StringComparison.OrdinalIgnoreCase));
    public bool HasIntelGpu => Gpus.Any(g => g.Vendor.Equals("Intel", StringComparison.OrdinalIgnoreCase));
}

public sealed record FfmpegCandidate(
    string BuildId,
    string Version,
    string Provider,
    string Channel,
    DateTimeOffset? ReleaseDate,
    string OperatingSystemName,
    string Architecture,
    string DownloadUrl,
    string? ExpectedSha256,
    string? ChecksumSourceUrl,
    string? BuildConfiguration,
    IReadOnlyList<string> AvailableEncoders,
    IReadOnlyList<string> AvailableDecoders,
    IReadOnlyList<string> AvailableFilters,
    IReadOnlyList<string> SupportedHardwareApis,
    string? KnownDriverRequirements,
    Version? MinimumNvidiaDriver,
    string? SharedLibraryRequirements,
    FfmpegSecurityStatus SecurityStatus,
    FfmpegCompatibilityConfidence Confidence,
    string LicenseSummary,
    bool IsTrustedSource,
    bool IsPackageManaged = false,
    double RankScore = 0,
    string? RecommendationNote = null,
    FfmpegValidationReport? ValidationResult = null,
    long? DownloadSizeBytes = null,
    string PackagingKind = "Static",
    FfmpegEligibilityStatus EligibilityStatus = FfmpegEligibilityStatus.Eligible,
    string? EligibilityReason = null,
    FfmpegVerificationStatus VerificationStatus = FfmpegVerificationStatus.Unverified,
    bool IsInstalledLocally = false,
    string? LocalFfmpegPath = null,
    string? LocalFfprobePath = null,
    string? ModePolicyReason = null)
{
    [JsonIgnore]
    public bool IsEligible => EligibilityStatus == FfmpegEligibilityStatus.Eligible;

    [JsonIgnore]
    public string IntegrityLabel => !string.IsNullOrWhiteSpace(ExpectedSha256)
        ? "Published SHA-256"
        : !string.IsNullOrWhiteSpace(ChecksumSourceUrl)
            ? "Upstream checksum file"
            : IsInstalledLocally
                ? "Local binary SHA-256"
                : "Checksum unavailable upstream";

    [JsonIgnore]
    public string DownloadSizeDisplay => IsInstalledLocally
        ? "Installed locally"
        : IsPackageManaged
            ? "OS package"
            : DownloadSizeBytes is > 0
                ? $"{DownloadSizeBytes.Value / (1024d * 1024d):F1} MB"
                : "Size unknown";

    [JsonIgnore]
    public string VerificationStatusLabel => VerificationStatus switch
    {
        FfmpegVerificationStatus.VerifiedHardwareCompatible => "Verified Hardware Compatible",
        FfmpegVerificationStatus.VerifiedCompatible => "Verified Compatible",
        FfmpegVerificationStatus.EstimatedCompatible => "Estimated Compatible",
        FfmpegVerificationStatus.FailedRuntimeValidation => "Failed Runtime Validation",
        FfmpegVerificationStatus.Rejected => "Rejected",
        _ => "Unverified"
    };

    [JsonIgnore]
    public string EligibilityDisplay => IsEligible
        ? "Eligible"
        : $"Ineligible ({EligibilityStatus})";

    [JsonIgnore]
    public string CandidateHeaderDisplay => $"{Provider} • {Version} ({Channel}, {PackagingKind})";

    [JsonIgnore]
    public string CandidateMetaDisplay =>
        $"{VerificationStatusLabel} • {EligibilityDisplay} • {DownloadSizeDisplay} • {IntegrityLabel}";
}

public sealed record FfmpegValidationReport(
    bool Passed,
    FfmpegInstallation? Installation,
    bool FfmpegVersionOk,
    bool FfprobeVersionOk,
    bool PairConsistent,
    bool RequiredMuxersOk,
    bool RequiredAudioEncodersOk,
    bool RequiredFiltersAndLibassOk,
    bool SoftwareH264Ok,
    bool SoftwareH265Ok,
    bool Mp3ExtractionOk,
    bool SubtitleBurnInOk,
    bool MkvSubtitleMuxOk,
    bool Mp4SubtitleMuxOk,
    bool ProgressParsingOk,
    bool FfprobeInspectionOk,
    IReadOnlyList<string> VerifiedCpuEncoders,
    IReadOnlyList<string> VerifiedGpuEncoders,
    IReadOnlyList<string> FailedChecks,
    IReadOnlyList<string> Warnings,
    DateTimeOffset TestedAt,
    IReadOnlyList<DeviceEncoderCapabilityKey>? VerifiedDeviceCapabilities = null,
    int VerifiedLegacyOriginalPresets = 0,
    int TotalLegacyOriginalPresets = 0,
    bool OutputBitDepthVerified = false,
    string? BitDepthVerificationSummary = null);

public sealed record FfmpegCompatibilityComparison(
    bool CandidatePreservesExistingCapabilities,
    bool CandidateImprovesHardwareSupport,
    IReadOnlyList<string> PreservedEncoders,
    IReadOnlyList<string> NewlyEnabledEncoders,
    IReadOnlyList<string> LostEncoders,
    IReadOnlyList<string> Warnings,
    string Summary,
    IReadOnlyList<DeviceEncoderCapabilityKey>? PreservedDeviceCapabilities = null,
    IReadOnlyList<DeviceEncoderCapabilityKey>? GainedDeviceCapabilities = null,
    IReadOnlyList<DeviceEncoderCapabilityKey>? LostDeviceCapabilities = null,
    bool HasDeviceTradeoff = false);

public sealed class FfmpegInstallationManifest
{
    public string? ActiveBuildId { get; set; }
    public string? PreviousBuildId { get; set; }
    public FfmpegUpdateMode UpdateMode { get; set; } = FfmpegUpdateMode.SmartCompatible;
    public string? CustomFfmpegDirectory { get; set; }
    public bool PreferSystemFfmpeg { get; set; }
    public DateTimeOffset? LastCheckedAt { get; set; }
    public List<FfmpegInstallation> ManagedInstallations { get; set; } = [];
    public List<FfmpegHistoryEntry> History { get; set; } = [];

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string ManagedRootDirectory(string? appDataDir = null)
        => Path.Combine(appDataDir ?? AppConstants.DefaultAppDataDirectory(), "tools", "ffmpeg");

    public static string ActiveManifestPath(string? appDataDir = null)
        => Path.Combine(ManagedRootDirectory(appDataDir), "active-installation.json");

    public static string HistoryPath(string? appDataDir = null)
        => Path.Combine(ManagedRootDirectory(appDataDir), "installation-history.json");

    public static string InstallationsDirectory(string? appDataDir = null)
        => Path.Combine(ManagedRootDirectory(appDataDir), "installations");

    public static string StagingDirectory(string? appDataDir = null)
        => Path.Combine(ManagedRootDirectory(appDataDir), "staging");

    public static FfmpegInstallationManifest Load(string? appDataDir = null)
    {
        var activePath = ActiveManifestPath(appDataDir);
        var histPath = HistoryPath(appDataDir);
        FfmpegInstallationManifest manifest;
        try
        {
            manifest = File.Exists(activePath)
                ? JsonSerializer.Deserialize<FfmpegInstallationManifest>(File.ReadAllText(activePath), JsonOptions) ?? new()
                : new();
        }
        catch
        {
            manifest = new();
        }

        try
        {
            if (File.Exists(histPath))
            {
                var hist = JsonSerializer.Deserialize<List<FfmpegHistoryEntry>>(File.ReadAllText(histPath), JsonOptions);
                if (hist is { Count: > 0 }) manifest.History = hist;
            }
        }
        catch { }

        return manifest;
    }

    public void Save(string? appDataDir = null)
    {
        var root = ManagedRootDirectory(appDataDir);
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(InstallationsDirectory(appDataDir));
        Directory.CreateDirectory(StagingDirectory(appDataDir));

        var activePath = ActiveManifestPath(appDataDir);
        var activeTmp = $"{activePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(activeTmp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(activeTmp, activePath, overwrite: true);

        var histPath = HistoryPath(appDataDir);
        var histTmp = $"{histPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(histTmp, JsonSerializer.Serialize(History.TakeLast(50).ToList(), JsonOptions));
        File.Move(histTmp, histPath, overwrite: true);
    }
}

public sealed record FfmpegHistoryEntry(
    DateTimeOffset Timestamp,
    string Action,
    string BuildId,
    string Version,
    string Source,
    bool Success,
    string Summary);

public sealed record CachedCandidateValidationEntry(
    string CacheKey,
    string BuildId,
    string CandidateFingerprint,
    string MachineProfileFingerprint,
    int SchemaVersion,
    FfmpegValidationReport Report,
    DateTimeOffset SavedAt);

/// <summary>
/// Persists staged and local candidate validation results across sessions, mode switches,
/// and refreshes, keyed by candidate build ID + content fingerprint + machine profile + schema version.
/// </summary>
public sealed class FfmpegCandidateValidationCache
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string cachePath;
    private readonly object gate = new();

    public FfmpegCandidateValidationCache(string? appDataDir = null)
    {
        cachePath = Path.Combine(FfmpegInstallationManifest.ManagedRootDirectory(appDataDir), "candidate-validation-cache.json");
    }

    public string CachePath => cachePath;

    public static string BuildCacheKey(FfmpegCandidate candidate, MachineCompatibilityProfile profile)
    {
        var candFp = !string.IsNullOrWhiteSpace(candidate.ExpectedSha256)
            ? candidate.ExpectedSha256.Trim().ToLowerInvariant()
            : !string.IsNullOrWhiteSpace(candidate.DownloadUrl)
                ? candidate.DownloadUrl.Trim()
                : candidate.LocalFfmpegPath ?? candidate.BuildId;
        return $"{candidate.BuildId}|{candFp}|{profile.Fingerprint}|s{AppConstants.EncoderPresetSchemaVersion}";
    }

    public Dictionary<string, CachedCandidateValidationEntry> LoadAll()
    {
        lock (gate)
        {
            try
            {
                if (!File.Exists(cachePath))
                    return new Dictionary<string, CachedCandidateValidationEntry>(StringComparer.Ordinal);
                var list = JsonSerializer.Deserialize<List<CachedCandidateValidationEntry>>(File.ReadAllText(cachePath), JsonOptions);
                if (list == null) return new Dictionary<string, CachedCandidateValidationEntry>(StringComparer.Ordinal);
                var dict = new Dictionary<string, CachedCandidateValidationEntry>(StringComparer.Ordinal);
                foreach (var e in list)
                {
                    if (!string.IsNullOrWhiteSpace(e.CacheKey))
                        dict[e.CacheKey] = e;
                }
                return dict;
            }
            catch
            {
                return new Dictionary<string, CachedCandidateValidationEntry>(StringComparer.Ordinal);
            }
        }
    }

    public FfmpegValidationReport? TryGet(FfmpegCandidate candidate, MachineCompatibilityProfile profile)
    {
        var key = BuildCacheKey(candidate, profile);
        var all = LoadAll();
        if (all.TryGetValue(key, out var entry) && entry.SchemaVersion == AppConstants.EncoderPresetSchemaVersion)
            return entry.Report;
        return null;
    }

    public void Save(FfmpegCandidate candidate, MachineCompatibilityProfile profile, FfmpegValidationReport report)
    {
        lock (gate)
        {
            var all = LoadAll();
            var key = BuildCacheKey(candidate, profile);
            var candFp = !string.IsNullOrWhiteSpace(candidate.ExpectedSha256)
                ? candidate.ExpectedSha256.Trim().ToLowerInvariant()
                : (!string.IsNullOrWhiteSpace(candidate.DownloadUrl) ? candidate.DownloadUrl : candidate.BuildId);

            all[key] = new CachedCandidateValidationEntry(
                key, candidate.BuildId, candFp, profile.Fingerprint, AppConstants.EncoderPresetSchemaVersion, report, DateTimeOffset.UtcNow);

            // Bound cache size cleanly (keep most recent 64 entries)
            var trimmed = all.Values.OrderByDescending(e => e.SavedAt).Take(64).ToList();
            var dir = Path.GetDirectoryName(cachePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var tmp = $"{cachePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(trimmed, JsonOptions));
            File.Move(tmp, cachePath, overwrite: true);
        }
    }

    public IReadOnlyList<FfmpegCandidate> MergeIntoCandidates(
        IEnumerable<FfmpegCandidate> candidates,
        MachineCompatibilityProfile profile)
    {
        var all = LoadAll();
        var merged = new List<FfmpegCandidate>();
        foreach (var c in candidates)
        {
            if (c.ValidationResult != null)
            {
                merged.Add(c);
                continue;
            }
            var key = BuildCacheKey(c, profile);
            if (all.TryGetValue(key, out var entry) && entry.SchemaVersion == AppConstants.EncoderPresetSchemaVersion)
            {
                var vr = entry.Report;
                var verStatus = !vr.Passed
                    ? FfmpegVerificationStatus.FailedRuntimeValidation
                    : vr.VerifiedGpuEncoders.Count > 0
                        ? FfmpegVerificationStatus.VerifiedHardwareCompatible
                        : FfmpegVerificationStatus.VerifiedCompatible;
                merged.Add(c with
                {
                    ValidationResult = vr,
                    VerificationStatus = verStatus,
                    AvailableEncoders = vr.VerifiedCpuEncoders.Concat(vr.VerifiedGpuEncoders).Distinct(StringComparer.Ordinal).ToArray()
                });
            }
            else
            {
                merged.Add(c);
            }
        }
        return merged;
    }
}

public sealed record CachedDiscoverySnapshot(
    string OperatingSystemName,
    string Architecture,
    DateTimeOffset SavedAt,
    List<FfmpegCandidate> RemoteCandidates,
    List<FfmpegProviderDiagnostic> Diagnostics);

public sealed class FfmpegDiscoveryCache
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string cachePath;
    private readonly object gate = new();

    public FfmpegDiscoveryCache(string? appDataDir = null)
    {
        cachePath = Path.Combine(FfmpegInstallationManifest.ManagedRootDirectory(appDataDir), "discovery-cache.json");
    }

    public CachedDiscoverySnapshot? TryLoad(string osName, string arch, TimeSpan? maxAge = null)
    {
        lock (gate)
        {
            try
            {
                if (!File.Exists(cachePath)) return null;
                var snap = JsonSerializer.Deserialize<CachedDiscoverySnapshot>(File.ReadAllText(cachePath), JsonOptions);
                if (snap == null) return null;
                if (!snap.OperatingSystemName.Equals(osName, StringComparison.OrdinalIgnoreCase) ||
                    !snap.Architecture.Equals(arch, StringComparison.OrdinalIgnoreCase))
                    return null;
                if (maxAge.HasValue && DateTimeOffset.UtcNow - snap.SavedAt > maxAge.Value)
                    return null;
                return snap;
            }
            catch
            {
                return null;
            }
        }
    }

    public void Save(string osName, string arch, IReadOnlyList<FfmpegCandidate> remoteCandidates, IReadOnlyList<FfmpegProviderDiagnostic> diagnostics)
    {
        lock (gate)
        {
            try
            {
                var dir = Path.GetDirectoryName(cachePath);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                var snap = new CachedDiscoverySnapshot(osName, arch, DateTimeOffset.UtcNow, remoteCandidates.ToList(), diagnostics.ToList());
                var tmp = $"{cachePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(snap, JsonOptions));
                File.Move(tmp, cachePath, overwrite: true);
            }
            catch { }
        }
    }
}
