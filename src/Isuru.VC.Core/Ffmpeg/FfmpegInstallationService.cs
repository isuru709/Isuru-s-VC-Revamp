using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Isuru.VC.Core.Ffmpeg;

/// <summary>
/// Resolves, verifies, and pins paired FFmpeg + FFprobe installations so binaries from
/// different builds are never mixed. Avoids untrusted current-working-directory lookups.
/// </summary>
public sealed class FfmpegInstallationService
{
    private readonly string appDataDir;
    private readonly object cacheLock = new();
    private FfmpegInstallation? activeCache;

    public FfmpegInstallationService(string? appDataDir = null)
    {
        this.appDataDir = appDataDir ?? AppConstants.DefaultAppDataDirectory();
    }

    public string AppDataDir => appDataDir;

    public FfmpegInstallationManifest LoadManifest() => FfmpegInstallationManifest.Load(appDataDir);

    public FfmpegInstallation? GetCachedActive()
    {
        lock (cacheLock) return activeCache;
    }

    public void InvalidateCache()
    {
        lock (cacheLock) activeCache = null;
    }

    /// <summary>
    /// Cleans up leftover staging directories or broken manifest references after an interrupted update/crash.
    /// </summary>
    public List<string> RecoverInterruptedInstallations()
    {
        var notes = new List<string>();
        var staging = FfmpegInstallationManifest.StagingDirectory(appDataDir);
        if (Directory.Exists(staging))
        {
            foreach (var dir in Directory.EnumerateDirectories(staging))
            {
                try
                {
                    Directory.Delete(dir, true);
                    notes.Add($"Cleaned interrupted FFmpeg staging folder: {Path.GetFileName(dir)}");
                }
                catch { }
            }
            foreach (var file in Directory.EnumerateFiles(staging))
            {
                try { File.Delete(file); } catch { }
            }
        }

        var manifest = LoadManifest();
        bool changed = false;

        // Prune broken managed entries whose executables no longer exist
        var validManaged = manifest.ManagedInstallations
            .Where(m => File.Exists(m.FfmpegPath) && File.Exists(m.FfprobePath))
            .ToList();
        if (validManaged.Count != manifest.ManagedInstallations.Count)
        {
            manifest.ManagedInstallations = validManaged;
            changed = true;
            notes.Add("Pruned missing managed FFmpeg installation records.");
        }

        if (!string.IsNullOrWhiteSpace(manifest.ActiveBuildId) &&
            !manifest.ManagedInstallations.Any(m => m.BuildId == manifest.ActiveBuildId))
        {
            if (!string.IsNullOrWhiteSpace(manifest.PreviousBuildId) &&
                manifest.ManagedInstallations.Any(m => m.BuildId == manifest.PreviousBuildId))
            {
                manifest.ActiveBuildId = manifest.PreviousBuildId;
                manifest.PreviousBuildId = null;
                notes.Add($"Recovered previous working FFmpeg build '{manifest.ActiveBuildId}' after incomplete installation.");
            }
            else
            {
                manifest.ActiveBuildId = null;
                notes.Add("Cleared broken active FFmpeg build reference; falling back to system FFmpeg.");
            }
            changed = true;
        }

        if (changed) manifest.Save(appDataDir);
        return notes;
    }

    /// <summary>
    /// Resolves and validates the active paired FFmpeg + FFprobe installation.
    /// Order: Custom (if configured) -> Active application-managed -> AppContext tools/ -> System PATH.
    /// </summary>
    public async Task<FfmpegInstallation?> ResolveActiveAsync(bool forceRefresh = false, CancellationToken token = default)
    {
        if (!forceRefresh)
        {
            lock (cacheLock)
            {
                if (activeCache != null && activeCache.IsValidPair && File.Exists(activeCache.FfmpegPath) && File.Exists(activeCache.FfprobePath))
                    return activeCache;
            }
        }

        var manifest = LoadManifest();
        var candidates = new List<(string Dir, string Source, bool IsManaged, bool IsCustom)>();

        if (!string.IsNullOrWhiteSpace(manifest.CustomFfmpegDirectory) &&
            manifest.UpdateMode == FfmpegUpdateMode.CustomInstallation)
        {
            candidates.Add((manifest.CustomFfmpegDirectory, "Custom installation", false, true));
        }

        if (!manifest.PreferSystemFfmpeg && !string.IsNullOrWhiteSpace(manifest.ActiveBuildId))
        {
            var active = manifest.ManagedInstallations.FirstOrDefault(m => m.BuildId == manifest.ActiveBuildId);
            if (active != null && Directory.Exists(active.DirectoryPath))
                candidates.Add((active.DirectoryPath, active.InstallSource, true, false));
        }

        // Bundled portable tools next to application executable (NEVER Environment.CurrentDirectory!)
        var baseTools = Path.Combine(AppContext.BaseDirectory, "tools");
        if (Directory.Exists(baseTools))
            candidates.Add((baseTools, "Bundled tools/", false, false));

        // Trusted PATH & standard install directories
        foreach (var dir in GetTrustedSearchDirectories())
            candidates.Add((dir, "System / PATH", false, false));

        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        FfmpegInstallation? firstInvalid = null;

        foreach (var (dir, source, isManaged, isCustom) in candidates)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            string fullDir;
            try { fullDir = Path.GetFullPath(dir.Trim('"')); }
            catch { continue; }
            if (!seen.Add(fullDir) || !Directory.Exists(fullDir)) continue;

            var ffmpegExe = Path.Combine(fullDir, ExeName("ffmpeg"));
            var ffprobeExe = Path.Combine(fullDir, ExeName("ffprobe"));
            if (!File.Exists(ffmpegExe) && !File.Exists(ffprobeExe)) continue;

            var inspected = await InspectPairAsync(ffmpegExe, ffprobeExe, source, isManaged, isCustom, token);
            if (inspected.IsValidPair)
            {
                lock (cacheLock) activeCache = inspected;
                Tools.SetActiveFfmpegInstallation(inspected);
                return inspected;
            }
            firstInvalid ??= inspected;
        }

        lock (cacheLock) activeCache = firstInvalid;
        if (firstInvalid != null && firstInvalid.IsValidPair)
            Tools.SetActiveFfmpegInstallation(firstInvalid);
        else
            Tools.SetActiveFfmpegInstallation(null);

        return firstInvalid;
    }

    /// <summary>
    /// Inspects an explicit FFmpeg + FFprobe pair in isolation (verifies both exist, are executable,
    /// return exit code 0 on -version, and belong to matching versions).
    /// </summary>
    public static async Task<FfmpegInstallation> InspectPairAsync(
        string ffmpegPath,
        string ffprobePath,
        string sourceHint,
        bool isAppManaged = false,
        bool isCustom = false,
        CancellationToken token = default)
    {
        var osName = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : RuntimeInformation.OSDescription;
        var arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;

        if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
        {
            return InvalidPair(ffmpegPath ?? "", ffprobePath ?? "", sourceHint, osName, arch, isAppManaged, isCustom,
                "FFmpeg executable not found at expected location.", now);
        }

        if (string.IsNullOrWhiteSpace(ffprobePath) || !File.Exists(ffprobePath))
        {
            return InvalidPair(ffmpegPath, ffprobePath ?? "", sourceHint, osName, arch, isAppManaged, isCustom,
                $"FFprobe executable is missing next to FFmpeg ('{Path.GetDirectoryName(ffmpegPath)}'). Paired FFmpeg and FFprobe binaries are required.", now);
        }

        if (!HasExecutablePermission(ffmpegPath))
        {
            return InvalidPair(ffmpegPath, ffprobePath, sourceHint, osName, arch, isAppManaged, isCustom,
                $"FFmpeg does not have execute permission: {ffmpegPath}", now);
        }

        if (!HasExecutablePermission(ffprobePath))
        {
            return InvalidPair(ffmpegPath, ffprobePath, sourceHint, osName, arch, isAppManaged, isCustom,
                $"FFprobe does not have execute permission: {ffprobePath}", now);
        }

        var ffRes = await RunVersionCommandAsync(ffmpegPath, token);
        if (ffRes.ExitCode != 0)
        {
            var detail = SummarizeCommandFailure(ffRes.Stderr, ffRes.ExitCode, ffRes.ExceptionMessage);
            return InvalidPair(ffmpegPath, ffprobePath, sourceHint, osName, arch, isAppManaged, isCustom,
                $"FFmpeg failed version verification: {detail}", now);
        }

        var fpRes = await RunVersionCommandAsync(ffprobePath, token);
        if (fpRes.ExitCode != 0)
        {
            var detail = SummarizeCommandFailure(fpRes.Stderr, fpRes.ExitCode, fpRes.ExceptionMessage);
            return InvalidPair(ffmpegPath, ffprobePath, sourceHint, osName, arch, isAppManaged, isCustom,
                $"FFprobe failed version verification: {detail}", now);
        }

        var ffVerLine = FirstLine(ffRes.Stdout);
        var fpVerLine = FirstLine(fpRes.Stdout);
        var ffVerToken = ExtractVersionToken(ffVerLine);
        var fpVerToken = ExtractVersionToken(fpVerLine);
        var configLine = ExtractConfigurationLine(ffRes.Stdout);

        if (!string.Equals(ffVerToken, fpVerToken, StringComparison.OrdinalIgnoreCase))
        {
            return new FfmpegInstallation(
                "mismatched",
                Path.GetFullPath(ffmpegPath),
                Path.GetFullPath(ffprobePath),
                ffVerLine,
                fpVerLine,
                configLine,
                sourceHint,
                "Unknown",
                osName,
                arch,
                ComputeFileSha256(ffmpegPath),
                ComputeFileSha256(ffprobePath),
                false,
                isAppManaged,
                isCustom,
                false,
                $"Mismatched FFmpeg ({ffVerToken}) and FFprobe ({fpVerToken}) versions in '{Path.GetDirectoryName(ffmpegPath)}'. Use matching binaries from the same build.",
                now);
        }

        var (resolvedSource, isPkgManaged) = await DetectPackageOwnershipAsync(ffmpegPath, sourceHint, isAppManaged, isCustom, token);
        var ffSha = ComputeFileSha256(ffmpegPath);
        var fpSha = ComputeFileSha256(ffprobePath);
        var buildId = isAppManaged
            ? Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(ffmpegPath)) ?? "managed")
            : $"local-{SanitizeBuildId(ffVerToken)}-{(ffSha.Length >= 8 ? ffSha[..8] : "0")}";
        var channel = InferChannel(ffVerToken, resolvedSource);

        return new FfmpegInstallation(
            buildId,
            Path.GetFullPath(ffmpegPath),
            Path.GetFullPath(ffprobePath),
            ffVerLine,
            fpVerLine,
            configLine,
            resolvedSource,
            channel,
            osName,
            arch,
            ffSha,
            fpSha,
            isPkgManaged,
            isAppManaged,
            isCustom,
            true,
            null,
            now);
    }

    public static async Task<(string Source, bool IsPackageManaged)> DetectPackageOwnershipAsync(
        string exePath,
        string fallbackHint,
        bool isAppManaged,
        bool isCustom,
        CancellationToken token)
    {
        if (isAppManaged) return (string.IsNullOrWhiteSpace(fallbackHint) ? "Application managed" : fallbackHint, false);
        if (isCustom) return ("Custom installation", false);

        var full = Path.GetFullPath(exePath);
        var baseTools = Path.Combine(AppContext.BaseDirectory, "tools");
        if (full.StartsWith(baseTools, StringComparison.OrdinalIgnoreCase))
            return ("Bundled tools/", false);

        if (OperatingSystem.IsLinux())
        {
            if (full.StartsWith("/snap/", StringComparison.Ordinal)) return ("Snap package", true);
            if (full.Contains("flatpak", StringComparison.OrdinalIgnoreCase)) return ("Flatpak", true);
            if (full.Contains("/.local/bin/", StringComparison.Ordinal) || full.Contains("/.local/pipx/", StringComparison.Ordinal))
                return ("pipx / user local", true);

            // Verify actual package-manager ownership instead of guessing solely from /usr/bin/
            if (Tools.Find("dpkg") is { } dpkg)
            {
                var r = await RunQuickCommandAsync(dpkg, ["-S", full], token);
                if (r.ExitCode == 0 && !string.IsNullOrWhiteSpace(r.Stdout))
                    return ($"APT/dpkg ({r.Stdout.Split(':')[0].Trim()})", true);
            }
            if (Tools.Find("rpm") is { } rpm)
            {
                var r = await RunQuickCommandAsync(rpm, ["-qf", full], token);
                if (r.ExitCode == 0 && !string.IsNullOrWhiteSpace(r.Stdout))
                    return ($"RPM ({FirstLine(r.Stdout)})", true);
            }
            if (Tools.Find("pacman") is { } pacman)
            {
                var r = await RunQuickCommandAsync(pacman, ["-Qo", full], token);
                if (r.ExitCode == 0 && !string.IsNullOrWhiteSpace(r.Stdout))
                    return ("Pacman package", true);
            }

            if (full.StartsWith("/usr/bin/", StringComparison.Ordinal) || full.StartsWith("/bin/", StringComparison.Ordinal))
                return ("System package", true);

            return ("Standalone / PATH", false);
        }

        if (OperatingSystem.IsWindows())
        {
            if (full.Contains("WinGet", StringComparison.OrdinalIgnoreCase)) return ("WinGet", true);
            if (full.Contains("scoop", StringComparison.OrdinalIgnoreCase)) return ("Scoop", true);
            if (full.Contains("chocolatey", StringComparison.OrdinalIgnoreCase)) return ("Chocolatey", true);
            if (full.Contains("Program Files", StringComparison.OrdinalIgnoreCase)) return ("Program Files", false);
            return ("Standalone / PATH", false);
        }

        return (fallbackHint, false);
    }

    public static bool HasExecutablePermission(string filePath)
    {
        if (!File.Exists(filePath)) return false;
        if (OperatingSystem.IsWindows()) return true;
        try
        {
            var mode = File.GetUnixFileMode(filePath);
            return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch
        {
            return true;
        }
    }

    public static string ComputeFileSha256(string filePath)
    {
        try
        {
            using var fs = File.OpenRead(filePath);
            return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        }
        catch
        {
            return "";
        }
    }

    public static string ExtractVersionToken(string versionLine)
    {
        var m = Regex.Match(versionLine ?? "", @"(?:ffmpeg|ffprobe)\s+version\s+(\S+)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.Trim() : "unknown";
    }

    public static string ExtractConfigurationLine(string fullStdout)
    {
        foreach (var line in (fullStdout ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("configuration:", StringComparison.OrdinalIgnoreCase))
                return line["configuration:".Length..].Trim();
        }
        return "";
    }

    private static string InferChannel(string versionToken, string source)
    {
        if (source.Contains("APT", StringComparison.OrdinalIgnoreCase) || source.Contains("System", StringComparison.OrdinalIgnoreCase))
            return "Distro Stable";
        if (versionToken.Contains("git", StringComparison.OrdinalIgnoreCase) || versionToken.StartsWith("N-", StringComparison.OrdinalIgnoreCase))
            return "Git / Nightly";
        return "Stable Release";
    }

    private static string SanitizeBuildId(string s)
        => Regex.Replace(s ?? "unknown", @"[^a-zA-Z0-9\._-]+", "-").Trim('-');

    private static string ExeName(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    private static IEnumerable<string> GetTrustedSearchDirectories()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(d => !string.IsNullOrWhiteSpace(d) && d.Trim() != "." && !string.Equals(d.Trim(), Environment.CurrentDirectory, StringComparison.OrdinalIgnoreCase));

        var dirs = new List<string>
        {
            AppContext.BaseDirectory,
            Path.Combine(home, ".local", "bin")
        };
        if (OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(pf))
        {
            dirs.Add(Path.Combine(pf, "ffmpeg", "bin"));
        }
        dirs.AddRange(pathDirs);
        return dirs;
    }

    private static FfmpegInstallation InvalidPair(
        string ffmpegPath, string ffprobePath, string source, string osName, string arch,
        bool isAppManaged, bool isCustom, string error, DateTimeOffset now)
        => new("invalid", ffmpegPath, ffprobePath, "unavailable", "unavailable", "", source, "Unknown",
            osName, arch, "", "", false, isAppManaged, isCustom, false, error, now);

    private static string FirstLine(string text)
        => (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";

    private static string SummarizeCommandFailure(string stderr, int exitCode, string? exMsg)
    {
        if (!string.IsNullOrWhiteSpace(exMsg)) return exMsg;
        var line = FirstLine(stderr);
        if (!string.IsNullOrWhiteSpace(line)) return $"exit {exitCode}: {line}";
        return $"exited with code {exitCode}";
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr, string? ExceptionMessage)> RunVersionCommandAsync(string exePath, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            using var p = new Process { StartInfo = Tools.StartInfo(exePath, ["-version"]) };
            p.Start();
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            using var reg = cts.Token.Register(() => Tools.Kill(p));
            await p.WaitForExitAsync(cts.Token);
            return (p.ExitCode, await stdout, await stderr, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return (-1, "", "", ex.Message);
        }
    }

    private static async Task<(int ExitCode, string Stdout)> RunQuickCommandAsync(string exe, string[] args, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var p = new Process { StartInfo = Tools.StartInfo(exe, args) };
            p.Start();
            var stdout = p.StandardOutput.ReadToEndAsync();
            using var reg = cts.Token.Register(() => Tools.Kill(p));
            await p.WaitForExitAsync(cts.Token);
            return (p.ExitCode, await stdout);
        }
        catch
        {
            return (-1, "");
        }
    }
}
