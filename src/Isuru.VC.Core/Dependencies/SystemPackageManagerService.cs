using System.Diagnostics;

namespace Isuru.VC.Core.Dependencies;

public enum SystemPackageManagerKind
{
    None,
    Apt,
    Dnf,
    Pacman,
    Zypper,
    Winget
}

public sealed record SystemPackageResult(
    bool Success,
    SystemPackageManagerKind PackageManager,
    IReadOnlyList<string> Packages,
    int ExitCode,
    string Message,
    string? Details = null);

/// <summary>
/// Safe OS package-manager adapter for Ubuntu/Debian (APT), Fedora/RHEL (DNF),
/// Arch (pacman), openSUSE (zypper), and Windows (WinGet).
///
/// Safety rules:
/// - Never performs a full OS upgrade.
/// - Installs/updates ONLY the explicitly selected packages and their dependencies.
/// - On Linux, requests explicit user authorization through polkit (pkexec) when not root;
///   never bypasses OS permission prompts and never runs media encoding as root.
/// </summary>
public sealed class SystemPackageManagerService
{
    private readonly Func<string, string?> findUtility;
    private readonly Func<string, string[], CancellationToken, Task<(int ExitCode, string Stdout, string Stderr)>> runCommand;

    public SystemPackageManagerService(
        Func<string, string?>? findUtility = null,
        Func<string, string[], CancellationToken, Task<(int ExitCode, string Stdout, string Stderr)>>? runCommand = null)
    {
        this.findUtility = findUtility ?? SystemUtilityResolver.Find;
        this.runCommand = runCommand ?? DefaultRunCommandAsync;
    }

    public SystemPackageManagerKind DetectPackageManager()
    {
        if (OperatingSystem.IsWindows())
            return findUtility("winget") != null ? SystemPackageManagerKind.Winget : SystemPackageManagerKind.None;

        if (OperatingSystem.IsLinux())
        {
            if (findUtility("apt-get") != null) return SystemPackageManagerKind.Apt;
            if (findUtility("dnf") != null) return SystemPackageManagerKind.Dnf;
            if (findUtility("pacman") != null) return SystemPackageManagerKind.Pacman;
            if (findUtility("zypper") != null) return SystemPackageManagerKind.Zypper;
        }
        return SystemPackageManagerKind.None;
    }

    public bool CanElevateOnLinux()
        => OperatingSystem.IsLinux() && (PrivilegeDiagnosticsService.IsLinuxRoot() || findUtility("pkexec") != null);

    public string[] ResolvePackageNames(ManagedMediaTool tool, SystemPackageManagerKind pm)
    {
        return pm switch
        {
            SystemPackageManagerKind.Apt => tool switch
            {
                ManagedMediaTool.Ffmpeg or ManagedMediaTool.Ffprobe => ["ffmpeg"],
                ManagedMediaTool.Mpv => ["mpv"],
                ManagedMediaTool.YtDlp => ["yt-dlp"],
                ManagedMediaTool.Python => ["python3", "python3-venv"],
                _ => []
            },
            SystemPackageManagerKind.Dnf => tool switch
            {
                ManagedMediaTool.Ffmpeg or ManagedMediaTool.Ffprobe => ["ffmpeg"],
                ManagedMediaTool.Mpv => ["mpv"],
                ManagedMediaTool.YtDlp => ["yt-dlp"],
                ManagedMediaTool.Python => ["python3"],
                _ => []
            },
            SystemPackageManagerKind.Pacman => tool switch
            {
                ManagedMediaTool.Ffmpeg or ManagedMediaTool.Ffprobe => ["ffmpeg"],
                ManagedMediaTool.Mpv => ["mpv"],
                ManagedMediaTool.YtDlp => ["yt-dlp"],
                ManagedMediaTool.Deno => ["deno"],
                ManagedMediaTool.Python => ["python"],
                _ => []
            },
            SystemPackageManagerKind.Zypper => tool switch
            {
                ManagedMediaTool.Ffmpeg or ManagedMediaTool.Ffprobe => ["ffmpeg"],
                ManagedMediaTool.Mpv => ["mpv"],
                ManagedMediaTool.YtDlp => ["yt-dlp"],
                ManagedMediaTool.Python => ["python3"],
                _ => []
            },
            SystemPackageManagerKind.Winget => tool switch
            {
                ManagedMediaTool.Ffmpeg or ManagedMediaTool.Ffprobe => ["Gyan.FFmpeg"],
                ManagedMediaTool.Mpv => ["shinchiro.mpv"],
                ManagedMediaTool.YtDlp => ["yt-dlp.yt-dlp"],
                ManagedMediaTool.Deno => ["DenoLand.Deno"],
                ManagedMediaTool.Python => ["Python.Python.3.12"],
                _ => []
            },
            _ => []
        };
    }

    public static readonly string[] ProtectedFfmpegPackagePrefixes =
    [
        "ffmpeg",
        "ffprobe",
        "libavcodec",
        "libavformat",
        "libavfilter",
        "libavutil",
        "libavdevice",
        "libswscale",
        "libswresample",
        "libpostproc"
    ];

    public static bool IsProtectedFfmpegPackageName(string packageName)
    {
        var lower = (packageName ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(lower)) return false;
        // Strip arch suffix like libavcodec60:amd64
        int colon = lower.IndexOf(':');
        if (colon > 0) lower = lower[..colon];
        return ProtectedFfmpegPackagePrefixes.Any(p =>
            lower.Equals(p, StringComparison.Ordinal) ||
            lower.StartsWith(p, StringComparison.Ordinal));
    }

    public static IReadOnlyList<string> ParseAptSimulationFfmpegImpacts(string simulationStdout)
    {
        var impacts = new List<string>();
        foreach (var raw in (simulationStdout ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.StartsWith("Inst ", StringComparison.Ordinal) ||
                raw.StartsWith("Remv ", StringComparison.Ordinal) ||
                raw.StartsWith("Purg ", StringComparison.Ordinal) ||
                raw.StartsWith("Conf ", StringComparison.Ordinal))
            {
                var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && IsProtectedFfmpegPackageName(parts[1]))
                    impacts.Add(raw);
            }
        }
        return impacts.Distinct(StringComparer.Ordinal).ToList();
    }

    public async Task<(bool TouchesFfmpeg, IReadOnlyList<string> ImpactedPackages, string? RawOutput)>
        SimulateTransactionForFfmpegImpactAsync(
            IReadOnlyList<string> packages,
            bool upgradeOnly = false,
            CancellationToken token = default)
    {
        var pm = DetectPackageManager();
        if (pm != SystemPackageManagerKind.Apt)
            return (false, [], null);

        var aptGet = findUtility("apt-get");
        if (string.IsNullOrWhiteSpace(aptGet))
            return (false, [], null);

        var simArgs = new List<string> { "-s", "install" };
        if (upgradeOnly) simArgs.Add("--only-upgrade");
        simArgs.AddRange(packages);

        var (code, stdout, stderr) = await runCommand(aptGet, simArgs.ToArray(), token);
        var combined = stdout + "\n" + stderr;
        var impacts = ParseAptSimulationFfmpegImpacts(combined);
        return (impacts.Count > 0, impacts, combined);
    }

    public async Task<string> SnapshotSystemMultimediaPackagesAsync(CancellationToken token = default)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                if (findUtility("dpkg-query") is { } dpkgQuery)
                {
                    var (code, stdout, _) = await runCommand(dpkgQuery, ["-W", "-f=${Package}=${Version}\n", "ffmpeg", "libavcodec*", "libavformat*", "libavfilter*", "libavutil*", "libswscale*"], token);
                    if (code == 0 || !string.IsNullOrWhiteSpace(stdout))
                    {
                        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Where(l => !l.EndsWith('='))
                            .OrderBy(l => l, StringComparer.Ordinal);
                        return string.Join(';', lines);
                    }
                }
                else if (findUtility("dpkg") is { } dpkg)
                {
                    var (code, stdout, _) = await runCommand(dpkg, ["-l", "ffmpeg", "libavcodec*", "libavformat*"], token);
                    if (code == 0 || !string.IsNullOrWhiteSpace(stdout))
                        return stdout.Trim();
                }
            }
        }
        catch { }
        return "";
    }

    public Task<SystemPackageResult> InstallOrUpgradeToolAsync(
        ManagedMediaTool tool,
        bool upgradeOnly = false,
        CancellationToken token = default,
        bool blockIfTouchesFfmpeg = false)
    {
        var pm = DetectPackageManager();
        var pkgs = ResolvePackageNames(tool, pm);
        if (pm == SystemPackageManagerKind.None || pkgs.Length == 0)
        {
            return Task.FromResult(new SystemPackageResult(
                false, pm, pkgs, -1,
                $"No supported system package adapter is available for {ManagedToolRegistry.DisplayName(tool)} on this OS."));
        }
        return InstallOrUpgradePackagesAsync(pkgs, upgradeOnly, token, blockIfTouchesFfmpeg);
    }

    public async Task<SystemPackageResult> InstallOrUpgradePackagesAsync(
        IReadOnlyList<string> packages,
        bool upgradeOnly = false,
        CancellationToken token = default,
        bool blockIfTouchesFfmpeg = false)
    {
        var cleanPkgs = packages
            .Where(p => !string.IsNullOrWhiteSpace(p) && p.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '+' or ':'))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var pm = DetectPackageManager();
        if (cleanPkgs.Length == 0)
            return new SystemPackageResult(false, pm, cleanPkgs, -1, "No valid package names specified.");

        if (pm == SystemPackageManagerKind.None)
            return new SystemPackageResult(false, pm, cleanPkgs, -1, "No supported system package manager detected.");

        // Stage 11 hard guard: during Update All / non-FFmpeg installs, block any package transaction
        // that directly names or indirectly pulls/modifies FFmpeg or libav* packages!
        if (blockIfTouchesFfmpeg)
        {
            var directBlocked = cleanPkgs.Where(IsProtectedFfmpegPackageName).ToList();
            if (directBlocked.Count > 0)
            {
                return new SystemPackageResult(false, pm, cleanPkgs, -2,
                    $"Blocked package transaction to protect FFmpeg/FFprobe ({string.Join(", ", directBlocked)}). Manage FFmpeg exclusively via Smart FFmpeg Compatibility Manager.");
            }

            var (touches, impacts, rawSim) = await SimulateTransactionForFfmpegImpactAsync(cleanPkgs, upgradeOnly, token);
            if (touches)
            {
                return new SystemPackageResult(false, pm, cleanPkgs, -2,
                    $"Blocked OS package transaction because APT simulation showed it would modify FFmpeg / multimedia libraries: {string.Join("; ", impacts.Take(3))}. Manage FFmpeg exclusively via Smart FFmpeg Compatibility Manager.",
                    rawSim);
            }
        }

        if (pm == SystemPackageManagerKind.Winget)
        {
            var winget = findUtility("winget")!;
            foreach (var pkg in cleanPkgs)
            {
                var verb = upgradeOnly ? "upgrade" : "install";
                var args = new[] { verb, "--exact", "--id", pkg, "--accept-package-agreements", "--accept-source-agreements" };
                var (code, stdout, stderr) = await runCommand(winget, args, token);
                if (code != 0)
                {
                    var detail = FirstUsefulLine(stderr, stdout);
                    return new SystemPackageResult(false, pm, cleanPkgs, code,
                        $"WinGet {verb} failed for '{pkg}' (exit {code}): {detail}", stderr);
                }
            }
            return new SystemPackageResult(true, pm, cleanPkgs, 0, $"WinGet installed/updated: {string.Join(", ", cleanPkgs)}.");
        }

        // Linux package managers: require pkexec (polkit authorization) when not already root.
        bool isRoot = PrivilegeDiagnosticsService.IsLinuxRoot();
        string? pkexec = isRoot ? null : findUtility("pkexec");
        if (!isRoot && string.IsNullOrWhiteSpace(pkexec))
        {
            var manualCmd = BuildManualCommandHint(pm, cleanPkgs, upgradeOnly);
            return new SystemPackageResult(false, pm, cleanPkgs, -1,
                $"Polkit (pkexec) is unavailable for elevated system package installation. Run manually: {manualCmd}");
        }

        string exe;
        string[] cmdArgs;
        switch (pm)
        {
            case SystemPackageManagerKind.Apt:
            {
                var aptGet = findUtility("apt-get")!;
                // Refresh index only for clean install, then install/upgrade ONLY the selected packages (no full upgrade).
                if (!upgradeOnly)
                {
                    var updExe = isRoot ? aptGet : pkexec!;
                    var updArgs = isRoot ? new[] { "update" } : new[] { aptGet, "update" };
                    var updRes = await runCommand(updExe, updArgs, token);
                    if (updRes.ExitCode is 126 or 127)
                        return new SystemPackageResult(false, pm, cleanPkgs, updRes.ExitCode, "System package authorization was cancelled or denied.");
                }
                var aptArgs = new List<string> { "install", "-y" };
                if (upgradeOnly) aptArgs.Add("--only-upgrade");
                aptArgs.AddRange(cleanPkgs);
                exe = isRoot ? aptGet : pkexec!;
                cmdArgs = isRoot ? aptArgs.ToArray() : [aptGet, ..aptArgs];
                break;
            }
            case SystemPackageManagerKind.Dnf:
            {
                var dnf = findUtility("dnf")!;
                var sub = new List<string> { upgradeOnly ? "upgrade" : "install", "-y" };
                sub.AddRange(cleanPkgs);
                exe = isRoot ? dnf : pkexec!;
                cmdArgs = isRoot ? sub.ToArray() : [dnf, ..sub];
                break;
            }
            case SystemPackageManagerKind.Pacman:
            {
                var pac = findUtility("pacman")!;
                var sub = new List<string> { "-S", "--needed", "--noconfirm" };
                sub.AddRange(cleanPkgs);
                exe = isRoot ? pac : pkexec!;
                cmdArgs = isRoot ? sub.ToArray() : [pac, ..sub];
                break;
            }
            case SystemPackageManagerKind.Zypper:
            {
                var zyp = findUtility("zypper")!;
                var sub = new List<string> { "--non-interactive", upgradeOnly ? "update" : "install" };
                sub.AddRange(cleanPkgs);
                exe = isRoot ? zyp : pkexec!;
                cmdArgs = isRoot ? sub.ToArray() : [zyp, ..sub];
                break;
            }
            default:
                return new SystemPackageResult(false, pm, cleanPkgs, -1, "Unsupported package manager.");
        }

        var (exitCode, outStr, errStr) = await runCommand(exe, cmdArgs, token);
        if (exitCode == 0)
            return new SystemPackageResult(true, pm, cleanPkgs, 0, $"System package operation succeeded ({pm}): {string.Join(", ", cleanPkgs)}.");
        if (exitCode is 126 or 127)
            return new SystemPackageResult(false, pm, cleanPkgs, exitCode, "System package authorization was cancelled or denied by user.", errStr);

        return new SystemPackageResult(false, pm, cleanPkgs, exitCode,
            $"System package operation failed ({pm}, exit {exitCode}): {FirstUsefulLine(errStr, outStr)}", errStr);
    }

    public static string BuildManualCommandHint(SystemPackageManagerKind pm, IReadOnlyList<string> packages, bool upgradeOnly = false)
    {
        var joined = string.Join(' ', packages);
        return pm switch
        {
            SystemPackageManagerKind.Apt => upgradeOnly
                ? $"sudo apt-get update && sudo apt-get install --only-upgrade {joined}"
                : $"sudo apt-get update && sudo apt-get install {joined}",
            SystemPackageManagerKind.Dnf => $"sudo dnf {(upgradeOnly ? "upgrade" : "install")} {joined}",
            SystemPackageManagerKind.Pacman => $"sudo pacman -S --needed {joined}",
            SystemPackageManagerKind.Zypper => $"sudo zypper {(upgradeOnly ? "update" : "install")} {joined}",
            SystemPackageManagerKind.Winget => $"winget {(upgradeOnly ? "upgrade" : "install")} --exact --id {joined}",
            _ => $"Install {joined} with your OS package manager."
        };
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> DefaultRunCommandAsync(
        string exePath, string[] args, CancellationToken token)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (OperatingSystem.IsLinux())
            psi.Environment["DEBIAN_FRONTEND"] = "noninteractive";

        using var p = new Process { StartInfo = psi };
        p.Start();
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderrTask = p.StandardError.ReadToEndAsync();
        using var reg = token.Register(() => Tools.Kill(p));
        await p.WaitForExitAsync(token);
        return (p.ExitCode, await stdoutTask, await stderrTask);
    }

    private static string FirstUsefulLine(string stderr, string stdout)
    {
        foreach (var src in new[] { stderr, stdout })
        {
            var line = (src ?? "")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(l => !l.StartsWith("Reading ", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(line))
                return line.Length > 200 ? line[..200] + "…" : line;
        }
        return "See activity logs for details.";
    }
}
