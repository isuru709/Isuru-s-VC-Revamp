using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Isuru.VC.Core.Ffmpeg;

namespace Isuru.VC.Core.Dependencies;

public enum ManagedMediaTool
{
    Ffmpeg,
    Ffprobe,
    YtDlp,
    Deno,
    Mpv,
    Python,
    Ffsubsync
}

public enum ManagedToolStatus
{
    Missing,
    Installed,
    Broken,
    Outdated
}

public sealed record ManagedToolResolution(
    ManagedMediaTool Tool,
    string ToolId,
    string DisplayName,
    ManagedToolStatus Status,
    string? ExecutablePath,
    string Version,
    string Architecture,
    string Sha256,
    string InstallDirectory,
    bool HasRollback,
    string? ErrorMessage);

public sealed record PrivateToolMetadata(
    string ToolId,
    string Version,
    string Source,
    string Channel,
    string Architecture,
    string ExecutableRelativePath,
    string Sha256,
    DateTimeOffset InstalledAt);

/// <summary>
/// Separate resolver strictly for legitimate OS diagnostic and platform utilities
/// (never resolves managed media applications such as ffmpeg, ffprobe, yt-dlp, deno, mpv, python, ffsubsync).
/// </summary>
public static class SystemUtilityResolver
{
    public static readonly IReadOnlySet<string> AllowedSystemUtilities = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "nvidia-smi",
        "lspci",
        "vainfo",
        "notify-send",
        "xdg-open",
        "explorer",
        "explorer.exe",
        "tar",
        "secret-tool",
        "pkexec",
        "powershell",
        "pwsh",
        "id",
        "groups",
        "dpkg",
        "rpm",
        "pacman"
    };

    public static bool IsAllowedSystemUtility(string name) => AllowedSystemUtilities.Contains(name.Trim());

    public static string? Find(string utilityName)
    {
        if (!IsAllowedSystemUtility(utilityName))
            return null;

        var exe = OperatingSystem.IsWindows() && !utilityName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? utilityName + ".exe"
            : utilityName;

        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(d => !string.IsNullOrWhiteSpace(d) && d.Trim() != "." && !string.Equals(d.Trim(), Environment.CurrentDirectory, StringComparison.OrdinalIgnoreCase));

        var extraDirs = OperatingSystem.IsWindows()
            ? new[] { Environment.GetFolderPath(Environment.SpecialFolder.System), Environment.GetFolderPath(Environment.SpecialFolder.Windows) }
            : new[] { "/usr/bin", "/bin", "/usr/sbin", "/sbin" };

        foreach (var dir in extraDirs.Concat(pathDirs))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try
            {
                var p = Path.Combine(dir.Trim('"'), exe);
                if (File.Exists(p) && FfmpegInstallationService.HasExecutablePermission(p))
                    return Path.GetFullPath(p);
            }
            catch { }
        }
        return null;
    }
}

/// <summary>
/// Strict private application-managed tool registry.
/// Resolves media applications (FFmpeg, FFprobe, yt-dlp, Deno, mpv, Python, ffsubsync)
/// EXCLUSIVELY from the application's private IsuruVC/tools/ directory tree.
/// Never falls back to system PATH, /usr/bin, ~/.local/bin, ~/.deno/bin, Program Files, WinGet, pipx, Snap, or Flatpak.
/// </summary>
public sealed class ManagedToolRegistry
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static ManagedToolRegistry Default { get; private set; } = new();

    public string AppDataRoot { get; }

    public ManagedToolRegistry(string? appDataRoot = null)
    {
        AppDataRoot = Path.GetFullPath(appDataRoot ?? AppConstants.DefaultAppDataDirectory());
    }

    public static void SetDefault(ManagedToolRegistry registry) => Default = registry;

    public string ToolsRoot => Path.Combine(AppDataRoot, "tools");
    public string ManifestsDir => Path.Combine(AppDataRoot, "manifests");
    public string MpvConfigDir => Path.Combine(AppDataRoot, "mpv-config");
    public string CacheDir => Path.Combine(AppDataRoot, "cache");
    public string LogsDir => Path.Combine(AppDataRoot, "logs");
    public string SettingsDir => Path.Combine(AppDataRoot, "settings");

    public string ToolRoot(ManagedMediaTool tool) => tool switch
    {
        ManagedMediaTool.Ffmpeg or ManagedMediaTool.Ffprobe => Path.Combine(ToolsRoot, "ffmpeg"),
        ManagedMediaTool.YtDlp => Path.Combine(ToolsRoot, "yt-dlp"),
        ManagedMediaTool.Deno => Path.Combine(ToolsRoot, "deno"),
        ManagedMediaTool.Mpv => Path.Combine(ToolsRoot, "mpv"),
        ManagedMediaTool.Python => Path.Combine(ToolsRoot, "python"),
        ManagedMediaTool.Ffsubsync => Path.Combine(ToolsRoot, "ffsubsync"),
        _ => Path.Combine(ToolsRoot, tool.ToString().ToLowerInvariant())
    };

    public string ActiveDir(ManagedMediaTool tool) => Path.Combine(ToolRoot(tool), "active");
    public string PreviousDir(ManagedMediaTool tool) => Path.Combine(ToolRoot(tool), "previous");
    public string StagingDir(ManagedMediaTool tool) => Path.Combine(ToolRoot(tool), "staging");
    public string FfsubsyncEnvsDir => Path.Combine(ToolRoot(ManagedMediaTool.Ffsubsync), "environments");
    public string FfsubsyncActiveEnvPath => Path.Combine(ToolRoot(ManagedMediaTool.Ffsubsync), "active-environment.json");

    public void EnsureDirectoryStructure()
    {
        foreach (var d in new[]
        {
            AppDataRoot, ToolsRoot, ManifestsDir, MpvConfigDir, CacheDir, LogsDir, SettingsDir,
            Path.Combine(ToolsRoot, "ffmpeg", "installations"),
            Path.Combine(ToolsRoot, "ffmpeg", "staging"),
            Path.Combine(ToolsRoot, "yt-dlp"),
            Path.Combine(ToolsRoot, "deno"),
            Path.Combine(ToolsRoot, "mpv"),
            Path.Combine(ToolsRoot, "python"),
            FfsubsyncEnvsDir
        })
        {
            Directory.CreateDirectory(d);
        }

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(AppDataRoot,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch { }
        }
    }

    public static bool TryParseManagedTool(string name, out ManagedMediaTool tool)
    {
        switch ((name ?? "").Trim().ToLowerInvariant())
        {
            case "ffmpeg": tool = ManagedMediaTool.Ffmpeg; return true;
            case "ffprobe": tool = ManagedMediaTool.Ffprobe; return true;
            case "yt-dlp": tool = ManagedMediaTool.YtDlp; return true;
            case "deno": tool = ManagedMediaTool.Deno; return true;
            case "mpv": tool = ManagedMediaTool.Mpv; return true;
            case "python" or "python3": tool = ManagedMediaTool.Python; return true;
            case "ffsubsync" or "ffs": tool = ManagedMediaTool.Ffsubsync; return true;
            default: tool = default; return false;
        }
    }

    public static string ToolId(ManagedMediaTool tool) => tool switch
    {
        ManagedMediaTool.Ffmpeg => "ffmpeg",
        ManagedMediaTool.Ffprobe => "ffprobe",
        ManagedMediaTool.YtDlp => "yt-dlp",
        ManagedMediaTool.Deno => "deno",
        ManagedMediaTool.Mpv => "mpv",
        ManagedMediaTool.Python => "python",
        ManagedMediaTool.Ffsubsync => "ffsubsync",
        _ => tool.ToString().ToLowerInvariant()
    };

    public static string DisplayName(ManagedMediaTool tool) => tool switch
    {
        ManagedMediaTool.Ffmpeg => "FFmpeg",
        ManagedMediaTool.Ffprobe => "FFprobe",
        ManagedMediaTool.YtDlp => "yt-dlp",
        ManagedMediaTool.Deno => "Deno",
        ManagedMediaTool.Mpv => "mpv",
        ManagedMediaTool.Python => "Private Python",
        ManagedMediaTool.Ffsubsync => "ffsubsync",
        _ => tool.ToString()
    };

    /// <summary>
    /// Fast synchronous path resolution strictly within the private managed tool store.
    /// Returns null if missing or non-executable (NEVER searches system PATH).
    /// </summary>
    public string? FindPrivateExecutable(ManagedMediaTool tool)
    {
        if (tool is ManagedMediaTool.Ffmpeg or ManagedMediaTool.Ffprobe)
        {
            var manifest = FfmpegInstallationManifest.Load(AppDataRoot);
            if (!string.IsNullOrWhiteSpace(manifest.ActiveBuildId))
            {
                var active = manifest.ManagedInstallations.FirstOrDefault(m => m.BuildId == manifest.ActiveBuildId);
                if (active != null)
                {
                    var p = tool == ManagedMediaTool.Ffmpeg ? active.FfmpegPath : active.FfprobePath;
                    if (!string.IsNullOrWhiteSpace(p) && File.Exists(p) && IsInsideRoot(p, AppDataRoot) && FfmpegInstallationService.HasExecutablePermission(p))
                        return Path.GetFullPath(p);
                }
            }
            return null;
        }

        if (tool == ManagedMediaTool.Ffsubsync)
        {
            var envDir = ReadActiveFfsubsyncEnvironmentDir();
            if (envDir == null || !Directory.Exists(envDir)) return null;
            var binDir = OperatingSystem.IsWindows() ? Path.Combine(envDir, "Scripts") : Path.Combine(envDir, "bin");
            var exe = Path.Combine(binDir, OperatingSystem.IsWindows() ? "ffsubsync.exe" : "ffsubsync");
            if (File.Exists(exe) && IsInsideRoot(exe, AppDataRoot) && FfmpegInstallationService.HasExecutablePermission(exe))
                return Path.GetFullPath(exe);
            return null;
        }

        var activeDir = ActiveDir(tool);
        if (!Directory.Exists(activeDir)) return null;

        // Check metadata first if present
        var metaPath = Path.Combine(activeDir, "tool-meta.json");
        if (File.Exists(metaPath))
        {
            try
            {
                var meta = JsonSerializer.Deserialize<PrivateToolMetadata>(File.ReadAllText(metaPath), JsonOptions);
                if (meta != null && !string.IsNullOrWhiteSpace(meta.ExecutableRelativePath))
                {
                    var p = Path.GetFullPath(Path.Combine(activeDir, meta.ExecutableRelativePath));
                    if (File.Exists(p) && IsInsideRoot(p, activeDir) && FfmpegInstallationService.HasExecutablePermission(p))
                        return p;
                }
            }
            catch { }
        }

        foreach (var candidateName in CandidateExecutableNames(tool))
        {
            var direct = Path.Combine(activeDir, candidateName);
            if (File.Exists(direct) && FfmpegInstallationService.HasExecutablePermission(direct))
                return Path.GetFullPath(direct);

            var subBin = Path.Combine(activeDir, "bin", candidateName);
            if (File.Exists(subBin) && FfmpegInstallationService.HasExecutablePermission(subBin))
                return Path.GetFullPath(subBin);
        }

        return null;
    }

    public string RequirePrivateExecutable(ManagedMediaTool tool)
        => FindPrivateExecutable(tool)
           ?? throw new InvalidOperationException($"Private {DisplayName(tool)} is not installed. Open '05 Tools & Plugins' to install it.");

    /// <summary>
    /// Full resolution with existence, permission, platform/architecture binary check,
    /// and actual --version execution. Failed version checks return Broken (never Installed).
    /// </summary>
    public async Task<ManagedToolResolution> ResolveAndValidateAsync(ManagedMediaTool tool, CancellationToken token = default)
    {
        var id = ToolId(tool);
        var name = DisplayName(tool);
        var arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        var installDir = tool is ManagedMediaTool.Ffmpeg or ManagedMediaTool.Ffprobe
            ? FfmpegInstallationManifest.InstallationsDirectory(AppDataRoot)
            : tool == ManagedMediaTool.Ffsubsync
                ? (ReadActiveFfsubsyncEnvironmentDir() ?? FfsubsyncEnvsDir)
                : ActiveDir(tool);
        bool hasRollback = HasRollbackAvailable(tool);

        var exePath = FindPrivateExecutable(tool);
        if (string.IsNullOrWhiteSpace(exePath))
        {
            // Distinguish missing vs broken (exists without execute bit or corrupt metadata)
            var rawCandidate = FindRawFileIgnoringPermissions(tool);
            if (rawCandidate != null)
            {
                return new ManagedToolResolution(tool, id, name, ManagedToolStatus.Broken, rawCandidate, "Broken", arch, "", installDir, hasRollback,
                    $"Private {name} exists at '{rawCandidate}' but is missing execute permission or is damaged. Click Repair.");
            }
            return new ManagedToolResolution(tool, id, name, ManagedToolStatus.Missing, null, "Not installed", arch, "", installDir, hasRollback,
                $"Private {name} is not installed yet. Click Install.");
        }

        // Validate platform & CPU architecture via binary header (allows text/shebang scripts like ffsubsync)
        var (archOk, archErr) = ValidateBinaryArchitecture(exePath);
        if (!archOk)
        {
            return new ManagedToolResolution(tool, id, name, ManagedToolStatus.Broken, exePath, "Wrong architecture", arch,
                FfmpegInstallationService.ComputeFileSha256(exePath), Path.GetDirectoryName(exePath) ?? installDir, hasRollback, archErr);
        }

        // Execute actual version check with controlled private child-process environment!
        var (ok, verLine, err) = await ProbeToolVersionAsync(tool, exePath, token);
        var sha = FfmpegInstallationService.ComputeFileSha256(exePath);
        if (!ok)
        {
            return new ManagedToolResolution(tool, id, name, ManagedToolStatus.Broken, exePath, "Broken", arch, sha,
                Path.GetDirectoryName(exePath) ?? installDir, hasRollback, err ?? $"{name} version command failed.");
        }

        return new ManagedToolResolution(tool, id, name, ManagedToolStatus.Installed, exePath, verLine, arch, sha,
            Path.GetDirectoryName(exePath) ?? installDir, hasRollback, null);
    }

    public bool HasRollbackAvailable(ManagedMediaTool tool)
    {
        if (tool is ManagedMediaTool.Ffmpeg or ManagedMediaTool.Ffprobe)
        {
            var m = FfmpegInstallationManifest.Load(AppDataRoot);
            return !string.IsNullOrWhiteSpace(m.PreviousBuildId) &&
                   m.ManagedInstallations.Any(x => x.BuildId == m.PreviousBuildId && File.Exists(x.FfmpegPath));
        }
        if (tool == ManagedMediaTool.Ffsubsync)
        {
            var info = ReadFfsubsyncActiveState();
            return info != null && !string.IsNullOrWhiteSpace(info.PreviousEnvDir) && Directory.Exists(info.PreviousEnvDir);
        }
        return Directory.Exists(PreviousDir(tool)) && Directory.EnumerateFileSystemEntries(PreviousDir(tool)).Any();
    }

    /// <summary>
    /// Configures child-process environment so managed tools resolve ONLY private companion tools
    /// (private FFmpeg/FFprobe, private Deno, private yt-dlp, private Python/ffsubsync) without
    /// modifying the user's global OS environment.
    /// </summary>
    public void ConfigureChildProcessEnvironment(ProcessStartInfo psi)
    {
        var privateDirs = new List<string>();
        foreach (var t in new[] { ManagedMediaTool.Ffmpeg, ManagedMediaTool.YtDlp, ManagedMediaTool.Deno, ManagedMediaTool.Mpv, ManagedMediaTool.Python, ManagedMediaTool.Ffsubsync })
        {
            var exe = FindPrivateExecutable(t);
            if (!string.IsNullOrWhiteSpace(exe))
            {
                var dir = Path.GetDirectoryName(exe);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) && !privateDirs.Contains(dir, StringComparer.Ordinal))
                    privateDirs.Add(dir);
            }
        }

        var ffExe = FindPrivateExecutable(ManagedMediaTool.Ffmpeg);
        var fpExe = FindPrivateExecutable(ManagedMediaTool.Ffprobe);
        if (!string.IsNullOrWhiteSpace(ffExe)) psi.Environment["FFMPEG_BINARY"] = ffExe;
        if (!string.IsNullOrWhiteSpace(fpExe)) psi.Environment["FFPROBE_BINARY"] = fpExe;

        // Isolate private Python invocations from system user-site packages
        psi.Environment["PYTHONNOUSERSITE"] = "1";
        psi.Environment["PIP_DISABLE_PIP_VERSION_CHECK"] = "1";

        // On Linux, help portable private FFmpeg builds locate host OS VA-API driver .so directories across distros/architectures
        if (OperatingSystem.IsLinux() && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LIBVA_DRIVERS_PATH")))
        {
            var driDirs = FfmpegCompatibilityService.DiscoverGpuRuntimeLibraries()
                .Where(p => p.EndsWith("_drv_video.so", StringComparison.Ordinal))
                .Select(Path.GetDirectoryName)
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (driDirs.Length > 0)
                psi.Environment["LIBVA_DRIVERS_PATH"] = string.Join(':', driDirs);
        }

        // Build a controlled per-process PATH with ONLY private managed dirs (no system media dirs!)
        // On Windows, keep System32 so OS DLLs resolve; on Linux, keep empty/private-only so system /usr/bin media binaries are never resolved via PATH.
        if (OperatingSystem.IsWindows())
        {
            var sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
            if (!string.IsNullOrWhiteSpace(sys32)) privateDirs.Add(sys32);
        }
        psi.Environment["PATH"] = string.Join(Path.PathSeparator, privateDirs);
    }

    public static (bool Ok, string? Error) ValidateBinaryArchitecture(string filePath)
    {
        try
        {
            var fi = new FileInfo(filePath);
            if (!fi.Exists || fi.Length < 4)
                return (false, "Executable is missing or empty.");

            var header = new byte[Math.Min(512, (int)fi.Length)];
            using (var fs = File.OpenRead(filePath))
                _ = fs.Read(header, 0, header.Length);

            // Allow text/shebang scripts (e.g. private ffsubsync script inside private Python venv or test scripts)
            if (header[0] == (byte)'#' && header[1] == (byte)'!')
                return (true, null);

            var expectedArch = RuntimeInformation.ProcessArchitecture;

            if (OperatingSystem.IsLinux())
            {
                // ELF header: 0x7F 'E' 'L' 'F', e_machine at offset 18 (little-endian uint16)
                if (header.Length >= 20 && header[0] == 0x7F && header[1] == (byte)'E' && header[2] == (byte)'L' && header[3] == (byte)'F')
                {
                    ushort machine = BitConverter.ToUInt16(header, 18);
                    // EM_X86_64 = 62 (0x3E), EM_AARCH64 = 183 (0xB7)
                    if (expectedArch == Architecture.X64 && machine != 62)
                        return (false, $"Wrong Linux binary architecture (ELF machine 0x{machine:X}; expected x64 / 0x3E).");
                    if (expectedArch == Architecture.Arm64 && machine != 183)
                        return (false, $"Wrong Linux binary architecture (ELF machine 0x{machine:X}; expected ARM64 / 0xB7).");
                    return (true, null);
                }
                if (header[0] == (byte)'M' && header[1] == (byte)'Z')
                    return (false, "Wrong operating system binary: Windows PE (.exe) cannot run natively on Linux.");
                return (false, "Unrecognized executable format on Linux (expected ELF binary or script).");
            }

            if (OperatingSystem.IsWindows())
            {
                if (header[0] == 0x7F && header[1] == (byte)'E' && header[2] == (byte)'L' && header[3] == (byte)'F')
                    return (false, "Wrong operating system binary: Linux ELF binary cannot run on Windows.");
                if (header[0] == (byte)'M' && header[1] == (byte)'Z' && header.Length >= 64)
                {
                    int peOffset = BitConverter.ToInt32(header, 60);
                    if (peOffset > 0 && peOffset + 6 <= header.Length &&
                        header[peOffset] == (byte)'P' && header[peOffset + 1] == (byte)'E')
                    {
                        ushort machine = BitConverter.ToUInt16(header, peOffset + 4);
                        // IMAGE_FILE_MACHINE_AMD64 = 0x8664, IMAGE_FILE_MACHINE_ARM64 = 0xAA64
                        if (expectedArch == Architecture.X64 && machine != 0x8664)
                            return (false, $"Wrong Windows binary architecture (PE machine 0x{machine:X}; expected x64).");
                        if (expectedArch == Architecture.Arm64 && machine != 0xAA64 && machine != 0x8664)
                            return (false, $"Wrong Windows binary architecture (PE machine 0x{machine:X}; expected ARM64).");
                        return (true, null);
                    }
                    return (true, null);
                }
                return (false, "Unrecognized executable format on Windows (expected PE .exe).");
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, "Failed to inspect executable header: " + ex.Message);
        }
    }

    public async Task<(bool Ok, string VersionLine, string? Error)> ProbeToolVersionAsync(
        ManagedMediaTool tool,
        string exePath,
        CancellationToken token = default)
    {
        string[] args = tool is ManagedMediaTool.Ffmpeg or ManagedMediaTool.Ffprobe ? ["-version"] : ["--version"];
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var psi = Tools.StartInfo(exePath, args);
            ConfigureChildProcessEnvironment(psi);
            using var p = new Process { StartInfo = psi };
            p.Start();
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            using var reg = cts.Token.Register(() => Tools.Kill(p));
            await p.WaitForExitAsync(cts.Token);
            var outText = await stdout;
            var errText = await stderr;
            if (p.ExitCode != 0)
            {
                var detail = FirstLine(errText) is { Length: > 0 } e ? e : $"exit code {p.ExitCode}";
                return (false, "", $"{DisplayName(tool)} failed version check: {detail}");
            }
            var first = FirstLine(outText);
            if (string.IsNullOrWhiteSpace(first))
                first = FirstLine(errText);
            if (string.IsNullOrWhiteSpace(first))
                return (false, "", $"{DisplayName(tool)} produced no version output.");
            return (true, first.Length > 96 ? first[..96] + "…" : first, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return (false, "", $"{DisplayName(tool)} failed to execute: {ex.Message}");
        }
    }

    public sealed record FfsubsyncActiveState(string? ActiveEnvDir, string? PreviousEnvDir, string? Version, DateTimeOffset UpdatedAt);

    public FfsubsyncActiveState? ReadFfsubsyncActiveState()
    {
        try
        {
            if (!File.Exists(FfsubsyncActiveEnvPath)) return null;
            return JsonSerializer.Deserialize<FfsubsyncActiveState>(File.ReadAllText(FfsubsyncActiveEnvPath), JsonOptions);
        }
        catch { return null; }
    }

    public void SaveFfsubsyncActiveState(FfsubsyncActiveState state)
    {
        EnsureDirectoryStructure();
        var tmp = $"{FfsubsyncActiveEnvPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOptions));
        File.Move(tmp, FfsubsyncActiveEnvPath, overwrite: true);
    }

    private string? ReadActiveFfsubsyncEnvironmentDir()
    {
        var st = ReadFfsubsyncActiveState();
        if (st != null && !string.IsNullOrWhiteSpace(st.ActiveEnvDir) && IsInsideRoot(st.ActiveEnvDir, AppDataRoot))
            return st.ActiveEnvDir;
        return null;
    }

    private string? FindRawFileIgnoringPermissions(ManagedMediaTool tool)
    {
        if (tool is ManagedMediaTool.Ffmpeg or ManagedMediaTool.Ffprobe)
        {
            var m = FfmpegInstallationManifest.Load(AppDataRoot);
            var active = m.ManagedInstallations.FirstOrDefault(x => x.BuildId == m.ActiveBuildId);
            var p = tool == ManagedMediaTool.Ffmpeg ? active?.FfmpegPath : active?.FfprobePath;
            return !string.IsNullOrWhiteSpace(p) && File.Exists(p) ? p : null;
        }
        var dir = ActiveDir(tool);
        if (!Directory.Exists(dir)) return null;
        foreach (var name in CandidateExecutableNames(tool))
        {
            var p = Path.Combine(dir, name);
            if (File.Exists(p)) return p;
            var pb = Path.Combine(dir, "bin", name);
            if (File.Exists(pb)) return pb;
        }
        return null;
    }

    public static string[] CandidateExecutableNames(ManagedMediaTool tool)
    {
        bool win = OperatingSystem.IsWindows();
        return tool switch
        {
            ManagedMediaTool.Ffmpeg => [win ? "ffmpeg.exe" : "ffmpeg"],
            ManagedMediaTool.Ffprobe => [win ? "ffprobe.exe" : "ffprobe"],
            ManagedMediaTool.YtDlp => win ? ["yt-dlp.exe", "yt-dlp_arm64.exe"] : ["yt-dlp", "yt-dlp_linux", "yt-dlp_linux_aarch64"],
            ManagedMediaTool.Deno => [win ? "deno.exe" : "deno"],
            ManagedMediaTool.Mpv => win ? ["mpv.exe"] : ["mpv", "mpv.AppImage"],
            ManagedMediaTool.Python => win ? ["python.exe"] : ["python3", "python"],
            ManagedMediaTool.Ffsubsync => [win ? "ffsubsync.exe" : "ffsubsync"],
            _ => []
        };
    }

    public static bool IsInsideRoot(string path, string root)
    {
        var fullP = Path.GetFullPath(path);
        var fullR = Path.GetFullPath(root);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return fullP.Equals(fullR, cmp) || fullP.StartsWith(fullR + Path.DirectorySeparatorChar, cmp);
    }

    private static string FirstLine(string text)
        => (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
}
