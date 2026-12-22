using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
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
    string? UpdateGuidance);

public sealed class DependencyUpdateService
{
    private readonly MpvConfigurationService mpvConfig;
    private readonly MpvPluginManager pluginManager;
    private readonly HttpClient http;

    public DependencyUpdateService(
        MpvConfigurationService mpvConfig,
        MpvPluginManager pluginManager,
        HttpMessageHandler? handler = null)
    {
        this.mpvConfig = mpvConfig;
        this.pluginManager = pluginManager;
        http = handler != null ? new HttpClient(handler) : new HttpClient();
        http.Timeout = TimeSpan.FromSeconds(20);
        http.DefaultRequestHeaders.Add("User-Agent", "IsuruVC/2.0");
    }

    public async Task<IReadOnlyList<DependencyInfo>> InspectAllAsync(CancellationToken token = default)
    {
        var list = new List<DependencyInfo>();
        foreach (var tool in new[] { "ffmpeg", "ffprobe", "yt-dlp", "deno", "mpv", "ffsubsync" })
            list.Add(await InspectToolAsync(tool, token));

        var manifest = pluginManager.GetManifest();
        list.Add(InspectPlugin(manifest, MpvPluginManager.UoscId, "uosc (mpv Modern UI)", mpvConfig.IsUoscInstalledAndActive()));
        list.Add(InspectPlugin(manifest, MpvPluginManager.ThumbfastId, "thumbfast (mpv Thumbnails)", mpvConfig.IsThumbfastInstalledAndActive()));
        return list;
    }

    public async Task<DependencyInfo> InspectToolAsync(string toolName, CancellationToken token = default)
    {
        var path = Tools.Find(toolName);
        var isOptional = toolName == "ffsubsync";

        if (string.IsNullOrWhiteSpace(path))
        {
            return new DependencyInfo(
                toolName,
                toolName == "ffsubsync" ? "ffsubsync (optional auto-sync)" : toolName,
                false,
                "Not installed",
                "Missing",
                null,
                null,
                isOptional ? "Optional" : "Missing",
                false,
                BuildGuidance(toolName, "Missing"));
        }

        var ver = await GetToolVersionAsync(toolName, path, token);
        var source = DetectInstallSource(toolName, path);
        var canDirectUpdate = toolName == "yt-dlp" && source is "Local tools/" or "User binary" or "Standalone";

        return new DependencyInfo(
            toolName,
            toolName == "ffsubsync" ? "ffsubsync (optional auto-sync)" : toolName,
            true,
            ver,
            source,
            path,
            null,
            "Installed",
            canDirectUpdate,
            BuildGuidance(toolName, source));
    }

    public DependencyInfo InspectPlugin(PluginManifest manifest, string pluginId, string displayName, bool active)
    {
        var entry = manifest.Find(pluginId);
        if (entry == null)
        {
            return new DependencyInfo(
                pluginId, displayName, false, "Not installed", "Managed plugin", null, null,
                "Optional • Not installed", true, "Install from official GitHub release via Plugin Manager.");
        }

        var status = entry.Enabled
            ? (active ? "Installed & enabled" : "Installed (files missing — click Repair)")
            : "Installed (disabled)";

        return new DependencyInfo(
            pluginId, displayName, true, entry.Version, "Managed plugin", entry.InstallPath, null,
            status, true, "Managed inside Isuru's VC mpv-config directory.");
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
