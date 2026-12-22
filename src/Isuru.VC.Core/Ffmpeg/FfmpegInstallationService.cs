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
    /// Resolves and validates the active paired FFmpeg + FFprobe installation according to
    /// DependencyResolutionMode (HybridAutomatic default, PrivateOnly, or SystemPreferred).
    /// Always enforces paired FFmpeg + FFprobe from the SAME directory/build — never mixes private
    /// ffmpeg with system ffprobe.
    /// </summary>
    public async Task<FfmpegInstallation?> ResolveActiveAsync(
        bool forceRefresh = false,
        CancellationToken token = default,
        Isuru.VC.Core.Dependencies.DependencyResolutionMode? modeOverride = null)
    {
        var mode = modeOverride ?? Isuru.VC.Core.Dependencies.ManagedToolRegistry.Default.ResolutionMode;

        if (!forceRefresh)
        {
            lock (cacheLock)
            {
                if (activeCache != null && activeCache.IsValidPair &&
                    File.Exists(activeCache.FfmpegPath) && File.Exists(activeCache.FfprobePath) &&
                    (mode != Isuru.VC.Core.Dependencies.DependencyResolutionMode.PrivateOnly ||
                     Isuru.VC.Core.Dependencies.ManagedToolRegistry.IsInsideRoot(activeCache.FfmpegPath, appDataDir)))
                    return activeCache;
            }
        }

        var manifest = LoadManifest();
        var privatePair = await ResolvePrivatePairAsync(manifest, token);
        var systemPair = mode == Isuru.VC.Core.Dependencies.DependencyResolutionMode.PrivateOnly
            ? null
            : await ResolveSystemPairAsync(token);

        FfmpegInstallation? chosen = null;

        if (mode == Isuru.VC.Core.Dependencies.DependencyResolutionMode.PrivateOnly)
        {
            chosen = privatePair;
        }
        else if (mode == Isuru.VC.Core.Dependencies.DependencyResolutionMode.SystemPreferred)
        {
            chosen = systemPair is { IsValidPair: true } ? systemPair : privatePair;
        }
        else
        {
            // HybridAutomatic:
            // 1. If user or smart hardware comparison selected System FFmpeg and it is valid, use it.
            // 2. Otherwise prefer valid Private pair; if Private is missing/broken, seamlessly fall back to verified System pair!
            if (manifest.PreferSystemFfmpeg && systemPair is { IsValidPair: true })
                chosen = systemPair;
            else if (privatePair is { IsValidPair: true })
                chosen = privatePair;
            else if (systemPair is { IsValidPair: true })
                chosen = systemPair;
            else
                chosen = privatePair ?? systemPair;
        }

        lock (cacheLock) activeCache = chosen;
        Tools.SetActiveFfmpegInstallation(chosen is { IsValidPair: true } ? chosen : null);
        return chosen;
    }

    public async Task<FfmpegInstallation?> ResolvePrivatePairAsync(
        FfmpegInstallationManifest? manifest = null,
        CancellationToken token = default)
    {
        manifest ??= LoadManifest();

        if (!string.IsNullOrWhiteSpace(manifest.ActiveBuildId))
        {
            var active = manifest.ManagedInstallations.FirstOrDefault(m => m.BuildId == manifest.ActiveBuildId);
            if (active != null &&
                Isuru.VC.Core.Dependencies.ManagedToolRegistry.IsInsideRoot(active.FfmpegPath, appDataDir) &&
                Isuru.VC.Core.Dependencies.ManagedToolRegistry.IsInsideRoot(active.FfprobePath, appDataDir))
            {
                var inspected = await InspectPairAsync(active.FfmpegPath, active.FfprobePath, active.InstallSource, true, active.IsCustom, token);
                return inspected with { BuildId = active.BuildId, Channel = active.Channel, VerifiedWorkingEncoders = active.VerifiedWorkingEncoders };
            }
        }

        var installsDir = FfmpegInstallationManifest.InstallationsDirectory(appDataDir);
        if (Directory.Exists(installsDir))
        {
            foreach (var dir in Directory.EnumerateDirectories(installsDir).OrderByDescending(Directory.GetCreationTimeUtc))
            {
                var ff = Path.Combine(dir, ExeName("ffmpeg"));
                var fp = Path.Combine(dir, ExeName("ffprobe"));
                if (!File.Exists(ff) || !File.Exists(fp)) continue;
                var inspected = await InspectPairAsync(ff, fp, "Application managed (private)", true, false, token);
                if (inspected.IsValidPair) return inspected;
            }
        }

        return null;
    }

    /// <summary>
    /// Discovers and verifies a trusted system-installed paired FFmpeg + FFprobe (same directory, matching version).
    /// </summary>
    public async Task<FfmpegInstallation?> ResolveSystemPairAsync(CancellationToken token = default)
    {
        var ff = Isuru.VC.Core.Dependencies.ManagedToolRegistry.Default.FindSystemExecutable(Isuru.VC.Core.Dependencies.ManagedMediaTool.Ffmpeg);
        if (string.IsNullOrWhiteSpace(ff)) return null;
        var dir = Path.GetDirectoryName(ff);
        if (string.IsNullOrWhiteSpace(dir)) return null;
        var fp = Path.Combine(dir, ExeName("ffprobe"));
        if (!File.Exists(fp)) return null;
        var inspected = await InspectPairAsync(ff, fp, "System installed", isAppManaged: false, isCustom: false, token);
        return inspected.IsValidPair ? inspected : null;
    }

    /// <summary>
    /// Stage 4: Compares private vs system FFmpeg pairs by REAL verified GPU encoder support.
    /// Does NOT prioritize raw version number over working hardware encoding!
    /// Returns recommendation details and optionally switches active selection in HybridAutomatic mode
    /// while preserving both installations.
    /// </summary>
    public async Task<(FfmpegInstallation? Recommended, FfmpegInstallation? PrivatePair, FfmpegInstallation? SystemPair, string Explanation)>
        ComparePrivateAndSystemByHardwareAsync(
            bool applyRecommendationInHybridMode = false,
            CancellationToken token = default)
    {
        var manifest = LoadManifest();
        var priv = await ResolvePrivatePairAsync(manifest, token);
        var sys = await ResolveSystemPairAsync(token);

        if (priv is not { IsValidPair: true } && sys is not { IsValidPair: true })
            return (null, priv, sys, "Neither private nor system FFmpeg is currently installed.");

        if (priv is not { IsValidPair: true })
            return (sys, priv, sys, $"System FFmpeg {sys!.ShortVersion} is active (no private FFmpeg installed).");

        if (sys is not { IsValidPair: true })
            return (priv, priv, sys, $"Private FFmpeg {priv.ShortVersion} is active (no system FFmpeg detected).");

        var privCaps = await new Isuru.VC.Core.Capabilities.EncoderCapabilityService(
            findFfmpeg: () => priv.FfmpegPath,
            cachePath: Path.Combine(Path.GetTempPath(), $"isuru-vc-cmp-priv-{priv.FfmpegSha256[..Math.Min(8, priv.FfmpegSha256.Length)]}.json"))
            .DetectAllAsync(forceRefresh: false, token: token);

        var sysCaps = await new Isuru.VC.Core.Capabilities.EncoderCapabilityService(
            findFfmpeg: () => sys.FfmpegPath,
            cachePath: Path.Combine(Path.GetTempPath(), $"isuru-vc-cmp-sys-{sys.FfmpegSha256[..Math.Min(8, sys.FfmpegSha256.Length)]}.json"))
            .DetectAllAsync(forceRefresh: false, token: token);

        var privDevTuples = ExtractHardwareDeviceTuples(privCaps.Capabilities);
        var sysDevTuples = ExtractHardwareDeviceTuples(sysCaps.Capabilities);
        var privKeys = privDevTuples.ToDictionary(d => d.TupleKey, d => d, StringComparer.Ordinal);
        var sysKeys = sysDevTuples.ToDictionary(d => d.TupleKey, d => d, StringComparer.Ordinal);

        var onlyInSys = sysKeys.Keys.Except(privKeys.Keys, StringComparer.Ordinal).Select(k => sysKeys[k]).ToList();
        var onlyInPriv = privKeys.Keys.Except(sysKeys.Keys, StringComparer.Ordinal).Select(k => privKeys[k]).ToList();
        bool hasTradeoff = onlyInSys.Count > 0 && onlyInPriv.Count > 0;

        FfmpegInstallation winner;
        string note;
        if (sysDevTuples.Count > privDevTuples.Count)
        {
            winner = sys with { VerifiedWorkingEncoders = sysCaps.Capabilities.Where(c => c.IsUsable).Select(c => c.EncoderId).ToArray() };
            var tradeoffText = hasTradeoff
                ? $" Tradeoff: gains [{string.Join(", ", onlyInSys.Select(d => d.DisplayLabel))}] but private uniquely had [{string.Join(", ", onlyInPriv.Select(d => d.DisplayLabel))}]."
                : "";
            note = $"System FFmpeg {sys.ShortVersion} recommended: {sysDevTuples.Count} verified per-device GPU capability tuple(s) ({string.Join(", ", sysDevTuples.Select(d => d.DisplayLabel))}) vs Private FFmpeg {priv.ShortVersion} ({privDevTuples.Count} tuple(s)).{tradeoffText} Both installations are preserved.";
            if (applyRecommendationInHybridMode &&
                Isuru.VC.Core.Dependencies.ManagedToolRegistry.Default.ResolutionMode == Isuru.VC.Core.Dependencies.DependencyResolutionMode.HybridAutomatic)
            {
                manifest.PreferSystemFfmpeg = true;
                manifest.Save(appDataDir);
                InvalidateCache();
                Tools.SetActiveFfmpegInstallation(winner);
            }
        }
        else
        {
            winner = priv with { VerifiedWorkingEncoders = privCaps.Capabilities.Where(c => c.IsUsable).Select(c => c.EncoderId).ToArray() };
            var tradeoffText = hasTradeoff
                ? $" Tradeoff: private has [{string.Join(", ", onlyInPriv.Select(d => d.DisplayLabel))}] while system uniquely has [{string.Join(", ", onlyInSys.Select(d => d.DisplayLabel))}]."
                : "";
            note = $"Private FFmpeg {priv.ShortVersion} recommended: {privDevTuples.Count} verified per-device GPU capability tuple(s) vs System FFmpeg {sys.ShortVersion} ({sysDevTuples.Count} tuple(s)).{tradeoffText} Both installations are preserved.";
            if (applyRecommendationInHybridMode &&
                Isuru.VC.Core.Dependencies.ManagedToolRegistry.Default.ResolutionMode == Isuru.VC.Core.Dependencies.DependencyResolutionMode.HybridAutomatic)
            {
                manifest.PreferSystemFfmpeg = false;
                manifest.Save(appDataDir);
                InvalidateCache();
                Tools.SetActiveFfmpegInstallation(winner);
            }
        }

        return (winner, priv, sys, note);
    }

    public static List<DeviceEncoderCapabilityKey> ExtractHardwareDeviceTuples(IReadOnlyList<Isuru.VC.Core.Capabilities.EncoderCapability> caps)
    {
        var list = new List<DeviceEncoderCapabilityKey>();
        foreach (var cap in caps.Where(c => c.IsUsable && c.Family != "cpu"))
        {
            var devs = cap.UsableDevices is { Count: > 0 }
                ? cap.UsableDevices
                : [new Isuru.VC.Core.Capabilities.UsableDeviceOption(cap.DeviceIdentifier ?? "auto", cap.DeviceName, cap.HardwareVendor, cap.Supports8Bit, cap.Supports10Bit, cap.Supports12Bit)];
            foreach (var d in devs)
            {
                if (d.Supports8Bit) list.Add(new DeviceEncoderCapabilityKey(d.DeviceId, d.Vendor, d.DeviceName, cap.EncoderId, 8, cap.PreferredVerifiedProfile, true));
                if (d.Supports10Bit) list.Add(new DeviceEncoderCapabilityKey(d.DeviceId, d.Vendor, d.DeviceName, cap.EncoderId, 10, cap.PreferredVerifiedProfile, true));
                if (d.Supports12Bit) list.Add(new DeviceEncoderCapabilityKey(d.DeviceId, d.Vendor, d.DeviceName, cap.EncoderId, 12, cap.PreferredVerifiedProfile, true));
            }
        }
        return list.GroupBy(x => x.TupleKey, StringComparer.Ordinal).Select(g => g.First()).ToList();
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
