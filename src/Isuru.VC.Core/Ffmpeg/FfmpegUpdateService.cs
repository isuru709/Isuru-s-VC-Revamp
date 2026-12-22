using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using Isuru.VC.Core.Dependencies;

namespace Isuru.VC.Core.Ffmpeg;

public sealed record FfmpegUpdateResult(
    bool Success,
    FfmpegOperationStage FinalStage,
    string Message,
    FfmpegInstallation? ActiveInstallation,
    FfmpegValidationReport? CandidateValidation,
    FfmpegCompatibilityComparison? Comparison);

/// <summary>
/// Handles atomic rollback and switching of application-managed FFmpeg installations.
/// Never touches /usr/bin/ffmpeg or system package-manager files.
/// </summary>
public sealed class FfmpegRollbackService
{
    private readonly FfmpegInstallationService installService;
    private readonly DependencyOperationLock opLock;

    public FfmpegRollbackService(FfmpegInstallationService installService, DependencyOperationLock opLock)
    {
        this.installService = installService;
        this.opLock = opLock;
    }

    public async Task<FfmpegUpdateResult> RollbackToPreviousAsync(
        Action<FfmpegOperationStage, string>? onStage = null,
        CancellationToken token = default)
    {
        using var lease = opLock.AcquireUpdateLease("FFmpeg rollback");
        onStage?.Invoke(FfmpegOperationStage.RollingBack, "Restoring previous working FFmpeg build…");

        var manifest = installService.LoadManifest();
        if (string.IsNullOrWhiteSpace(manifest.PreviousBuildId))
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, "No previous application-managed FFmpeg version is available to restore.", installService.GetCachedActive(), null, null);

        var prev = manifest.ManagedInstallations.FirstOrDefault(m => m.BuildId == manifest.PreviousBuildId);
        if (prev == null || !File.Exists(prev.FfmpegPath) || !File.Exists(prev.FfprobePath))
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, $"Previous managed build '{manifest.PreviousBuildId}' is no longer present on disk.", installService.GetCachedActive(), null, null);

        var verified = await FfmpegInstallationService.InspectPairAsync(prev.FfmpegPath, prev.FfprobePath, prev.InstallSource, true, false, token);
        if (!verified.IsValidPair)
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, $"Previous build failed executable verification: {verified.ValidationError}", installService.GetCachedActive(), null, null);

        var oldActive = manifest.ActiveBuildId;
        manifest.ActiveBuildId = prev.BuildId;
        manifest.PreviousBuildId = oldActive;
        manifest.PreferSystemFfmpeg = false;
        manifest.UpdateMode = manifest.UpdateMode == FfmpegUpdateMode.CustomPrivateImport ? FfmpegUpdateMode.SmartCompatible : manifest.UpdateMode;
        manifest.History.Add(new FfmpegHistoryEntry(DateTimeOffset.UtcNow, "Rollback", prev.BuildId, prev.ShortVersion, prev.InstallSource, true, $"Restored previous managed FFmpeg build {prev.BuildId}."));
        var (active, activationError) = await CommitVerifiedSelectionAsync(manifest, verified with { BuildId = prev.BuildId }, token);
        if (activationError != null)
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, activationError, active, null, null);

        onStage?.Invoke(FfmpegOperationStage.Completed, $"Restored FFmpeg {prev.ShortVersion}.");
        return new FfmpegUpdateResult(true, FfmpegOperationStage.Completed, $"Restored previous working FFmpeg build ({prev.ShortVersion}).", active, null, null);
    }

    /// <summary>
    /// Validates and imports a user-selected custom FFmpeg + FFprobe folder into the private
    /// IsuruVC/tools/ffmpeg/installations/ store so the app never references external system binaries directly.
    /// </summary>
    public async Task<FfmpegUpdateResult> ImportCustomDirectoryAsync(
        string directory,
        bool runFullSyntheticValidation = false,
        Action<FfmpegOperationStage, string>? onStage = null,
        CancellationToken token = default)
    {
        using var lease = opLock.AcquireUpdateLease("Import custom private FFmpeg installation");
        if (ManagedToolRegistry.Default.ResolutionMode == DependencyResolutionMode.SystemPreferred &&
            await installService.ResolveSystemPairAsync(token) is { IsValidPair: true })
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed,
                "System Preferred is active. Switch to Hybrid Automatic or Private Only before importing and activating a private FFmpeg build.",
                installService.GetCachedActive(), null, null);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, "Selected FFmpeg folder does not exist.", installService.GetCachedActive(), null, null);

        var exeName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var probeName = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        var sourceDir = Path.GetFullPath(directory);
        var ff = Path.Combine(sourceDir, exeName);
        var fp = Path.Combine(sourceDir, probeName);
        if (!File.Exists(ff) && Directory.Exists(Path.Combine(sourceDir, "bin")))
        {
            sourceDir = Path.Combine(sourceDir, "bin");
            ff = Path.Combine(sourceDir, exeName);
            fp = Path.Combine(sourceDir, probeName);
        }

        onStage?.Invoke(FfmpegOperationStage.TestingExecutable, "Validating paired FFmpeg + FFprobe executables…");
        var inspected = await FfmpegInstallationService.InspectPairAsync(ff, fp, "Private custom import", true, true, token);
        if (!inspected.IsValidPair)
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, inspected.ValidationError ?? "Selected folder does not contain a valid matching FFmpeg + FFprobe pair.", installService.GetCachedActive(), null, null);

        FfmpegValidationReport? valReport = null;
        if (runFullSyntheticValidation)
        {
            var valSvc = new FfmpegValidationService();
            valReport = await valSvc.ValidateInstallationAsync(ff, fp, "Private custom import", true, true, onStage, token);
            if (!valReport.Passed)
                return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, "Custom FFmpeg failed runtime validation: " + string.Join("; ", valReport.FailedChecks), installService.GetCachedActive(), valReport, null);
        }

        onStage?.Invoke(FfmpegOperationStage.Activating, "Importing validated FFmpeg + FFprobe into private managed store…");
        var installsRoot = FfmpegInstallationManifest.InstallationsDirectory(installService.AppDataDir);
        Directory.CreateDirectory(installsRoot);
        var buildId = $"private-import-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var targetDir = Path.Combine(installsRoot, buildId);
        Directory.CreateDirectory(targetDir);

        // Copy only ffmpeg, ffprobe, and sibling shared libraries (.dll/.so*) when present in a dedicated portable folder
        // (Avoid copying the entirety of /usr/bin if a user selects a system folder!)
        var targetFf = Path.Combine(targetDir, exeName);
        var targetFp = Path.Combine(targetDir, probeName);
        File.Copy(ff, targetFf, overwrite: true);
        File.Copy(fp, targetFp, overwrite: true);

        bool looksLikeSharedSystemBin = sourceDir.Equals("/usr/bin", StringComparison.Ordinal) || sourceDir.Equals("/bin", StringComparison.Ordinal);
        if (!looksLikeSharedSystemBin)
        {
            foreach (var lib in Directory.EnumerateFiles(sourceDir))
            {
                var n = Path.GetFileName(lib);
                if (n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || n.Contains(".so", StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Copy(lib, Path.Combine(targetDir, n), overwrite: true); } catch { }
                }
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            foreach (var p in new[] { targetFf, targetFp })
            {
                try
                {
                    File.SetUnixFileMode(p,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
                }
                catch { }
            }
        }

        var privateInst = (valReport?.Installation ?? inspected) with
        {
            BuildId = buildId,
            FfmpegPath = targetFf,
            FfprobePath = targetFp,
            InstallSource = "Application managed (private import)",
            IsApplicationManaged = true,
            IsPackageManaged = false,
            IsCustom = true
        };

        var manifest = installService.LoadManifest();
        if (!string.IsNullOrWhiteSpace(manifest.ActiveBuildId) && manifest.ActiveBuildId != buildId)
            manifest.PreviousBuildId = manifest.ActiveBuildId;
        manifest.ManagedInstallations.RemoveAll(m => m.BuildId == buildId);
        manifest.ManagedInstallations.Add(privateInst);
        manifest.ActiveBuildId = buildId;
        manifest.PreferSystemFfmpeg = false;
        manifest.UpdateMode = FfmpegUpdateMode.CustomPrivateImport;
        manifest.History.Add(new FfmpegHistoryEntry(DateTimeOffset.UtcNow, "PrivateImport", buildId, privateInst.ShortVersion, privateInst.InstallSource, true, $"Imported private FFmpeg {privateInst.ShortVersion} into managed store."));
        var (active, activationError) = await CommitVerifiedSelectionAsync(manifest, privateInst, token);
        if (activationError != null)
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, activationError, active, valReport, null);
        onStage?.Invoke(FfmpegOperationStage.Completed, $"Imported private FFmpeg {privateInst.ShortVersion}.");
        return new FfmpegUpdateResult(true, FfmpegOperationStage.Completed, $"Imported and activated private FFmpeg {privateInst.ShortVersion}.", active, valReport, null);
    }

    public async Task<FfmpegUpdateResult> SwitchToSystemFfmpegAsync(
        Action<FfmpegOperationStage, string>? onStage = null,
        CancellationToken token = default)
    {
        using var lease = opLock.AcquireUpdateLease("Switch to system FFmpeg");
        if (ManagedToolRegistry.Default.ResolutionMode == DependencyResolutionMode.PrivateOnly)
        {
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed,
                "Cannot switch to System FFmpeg while 'Private Only' dependency mode is active. Switch Dependency Mode to 'Hybrid Automatic' or 'System Preferred' first.",
                installService.GetCachedActive(), null, null);
        }

        onStage?.Invoke(FfmpegOperationStage.TestingExecutable, "Verifying system FFmpeg + FFprobe pair…");
        var sys = await installService.ResolveSystemPairAsync(token);
        if (sys is not { IsValidPair: true })
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed,
                "No verified system FFmpeg + FFprobe pair found. Use 'Install / Update System FFmpeg' to install it via your OS package manager.",
                installService.GetCachedActive(), null, null);

        var manifest = installService.LoadManifest();
        manifest.PreferSystemFfmpeg = true;
        manifest.History.Add(new FfmpegHistoryEntry(DateTimeOffset.UtcNow, "SwitchToSystem", sys.BuildId, sys.ShortVersion, sys.InstallSource, true,
            $"Switched active FFmpeg to verified system pair ({sys.FfmpegPath}). Private installations preserved."));
        var (active, activationError) = await CommitVerifiedSelectionAsync(manifest, sys, token);
        if (activationError != null)
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, activationError, active, null, null);

        onStage?.Invoke(FfmpegOperationStage.Completed, $"Active FFmpeg switched to System ({sys.ShortVersion}).");
        return new FfmpegUpdateResult(true, FfmpegOperationStage.Completed, $"Switched to verified system FFmpeg {sys.ShortVersion} ({sys.FfmpegPath}).", active, null, null);
    }

    public async Task<FfmpegUpdateResult> SwitchToPrivateFfmpegAsync(
        Action<FfmpegOperationStage, string>? onStage = null,
        CancellationToken token = default,
        string? buildId = null)
    {
        if (!string.IsNullOrWhiteSpace(buildId))
            return await ActivateInstallationByIdAsync(buildId, onStage, token);

        using var lease = opLock.AcquireUpdateLease("Switch to private FFmpeg");
        if (ManagedToolRegistry.Default.ResolutionMode == DependencyResolutionMode.SystemPreferred)
        {
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed,
                "System Preferred dependency mode always prioritizes System FFmpeg when installed. Switch Dependency Mode to 'Hybrid Automatic' or 'Private Only' to pin Private FFmpeg.",
                installService.GetCachedActive(), null, null);
        }

        onStage?.Invoke(FfmpegOperationStage.TestingExecutable, "Verifying private managed FFmpeg + FFprobe pair…");
        var manifest = installService.LoadManifest();
        var priv = await installService.ResolvePrivatePairAsync(manifest, token);
        if (priv is not { IsValidPair: true })
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed,
                "No verified private FFmpeg installation is present. Download a candidate or import a custom FFmpeg folder first.",
                installService.GetCachedActive(), null, null);

        manifest.PreferSystemFfmpeg = false;
        manifest.ActiveBuildId = priv.BuildId;
        manifest.History.Add(new FfmpegHistoryEntry(DateTimeOffset.UtcNow, "SwitchToPrivate", priv.BuildId, priv.ShortVersion, priv.InstallSource, true,
            $"Switched active FFmpeg to private build {priv.ShortVersion} ({priv.BuildId})."));
        var (active, activationError) = await CommitVerifiedSelectionAsync(manifest, priv, token);
        if (activationError != null)
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, activationError, active, null, null);

        onStage?.Invoke(FfmpegOperationStage.Completed, $"Active FFmpeg switched to Private ({priv.ShortVersion}).");
        return new FfmpegUpdateResult(true, FfmpegOperationStage.Completed, $"Switched to private FFmpeg {priv.ShortVersion} ({priv.BuildId}).", active, null, null);
    }

    /// <summary>
    /// Stage 9: Activates an exact FFmpeg installation by unique BuildId (custom import, private managed, or system pair),
    /// enforces DependencyOperationLock and dependency-mode conflict checks, and verifies post-activation path/SHA-256/BuildId.
    /// </summary>
    public async Task<FfmpegUpdateResult> ActivateInstallationByIdAsync(
        string buildId,
        Action<FfmpegOperationStage, string>? onStage = null,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(buildId))
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, "Target FFmpeg BuildId is required.", installService.GetCachedActive(), null, null);

        using var lease = opLock.AcquireUpdateLease($"Activate FFmpeg {buildId}");
        onStage?.Invoke(FfmpegOperationStage.TestingExecutable, $"Verifying target FFmpeg installation '{buildId}'…");

        var manifest = installService.LoadManifest();
        var managed = manifest.ManagedInstallations.FirstOrDefault(m => string.Equals(m.BuildId, buildId, StringComparison.OrdinalIgnoreCase));

        if (managed != null)
        {
            if (ManagedToolRegistry.Default.ResolutionMode == DependencyResolutionMode.SystemPreferred)
            {
                var sysCheck = await installService.ResolveSystemPairAsync(token);
                if (sysCheck is { IsValidPair: true })
                {
                    return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed,
                        $"Cannot activate private/custom build '{buildId}' while 'System Preferred' dependency mode is active and System FFmpeg is installed. Switch Dependency Mode to 'Hybrid Automatic' or 'Private Only' first.",
                        installService.GetCachedActive(), null, null);
                }
            }

            if (!File.Exists(managed.FfmpegPath) || !File.Exists(managed.FfprobePath))
            {
                return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed,
                    $"Installation '{buildId}' files are missing on disk ({managed.FfmpegPath}).",
                    installService.GetCachedActive(), null, null);
            }

            var verified = await FfmpegInstallationService.InspectPairAsync(
                managed.FfmpegPath, managed.FfprobePath, managed.InstallSource, true, managed.IsCustom, token);
            if (!verified.IsValidPair)
            {
                return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed,
                    $"Installation '{buildId}' failed pair verification: {verified.ValidationError}",
                    installService.GetCachedActive(), null, null);
            }

            if (!string.IsNullOrWhiteSpace(manifest.ActiveBuildId) &&
                !string.Equals(manifest.ActiveBuildId, managed.BuildId, StringComparison.OrdinalIgnoreCase))
            {
                manifest.PreviousBuildId = manifest.ActiveBuildId;
            }
            manifest.ActiveBuildId = managed.BuildId;
            manifest.PreferSystemFfmpeg = false;
            manifest.History.Add(new FfmpegHistoryEntry(DateTimeOffset.UtcNow, "ActivateById", managed.BuildId, verified.ShortVersion, managed.InstallSource, true,
                $"Activated exact FFmpeg build '{managed.BuildId}' ({verified.ShortVersion})."));
            var (active, activationError) = await CommitVerifiedSelectionAsync(manifest, verified with { BuildId = managed.BuildId }, token);
            if (activationError != null)
                return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, activationError, active, null, null);

            onStage?.Invoke(FfmpegOperationStage.Completed, $"Activated FFmpeg {verified.ShortVersion} ({managed.BuildId}).");
            return new FfmpegUpdateResult(true, FfmpegOperationStage.Completed,
                $"Activated exact FFmpeg build '{managed.BuildId}' ({verified.ShortVersion}).", active, null, null);
        }

        // Check if buildId matches the verified system installation
        var sys = await installService.ResolveSystemPairAsync(token);
        if (sys is { IsValidPair: true } && string.Equals(sys.BuildId, buildId, StringComparison.OrdinalIgnoreCase))
        {
            if (ManagedToolRegistry.Default.ResolutionMode == DependencyResolutionMode.PrivateOnly)
            {
                return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed,
                    $"Cannot activate System FFmpeg '{buildId}' while 'Private Only' dependency mode is active. Switch to 'Hybrid Automatic' or 'System Preferred' first.",
                    installService.GetCachedActive(), null, null);
            }

            manifest.PreferSystemFfmpeg = true;
            manifest.History.Add(new FfmpegHistoryEntry(DateTimeOffset.UtcNow, "ActivateById", sys.BuildId, sys.ShortVersion, sys.InstallSource, true,
                $"Activated system FFmpeg '{sys.BuildId}' ({sys.FfmpegPath})."));
            var (active, activationError) = await CommitVerifiedSelectionAsync(manifest, sys, token);
            if (activationError != null)
                return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, activationError, active, null, null);

            onStage?.Invoke(FfmpegOperationStage.Completed, $"Activated System FFmpeg {sys.ShortVersion} ({sys.BuildId}).");
            return new FfmpegUpdateResult(true, FfmpegOperationStage.Completed,
                $"Activated verified system FFmpeg '{sys.BuildId}' ({sys.ShortVersion}).", active, null, null);
        }

        return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed,
            $"FFmpeg build '{buildId}' was not found among managed or system installations.",
            installService.GetCachedActive(), null, null);
    }

    // Fix Pack 03: commit an existing installation selection only if the actual pair matches.
    private async Task<(FfmpegInstallation? Active, string? Error)> CommitVerifiedSelectionAsync(
        FfmpegInstallationManifest nextManifest, FfmpegInstallation expected, CancellationToken token)
    {
        var original = installService.LoadManifest();
        try
        {
            token.ThrowIfCancellationRequested();
            nextManifest.Save(installService.AppDataDir);
            installService.InvalidateCache();
            var active = await installService.ResolveActiveAsync(forceRefresh: true, token);
            if (!VerifyPostActivationMatch(active, expected))
                throw new InvalidOperationException("The active FFmpeg pair did not match the requested installation.");
            token.ThrowIfCancellationRequested();
            return (active, null);
        }
        catch (Exception ex)
        {
            try
            {
                original.Save(installService.AppDataDir);
                installService.InvalidateCache();
                var restored = await installService.ResolveActiveAsync(forceRefresh: true, CancellationToken.None);
                return (restored, "Activation failed; previous selection restored: " + ex.Message);
            }
            catch (Exception restoreError)
            {
                return (installService.GetCachedActive(), "Activation failed and previous selection could not be restored: " + restoreError.Message);
            }
        }
    }

    private static bool VerifyPostActivationMatch(FfmpegInstallation? actual, FfmpegInstallation expected)
    {
        if (actual is not { IsValidPair: true }) return false;
        if (!string.Equals(actual.BuildId, expected.BuildId, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(Path.GetFullPath(actual.FfmpegPath), Path.GetFullPath(expected.FfmpegPath), StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(Path.GetFullPath(actual.FfprobePath), Path.GetFullPath(expected.FfprobePath), StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrWhiteSpace(expected.FfmpegSha256) &&
            !string.Equals(actual.FfmpegSha256, expected.FfmpegSha256, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrWhiteSpace(expected.FfprobeSha256) &&
            !string.Equals(actual.FfprobeSha256, expected.FfprobeSha256, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    public async Task<FfmpegUpdateResult> InstallOrUpdateSystemFfmpegAsync(
        Action<FfmpegOperationStage, string>? onStage = null,
        CancellationToken token = default,
        FfmpegValidationReport? existingBaseline = null,
        bool allowCapabilityRegression = false)
    {
        using var lease = opLock.AcquireUpdateLease("Install/Update system FFmpeg");
        if (ManagedToolRegistry.Default.ResolutionMode == DependencyResolutionMode.PrivateOnly)
        {
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed,
                "System FFmpeg cannot be activated while 'Private Only' dependency mode is selected. Switch Dependency Mode to 'Hybrid Automatic' or 'System Preferred' first.",
                installService.GetCachedActive(), null, null);
        }

        var pkgSvc = new SystemPackageManagerService();
        var pm = pkgSvc.DetectPackageManager();
        if (pm == SystemPackageManagerKind.None)
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, "No supported system package manager found on this OS.", installService.GetCachedActive(), null, null);

        // Stage 10: Capture current working baseline BEFORE system install/update so we can detect regressions!
        var valSvc = new FfmpegValidationService();
        var baseline = existingBaseline;
        if (baseline == null)
        {
            var curActive = await installService.ResolveActiveAsync(forceRefresh: true, token);
            if (curActive is { IsValidPair: true })
            {
                onStage?.Invoke(FfmpegOperationStage.TestingExecutable, "Capturing baseline validation of current FFmpeg before system update…");
                baseline = await valSvc.ValidateInstallationAsync(
                    curActive.FfmpegPath, curActive.FfprobePath, curActive.InstallSource,
                    curActive.IsApplicationManaged, curActive.IsCustom, onStage, token);
            }
        }

        onStage?.Invoke(FfmpegOperationStage.Downloading, $"Installing/updating system FFmpeg via {pm} (authorization prompt may appear)…");
        var res = await pkgSvc.InstallOrUpgradeToolAsync(ManagedMediaTool.Ffmpeg, upgradeOnly: false, token);
        if (!res.Success)
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, res.Message, installService.GetCachedActive(), null, null);

        onStage?.Invoke(FfmpegOperationStage.TestingExecutable, "Running full baseline validation on newly installed system FFmpeg + FFprobe…");
        var sys = await installService.ResolveSystemPairAsync(token);
        if (sys is not { IsValidPair: true })
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, "System package command succeeded, but paired ffmpeg + ffprobe could not be verified.", installService.GetCachedActive(), null, null);

        var sysValidation = await valSvc.ValidateInstallationAsync(
            sys.FfmpegPath, sys.FfprobePath, sys.InstallSource, isAppManaged: false, isCustom: false, onStage: onStage, token: token);
        var comparison = FfmpegCompatibilityService.CompareAgainstBaseline(baseline, sysValidation);

        if (!sysValidation.Passed)
        {
            var mFail = installService.LoadManifest();
            mFail.History.Add(new FfmpegHistoryEntry(DateTimeOffset.UtcNow, "SystemValidationFailed", sys.BuildId, sys.ShortVersion, sys.InstallSource, false, comparison.Summary));
            mFail.Save(installService.AppDataDir);
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed,
                $"System FFmpeg failed full baseline validation and was NOT activated: {comparison.Summary}",
                installService.GetCachedActive(), sysValidation, comparison);
        }

        if (baseline is { Passed: true } && !comparison.CandidatePreservesExistingCapabilities && !allowCapabilityRegression)
        {
            var mReg = installService.LoadManifest();
            mReg.History.Add(new FfmpegHistoryEntry(DateTimeOffset.UtcNow, "SystemRegressionBlocked", sys.BuildId, sys.ShortVersion, sys.InstallSource, false, comparison.Summary));
            mReg.Save(installService.AppDataDir);
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed,
                $"System FFmpeg passed basic tests but regressed existing capabilities and was NOT activated: {comparison.Summary}",
                installService.GetCachedActive(), sysValidation, comparison);
        }

        var manifest = installService.LoadManifest();
        manifest.PreferSystemFfmpeg = true;
        manifest.History.Add(new FfmpegHistoryEntry(DateTimeOffset.UtcNow, "SystemInstall", sys.BuildId, sys.ShortVersion, sys.InstallSource, true,
            $"Installed/updated and validated system FFmpeg {sys.ShortVersion} via {pm}. {comparison.Summary}"));
        var (active, activationError) = await CommitVerifiedSelectionAsync(manifest, sys, token);
        if (activationError != null)
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, activationError + " OS package changes are not rolled back.", active, sysValidation, comparison);
        onStage?.Invoke(FfmpegOperationStage.Completed, $"System FFmpeg {sys.ShortVersion} verified and active.");
        return new FfmpegUpdateResult(true, FfmpegOperationStage.Completed,
            $"System FFmpeg {sys.ShortVersion} installed via {pm}, validated, and activated. {comparison.Summary}",
            active, sysValidation, comparison);
    }
}

public sealed record FfmpegAutoSearchPlan(
    int LocalCandidatesToTest,
    int RemoteCandidatesToTest,
    long EstimatedRemoteDownloadBytes,
    IReadOnlyList<FfmpegCandidate> Shortlist)
{
    public double EstimatedDownloadMb => EstimatedRemoteDownloadBytes / (1024d * 1024d);
    public string Summary =>
        $"Shortlist: {LocalCandidatesToTest} local + {RemoteCandidatesToTest} remote candidate(s) (estimated download ~{EstimatedDownloadMb:F1} MB).";
}

public sealed record FfmpegAutoSearchResult(
    bool Cancelled,
    int CandidatesTested,
    IReadOnlyList<FfmpegCandidate> RankedCandidates,
    FfmpegCandidate? RecommendedCandidate,
    string Summary);

/// <summary>
/// Downloads, verifies, extracts, runtime-tests, compares against baseline, and atomically
/// activates trusted FFmpeg candidates inside IsuruVC/tools/ffmpeg/installations/.
/// </summary>
public sealed class FfmpegUpdateService
{
    private const long MaxArchiveBytes = 350L * 1024 * 1024;
    private const int MaxArchiveEntries = 2000;

    private readonly FfmpegInstallationService installService;
    private readonly FfmpegValidationService validationService;
    private readonly DependencyOperationLock opLock;
    private readonly HttpClient http;

    public FfmpegUpdateService(
        FfmpegInstallationService installService,
        FfmpegValidationService validationService,
        DependencyOperationLock opLock,
        HttpMessageHandler? handler = null)
    {
        this.installService = installService;
        this.validationService = validationService;
        this.opLock = opLock;
        http = handler != null
            ? new HttpClient(handler)
            : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        http.Timeout = TimeSpan.FromMinutes(10);
        http.DefaultRequestHeaders.Add("User-Agent", AppConstants.UserAgent);
    }

    public static FfmpegAutoSearchPlan PlanBoundedAutoSearch(
        IReadOnlyList<FfmpegCandidate> candidates,
        MachineCompatibilityProfile profile,
        FfmpegUpdateMode mode,
        int maxRemoteDownloads = 2)
    {
        maxRemoteDownloads = Math.Clamp(maxRemoteDownloads, 0, 3);
        var ranked = FfmpegCompatibilityService.RankCandidates(candidates, profile, mode);
        var eligible = ranked.Where(c => c.IsEligible && c.ValidationResult == null).ToList();

        var localList = eligible.Where(c => c.IsInstalledLocally || c.IsPackageManaged).Take(2).ToList();
        var remoteList = eligible
            .Where(c => !c.IsInstalledLocally && !c.IsPackageManaged && !string.IsNullOrWhiteSpace(c.DownloadUrl))
            .Take(maxRemoteDownloads)
            .ToList();

        long estBytes = remoteList.Sum(c => c.DownloadSizeBytes ?? 65L * 1024 * 1024);
        var shortlist = localList.Concat(remoteList).ToList();
        return new FfmpegAutoSearchPlan(localList.Count, remoteList.Count, estBytes, shortlist);
    }

    /// <summary>
    /// Stage 7 & 9 fix: Validates an explicit local/system/custom candidate using ITS OWN paths
    /// (never assuming it is currently active!), and persists the report to FfmpegCandidateValidationCache.
    /// </summary>
    public async Task<FfmpegValidationReport> ValidateLocalCandidateAsync(
        FfmpegCandidate candidate,
        MachineCompatibilityProfile? profile = null,
        Action<FfmpegOperationStage, string>? onStage = null,
        CancellationToken token = default)
    {
        string? ff = candidate.LocalFfmpegPath;
        string? fp = candidate.LocalFfprobePath;

        if ((string.IsNullOrWhiteSpace(ff) || string.IsNullOrWhiteSpace(fp)) && candidate.IsPackageManaged)
        {
            var sys = await installService.ResolveSystemPairAsync(token);
            ff = sys?.FfmpegPath;
            fp = sys?.FfprobePath;
        }
        else if (string.IsNullOrWhiteSpace(ff) || string.IsNullOrWhiteSpace(fp))
        {
            var manifest = installService.LoadManifest();
            var match = manifest.ManagedInstallations.FirstOrDefault(m => string.Equals(m.BuildId, candidate.BuildId, StringComparison.OrdinalIgnoreCase));
            ff = match?.FfmpegPath;
            fp = match?.FfprobePath;
        }

        if (string.IsNullOrWhiteSpace(ff) || string.IsNullOrWhiteSpace(fp))
        {
            var fail = new FfmpegValidationReport(
                false, null, false, false, false, false, false, false, false, false, false, false, false, false, false, false,
                [], [], [$"Local executables for candidate '{candidate.BuildId}' could not be located."], [], DateTimeOffset.UtcNow);
            if (profile != null)
                new FfmpegCandidateValidationCache(installService.AppDataDir).Save(candidate, profile, fail);
            return fail;
        }

        var report = await validationService.ValidateInstallationAsync(
            ff, fp, candidate.Provider,
            isAppManaged: !candidate.IsPackageManaged,
            isCustom: FfmpegCompatibilityService.IsCustomCandidate(candidate),
            onStage: onStage, token: token);

        if (profile != null)
            new FfmpegCandidateValidationCache(installService.AppDataDir).Save(candidate, profile, report);

        return report;
    }

    /// <summary>
    /// Stage 8: Bounded automatic candidate search. Evaluates eligible local candidates first (0 download cost),
    /// then downloads and runtime-tests up to maxRemoteDownloads shortlisted remote builds, persists every result
    /// to FfmpegCandidateValidationCache, re-ranks candidates, and stops early when a verified winner is found.
    /// </summary>
    public async Task<FfmpegAutoSearchResult> AutoSearchBestCandidateAsync(
        IReadOnlyList<FfmpegCandidate> rawCandidates,
        MachineCompatibilityProfile profile,
        FfmpegUpdateMode mode,
        FfmpegValidationReport? baseline,
        int maxRemoteDownloads = 2,
        bool includeRemoteDownloads = true,
        Action<FfmpegAutoSearchPlan>? onPlanReady = null,
        Action<FfmpegOperationStage, string>? onStage = null,
        Action<double>? onDownloadProgress = null,
        CancellationToken token = default)
    {
        var working = rawCandidates.ToList();
        var plan = PlanBoundedAutoSearch(working, profile, mode, includeRemoteDownloads ? maxRemoteDownloads : 0);
        onPlanReady?.Invoke(plan);

        var valCache = new FfmpegCandidateValidationCache(installService.AppDataDir);
        int tested = 0;
        bool cancelled = false;

        foreach (var target in plan.Shortlist)
        {
            if (token.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            FfmpegValidationReport? report = null;
            try
            {
                if (target.IsInstalledLocally || target.IsPackageManaged)
                {
                    onStage?.Invoke(FfmpegOperationStage.TestingExecutable,
                        $"Auto-search ({tested + 1}/{plan.Shortlist.Count}): validating local {target.Provider} {target.Version}…");
                    report = await ValidateLocalCandidateAsync(target, profile, onStage, token);
                }
                else
                {
                    onStage?.Invoke(FfmpegOperationStage.Downloading,
                        $"Auto-search ({tested + 1}/{plan.Shortlist.Count}): staged download & test of {target.Provider} {target.Version} ({target.DownloadSizeDisplay})…");
                    var res = await DownloadTestAndActivateAsync(
                        target, baseline, testOnly: true, allowCapabilityRegression: true,
                        onStage: onStage, onDownloadProgress: onDownloadProgress, token: token, profileForCache: profile);
                    if (token.IsCancellationRequested) { cancelled = true; break; }
                    report = res.CandidateValidation;
                    if (report != null) valCache.Save(target, profile, report);
                    else onStage?.Invoke(FfmpegOperationStage.Failed, res.Message);
                }
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                break;
            }
            catch (Exception ex)
            {
                // Transport/process errors without a real test result are retryable.
                onStage?.Invoke(FfmpegOperationStage.Failed, ex.Message);
            }

            tested++;
            if (report != null)
            {
                int idx = working.FindIndex(c => string.Equals(c.BuildId, target.BuildId, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    var verStatus = !report.Passed
                        ? FfmpegVerificationStatus.FailedRuntimeValidation
                        : report.VerifiedGpuEncoders.Count > 0
                            ? FfmpegVerificationStatus.VerifiedHardwareCompatible
                            : FfmpegVerificationStatus.VerifiedCompatible;
                    working[idx] = working[idx] with
                    {
                        ValidationResult = report,
                        VerificationStatus = verStatus,
                        AvailableEncoders = report.VerifiedCpuEncoders.Concat(report.VerifiedGpuEncoders).Distinct(StringComparer.Ordinal).ToArray()
                    };
                }

                // Early stop: if a verified local/hardware candidate already wins cleanly without regression for SmartCompatible/MaximumHardwareSupport/LegacyCompatibility
                if (report.Passed &&
                    (mode == FfmpegUpdateMode.SmartCompatible))
                {
                    var cmp = FfmpegCompatibilityService.CompareAgainstBaseline(baseline, report);
                    if (cmp.CandidatePreservesExistingCapabilities &&
                        (report.VerifiedGpuEncoders.Count > 0 || (!profile.HasIntelGpu && !profile.HasAmdGpu && !profile.HasNvidiaGpu)))
                    {
                        var midRank = FfmpegCompatibilityService.RankCandidates(working, profile, mode);
                        var top = FfmpegCompatibilityService.GetRecommendedCandidate(midRank);
                        if (top != null && string.Equals(top.BuildId, target.BuildId, StringComparison.OrdinalIgnoreCase))
                            break;
                    }
                }
            }
        }

        var finalRanked = FfmpegCompatibilityService.RankCandidates(working, profile, mode);
        var winner = FfmpegCompatibilityService.GetRecommendedCandidate(finalRanked.Where(c => c.ValidationResult is { Passed: true }));
        var summary = cancelled
            ? $"Auto-search cancelled after testing {tested} candidate(s). Verified results were cached."
            : winner != null
                ? $"Auto-search tested {tested} candidate(s). Best verified match for {mode}: {winner.Provider} {winner.Version} ({winner.VerificationStatusLabel})."
                : $"Auto-search tested {tested} candidate(s), but no eligible compatible build was found for {mode}.";

        return new FfmpegAutoSearchResult(cancelled, tested, finalRanked, winner, summary);
    }

    public async Task<FfmpegUpdateResult> DownloadTestAndActivateAsync(
        FfmpegCandidate candidate,
        FfmpegValidationReport? existingBaseline,
        bool testOnly = false,
        bool allowCapabilityRegression = false,
        Action<FfmpegOperationStage, string>? onStage = null,
        Action<double>? onDownloadProgress = null,
        CancellationToken token = default,
        MachineCompatibilityProfile? profileForCache = null)
    {
        using var lease = opLock.AcquireUpdateLease($"FFmpeg update ({candidate.BuildId})");

        if (!testOnly && ManagedToolRegistry.Default.ResolutionMode == DependencyResolutionMode.SystemPreferred &&
            await installService.ResolveSystemPairAsync(token) is { IsValidPair: true })
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed,
                "System Preferred is active. Switch to Hybrid Automatic or Private Only to activate a private build. Testing is still available.",
                installService.GetCachedActive(), null, null);

        if (candidate.IsPackageManaged || string.IsNullOrWhiteSpace(candidate.DownloadUrl))
        {
            return new FfmpegUpdateResult(
                false, FfmpegOperationStage.Failed,
                "This candidate is managed by your operating system package manager. Update it using your system package manager (e.g. 'sudo apt upgrade ffmpeg') so system libraries stay consistent.",
                installService.GetCachedActive(), null, null);
        }

        if (!candidate.IsTrustedSource || !FfmpegCompatibilityService.IsApprovedDownloadUrl(candidate.DownloadUrl))
        {
            return new FfmpegUpdateResult(
                false, FfmpegOperationStage.Failed,
                "Rejected candidate: download URL is not an approved HTTPS FFmpeg distribution host.",
                installService.GetCachedActive(), null, null);
        }

        var stagingRoot = FfmpegInstallationManifest.StagingDirectory(installService.AppDataDir);
        Directory.CreateDirectory(stagingRoot);
        var stageRunDir = Path.Combine(stagingRoot, $"{SanitizeId(candidate.BuildId)}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageRunDir);

        try
        {
            onStage?.Invoke(FfmpegOperationStage.Downloading, $"Downloading {candidate.Provider} ({candidate.Version})…");
            var ext = candidate.DownloadUrl.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase) ? ".tar.xz"
                : candidate.DownloadUrl.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ? ".tar.gz"
                : ".zip";
            var archivePath = Path.Combine(stageRunDir, "candidate" + ext);

            await StreamDownloadCheckedAsync(candidate.DownloadUrl, archivePath, onDownloadProgress, token);

            onStage?.Invoke(FfmpegOperationStage.VerifyingIntegrity, "Verifying archive integrity and checksum…");
            var actualSha = FfmpegInstallationService.ComputeFileSha256(archivePath);
            if (!string.IsNullOrWhiteSpace(candidate.ExpectedSha256))
            {
                if (!string.Equals(actualSha, candidate.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    RecordHistory(candidate, "UpdateRejected", false, "SHA-256 checksum mismatch.");
                    return new FfmpegUpdateResult(
                        false, FfmpegOperationStage.Failed,
                        $"Integrity check failed: expected SHA-256 {candidate.ExpectedSha256[..Math.Min(16, candidate.ExpectedSha256.Length)]}…, got {actualSha[..Math.Min(16, actualSha.Length)]}…. Candidate rejected.",
                        installService.GetCachedActive(), null, null);
                }
            }

            var extractDir = Path.Combine(stageRunDir, "extracted");
            Directory.CreateDirectory(extractDir);
            await ExtractArchiveSafelyAsync(archivePath, extractDir, token);

            var binDir = LocateBinDirectory(extractDir);
            if (binDir == null)
            {
                RecordHistory(candidate, "UpdateRejected", false, "Archive missing paired ffmpeg and ffprobe executables.");
                return new FfmpegUpdateResult(
                    false, FfmpegOperationStage.Failed,
                    "Archive did not contain a valid matching FFmpeg and FFprobe binary pair.",
                    installService.GetCachedActive(), null, null);
            }

            var exeName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
            var probeName = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
            var stagedFf = Path.Combine(binDir, exeName);
            var stagedFp = Path.Combine(binDir, probeName);
            EnsureExecutableBits(stagedFf, stagedFp);

            var validation = await validationService.ValidateInstallationAsync(
                stagedFf, stagedFp, candidate.Provider, isAppManaged: true, isCustom: false, onStage: onStage, token: token);

            if (profileForCache != null)
                new FfmpegCandidateValidationCache(installService.AppDataDir).Save(candidate, profileForCache, validation);

            var comparison = FfmpegCompatibilityService.CompareAgainstBaseline(existingBaseline, validation);
            if (!validation.Passed)
            {
                RecordHistory(candidate, "TestFailed", false, comparison.Summary);
                onStage?.Invoke(FfmpegOperationStage.Failed, comparison.Summary);
                return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, comparison.Summary, installService.GetCachedActive(), validation, comparison);
            }

            if (!comparison.CandidatePreservesExistingCapabilities && !allowCapabilityRegression)
            {
                RecordHistory(candidate, "UpdateRejected", false, comparison.Summary);
                onStage?.Invoke(FfmpegOperationStage.Failed, comparison.Summary);
                return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, comparison.Summary, installService.GetCachedActive(), validation, comparison);
            }

            if (testOnly)
            {
                onStage?.Invoke(FfmpegOperationStage.Completed, $"Staged test passed: {comparison.Summary}");
                return new FfmpegUpdateResult(true, FfmpegOperationStage.Completed, $"Staged test passed (not activated): {comparison.Summary}", installService.GetCachedActive(), validation, comparison);
            }

            // Atomic activation into versioned managed installation folder
            onStage?.Invoke(FfmpegOperationStage.Activating, $"Activating verified FFmpeg {candidate.Version}…");
            var installsRoot = FfmpegInstallationManifest.InstallationsDirectory(installService.AppDataDir);
            Directory.CreateDirectory(installsRoot);
            var uniqueBuildId = $"{SanitizeId(candidate.BuildId)}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
            var finalDir = Path.Combine(installsRoot, uniqueBuildId);
            CopyDirectory(binDir, finalDir);
            var finalFf = Path.Combine(finalDir, exeName);
            var finalFp = Path.Combine(finalDir, probeName);
            EnsureExecutableBits(finalFf, finalFp);

            var finalInst = validation.Installation! with
            {
                BuildId = uniqueBuildId,
                FfmpegPath = finalFf,
                FfprobePath = finalFp,
                Channel = candidate.Channel,
                InstallSource = candidate.Provider,
                IsApplicationManaged = true,
                IsPackageManaged = false,
                IsCustom = false
            };

            var originalManifest = installService.LoadManifest();
            var manifest = installService.LoadManifest();
            if (!string.IsNullOrWhiteSpace(manifest.ActiveBuildId) && manifest.ActiveBuildId != uniqueBuildId)
                manifest.PreviousBuildId = manifest.ActiveBuildId;

            manifest.ManagedInstallations.RemoveAll(m => m.BuildId == uniqueBuildId);
            manifest.ManagedInstallations.Add(finalInst);

            // Preserve existing installations until an explicit cleanup operation is available.
            // Never delete a rollback target while activating a candidate.

            manifest.ActiveBuildId = uniqueBuildId;
            manifest.PreferSystemFfmpeg = false;
            manifest.LastCheckedAt = DateTimeOffset.UtcNow;
            manifest.History.Add(new FfmpegHistoryEntry(DateTimeOffset.UtcNow, "Activate", uniqueBuildId, finalInst.ShortVersion, candidate.Provider, true, comparison.Summary));
            FfmpegInstallation? resolved;
            try
            {
                token.ThrowIfCancellationRequested();
                manifest.Save(installService.AppDataDir);
                installService.InvalidateCache();
                resolved = await installService.ResolveActiveAsync(forceRefresh: true, token);
                if (resolved is not { IsValidPair: true } || resolved.BuildId != finalInst.BuildId ||
                    !string.Equals(resolved.IdentityFingerprint, finalInst.IdentityFingerprint, StringComparison.Ordinal))
                    throw new InvalidOperationException("Resolved FFmpeg does not match the selected installation.");
            }
            catch
            {
                originalManifest.Save(installService.AppDataDir);
                installService.InvalidateCache();
                await installService.ResolveActiveAsync(forceRefresh: true, CancellationToken.None);
                throw;
            }
            onStage?.Invoke(FfmpegOperationStage.Completed, $"Activated FFmpeg {finalInst.ShortVersion}.");
            return new FfmpegUpdateResult(true, FfmpegOperationStage.Completed, $"Activated verified FFmpeg {finalInst.ShortVersion}. {comparison.Summary}", resolved, validation, comparison);
        }
        catch (OperationCanceledException)
        {
            onStage?.Invoke(FfmpegOperationStage.Failed, "FFmpeg download/validation cancelled. Previous working installation preserved.");
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, "Operation cancelled. Previous working FFmpeg installation preserved.", installService.GetCachedActive(), null, null);
        }
        catch (Exception ex)
        {
            RecordHistory(candidate, "UpdateFailed", false, ex.Message);
            onStage?.Invoke(FfmpegOperationStage.Failed, ex.Message);
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, $"FFmpeg update failed (previous working version preserved): {ex.Message}", installService.GetCachedActive(), null, null);
        }
        finally
        {
            if (Directory.Exists(stageRunDir))
                try { Directory.Delete(stageRunDir, true); } catch { }
        }
    }

    private void RecordHistory(FfmpegCandidate c, string action, bool ok, string summary)
    {
        try
        {
            var m = installService.LoadManifest();
            m.History.Add(new FfmpegHistoryEntry(DateTimeOffset.UtcNow, action, c.BuildId, c.Version, c.Provider, ok, summary));
            m.Save(installService.AppDataDir);
        }
        catch { }
    }

    private async Task StreamDownloadCheckedAsync(string url, string destPath, Action<double>? onProgress, CancellationToken token)
    {
        var currentUrl = url;
        HttpResponseMessage? resp = null;
        try
        {
            for (int redirects = 0; redirects < 5; redirects++)
            {
                if (!FfmpegCompatibilityService.IsApprovedDownloadUrl(currentUrl))
                    throw new InvalidOperationException($"Redirected to unapproved host: {currentUrl}");

                resp?.Dispose();
                resp = await http.GetAsync(currentUrl, HttpCompletionOption.ResponseHeadersRead, token);
                if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location != null)
                {
                    var next = resp.Headers.Location.IsAbsoluteUri
                        ? resp.Headers.Location.ToString()
                        : new Uri(new Uri(currentUrl), resp.Headers.Location).ToString();
                    currentUrl = next;
                    continue;
                }
                break;
            }

            if (resp == null) throw new IOException("No HTTP response received.");
            resp.EnsureSuccessStatusCode();

            var contentLength = resp.Content.Headers.ContentLength;
            if (contentLength.HasValue && contentLength.Value > MaxArchiveBytes)
                throw new InvalidOperationException($"FFmpeg archive exceeds maximum allowed size ({MaxArchiveBytes / (1024 * 1024)} MB).");

            await using var netStream = await resp.Content.ReadAsStreamAsync(token);
            await using var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await netStream.ReadAsync(buffer, token)) > 0)
            {
                total += read;
                if (total > MaxArchiveBytes)
                    throw new InvalidOperationException("FFmpeg archive exceeded streaming download size limit.");
                await fs.WriteAsync(buffer.AsMemory(0, read), token);
                if (contentLength is > 0)
                    onProgress?.Invoke(Math.Clamp(total * 100d / contentLength.Value, 0, 100));
            }
            if (total == 0)
                throw new IOException("Downloaded FFmpeg archive was empty.");
        }
        finally
        {
            resp?.Dispose();
        }
    }

    public static async Task ExtractArchiveSafelyAsync(string archivePath, string destDir, CancellationToken token)
    {
        var fullDest = Path.GetFullPath(destDir);
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(archivePath);
            if (zip.Entries.Count > MaxArchiveEntries)
                throw new InvalidOperationException("Archive contains too many entries.");
            long totalUncompressed = 0;
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                // Reject Unix symlinks stored in ZIP external attributes (0120000)
                if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                    throw new InvalidOperationException($"Symbolic link rejected in archive: {entry.FullName}");

                var norm = entry.FullName.Replace('\\', '/');
                if (norm.StartsWith('/') || norm.Contains("..", StringComparison.Ordinal) || norm.Contains(':'))
                    throw new InvalidOperationException($"Unsafe archive path rejected: {entry.FullName}");

                var target = Path.GetFullPath(Path.Combine(fullDest, norm));
                if (!target.StartsWith(fullDest + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                    !target.Equals(fullDest, StringComparison.Ordinal))
                    throw new InvalidOperationException($"Zip-slip path rejected: {entry.FullName}");

                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(target);
                    continue;
                }

                totalUncompressed += entry.Length;
                if (totalUncompressed > MaxArchiveBytes * 3)
                    throw new InvalidOperationException("Archive exceeded uncompressed safety ceiling.");

                var parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
                entry.ExtractToFile(target, overwrite: true);
            }
            return;
        }

        if (OperatingSystem.IsLinux() && (archivePath.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase) || archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)))
        {
            var tar = Tools.Find("tar") ?? throw new InvalidOperationException("tar utility is required to extract .tar.xz FFmpeg archives on Linux.");
            // List entries first and reject traversal/absolute paths
            using (var listProc = new Process { StartInfo = Tools.StartInfo(tar, ["-tf", archivePath]) })
            {
                listProc.Start();
                var listOut = await listProc.StandardOutput.ReadToEndAsync(token);
                await listProc.WaitForExitAsync(token);
                if (listProc.ExitCode != 0) throw new InvalidOperationException("Corrupt or unreadable tar archive.");
                foreach (var line in listOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (line.StartsWith('/') || line.Contains("..", StringComparison.Ordinal))
                        throw new InvalidOperationException($"Unsafe tar archive entry rejected: {line}");
                }
            }
            using var extProc = new Process { StartInfo = Tools.StartInfo(tar, ["-xf", archivePath, "-C", fullDest, "--no-same-owner"]) };
            extProc.Start();
            await extProc.WaitForExitAsync(token);
            if (extProc.ExitCode != 0) throw new InvalidOperationException("Failed to extract tar archive.");
            return;
        }

        throw new InvalidOperationException("Unsupported archive format.");
    }

    private static string? LocateBinDirectory(string extractedRoot)
    {
        var ffName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var fpName = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        foreach (var ff in Directory.EnumerateFiles(extractedRoot, ffName, SearchOption.AllDirectories))
        {
            var dir = Path.GetDirectoryName(ff);
            if (dir != null && File.Exists(Path.Combine(dir, fpName)))
                return dir;
        }
        return null;
    }

    private static void EnsureExecutableBits(params string[] paths)
    {
        if (OperatingSystem.IsWindows()) return;
        foreach (var p in paths)
        {
            if (!File.Exists(p)) continue;
            try
            {
                File.SetUnixFileMode(p,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            catch { }
        }
    }

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        foreach (var sub in Directory.EnumerateDirectories(sourceDir))
            CopyDirectory(sub, Path.Combine(destDir, Path.GetFileName(sub)));
    }

    private static string SanitizeId(string id)
        => System.Text.RegularExpressions.Regex.Replace(id ?? "build", @"[^a-zA-Z0-9\._-]+", "-").Trim('-');
}
