using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Isuru.VC.Core.Ffmpeg;
using Isuru.VC.Core.Player;

namespace Isuru.VC.Core.Dependencies;

public sealed record ManagedToolAsset(
    ManagedMediaTool Tool,
    string Version,
    string DownloadUrl,
    string? ExpectedSha256,
    string SourceLabel,
    string Channel = "stable");

public sealed record ManagedToolOperationResult(
    string ToolId,
    string DisplayName,
    bool Success,
    string Outcome, // "Installed", "Updated", "Repaired", "Already up to date", "Skipped", "Excluded", "Rolled back", "Failed", "Cancelled"
    string Version,
    string Message);

public sealed record UpdateAllProgress(
    int CompletedCount,
    int TotalCount,
    string CurrentToolName,
    double CurrentToolPercent,
    string StatusMessage);

public sealed record UpdateAllSummary(
    bool AllSucceeded,
    bool Cancelled,
    IReadOnlyList<ManagedToolOperationResult> Results,
    string SummaryText);

/// <summary>
/// Centralized private dependency installer, updater, repairer, and rollback engine for
/// yt-dlp, Deno, mpv, private Python, ffsubsync, uosc, and thumbfast.
///
/// HARD ARCHITECTURAL GUARANTEE:
/// UpdateAllNonFfmpegToolsAsync NEVER installs, updates, replaces, switches, rolls back,
/// or modifies FFmpeg or FFprobe. FFmpeg & FFprobe are controlled exclusively by
/// FfmpegUpdateService / FfmpegRollbackService.
/// </summary>
public sealed class ManagedDependencyInstaller
{
    private const long MaxToolDownloadBytes = 250L * 1024 * 1024;
    private const int MaxZipEntries = 15000; // standalone Python contains several thousand stdlib files

    public static readonly IReadOnlySet<string> ApprovedToolHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "raw.githubusercontent.com",
        "sourceforge.net",
        "downloads.sourceforge.net"
    };

    private readonly ManagedToolRegistry registry;
    private readonly MpvConfigurationService mpvConfig;
    private readonly MpvPluginManager pluginManager;
    private readonly DependencyOperationLock opLock;
    private readonly HttpClient http;
    private readonly Func<ManagedMediaTool, CancellationToken, Task<ManagedToolAsset?>>? customAssetResolver;

    public ManagedDependencyInstaller(
        ManagedToolRegistry registry,
        MpvConfigurationService mpvConfig,
        MpvPluginManager pluginManager,
        DependencyOperationLock opLock,
        HttpMessageHandler? handler = null,
        Func<ManagedMediaTool, CancellationToken, Task<ManagedToolAsset?>>? customAssetResolver = null)
    {
        this.registry = registry;
        this.mpvConfig = mpvConfig;
        this.pluginManager = pluginManager;
        this.opLock = opLock;
        this.customAssetResolver = customAssetResolver;
        http = handler != null
            ? new HttpClient(handler)
            : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        http.Timeout = TimeSpan.FromMinutes(10);
        http.DefaultRequestHeaders.Add("User-Agent", AppConstants.UserAgent);
    }

    public static bool IsApprovedToolUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) &&
           u.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
           ApprovedToolHosts.Contains(u.Host);

    /// <summary>
    /// Installs when missing, repairs when broken, updates when outdated, or reinstalls when forced.
    /// Never requires the tool to already exist!
    /// Explicitly rejects FFmpeg and FFprobe so they remain under Smart FFmpeg Compatibility Manager.
    /// </summary>
    public async Task<ManagedToolOperationResult> InstallOrUpdateAsync(
        ManagedMediaTool tool,
        bool forceReinstall = false,
        Action<double, string>? onProgress = null,
        CancellationToken token = default)
    {
        if (tool is ManagedMediaTool.Ffmpeg or ManagedMediaTool.Ffprobe)
        {
            return new ManagedToolOperationResult(
                ManagedToolRegistry.ToolId(tool),
                ManagedToolRegistry.DisplayName(tool),
                false,
                "Excluded",
                "",
                "FFmpeg and FFprobe are controlled exclusively by the Smart FFmpeg Compatibility Manager.");
        }

        using var lease = opLock.AcquireUpdateLease($"Install/Update {ManagedToolRegistry.DisplayName(tool)}");
        return await InstallOrUpdateCoreNoLockAsync(tool, forceReinstall, onProgress, token);
    }

    /// <summary>
    /// Top-level "Update All Tools" workflow.
    /// Strictly excludes FFmpeg and FFprobe at the core service level, respects dependency ordering
    /// (Python before ffsubsync; mpv before uosc/thumbfast), continues independent tools on partial failure,
    /// and never claims full success if any tool failed.
    /// </summary>
    public async Task<UpdateAllSummary> UpdateAllNonFfmpegToolsAsync(
        bool includeOptionalFfsubsync = false,
        Action<UpdateAllProgress>? onProgress = null,
        CancellationToken token = default)
    {
        using var lease = opLock.AcquireUpdateLease("Update All Tools");

        // Snapshot FFmpeg & FFprobe identity BEFORE Update All to guarantee invariance
        var ffBefore = FfmpegInstallationManifest.Load(registry.AppDataRoot).ActiveBuildId;

        var results = new List<ManagedToolOperationResult>();
        var plan = new List<string> { "yt-dlp", "deno", "mpv" };

        var ffsRes = await registry.ResolveAndValidateAsync(ManagedMediaTool.Ffsubsync, token);
        bool runFfsubsync = includeOptionalFfsubsync || ffsRes.Status != ManagedToolStatus.Missing;
        if (runFfsubsync)
        {
            plan.Add("python");
            plan.Add("ffsubsync");
        }

        var manifest = pluginManager.GetManifest();
        var uoscEntry = manifest.Find(MpvPluginManager.UoscId);
        var tfEntry = manifest.Find(MpvPluginManager.ThumbfastId);
        plan.Add("uosc");
        plan.Add("thumbfast");

        int total = plan.Count;
        int idx = 0;
        bool cancelled = false;

        foreach (var item in plan)
        {
            if (token.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            onProgress?.Invoke(new UpdateAllProgress(idx, total, item, 0, $"Processing {item} ({idx + 1}/{total})…"));
            ManagedToolOperationResult r;
            try
            {
                r = item switch
                {
                    "yt-dlp" => await InstallOrUpdateCoreNoLockAsync(ManagedMediaTool.YtDlp, false, (p, m) => onProgress?.Invoke(new UpdateAllProgress(idx, total, "yt-dlp", p, m)), token),
                    "deno" => await InstallOrUpdateCoreNoLockAsync(ManagedMediaTool.Deno, false, (p, m) => onProgress?.Invoke(new UpdateAllProgress(idx, total, "Deno", p, m)), token),
                    "mpv" => await InstallOrUpdateCoreNoLockAsync(ManagedMediaTool.Mpv, false, (p, m) => onProgress?.Invoke(new UpdateAllProgress(idx, total, "mpv", p, m)), token),
                    "python" => await InstallOrUpdateCoreNoLockAsync(ManagedMediaTool.Python, false, (p, m) => onProgress?.Invoke(new UpdateAllProgress(idx, total, "Private Python", p, m)), token),
                    "ffsubsync" => await InstallOrUpdateCoreNoLockAsync(ManagedMediaTool.Ffsubsync, false, (p, m) => onProgress?.Invoke(new UpdateAllProgress(idx, total, "ffsubsync", p, m)), token),
                    "uosc" => await UpdatePluginStepAsync(MpvPluginManager.UoscId, uoscEntry, true, token),
                    "thumbfast" => await UpdatePluginStepAsync(MpvPluginManager.ThumbfastId, tfEntry, false, token),
                    _ => new ManagedToolOperationResult(item, item, false, "Failed", "", "Unknown dependency item.")
                };
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                results.Add(new ManagedToolOperationResult(item, item, false, "Cancelled", "", "Cancelled by user."));
                break;
            }
            catch (Exception ex)
            {
                r = new ManagedToolOperationResult(item, item, false, "Failed", "", ex.Message);
            }

            results.Add(r);
            idx++;
            onProgress?.Invoke(new UpdateAllProgress(idx, total, r.DisplayName, 100, $"{r.DisplayName}: {r.Outcome}"));
        }

        // Explicitly append FFmpeg and FFprobe exclusion entries and assert invariance
        var ffAfter = FfmpegInstallationManifest.Load(registry.AppDataRoot).ActiveBuildId;
        if (!string.Equals(ffBefore, ffAfter, StringComparison.Ordinal))
            throw new InvalidOperationException("Invariant violation: FFmpeg active installation changed during Update All.");

        results.Add(new ManagedToolOperationResult("ffmpeg", "FFmpeg", true, "Excluded", "", "Managed exclusively by Smart FFmpeg Compatibility Manager."));
        results.Add(new ManagedToolOperationResult("ffprobe", "FFprobe", true, "Excluded", "", "Managed exclusively by Smart FFmpeg Compatibility Manager."));

        bool allOk = !cancelled && results.All(x => x.Success || x.Outcome is "Skipped" or "Excluded");
        var summaryLines = results.Select(x => $"{x.DisplayName} — {x.Outcome}{(string.IsNullOrWhiteSpace(x.Message) ? "" : $" ({x.Message})")}");
        var summaryText = string.Join(Environment.NewLine, summaryLines);
        return new UpdateAllSummary(allOk, cancelled, results, summaryText);
    }

    private async Task<ManagedToolOperationResult> UpdatePluginStepAsync(
        string pluginId, ManagedPluginEntry? existing, bool installIfMissingWhenMpvInstalled, CancellationToken token)
    {
        var name = pluginId == MpvPluginManager.UoscId ? "uosc" : "thumbfast";
        if (existing is { Enabled: false })
            return new ManagedToolOperationResult(pluginId, name, true, "Skipped", existing.Version, "Disabled by user.");

        if (existing == null && !installIfMissingWhenMpvInstalled)
            return new ManagedToolOperationResult(pluginId, name, true, "Skipped", "", "Optional plugin not installed.");

        // Ensure private mpv exists before installing/updating mpv plugins
        var mpvExe = registry.FindPrivateExecutable(ManagedMediaTool.Mpv);
        if (mpvExe == null && existing == null)
            return new ManagedToolOperationResult(pluginId, name, true, "Skipped", "", "Private mpv not installed yet.");

        try
        {
            var rel = await pluginManager.CheckLatestReleaseAsync(pluginId, token);
            if (existing != null && string.Equals(existing.Version, rel.Version, StringComparison.OrdinalIgnoreCase))
                return new ManagedToolOperationResult(pluginId, name, true, "Already up to date", existing.Version, "Current version verified.");

            var entry = pluginId == MpvPluginManager.UoscId
                ? await pluginManager.InstallOrUpdateUoscAsync(rel, token)
                : await pluginManager.InstallOrUpdateThumbfastAsync(rel, token);
            return new ManagedToolOperationResult(pluginId, name, true, existing == null ? "Installed" : "Updated", entry.Version, "Verified & activated.");
        }
        catch (Exception ex)
        {
            return new ManagedToolOperationResult(pluginId, name, false, "Failed", existing?.Version ?? "", ex.Message);
        }
    }

    private async Task<ManagedToolOperationResult> InstallOrUpdateCoreNoLockAsync(
        ManagedMediaTool tool,
        bool forceReinstall,
        Action<double, string>? onProgress,
        CancellationToken token)
    {
        registry.EnsureDirectoryStructure();
        var id = ManagedToolRegistry.ToolId(tool);
        var name = ManagedToolRegistry.DisplayName(tool);

        if (tool == ManagedMediaTool.Ffsubsync)
            return await InstallOrUpdateFfsubsyncCoreAsync(forceReinstall, onProgress, token);

        var current = await registry.ResolveAndValidateAsync(tool, token);
        bool wasMissing = current.Status == ManagedToolStatus.Missing;
        bool wasBroken = current.Status == ManagedToolStatus.Broken;

        onProgress?.Invoke(5, $"Checking official upstream release for {name}…");
        var asset = customAssetResolver != null
            ? await customAssetResolver(tool, token)
            : await DiscoverOfficialAssetAsync(tool, token);

        if (asset == null)
        {
            var reason = tool == ManagedMediaTool.Mpv && OperatingSystem.IsLinux()
                ? "No official portable Linux mpv archive is published upstream for this architecture. You can import a compatible portable mpv bundle (e.g., AppImage) via 'Import private mpv' without falling back to system /usr/bin/mpv."
                : $"No compatible official {name} build was found for {RuntimeInformation.OSDescription} / {RuntimeInformation.ProcessArchitecture}.";
            return new ManagedToolOperationResult(id, name, false, "Failed", current.Version, reason);
        }

        if (!forceReinstall && current.Status == ManagedToolStatus.Installed &&
            current.Version.Contains(asset.Version.TrimStart('v'), StringComparison.OrdinalIgnoreCase))
        {
            return new ManagedToolOperationResult(id, name, true, "Already up to date", current.Version, $"Already running {asset.Version}.");
        }

        if (!IsApprovedToolUrl(asset.DownloadUrl))
            return new ManagedToolOperationResult(id, name, false, "Failed", current.Version, "Rejected unapproved download host.");

        var stageRoot = registry.StagingDir(tool);
        Directory.CreateDirectory(stageRoot);
        var stageDir = Path.Combine(stageRoot, $"{id}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);

        try
        {
            var fileName = Path.GetFileName(new Uri(asset.DownloadUrl).AbsolutePath);
            if (string.IsNullOrWhiteSpace(fileName)) fileName = id + ".bin";
            var dlPath = Path.Combine(stageDir, fileName);

            onProgress?.Invoke(15, $"Downloading {name} {asset.Version}…");
            await StreamDownloadCheckedAsync(asset.DownloadUrl, dlPath, p => onProgress?.Invoke(15 + p * 0.55, $"Downloading {name} ({p:0}%)…"), token);

            onProgress?.Invoke(72, $"Verifying SHA-256 checksum for {name}…");
            var actualSha = FfmpegInstallationService.ComputeFileSha256(dlPath);
            if (!string.IsNullOrWhiteSpace(asset.ExpectedSha256) &&
                !string.Equals(actualSha, asset.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return new ManagedToolOperationResult(id, name, false, "Failed", current.Version,
                    $"SHA-256 checksum mismatch for {name}. Previous installation preserved.");
            }

            var payloadDir = Path.Combine(stageDir, "payload");
            Directory.CreateDirectory(payloadDir);

            onProgress?.Invoke(80, $"Extracting and validating {name}…");
            if (fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase))
            {
                await ExtractArchiveSafelyAsync(dlPath, payloadDir, token);
            }
            else
            {
                var targetName = ManagedToolRegistry.CandidateExecutableNames(tool).First();
                var targetFile = Path.Combine(payloadDir, targetName);
                File.Move(dlPath, targetFile, overwrite: true);
                EnsureExecutableIfUnix(targetFile);
            }

            var stagedExe = LocateToolExecutableInPayload(tool, payloadDir);
            if (stagedExe == null)
                return new ManagedToolOperationResult(id, name, false, "Failed", current.Version, $"Downloaded package did not contain a valid {name} executable.");

            EnsureExecutableIfUnix(stagedExe);
            var (archOk, archErr) = ManagedToolRegistry.ValidateBinaryArchitecture(stagedExe);
            if (!archOk)
                return new ManagedToolOperationResult(id, name, false, "Failed", current.Version, archErr ?? "Architecture validation failed.");

            var (verOk, verLine, verErr) = await registry.ProbeToolVersionAsync(tool, stagedExe, token);
            if (!verOk)
                return new ManagedToolOperationResult(id, name, false, "Failed", current.Version, verErr ?? "Staged binary failed --version validation.");

            // Write metadata & atomically activate with previous-version backup
            onProgress?.Invoke(92, $"Activating private {name}…");
            var rootPayload = DetermineActivationRoot(payloadDir, stagedExe);
            var relExe = Path.GetRelativePath(rootPayload, stagedExe);
            var meta = new PrivateToolMetadata(id, asset.Version, asset.SourceLabel, asset.Channel,
                RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), relExe,
                FfmpegInstallationService.ComputeFileSha256(stagedExe), DateTimeOffset.UtcNow);
            File.WriteAllText(Path.Combine(rootPayload, "tool-meta.json"), JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));

            ActivateDirectoryAtomically(tool, rootPayload);

            var outcome = wasMissing ? "Installed" : wasBroken ? "Repaired" : "Updated";
            onProgress?.Invoke(100, $"{name} {outcome.ToLowerInvariant()} ({verLine}).");
            return new ManagedToolOperationResult(id, name, true, outcome, verLine, $"{outcome} into private tools store.");
        }
        catch (OperationCanceledException)
        {
            return new ManagedToolOperationResult(id, name, false, "Cancelled", current.Version, "Installation cancelled. Previous version preserved.");
        }
        catch (Exception ex)
        {
            return new ManagedToolOperationResult(id, name, false, "Failed", current.Version, ex.Message);
        }
        finally
        {
            if (Directory.Exists(stageDir)) try { Directory.Delete(stageDir, true); } catch { }
        }
    }

    private async Task<ManagedToolOperationResult> InstallOrUpdateFfsubsyncCoreAsync(
        bool forceReinstall,
        Action<double, string>? onProgress,
        CancellationToken token)
    {
        var current = await registry.ResolveAndValidateAsync(ManagedMediaTool.Ffsubsync, token);
        bool wasMissing = current.Status == ManagedToolStatus.Missing;
        bool wasBroken = current.Status == ManagedToolStatus.Broken;

        // 1. Ensure private Python runtime exists (install automatically if missing; NEVER use system Python/pip/pipx!)
        var pyRes = await registry.ResolveAndValidateAsync(ManagedMediaTool.Python, token);
        if (pyRes.Status != ManagedToolStatus.Installed)
        {
            onProgress?.Invoke(10, "Installing private Python runtime required by ffsubsync…");
            var pyInstall = await InstallOrUpdateCoreNoLockAsync(ManagedMediaTool.Python, false, (p, m) => onProgress?.Invoke(10 + p * 0.4, m), token);
            if (!pyInstall.Success)
                return new ManagedToolOperationResult("ffsubsync", "ffsubsync", false, "Failed", current.Version,
                    "Private Python installation failed (required for ffsubsync): " + pyInstall.Message);
            pyRes = await registry.ResolveAndValidateAsync(ManagedMediaTool.Python, token);
        }

        if (string.IsNullOrWhiteSpace(pyRes.ExecutablePath))
            return new ManagedToolOperationResult("ffsubsync", "ffsubsync", false, "Failed", current.Version, "Private Python executable unavailable.");

        // 2. Create isolated private Python virtual environment under IsuruVC/tools/ffsubsync/environments/<stamp>
        var envDir = Path.Combine(registry.FfsubsyncEnvsDir, $"env-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6]}");
        try
        {
            onProgress?.Invoke(55, "Creating isolated private Python environment for ffsubsync…");
            var venvRes = await RunPrivateProcessAsync(pyRes.ExecutablePath, ["-m", "venv", envDir], TimeSpan.FromMinutes(2), token);
            if (venvRes.ExitCode != 0)
                throw new InvalidOperationException("Failed to create private Python venv: " + venvRes.Stderr);

            var envBin = OperatingSystem.IsWindows() ? Path.Combine(envDir, "Scripts") : Path.Combine(envDir, "bin");
            var envPy = Path.Combine(envBin, OperatingSystem.IsWindows() ? "python.exe" : "python");
            var envFfs = Path.Combine(envBin, OperatingSystem.IsWindows() ? "ffsubsync.exe" : "ffsubsync");

            onProgress?.Invoke(70, "Installing ffsubsync into private environment…");
            var pipRes = await RunPrivateProcessAsync(envPy, ["-m", "pip", "install", "--upgrade", "ffsubsync"], TimeSpan.FromMinutes(6), token);
            if (pipRes.ExitCode != 0 || !File.Exists(envFfs))
                throw new InvalidOperationException("Private pip install ffsubsync failed: " + FirstLine(pipRes.Stderr));

            EnsureExecutableIfUnix(envFfs);
            onProgress?.Invoke(90, "Validating private ffsubsync installation…");
            var (verOk, verLine, verErr) = await registry.ProbeToolVersionAsync(ManagedMediaTool.Ffsubsync, envFfs, token);
            if (!verOk)
                throw new InvalidOperationException(verErr ?? "ffsubsync --version failed.");

            var prevState = registry.ReadFfsubsyncActiveState();
            registry.SaveFfsubsyncActiveState(new ManagedToolRegistry.FfsubsyncActiveState(
                envDir, prevState?.ActiveEnvDir, verLine, DateTimeOffset.UtcNow));

            var outcome = wasMissing ? "Installed" : wasBroken ? "Repaired" : "Updated";
            onProgress?.Invoke(100, $"ffsubsync {outcome.ToLowerInvariant()} ({verLine}).");
            return new ManagedToolOperationResult("ffsubsync", "ffsubsync", true, outcome, verLine, "Installed inside isolated private Python environment (FFmpeg untouched).");
        }
        catch (OperationCanceledException)
        {
            if (Directory.Exists(envDir)) try { Directory.Delete(envDir, true); } catch { }
            return new ManagedToolOperationResult("ffsubsync", "ffsubsync", false, "Cancelled", current.Version, "ffsubsync installation cancelled.");
        }
        catch (Exception ex)
        {
            if (Directory.Exists(envDir)) try { Directory.Delete(envDir, true); } catch { }
            return new ManagedToolOperationResult("ffsubsync", "ffsubsync", false, "Failed", current.Version, ex.Message);
        }
    }

    public ManagedToolOperationResult RollbackTool(ManagedMediaTool tool)
    {
        if (tool is ManagedMediaTool.Ffmpeg or ManagedMediaTool.Ffprobe)
            return new ManagedToolOperationResult(ManagedToolRegistry.ToolId(tool), ManagedToolRegistry.DisplayName(tool), false, "Excluded", "", "Use Smart FFmpeg Compatibility Manager to roll back FFmpeg.");

        using var lease = opLock.AcquireUpdateLease($"Rollback {ManagedToolRegistry.DisplayName(tool)}");
        var id = ManagedToolRegistry.ToolId(tool);
        var name = ManagedToolRegistry.DisplayName(tool);

        if (tool == ManagedMediaTool.Ffsubsync)
        {
            var st = registry.ReadFfsubsyncActiveState();
            if (st == null || string.IsNullOrWhiteSpace(st.PreviousEnvDir) || !Directory.Exists(st.PreviousEnvDir))
                return new ManagedToolOperationResult(id, name, false, "Failed", "", "No previous ffsubsync environment available.");
            registry.SaveFfsubsyncActiveState(new ManagedToolRegistry.FfsubsyncActiveState(st.PreviousEnvDir, st.ActiveEnvDir, st.Version, DateTimeOffset.UtcNow));
            return new ManagedToolOperationResult(id, name, true, "Rolled back", st.Version ?? "", "Restored previous private ffsubsync environment.");
        }

        var active = registry.ActiveDir(tool);
        var prev = registry.PreviousDir(tool);
        if (!Directory.Exists(prev) || !Directory.EnumerateFileSystemEntries(prev).Any())
            return new ManagedToolOperationResult(id, name, false, "Failed", "", $"No previous private {name} version available.");

        var swap = Path.Combine(registry.ToolRoot(tool), "swap-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (Directory.Exists(active)) Directory.Move(active, swap);
            Directory.Move(prev, active);
            if (Directory.Exists(swap)) Directory.Move(swap, prev);
            return new ManagedToolOperationResult(id, name, true, "Rolled back", "", $"Restored previous private {name} version.");
        }
        catch (Exception ex)
        {
            if (!Directory.Exists(active) && Directory.Exists(swap)) try { Directory.Move(swap, active); } catch { }
            return new ManagedToolOperationResult(id, name, false, "Failed", "", "Rollback failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Imports a local binary or directory into the private managed store after validation
    /// (supports portable offline installation and isolated automated testing without referencing system paths).
    /// </summary>
    public async Task<ManagedToolOperationResult> ImportLocalBinaryAsync(
        ManagedMediaTool tool,
        string sourceExeOrDir,
        string sourceLabel = "Private import",
        CancellationToken token = default)
    {
        using var lease = opLock.AcquireUpdateLease($"Import private {ManagedToolRegistry.DisplayName(tool)}");
        registry.EnsureDirectoryStructure();
        var id = ManagedToolRegistry.ToolId(tool);
        var name = ManagedToolRegistry.DisplayName(tool);

        var stageDir = Path.Combine(registry.StagingDir(tool), "import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stageDir);
        try
        {
            if (Directory.Exists(sourceExeOrDir))
                CopyDirectory(sourceExeOrDir, stageDir);
            else if (File.Exists(sourceExeOrDir))
            {
                var targetName = ManagedToolRegistry.CandidateExecutableNames(tool).First();
                var dst = Path.Combine(stageDir, targetName);
                File.Copy(sourceExeOrDir, dst, overwrite: true);
                EnsureExecutableIfUnix(dst);
            }
            else
                return new ManagedToolOperationResult(id, name, false, "Failed", "", "Source path does not exist.");

            var exe = LocateToolExecutableInPayload(tool, stageDir);
            if (exe == null)
                return new ManagedToolOperationResult(id, name, false, "Failed", "", $"No valid {name} executable found in source.");

            EnsureExecutableIfUnix(exe);
            var (archOk, archErr) = ManagedToolRegistry.ValidateBinaryArchitecture(exe);
            if (!archOk) return new ManagedToolOperationResult(id, name, false, "Failed", "", archErr ?? "Architecture mismatch.");

            var (verOk, verLine, verErr) = await registry.ProbeToolVersionAsync(tool, exe, token);
            if (!verOk) return new ManagedToolOperationResult(id, name, false, "Failed", "", verErr ?? "Version check failed.");

            var rel = Path.GetRelativePath(stageDir, exe);
            var meta = new PrivateToolMetadata(id, verLine, sourceLabel, "imported",
                RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), rel,
                FfmpegInstallationService.ComputeFileSha256(exe), DateTimeOffset.UtcNow);
            File.WriteAllText(Path.Combine(stageDir, "tool-meta.json"), JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));

            ActivateDirectoryAtomically(tool, stageDir);
            return new ManagedToolOperationResult(id, name, true, "Installed", verLine, $"Imported into private store ({sourceLabel}).");
        }
        finally
        {
            if (Directory.Exists(stageDir)) try { Directory.Delete(stageDir, true); } catch { }
        }
    }

    public async Task<ManagedToolAsset?> DiscoverOfficialAssetAsync(ManagedMediaTool tool, CancellationToken token)
    {
        bool win = OperatingSystem.IsWindows();
        bool linux = OperatingSystem.IsLinux();
        var arch = RuntimeInformation.ProcessArchitecture;

        if (tool == ManagedMediaTool.YtDlp)
        {
            using var resp = await http.GetAsync("https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest", token);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(token));
            var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "latest";
            var wantAsset = (win, arch) switch
            {
                (true, Architecture.Arm64) => "yt-dlp_arm64.exe",
                (true, _) => "yt-dlp.exe",
                (false, Architecture.Arm64) => "yt-dlp_linux_aarch64",
                _ => "yt-dlp_linux"
            };
            string? url = null, shaUrl = null, digest = null;
            foreach (var a in doc.RootElement.GetProperty("assets").EnumerateArray())
            {
                var n = a.GetProperty("name").GetString() ?? "";
                var u = a.GetProperty("browser_download_url").GetString();
                if (n.Equals(wantAsset, StringComparison.OrdinalIgnoreCase))
                {
                    url = u;
                    if (a.TryGetProperty("digest", out var d) && d.GetString() is { } ds && ds.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        digest = ds["sha256:".Length..].ToLowerInvariant();
                }
                else if (n.Equals("SHA2-256SUMS", StringComparison.OrdinalIgnoreCase))
                {
                    shaUrl = u;
                }
            }
            if (string.IsNullOrWhiteSpace(digest) && !string.IsNullOrWhiteSpace(shaUrl) && IsApprovedToolUrl(shaUrl))
                digest = await TryFetchChecksumFromListAsync(shaUrl, wantAsset, token);
            return string.IsNullOrWhiteSpace(url) ? null : new ManagedToolAsset(tool, tag, url, digest, "Official yt-dlp GitHub Release");
        }

        if (tool == ManagedMediaTool.Deno)
        {
            using var resp = await http.GetAsync("https://api.github.com/repos/denoland/deno/releases/latest", token);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(token));
            var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "latest";
            var wantAsset = (win, arch) switch
            {
                (true, Architecture.Arm64) => "deno-aarch64-pc-windows-msvc.zip",
                (true, _) => "deno-x86_64-pc-windows-msvc.zip",
                (false, Architecture.Arm64) => "deno-aarch64-unknown-linux-gnu.zip",
                _ => "deno-x86_64-unknown-linux-gnu.zip"
            };
            foreach (var a in doc.RootElement.GetProperty("assets").EnumerateArray())
            {
                var n = a.GetProperty("name").GetString() ?? "";
                if (!n.Equals(wantAsset, StringComparison.OrdinalIgnoreCase)) continue;
                var u = a.GetProperty("browser_download_url").GetString();
                string? digest = null;
                if (a.TryGetProperty("digest", out var d) && d.GetString() is { } ds && ds.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    digest = ds["sha256:".Length..].ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(u))
                    return new ManagedToolAsset(tool, tag, u, digest, "Official Deno GitHub Release");
            }
            return null;
        }

        if (tool == ManagedMediaTool.Mpv)
        {
            if (win)
            {
                // Official Windows portable builds referenced by https://mpv.io/installation/ (zhongfly / shinchiro)
                using var resp = await http.GetAsync("https://api.github.com/repos/zhongfly/mpv-winbuild/releases/latest", token);
                if (!resp.IsSuccessStatusCode) return null;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(token));
                var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "latest";
                var archToken = arch == Architecture.Arm64 ? "aarch64" : "x86_64";
                foreach (var a in doc.RootElement.GetProperty("assets").EnumerateArray())
                {
                    var n = a.GetProperty("name").GetString() ?? "";
                    if (n.StartsWith("mpv-", StringComparison.OrdinalIgnoreCase) &&
                        n.Contains(archToken, StringComparison.OrdinalIgnoreCase) &&
                        n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                        !n.Contains("dev", StringComparison.OrdinalIgnoreCase))
                    {
                        var u = a.GetProperty("browser_download_url").GetString();
                        string? digest = null;
                        if (a.TryGetProperty("digest", out var d) && d.GetString() is { } ds && ds.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                            digest = ds["sha256:".Length..].ToLowerInvariant();
                        if (!string.IsNullOrWhiteSpace(u))
                            return new ManagedToolAsset(tool, tag, u, digest, "Official Windows Portable mpv");
                    }
                }
            }
            return null;
        }

        if (tool == ManagedMediaTool.Python)
        {
            using var resp = await http.GetAsync("https://api.github.com/repos/astral-sh/python-build-standalone/releases/latest", token);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(token));
            var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "latest";
            var triple = (win, linux, arch) switch
            {
                (true, _, Architecture.Arm64) => "aarch64-pc-windows-msvc-install_only_stripped.tar.gz",
                (true, _, _) => "x86_64-pc-windows-msvc-install_only_stripped.tar.gz",
                (_, true, Architecture.Arm64) => "aarch64-unknown-linux-gnu-install_only_stripped.tar.gz",
                _ => "x86_64-unknown-linux-gnu-install_only_stripped.tar.gz"
            };
            // Prefer Python 3.12 standalone for broadest ffsubsync/webrtcvad wheel compatibility
            string? url = null, sha = null;
            foreach (var a in doc.RootElement.GetProperty("assets").EnumerateArray())
            {
                var n = a.GetProperty("name").GetString() ?? "";
                if (n.StartsWith("cpython-3.12.", StringComparison.OrdinalIgnoreCase) && n.EndsWith(triple, StringComparison.OrdinalIgnoreCase))
                {
                    url = a.GetProperty("browser_download_url").GetString();
                    if (a.TryGetProperty("digest", out var d) && d.GetString() is { } ds && ds.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        sha = ds["sha256:".Length..].ToLowerInvariant();
                    break;
                }
            }
            return string.IsNullOrWhiteSpace(url) ? null : new ManagedToolAsset(tool, tag, url, sha, "Official python-build-standalone");
        }

        return null;
    }

    private async Task<string?> TryFetchChecksumFromListAsync(string url, string assetName, CancellationToken token)
    {
        try
        {
            var text = await http.GetStringAsync(url, token);
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = Regex.Split(line.Trim(), @"\s+");
                if (parts.Length >= 2 && parts[0].Length == 64 && parts[1].TrimStart('*').Equals(assetName, StringComparison.OrdinalIgnoreCase))
                    return parts[0].ToLowerInvariant();
            }
        }
        catch { }
        return null;
    }

    private void ActivateDirectoryAtomically(ManagedMediaTool tool, string stagedPayloadDir)
    {
        var active = registry.ActiveDir(tool);
        var prev = registry.PreviousDir(tool);
        var stagedCopy = Path.Combine(registry.ToolRoot(tool), "incoming-" + Guid.NewGuid().ToString("N"));
        CopyDirectory(stagedPayloadDir, stagedCopy);

        try
        {
            if (Directory.Exists(active))
            {
                if (Directory.Exists(prev)) Directory.Delete(prev, true);
                Directory.Move(active, prev);
            }
            Directory.Move(stagedCopy, active);
        }
        catch
        {
            if (!Directory.Exists(active) && Directory.Exists(prev))
                try { Directory.Move(prev, active); } catch { }
            if (Directory.Exists(stagedCopy))
                try { Directory.Delete(stagedCopy, true); } catch { }
            throw;
        }
    }

    private async Task StreamDownloadCheckedAsync(string url, string destPath, Action<double>? onProgress, CancellationToken token)
    {
        var currentUrl = url;
        HttpResponseMessage? resp = null;
        try
        {
            for (int r = 0; r < 6; r++)
            {
                if (!IsApprovedToolUrl(currentUrl))
                    throw new InvalidOperationException($"Redirected to unapproved host: {currentUrl}");

                resp?.Dispose();
                resp = await http.GetAsync(currentUrl, HttpCompletionOption.ResponseHeadersRead, token);
                if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location != null)
                {
                    currentUrl = resp.Headers.Location.IsAbsoluteUri
                        ? resp.Headers.Location.ToString()
                        : new Uri(new Uri(currentUrl), resp.Headers.Location).ToString();
                    continue;
                }
                break;
            }
            if (resp == null) throw new IOException("No HTTP response received.");
            resp.EnsureSuccessStatusCode();

            var contentLength = resp.Content.Headers.ContentLength;
            if (contentLength is > MaxToolDownloadBytes)
                throw new InvalidOperationException($"Download exceeds safety limit ({MaxToolDownloadBytes / (1024 * 1024)} MB).");

            await using var net = await resp.Content.ReadAsStreamAsync(token);
            await using var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
            var buf = new byte[81920];
            long total = 0;
            int n;
            while ((n = await net.ReadAsync(buf, token)) > 0)
            {
                total += n;
                if (total > MaxToolDownloadBytes)
                    throw new InvalidOperationException("Download exceeded streaming byte limit.");
                await fs.WriteAsync(buf.AsMemory(0, n), token);
                if (contentLength is > 0)
                    onProgress?.Invoke(Math.Clamp(total * 100d / contentLength.Value, 0, 100));
            }
            if (total == 0) throw new IOException("Downloaded file was empty.");
        }
        finally { resp?.Dispose(); }
    }

    public static async Task ExtractArchiveSafelyAsync(string archivePath, string destDir, CancellationToken token)
    {
        var fullDest = Path.GetFullPath(destDir);
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(archivePath);
            if (zip.Entries.Count > MaxZipEntries)
                throw new InvalidOperationException("Archive contains too many entries.");
            long total = 0;
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                    throw new InvalidOperationException($"Symlink rejected in archive: {entry.FullName}");
                var norm = entry.FullName.Replace('\\', '/');
                if (norm.StartsWith('/') || norm.Contains("..", StringComparison.Ordinal) || norm.Contains(':'))
                    throw new InvalidOperationException($"Unsafe archive path rejected: {entry.FullName}");
                var target = Path.GetFullPath(Path.Combine(fullDest, norm));
                if (!target.StartsWith(fullDest + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !target.Equals(fullDest, StringComparison.Ordinal))
                    throw new InvalidOperationException($"Zip-slip rejected: {entry.FullName}");
                if (string.IsNullOrEmpty(entry.Name)) { Directory.CreateDirectory(target); continue; }
                total += entry.Length;
                if (total > MaxToolDownloadBytes * 4) throw new InvalidOperationException("Archive exceeded uncompressed safety limit.");
                var parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
                entry.ExtractToFile(target, overwrite: true);
            }
            return;
        }

        if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || archivePath.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase))
        {
            var tar = SystemUtilityResolver.Find("tar") ?? throw new InvalidOperationException("System 'tar' utility is required to extract tar archives.");
            using (var listProc = new Process { StartInfo = Tools.StartInfo(tar, ["-tf", archivePath]) })
            {
                listProc.Start();
                var listOut = await listProc.StandardOutput.ReadToEndAsync(token);
                await listProc.WaitForExitAsync(token);
                if (listProc.ExitCode != 0) throw new InvalidOperationException("Corrupt tar archive.");
                foreach (var line in listOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (line.StartsWith('/') || line.Contains("..", StringComparison.Ordinal))
                        throw new InvalidOperationException($"Unsafe tar entry rejected: {line}");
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

    private static string? LocateToolExecutableInPayload(ManagedMediaTool tool, string payloadDir)
    {
        foreach (var candidate in ManagedToolRegistry.CandidateExecutableNames(tool))
        {
            var direct = Path.Combine(payloadDir, candidate);
            if (File.Exists(direct)) return direct;
            var match = Directory.EnumerateFiles(payloadDir, candidate, SearchOption.AllDirectories).FirstOrDefault();
            if (match != null) return match;
        }
        return null;
    }

    private static string DetermineActivationRoot(string payloadDir, string stagedExe)
    {
        // If archive unpacked into a single top-level folder (like python/), keep that clean root
        var topDirs = Directory.GetDirectories(payloadDir);
        var topFiles = Directory.GetFiles(payloadDir);
        if (topFiles.Length == 0 && topDirs.Length == 1 && stagedExe.StartsWith(topDirs[0], StringComparison.OrdinalIgnoreCase))
            return topDirs[0];
        return payloadDir;
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> RunPrivateProcessAsync(string exe, string[] args, TimeSpan timeout, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        var psi = Tools.StartInfo(exe, args);
        registry.ConfigureChildProcessEnvironment(psi);
        using var p = new Process { StartInfo = psi };
        p.Start();
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using var reg = cts.Token.Register(() => Tools.Kill(p));
        await p.WaitForExitAsync(cts.Token);
        return (p.ExitCode, await stdout, await stderr);
    }

    private static void EnsureExecutableIfUnix(string path)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(path)) return;
        try
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        }
        catch { }
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.EnumerateFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        foreach (var d in Directory.EnumerateDirectories(src))
            CopyDirectory(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    private static string FirstLine(string text)
        => (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
}
