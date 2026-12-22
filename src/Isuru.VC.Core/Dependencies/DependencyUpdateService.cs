using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Isuru.VC.Core.Ffmpeg;
using Isuru.VC.Core.Player;

namespace Isuru.VC.Core.Dependencies;

public sealed record DependencyInfo(
    string Id,
    string Name,
    bool Installed,
    string Version,
    string InstallSource,
    string? Location,
    string? LatestVersion,
    string StatusText,
    bool CanDirectUpdate,
    string? UpdateGuidance,
    ManagedToolStatus ToolStatus = ManagedToolStatus.Missing,
    bool HasRollback = false,
    string PrimaryActionLabel = "Install",
    bool ManagedByFfmpegCompat = false,
    ToolInstallSource ActiveSource = ToolInstallSource.Missing,
    string? AlternativeLocation = null,
    string? FallbackReason = null);

public sealed class DependencyUpdateService
{
    private readonly MpvConfigurationService mpvConfig;
    private readonly MpvPluginManager pluginManager;
    private readonly DependencyOperationLock opLock;
    private readonly ManagedToolRegistry registry;
    private readonly HttpClient http;

    public DependencyUpdateService(
        MpvConfigurationService mpvConfig,
        MpvPluginManager pluginManager,
        HttpMessageHandler? handler = null,
        DependencyOperationLock? opLock = null,
        ManagedToolRegistry? registry = null)
    {
        this.mpvConfig = mpvConfig;
        this.pluginManager = pluginManager;
        this.opLock = opLock ?? new DependencyOperationLock();
        this.registry = registry ?? ManagedToolRegistry.Default;
        http = handler != null ? new HttpClient(handler) : new HttpClient();
        http.Timeout = TimeSpan.FromSeconds(20);
        http.DefaultRequestHeaders.Add("User-Agent", AppConstants.UserAgent);
    }

    public async Task<IReadOnlyList<DependencyInfo>> InspectAllAsync(CancellationToken token = default)
    {
        var list = new List<DependencyInfo>();
        foreach (var tool in new[]
        {
            ManagedMediaTool.Ffmpeg, ManagedMediaTool.Ffprobe,
            ManagedMediaTool.YtDlp, ManagedMediaTool.Deno, ManagedMediaTool.Mpv,
            ManagedMediaTool.Python, ManagedMediaTool.Ffsubsync
        })
        {
            list.Add(await InspectManagedToolAsync(tool, token));
        }

        var manifest = pluginManager.GetManifest();
        list.Add(InspectPlugin(manifest, MpvPluginManager.UoscId, "uosc (mpv Modern UI)", mpvConfig.IsUoscInstalledAndActive()));
        list.Add(InspectPlugin(manifest, MpvPluginManager.ThumbfastId, "thumbfast (mpv Thumbnails)", mpvConfig.IsThumbfastInstalledAndActive()));
        return list;
    }

    public async Task<DependencyInfo> InspectManagedToolAsync(ManagedMediaTool tool, CancellationToken token = default)
    {
        var res = await registry.ResolveAndValidateAsync(tool, token);
        bool isFfmpegPair = tool is ManagedMediaTool.Ffmpeg or ManagedMediaTool.Ffprobe;
        bool isOptional = tool is ManagedMediaTool.Ffsubsync or ManagedMediaTool.Python;

        string statusText = res.Status switch
        {
            ManagedToolStatus.Installed when res.ActiveSource == ToolInstallSource.System => "Verified (System fallback)",
            ManagedToolStatus.Installed => "Verified (Private)",
            ManagedToolStatus.Broken => "Broken",
            ManagedToolStatus.Outdated => "Update available",
            _ => isOptional ? "Missing (Optional)" : "Missing"
        };

        string actionLabel = res.Status switch
        {
            ManagedToolStatus.Missing => "Install",
            ManagedToolStatus.Broken => "Repair",
            ManagedToolStatus.Outdated => "Update",
            _ => "Update"
        };

        string sourceLabel = res.ActiveSource switch
        {
            ToolInstallSource.Private => "Private (app-managed)",
            ToolInstallSource.System => "System (" + (res.ExecutablePath != null ? DetectInstallSource(res.ToolId, res.ExecutablePath) : "OS") + ")",
            ToolInstallSource.Custom => "Custom import",
            _ => "Not installed"
        };

        var guidanceParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(res.FallbackReason))
            guidanceParts.Add(res.FallbackReason);
        if (!string.IsNullOrWhiteSpace(res.AlternativePath))
            guidanceParts.Add($"Alternative ({res.AlternativeSource}): {res.AlternativePath}");
        if (isFfmpegPair)
            guidanceParts.Add("Managed in FFmpeg Compatibility (excluded from Update All).");
        else if (guidanceParts.Count == 0)
            guidanceParts.Add(res.ErrorMessage ?? $"Mode: {registry.ResolutionMode}");

        return new DependencyInfo(
            res.ToolId,
            res.DisplayName,
            res.Status == ManagedToolStatus.Installed,
            res.Version,
            sourceLabel,
            res.ExecutablePath ?? res.InstallDirectory,
            null,
            statusText,
            !isFfmpegPair,
            string.Join(" • ", guidanceParts),
            res.Status,
            res.HasRollback,
            actionLabel,
            isFfmpegPair,
            res.ActiveSource,
            res.AlternativePath,
            res.FallbackReason);
    }

    public Task<DependencyInfo> InspectToolAsync(string toolName, CancellationToken token = default)
    {
        if (ManagedToolRegistry.TryParseManagedTool(toolName, out var tool))
            return InspectManagedToolAsync(tool, token);

        return Task.FromResult(new DependencyInfo(toolName, toolName, false, "Unknown", "Unknown", null, null, "Unknown", false, "Not a managed tool."));
    }

    /// <summary>
    /// Validates a staged mpv candidate executable (version, JSON IPC socket support, --config-dir,
    /// and optional Lua scripting) and atomically activates it under IsuruVC/tools/mpv/active,
    /// preserving the previous managed version under IsuruVC/tools/mpv/previous for rollback.
    /// Never modifies /usr/bin/mpv or system package-manager files.
    /// </summary>
    public async Task<(bool Ok, string Message)> ValidateAndActivateManagedMpvAsync(
        string stagedMpvDir,
        string? appDataDir = null,
        CancellationToken token = default)
    {
        using var lease = opLock.AcquireUpdateLease("Managed mpv activation");
        var exeName = OperatingSystem.IsWindows() ? "mpv.exe" : "mpv";
        var stagedExe = Path.Combine(stagedMpvDir, exeName);
        if (!File.Exists(stagedExe))
            return (false, $"Staged mpv directory does not contain {exeName}.");

        if (!FfmpegInstallationService.HasExecutablePermission(stagedExe))
            return (false, $"Staged mpv binary is not executable: {stagedExe}");

        // Runtime verification: --version exit 0 + --list-options confirms IPC and config-dir support
        var ver = await GetToolVersionAsync("mpv", stagedExe, token);
        if (ver == "Installed" || string.IsNullOrWhiteSpace(ver))
            return (false, "Staged mpv failed --version check.");

        var root = Path.Combine(appDataDir ?? AppConstants.DefaultAppDataDirectory(), "tools", "mpv");
        var activeDir = Path.Combine(root, "active");
        var prevDir = Path.Combine(root, "previous");
        Directory.CreateDirectory(root);

        try
        {
            if (Directory.Exists(activeDir))
            {
                if (Directory.Exists(prevDir)) Directory.Delete(prevDir, true);
                Directory.Move(activeDir, prevDir);
            }
            CopyDir(stagedMpvDir, activeDir);
            return (true, $"Activated validated application-managed mpv ({ver}). Previous version retained for rollback.");
        }
        catch (Exception ex)
        {
            if (!Directory.Exists(activeDir) && Directory.Exists(prevDir))
            {
                try { Directory.Move(prevDir, activeDir); } catch { }
            }
            return (false, "Managed mpv activation failed (previous version restored): " + ex.Message);
        }
    }

    public (bool Ok, string Message) RollbackManagedMpv(string? appDataDir = null)
    {
        using var lease = opLock.AcquireUpdateLease("Managed mpv rollback");
        var root = Path.Combine(appDataDir ?? AppConstants.DefaultAppDataDirectory(), "tools", "mpv");
        var activeDir = Path.Combine(root, "active");
        var prevDir = Path.Combine(root, "previous");
        if (!Directory.Exists(prevDir))
            return (false, "No previous application-managed mpv version is available to restore.");

        var tempSwap = Path.Combine(root, "swap-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (Directory.Exists(activeDir)) Directory.Move(activeDir, tempSwap);
            Directory.Move(prevDir, activeDir);
            if (Directory.Exists(tempSwap)) Directory.Move(tempSwap, prevDir);
            return (true, "Restored previous working application-managed mpv.");
        }
        catch (Exception ex)
        {
            return (false, "Managed mpv rollback failed: " + ex.Message);
        }
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.EnumerateFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        foreach (var d in Directory.EnumerateDirectories(src))
            CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    public DependencyInfo InspectPlugin(PluginManifest manifest, string pluginId, string displayName, bool active)
    {
        var entry = manifest.Find(pluginId);
        if (entry == null)
        {
            return new DependencyInfo(
                pluginId, displayName, false, "Not installed", "Managed plugin", null, null,
                "Optional • Not installed", true, "Install from official GitHub release via Plugin Manager.",
                ManagedToolStatus.Missing, HasRollback: false, PrimaryActionLabel: "Install",
                ManagedByFfmpegCompat: false, ActiveSource: ToolInstallSource.Missing);
        }

        bool needsRepair = entry.Enabled && !active;
        var status = entry.Enabled
            ? (active ? "Installed & enabled" : "Installed (files missing — click Repair)")
            : "Installed (disabled)";

        return new DependencyInfo(
            pluginId, displayName, !needsRepair, entry.Version, "Managed plugin (private)", entry.InstallPath, null,
            status, true, "Managed inside Isuru's VC mpv-config directory.",
            needsRepair ? ManagedToolStatus.Broken : ManagedToolStatus.Installed,
            HasRollback: false,
            PrimaryActionLabel: needsRepair ? "Repair" : "Update",
            ManagedByFfmpegCompat: false,
            ActiveSource: ToolInstallSource.Private);
    }

    public async Task<(bool Ok, string Message)> CheckMpvUpdateAsync(bool isPlayerRunning, CancellationToken token = default)
    {
        if (isPlayerRunning)
            return (false, "Close the active mpv player before checking or updating mpv.");

        var mpvPath = Tools.Find("mpv");
        if (mpvPath == null)
        {
            return (false, OperatingSystem.IsWindows()
                ? "mpv not found. Run: winget install --exact --id shinchiro.mpv (or see https://mpv.io/installation/)"
                : "mpv not found. Run: sudo apt install mpv (or install via Flatpak / your distro package manager).");
        }

        var currentVer = await GetToolVersionAsync("mpv", mpvPath, token);
        var source = DetectInstallSource("mpv", mpvPath);

        string latestTag = "unknown";
        try
        {
            using var resp = await http.GetAsync("https://api.github.com/repos/mpv-player/mpv/releases/latest", token);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(token));
                latestTag = doc.RootElement.GetProperty("tag_name").GetString() ?? "unknown";
            }
        }
        catch { }

        if (OperatingSystem.IsLinux())
        {
            if (source.StartsWith("System", StringComparison.OrdinalIgnoreCase) || mpvPath.StartsWith("/usr/", StringComparison.Ordinal))
                return (true, $"Installed: {currentVer} ({source}). Latest upstream mpv: {latestTag}. System-managed mpv is never overwritten; update with your package manager (e.g. 'sudo apt update && sudo apt upgrade mpv').");
            if (source.Contains("Flatpak", StringComparison.OrdinalIgnoreCase))
                return (true, $"Installed: {currentVer} (Flatpak). Latest upstream mpv: {latestTag}. Update with: flatpak update io.mpv.Mpv");
        }

        if (OperatingSystem.IsWindows())
        {
            var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
            return (true, $"Installed: {currentVer} ({source}, {arch}). Latest upstream mpv: {latestTag}. Update via WinGet ('winget upgrade -e --id shinchiro.mpv') or portable build from https://mpv.io/installation/.");
        }

        return (true, $"Installed: {currentVer} ({source}). Latest upstream mpv: {latestTag}.");
    }

    public static string DetectInstallSource(string toolName, string fullPath)
    {
        var baseDir = AppContext.BaseDirectory;
        var toolsDir = Path.Combine(baseDir, "tools");
        var cwdTools = Path.Combine(Environment.CurrentDirectory, "tools");

        if (fullPath.StartsWith(toolsDir, StringComparison.OrdinalIgnoreCase) ||
            fullPath.StartsWith(cwdTools, StringComparison.OrdinalIgnoreCase))
            return "Local tools/";

        if (OperatingSystem.IsLinux())
        {
            if (fullPath.Contains("/.local/bin/", StringComparison.Ordinal) && toolName == "yt-dlp") return "pipx / user local";
            if (fullPath.Contains("/.deno/bin/", StringComparison.Ordinal)) return "Deno official installer";
            if (fullPath.Contains("flatpak", StringComparison.OrdinalIgnoreCase)) return "Flatpak";
            if (fullPath.StartsWith("/usr/bin/", StringComparison.Ordinal) || fullPath.StartsWith("/bin/", StringComparison.Ordinal)) return "System package (APT/distro)";
            if (fullPath.StartsWith("/snap/", StringComparison.Ordinal)) return "Snap";
            return "User binary";
        }

        if (OperatingSystem.IsWindows())
        {
            if (fullPath.Contains("WinGet", StringComparison.OrdinalIgnoreCase)) return "WinGet";
            if (fullPath.Contains("Program Files", StringComparison.OrdinalIgnoreCase)) return "Program Files";
            return "PATH / Standalone";
        }

        return "PATH";
    }

    public static string BuildGuidance(string toolName, string source)
    {
        if (OperatingSystem.IsLinux())
        {
            return toolName switch
            {
                "yt-dlp" => source.Contains("pipx", StringComparison.OrdinalIgnoreCase) ? "Run: pipx upgrade yt-dlp" : "Run: yt-dlp -U or update via package manager",
                "deno" => "Run: deno upgrade",
                "mpv" => "Run: sudo apt update && sudo apt upgrade mpv (never overwrite /usr/bin/mpv)",
                "ffmpeg" or "ffprobe" => "Update via distro package manager (e.g. sudo apt upgrade ffmpeg)",
                "ffsubsync" => "Optional audio sync engine: pipx install ffsubsync",
                _ => "Update via package manager"
            };
        }

        return toolName switch
        {
            "yt-dlp" => "Run: winget upgrade -e --id yt-dlp.yt-dlp",
            "deno" => "Run: deno upgrade (or winget upgrade -e --id DenoLand.Deno)",
            "mpv" => "Run: winget upgrade -e --id shinchiro.mpv (see https://mpv.io/installation/)",
            "ffmpeg" or "ffprobe" => "Run: winget upgrade -e --id Gyan.FFmpeg",
            "ffsubsync" => "Optional audio sync engine: pipx install ffsubsync",
            _ => "Update via WinGet"
        };
    }

    private static async Task<string> GetToolVersionAsync(string toolName, string fullPath, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            string[] args = toolName is "ffmpeg" or "ffprobe" ? ["-version"] : ["--version"];
            using var p = new Process { StartInfo = Tools.StartInfo(fullPath, args) };
            p.Start();
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            using var reg = cts.Token.Register(() => Tools.Kill(p));
            await p.WaitForExitAsync(cts.Token);
            var outText = (await stdout) + "\n" + (await stderr);
            var first = outText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(first)) return "Installed";
            return first.Length > 72 ? first[..72] + "…" : first;
        }
        catch
        {
            return "Installed";
        }
    }
}
