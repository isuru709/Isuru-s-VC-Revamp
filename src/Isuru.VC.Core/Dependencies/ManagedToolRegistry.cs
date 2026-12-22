using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Isuru.VC.Core.Ffmpeg;

namespace Isuru.VC.Core.Dependencies;

public enum DependencyResolutionMode
{
    HybridAutomatic,
    PrivateOnly,
    SystemPreferred
}

public enum ToolInstallSource
{
    Missing,
    Private,
    System,
    Custom
}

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
    string? ErrorMessage,
    ToolInstallSource ActiveSource = ToolInstallSource.Missing,
    string? AlternativePath = null,
    ToolInstallSource AlternativeSource = ToolInstallSource.Missing,
    string? FallbackReason = null);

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
        "dpkg-query",
        "rpm",
        "pacman",
        "apt-get",
        "dnf",
        "zypper",
        "winget",
        "pipx",
        "usermod"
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
/// Hybrid application-managed & trusted system tool registry.
/// Default mode is HybridAutomatic: prefers a validated private installation under IsuruVC/tools/,
/// and falls back seamlessly to a validated trusted system-installed equivalent when the private
/// installation is missing, broken, or incompatible.
/// Optional PrivateOnly and SystemPreferred modes are also supported.
/// Never searches untrusted current-working-directory or temporary paths.
/// </summary>
public sealed class ManagedToolRegistry
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static ManagedToolRegistry Default { get; private set; } = new();

    public string AppDataRoot { get; }
    public DependencyResolutionMode ResolutionMode { get; set; } = DependencyResolutionMode.HybridAutomatic;
    private readonly IReadOnlyList<string>? systemSearchDirectoriesOverride;
    private readonly ConcurrentDictionary<string, (bool Ok, string VersionLine, string? Error)> runtimeProbeCache = new(StringComparer.Ordinal);

    public ManagedToolRegistry(
        string? appDataRoot = null,
        DependencyResolutionMode resolutionMode = DependencyResolutionMode.HybridAutomatic,
        IReadOnlyList<string>? systemSearchDirectoriesOverride = null)
    {
        AppDataRoot = Path.GetFullPath(appDataRoot ?? AppConstants.DefaultAppDataDirectory());
        ResolutionMode = resolutionMode;
        this.systemSearchDirectoriesOverride = systemSearchDirectoriesOverride;
    }

    public void ClearRuntimeProbeCache() => runtimeProbeCache.Clear();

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

    /// <summary>
    /// Fast synchronous resolution honoring the configured DependencyResolutionMode
    /// (HybridAutomatic default, PrivateOnly, or SystemPreferred).
    /// Stage 12: Verifies both binary architecture AND cached runtime execution (keyed by path+length+mtime)
    /// across Private and ALL trusted system directories so a binary with a valid ELF/PE header that
    /// fails at runtime (e.g. missing shared library or non-zero exit) immediately falls back cleanly!
    /// </summary>
    public string? FindExecutable(ManagedMediaTool tool, DependencyResolutionMode? modeOverride = null)
    {
        var mode = modeOverride ?? ResolutionMode;

        if (mode == DependencyResolutionMode.PrivateOnly)
        {
            var privOnly = FindPrivateExecutable(tool);
            return privOnly != null && IsExecutableRuntimeValidCached(tool, privOnly) ? privOnly : null;
        }

        if (mode == DependencyResolutionMode.SystemPreferred)
        {
            foreach (var sysCand in EnumerateSystemExecutables(tool))
            {
                if (IsExecutableRuntimeValidCached(tool, sysCand))
                    return sysCand;
            }
            var privFallback = FindPrivateExecutable(tool);
            if (privFallback != null && IsExecutableRuntimeValidCached(tool, privFallback))
                return privFallback;
            return null;
        }

        // HybridAutomatic (default): prefer runtime-verified private executable, fall back across ALL trusted system directories.
        var priv = FindPrivateExecutable(tool);
        if (priv != null && IsExecutableRuntimeValidCached(tool, priv))
            return priv;

        foreach (var sysCand in EnumerateSystemExecutables(tool))
        {
            if (IsExecutableRuntimeValidCached(tool, sysCand))
                return sysCand;
        }

        return null;
    }

    public bool IsExecutableRuntimeValidCached(ManagedMediaTool tool, string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return false;
        if (!ValidateBinaryArchitecture(exePath).Ok) return false;

        var key = BuildRuntimeProbeCacheKey(tool, exePath);
        if (runtimeProbeCache.TryGetValue(key, out var cached))
            return cached.Ok;

        var probed = ProbeToolVersionSync(tool, exePath);
        runtimeProbeCache[key] = probed;
        return probed.Ok;
    }

    private static string BuildRuntimeProbeCacheKey(ManagedMediaTool tool, string exePath)
    {
        try
        {
            var full = Path.GetFullPath(exePath);
            var fi = new FileInfo(full);
            // Resolve symlink target mtime/length when symlinked so updating target invalidates cache
            var resolved = fi.ResolveLinkTarget(returnFinalTarget: true) as FileInfo ?? fi;
            return $"{tool}|{full}|{resolved.Length}|{resolved.LastWriteTimeUtc.Ticks}";
        }
        catch
        {
            return $"{tool}|{exePath}";
        }
    }

    private static (bool Ok, string VersionLine, string? Error) ProbeToolVersionSync(ManagedMediaTool tool, string exePath)
    {
        string[] args = tool is ManagedMediaTool.Ffmpeg or ManagedMediaTool.Ffprobe ? ["-version"] : ["--version"];
        try
        {
            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var p = new Process { StartInfo = psi };
            p.Start();
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(3500))
            {
                Tools.Kill(p);
                return (false, "", $"{DisplayName(tool)} version check timed out.");
            }
            var outText = outTask.GetAwaiter().GetResult();
            var errText = errTask.GetAwaiter().GetResult();
            if (p.ExitCode != 0)
            {
                var detail = FirstLine(errText) is { Length: > 0 } e ? e : $"exit code {p.ExitCode}";
                return (false, "", $"{DisplayName(tool)} failed version check: {detail}");
            }
            var first = FirstLine(outText);
            if (string.IsNullOrWhiteSpace(first)) first = FirstLine(errText);
            if (string.IsNullOrWhiteSpace(first))
                return (false, "", $"{DisplayName(tool)} produced no version output.");
            return (true, first.Length > 96 ? first[..96] + "…" : first, null);
        }
        catch (Exception ex)
        {
            return (false, "", $"{DisplayName(tool)} failed to execute: {ex.Message}");
        }
    }

    /// <summary>
    /// Searches ONLY explicit trusted absolute system/user-tool directories (never CWD, ".", or /tmp;
    /// and never user-writable home directories when running with elevated root privileges).
    /// Returns the first runtime-verified system candidate (or first found if none pass runtime validation).
    /// </summary>
    public string? FindSystemExecutable(ManagedMediaTool tool)
    {
        string? firstFound = null;
        foreach (var cand in EnumerateSystemExecutables(tool))
        {
            firstFound ??= cand;
            if (IsExecutableRuntimeValidCached(tool, cand))
                return cand;
        }
        return firstFound;
    }

    /// <summary>
    /// Enumerates ALL matching executables across all trusted system directories in priority order,
    /// enforcing paired FFmpeg + FFprobe sibling rules so binaries from different directories are never mixed.
    /// </summary>
    public IReadOnlyList<string> EnumerateSystemExecutables(ManagedMediaTool tool)
    {
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dirs = GetTrustedSystemSearchDirectories();
        var names = SystemCandidateExecutableNames(tool);

        foreach (var dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            string fullDir;
            try { fullDir = Path.GetFullPath(dir.Trim('"')); } catch { continue; }
            if (!Directory.Exists(fullDir)) continue;
            if (IsInsideRoot(fullDir, AppDataRoot)) continue;

            foreach (var name in names)
            {
                try
                {
                    var candidate = Path.Combine(fullDir, name);
                    if (File.Exists(candidate) && FfmpegInstallationService.HasExecutablePermission(candidate))
                    {
                        var fullCandidate = Path.GetFullPath(candidate);
                        // For FFmpeg/FFprobe pairs, require sibling pair in the same directory so binaries are never mixed!
                        if (tool == ManagedMediaTool.Ffmpeg)
                        {
                            var siblingProbe = Path.Combine(fullDir, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
                            if (!File.Exists(siblingProbe) || !FfmpegInstallationService.HasExecutablePermission(siblingProbe))
                                continue;
                        }
                        else if (tool == ManagedMediaTool.Ffprobe)
                        {
                            var siblingFfmpeg = Path.Combine(fullDir, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
                            if (!File.Exists(siblingFfmpeg) || !FfmpegInstallationService.HasExecutablePermission(siblingFfmpeg))
                                continue;
                        }

                        if (seen.Add(fullCandidate))
                            found.Add(fullCandidate);
                    }
                }
                catch { }
            }
        }
        return found;
    }

    public IReadOnlyList<string> GetTrustedSystemSearchDirectories()
    {
        if (systemSearchDirectoriesOverride != null)
            return systemSearchDirectoriesOverride;

        var list = new List<string>();
        bool elevated = Environment.IsPrivilegedProcess;

        if (OperatingSystem.IsLinux())
        {
            list.Add("/usr/bin");
            list.Add("/usr/local/bin");
            list.Add("/bin");
            if (!elevated)
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(home))
                {
                    list.Add(Path.Combine(home, ".local", "bin"));
                    list.Add(Path.Combine(home, ".deno", "bin"));
                    list.Add(Path.Combine(home, ".cargo", "bin"));
                }
            }
            return list;
        }

        if (OperatingSystem.IsWindows())
        {
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var pfx86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            if (!string.IsNullOrWhiteSpace(localApp))
                list.Add(Path.Combine(localApp, "Microsoft", "WinGet", "Links"));

            if (!string.IsNullOrWhiteSpace(pf))
            {
                list.Add(Path.Combine(pf, "ffmpeg", "bin"));
                list.Add(Path.Combine(pf, "mpv"));
                list.Add(Path.Combine(pf, "yt-dlp"));
            }
            if (!string.IsNullOrWhiteSpace(pfx86))
                list.Add(Path.Combine(pfx86, "ffmpeg", "bin"));

            if (!string.IsNullOrWhiteSpace(home))
            {
                list.Add(Path.Combine(home, ".deno", "bin"));
                list.Add(Path.Combine(home, ".local", "bin"));
            }

            // Include absolute trusted PATH entries (excluding CWD, ".", Temp, and user appdata private store)
            var cwd = Path.GetFullPath(Environment.CurrentDirectory);
            var temp = Path.GetFullPath(Path.GetTempPath());
            foreach (var raw in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var d = raw.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(d) || d == "." || !Path.IsPathRooted(d)) continue;
                try
                {
                    var full = Path.GetFullPath(d);
                    if (full.Equals(cwd, StringComparison.OrdinalIgnoreCase)) continue;
                    if (IsInsideRoot(full, temp) || IsInsideRoot(full, AppDataRoot)) continue;
                    if (!list.Contains(full, StringComparer.OrdinalIgnoreCase))
                        list.Add(full);
                }
                catch { }
            }
        }

        return list;
    }

    public static string[] SystemCandidateExecutableNames(ManagedMediaTool tool)
    {
        bool win = OperatingSystem.IsWindows();
        return tool switch
        {
            ManagedMediaTool.Ffmpeg => [win ? "ffmpeg.exe" : "ffmpeg"],
            ManagedMediaTool.Ffprobe => [win ? "ffprobe.exe" : "ffprobe"],
            ManagedMediaTool.YtDlp => [win ? "yt-dlp.exe" : "yt-dlp"],
            ManagedMediaTool.Deno => [win ? "deno.exe" : "deno"],
            ManagedMediaTool.Mpv => [win ? "mpv.exe" : "mpv"],
            ManagedMediaTool.Python => win ? ["python.exe", "python3.exe"] : ["python3", "python"],
            ManagedMediaTool.Ffsubsync => [win ? "ffsubsync.exe" : "ffsubsync"],
            _ => []
        };
    }

    public string RequirePrivateExecutable(ManagedMediaTool tool)
        => FindPrivateExecutable(tool)
           ?? throw new InvalidOperationException($"Private {DisplayName(tool)} is not installed. Open '05 Tools & Plugins' to install it.");

    public string RequireExecutable(ManagedMediaTool tool, DependencyResolutionMode? modeOverride = null)
        => FindExecutable(tool, modeOverride)
           ?? throw new InvalidOperationException($"{DisplayName(tool)} is not installed (mode: {modeOverride ?? ResolutionMode}). Open '05 Tools & Plugins' to install it.");

    /// <summary>
    /// Full resolution with existence, permission, platform/architecture binary check,
    /// and actual --version execution across Private and (when allowed) trusted System installations.
    /// Failed version checks return Broken (never Installed) and trigger verified fallback in HybridAutomatic mode.
    /// </summary>
    public async Task<ManagedToolResolution> ResolveAndValidateAsync(
        ManagedMediaTool tool,
        CancellationToken token = default,
        DependencyResolutionMode? modeOverride = null)
    {
        var mode = modeOverride ?? ResolutionMode;
        var id = ToolId(tool);
        var name = DisplayName(tool);
        var arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        var installDir = tool is ManagedMediaTool.Ffmpeg or ManagedMediaTool.Ffprobe
            ? FfmpegInstallationManifest.InstallationsDirectory(AppDataRoot)
            : tool == ManagedMediaTool.Ffsubsync
                ? (ReadActiveFfsubsyncEnvironmentDir() ?? FfsubsyncEnvsDir)
                : ActiveDir(tool);
        bool hasRollback = HasRollbackAvailable(tool);

        var privRes = await ValidateSingleCandidateAsync(tool, FindPrivateExecutable(tool), FindRawFileIgnoringPermissions(tool), ToolInstallSource.Private, installDir, hasRollback, token);
        if (mode == DependencyResolutionMode.PrivateOnly)
            return privRes;

        ManagedToolResolution? sysRes = null;
        foreach (var sysCand in EnumerateSystemExecutables(tool))
        {
            var probe = await ValidateSingleCandidateAsync(tool, sysCand, sysCand, ToolInstallSource.System, Path.GetDirectoryName(sysCand) ?? "", hasRollback, token);
            if (probe.Status == ManagedToolStatus.Installed)
            {
                sysRes = probe;
                break;
            }
            sysRes ??= probe;
        }

        if (mode == DependencyResolutionMode.SystemPreferred)
        {
            if (sysRes is { Status: ManagedToolStatus.Installed })
            {
                return sysRes with
                {
                    AlternativePath = privRes.Status == ManagedToolStatus.Installed ? privRes.ExecutablePath : null,
                    AlternativeSource = privRes.Status == ManagedToolStatus.Installed ? ToolInstallSource.Private : ToolInstallSource.Missing,
                    FallbackReason = null
                };
            }
            if (privRes.Status == ManagedToolStatus.Installed)
            {
                var reason = sysRes == null
                    ? $"System {name} not installed — using private application-managed installation."
                    : $"System {name} failed validation ({sysRes.ErrorMessage}) — using private installation.";
                return privRes with
                {
                    AlternativePath = sysRes?.ExecutablePath,
                    AlternativeSource = sysRes != null ? ToolInstallSource.System : ToolInstallSource.Missing,
                    FallbackReason = reason
                };
            }
            return sysRes ?? privRes;
        }

        // HybridAutomatic (default): prefer verified private installation; fall back cleanly to verified system installation.
        if (privRes.Status == ManagedToolStatus.Installed)
        {
            // Special awareness: if FFmpeg is explicitly pinned to a system installation in Tools or manifest, reflect that!
            if (tool is ManagedMediaTool.Ffmpeg or ManagedMediaTool.Ffprobe)
            {
                var pinned = Tools.GetActiveFfmpegInstallation();
                if (pinned is { IsValidPair: true, IsApplicationManaged: false } && sysRes is { Status: ManagedToolStatus.Installed })
                {
                    return sysRes with
                    {
                        AlternativePath = privRes.ExecutablePath,
                        AlternativeSource = ToolInstallSource.Private,
                        FallbackReason = "System FFmpeg selected for better hardware/driver compatibility (private build preserved)."
                    };
                }
            }

            return privRes with
            {
                AlternativePath = sysRes is { Status: ManagedToolStatus.Installed } ? sysRes.ExecutablePath : null,
                AlternativeSource = sysRes is { Status: ManagedToolStatus.Installed } ? ToolInstallSource.System : ToolInstallSource.Missing,
                FallbackReason = null
            };
        }

        if (sysRes is { Status: ManagedToolStatus.Installed })
        {
            var reason = privRes.Status == ManagedToolStatus.Broken
                ? $"Private {name} is broken/incompatible ({privRes.ErrorMessage}) — using verified system installation."
                : $"Private {name} is not installed — using verified system installation.";
            return sysRes with
            {
                AlternativePath = privRes.ExecutablePath,
                AlternativeSource = privRes.ExecutablePath != null ? ToolInstallSource.Private : ToolInstallSource.Missing,
                FallbackReason = reason
            };
        }

        // Neither private nor system worked: return most actionable failure.
        return privRes.Status == ManagedToolStatus.Broken ? privRes : (sysRes ?? privRes);
    }

    private async Task<ManagedToolResolution> ValidateSingleCandidateAsync(
        ManagedMediaTool tool,
        string? exePath,
        string? rawPathIgnoringPerms,
        ToolInstallSource source,
        string defaultDir,
        bool hasRollback,
        CancellationToken token)
    {
        var id = ToolId(tool);
        var name = DisplayName(tool);
        var arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        var srcLabel = source == ToolInstallSource.System ? "System" : "Private";

        if (string.IsNullOrWhiteSpace(exePath))
        {
            if (rawPathIgnoringPerms != null)
            {
                return new ManagedToolResolution(tool, id, name, ManagedToolStatus.Broken, rawPathIgnoringPerms, "Broken", arch, "", defaultDir, hasRollback,
                    $"{srcLabel} {name} exists at '{rawPathIgnoringPerms}' but is missing execute permission or is damaged.", source);
            }
            return new ManagedToolResolution(tool, id, name, ManagedToolStatus.Missing, null, "Not installed", arch, "", defaultDir, hasRollback,
                $"{srcLabel} {name} is not installed yet. Click Install.", ToolInstallSource.Missing);
        }

        var (archOk, archErr) = ValidateBinaryArchitecture(exePath);
        if (!archOk)
        {
            return new ManagedToolResolution(tool, id, name, ManagedToolStatus.Broken, exePath, "Wrong architecture", arch,
                FfmpegInstallationService.ComputeFileSha256(exePath), Path.GetDirectoryName(exePath) ?? defaultDir, hasRollback, archErr, source);
        }

        var (ok, verLine, err) = await ProbeToolVersionAsync(tool, exePath, token);
        runtimeProbeCache[BuildRuntimeProbeCacheKey(tool, exePath)] = (ok, verLine, err);
        var sha = FfmpegInstallationService.ComputeFileSha256(exePath);
        if (!ok)
        {
            return new ManagedToolResolution(tool, id, name, ManagedToolStatus.Broken, exePath, "Broken", arch, sha,
                Path.GetDirectoryName(exePath) ?? defaultDir, hasRollback, err ?? $"{name} version command failed.", source);
        }

        return new ManagedToolResolution(tool, id, name, ManagedToolStatus.Installed, exePath, verLine, arch, sha,
            Path.GetDirectoryName(exePath) ?? defaultDir, hasRollback, null, source);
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
    /// Stage 11: Safe per-process child environment based on resolved dependency configuration.
    /// - Sets explicit FFMPEG_BINARY and FFPROBE_BINARY (allowing staged candidate overrides so
    ///   staged tests never accidentally invoke the currently active FFmpeg).
    /// - Places resolved active tool directories first on child PATH, followed by trusted OS
    ///   utility directories (/usr/local/bin:/usr/bin:/bin on Linux; System32 on Windows) so
    ///   system-fallback tools and OS helpers function reliably without modifying global PATH.
    /// - Sets LIBVA_DRIVERS_PATH dynamically if unset; NEVER forces one LIBVA_DRIVER_NAME globally
    ///   on hybrid Intel+AMD systems.
    /// </summary>
    public void ConfigureChildProcessEnvironment(
        ProcessStartInfo psi,
        string? explicitFfmpegPath = null,
        string? explicitFfprobePath = null)
    {
        var pathDirs = new List<string>();
        var isPrivateLaunch = !string.IsNullOrWhiteSpace(psi.FileName) && IsInsideRoot(psi.FileName, AppDataRoot);

        // If an explicit staged candidate binary is being tested, put its directory first and pin FFMPEG/FFPROBE_BINARY to it!
        if (!string.IsNullOrWhiteSpace(explicitFfmpegPath))
        {
            var dir = Path.GetDirectoryName(explicitFfmpegPath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                pathDirs.Add(dir);
            psi.Environment["FFMPEG_BINARY"] = explicitFfmpegPath;
        }
        if (!string.IsNullOrWhiteSpace(explicitFfprobePath))
            psi.Environment["FFPROBE_BINARY"] = explicitFfprobePath;

        var activeFfmpeg = explicitFfmpegPath ?? Tools.GetActiveFfmpegInstallation()?.FfmpegPath ?? FindExecutable(ManagedMediaTool.Ffmpeg);
        var activeFfprobe = explicitFfprobePath ?? Tools.GetActiveFfmpegInstallation()?.FfprobePath ?? FindExecutable(ManagedMediaTool.Ffprobe);
        if (!string.IsNullOrWhiteSpace(activeFfmpeg)) psi.Environment["FFMPEG_BINARY"] = activeFfmpeg;
        if (!string.IsNullOrWhiteSpace(activeFfprobe)) psi.Environment["FFPROBE_BINARY"] = activeFfprobe;

        // Add resolved active directories for companion media tools
        foreach (var candidateExe in new[]
        {
            activeFfmpeg,
            FindExecutable(ManagedMediaTool.YtDlp),
            FindExecutable(ManagedMediaTool.Deno),
            FindExecutable(ManagedMediaTool.Mpv),
            FindExecutable(ManagedMediaTool.Python),
            FindExecutable(ManagedMediaTool.Ffsubsync)
        })
        {
            if (string.IsNullOrWhiteSpace(candidateExe)) continue;
            var dir = Path.GetDirectoryName(candidateExe);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) && !pathDirs.Contains(dir, StringComparer.Ordinal))
                pathDirs.Add(dir);
        }

        // Isolate private Python invocations without breaking system Python or external helper utilities
        if (isPrivateLaunch)
        {
            psi.Environment["PYTHONNOUSERSITE"] = "1";
            psi.Environment["PIP_DISABLE_PIP_VERSION_CHECK"] = "1";
        }

        // On Linux, discover VA-API driver directories dynamically if unset; NEVER force a single LIBVA_DRIVER_NAME globally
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

        // Retain trusted OS utility directories (never strip /usr/bin:/bin on Linux unless strictly PrivateOnly)
        if (OperatingSystem.IsWindows())
        {
            var sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
            if (!string.IsNullOrWhiteSpace(sys32) && !pathDirs.Contains(sys32, StringComparer.OrdinalIgnoreCase))
                pathDirs.Add(sys32);
        }
        else if (OperatingSystem.IsLinux() && ResolutionMode != DependencyResolutionMode.PrivateOnly)
        {
            foreach (var sysDir in new[] { "/usr/local/bin", "/usr/bin", "/bin" })
            {
                if (Directory.Exists(sysDir) && !pathDirs.Contains(sysDir, StringComparer.Ordinal))
                    pathDirs.Add(sysDir);
            }
        }

        psi.Environment["PATH"] = string.Join(Path.PathSeparator, pathDirs);
    }

    public static (bool Ok, string? Error) ValidateBinaryArchitecture(string filePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return (false, "Executable is missing.");

            // Always read directly from the stream (following Linux symlinks such as python3 -> python3.12!)
            // NEVER size the buffer with FileInfo.Length because on Linux FileInfo.Length of a symlink
            // returns the length of the link target path string (e.g. 10 bytes for "python3.12"), not the ELF binary!
            var header = new byte[512];
            int bytesRead;
            using (var fs = File.OpenRead(filePath))
                bytesRead = fs.Read(header, 0, header.Length);

            if (bytesRead < 4)
                return (false, "Executable is empty or truncated.");

            // Allow text/shebang scripts (e.g. private ffsubsync script inside private Python venv or test scripts)
            if (header[0] == (byte)'#' && header[1] == (byte)'!')
                return (true, null);

            var expectedArch = RuntimeInformation.ProcessArchitecture;

            if (OperatingSystem.IsLinux())
            {
                // ELF header: 0x7F 'E' 'L' 'F', e_machine at offset 18 (little-endian uint16)
                if (bytesRead >= 20 && header[0] == 0x7F && header[1] == (byte)'E' && header[2] == (byte)'L' && header[3] == (byte)'F')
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
                if (bytesRead >= 4 && header[0] == 0x7F && header[1] == (byte)'E' && header[2] == (byte)'L' && header[3] == (byte)'F')
                    return (false, "Wrong operating system binary: Linux ELF binary cannot run on Windows.");
                if (header[0] == (byte)'M' && header[1] == (byte)'Z' && bytesRead >= 64)
                {
                    int peOffset = BitConverter.ToInt32(header, 60);
                    if (peOffset > 0 && peOffset + 6 <= bytesRead &&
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
