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
        manifest.Save(installService.AppDataDir);

        installService.InvalidateCache();
        var active = await installService.ResolveActiveAsync(forceRefresh: true, token);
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
        manifest.Save(installService.AppDataDir);

        installService.InvalidateCache();
        var active = await installService.ResolveActiveAsync(forceRefresh: true, token);
        onStage?.Invoke(FfmpegOperationStage.Completed, $"Imported private FFmpeg {privateInst.ShortVersion}.");
        return new FfmpegUpdateResult(true, FfmpegOperationStage.Completed, $"Imported and activated private FFmpeg {privateInst.ShortVersion}.", active, valReport, null);
    }

    public async Task<FfmpegUpdateResult> SwitchToSystemFfmpegAsync(
        Action<FfmpegOperationStage, string>? onStage = null,
        CancellationToken token = default)
    {
        using var lease = opLock.AcquireUpdateLease("Switch to system FFmpeg");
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
        manifest.Save(installService.AppDataDir);

        installService.InvalidateCache();
        var active = await installService.ResolveActiveAsync(forceRefresh: true, token);
        onStage?.Invoke(FfmpegOperationStage.Completed, $"Active FFmpeg switched to System ({sys.ShortVersion}).");
        return new FfmpegUpdateResult(true, FfmpegOperationStage.Completed, $"Switched to verified system FFmpeg {sys.ShortVersion} ({sys.FfmpegPath}).", active, null, null);
    }

    public async Task<FfmpegUpdateResult> SwitchToPrivateFfmpegAsync(
        Action<FfmpegOperationStage, string>? onStage = null,
        CancellationToken token = default)
    {
        using var lease = opLock.AcquireUpdateLease("Switch to private FFmpeg");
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
            $"Switched active FFmpeg to private build {priv.ShortVersion}."));
        manifest.Save(installService.AppDataDir);

        installService.InvalidateCache();
        var active = await installService.ResolveActiveAsync(forceRefresh: true, token);
        onStage?.Invoke(FfmpegOperationStage.Completed, $"Active FFmpeg switched to Private ({priv.ShortVersion}).");
        return new FfmpegUpdateResult(true, FfmpegOperationStage.Completed, $"Switched to private FFmpeg {priv.ShortVersion}.", active, null, null);
    }

    public async Task<FfmpegUpdateResult> InstallOrUpdateSystemFfmpegAsync(
        Action<FfmpegOperationStage, string>? onStage = null,
        CancellationToken token = default)
    {
        using var lease = opLock.AcquireUpdateLease("Install/Update system FFmpeg");
        var pkgSvc = new SystemPackageManagerService();
        var pm = pkgSvc.DetectPackageManager();
        if (pm == SystemPackageManagerKind.None)
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, "No supported system package manager found on this OS.", installService.GetCachedActive(), null, null);

        onStage?.Invoke(FfmpegOperationStage.Downloading, $"Installing/updating system FFmpeg via {pm} (authorization prompt may appear)…");
        var res = await pkgSvc.InstallOrUpgradeToolAsync(ManagedMediaTool.Ffmpeg, upgradeOnly: false, token);
        if (!res.Success)
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, res.Message, installService.GetCachedActive(), null, null);

        onStage?.Invoke(FfmpegOperationStage.TestingExecutable, "Validating newly installed system FFmpeg + FFprobe pair…");
        var sys = await installService.ResolveSystemPairAsync(token);
        if (sys is not { IsValidPair: true })
            return new FfmpegUpdateResult(false, FfmpegOperationStage.Failed, "System package command succeeded, but paired ffmpeg + ffprobe could not be verified.", installService.GetCachedActive(), null, null);

        var manifest = installService.LoadManifest();
        manifest.PreferSystemFfmpeg = true;
        manifest.History.Add(new FfmpegHistoryEntry(DateTimeOffset.UtcNow, "SystemInstall", sys.BuildId, sys.ShortVersion, sys.InstallSource, true,
            $"Installed/updated system FFmpeg {sys.ShortVersion} via {pm}."));
        manifest.Save(installService.AppDataDir);

        installService.InvalidateCache();
        var active = await installService.ResolveActiveAsync(forceRefresh: true, token);
        onStage?.Invoke(FfmpegOperationStage.Completed, $"System FFmpeg {sys.ShortVersion} verified and active.");
        return new FfmpegUpdateResult(true, FfmpegOperationStage.Completed, $"System FFmpeg {sys.ShortVersion} installed via {pm} and activated.", active, null, null);
    }
}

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

    public async Task<FfmpegUpdateResult> DownloadTestAndActivateAsync(
        FfmpegCandidate candidate,
        FfmpegValidationReport? existingBaseline,
        bool testOnly = false,
        bool allowCapabilityRegression = false,
        Action<FfmpegOperationStage, string>? onStage = null,
        Action<double>? onDownloadProgress = null,
        CancellationToken token = default)
    {
        using var lease = opLock.AcquireUpdateLease($"FFmpeg update ({candidate.BuildId})");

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

            var manifest = installService.LoadManifest();
            if (!string.IsNullOrWhiteSpace(manifest.ActiveBuildId) && manifest.ActiveBuildId != uniqueBuildId)
                manifest.PreviousBuildId = manifest.ActiveBuildId;

            manifest.ManagedInstallations.RemoveAll(m => m.BuildId == uniqueBuildId);
            manifest.ManagedInstallations.Add(finalInst);

            // Keep active + previous + at most 1 extra managed build to avoid unbounded disk growth
            while (manifest.ManagedInstallations.Count > 3)
            {
                var oldest = manifest.ManagedInstallations
                    .FirstOrDefault(m => m.BuildId != uniqueBuildId && m.BuildId != manifest.PreviousBuildId);
                if (oldest == null) break;
                manifest.ManagedInstallations.Remove(oldest);
                try { if (Directory.Exists(oldest.DirectoryPath)) Directory.Delete(oldest.DirectoryPath, true); } catch { }
            }

            manifest.ActiveBuildId = uniqueBuildId;
            manifest.PreferSystemFfmpeg = false;
            manifest.LastCheckedAt = DateTimeOffset.UtcNow;
            manifest.History.Add(new FfmpegHistoryEntry(DateTimeOffset.UtcNow, "Activate", uniqueBuildId, finalInst.ShortVersion, candidate.Provider, true, comparison.Summary));
            manifest.Save(installService.AppDataDir);

            installService.InvalidateCache();
            var resolved = await installService.ResolveActiveAsync(forceRefresh: true, token);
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
