using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Isuru.VC.Core.Dependencies;

namespace Isuru.VC.Core.Player;

public sealed record PluginReleaseInfo(string PluginId, string Version, string DownloadUrl, string? SecondaryConfigUrl = null);

public sealed class MpvPluginManager
{
    public const string UoscId = "uosc";
    public const string ThumbfastId = "thumbfast";

    private const long MaxPluginArchiveBytes = 40 * 1024 * 1024;
    private const int MaxZipEntries = 400;

    private static readonly HashSet<string> AllowedArchiveExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".lua", ".conf", ".ttf", ".otf", ".json", ".txt", ".md", ".svg", ".png", ".exe", ".bin", ""
    };

    private readonly MpvConfigurationService configService;
    private readonly HttpClient http;

    public MpvPluginManager(MpvConfigurationService configService, HttpMessageHandler? handler = null)
    {
        this.configService = configService;
        http = handler != null ? new HttpClient(handler) : new HttpClient();
        http.Timeout = TimeSpan.FromSeconds(45);
        http.DefaultRequestHeaders.Add("User-Agent", "IsuruVC/2.0");
    }

    public string ManifestPath => PluginManifest.DefaultPath(configService.ManagedConfigDir);

    public PluginManifest GetManifest() => PluginManifest.Load(ManifestPath);

    public async Task<PluginReleaseInfo> CheckLatestReleaseAsync(string pluginId, CancellationToken token = default)
    {
        if (pluginId.Equals(UoscId, StringComparison.OrdinalIgnoreCase))
        {
            using var resp = await http.GetAsync("https://api.github.com/repos/tomasklaen/uosc/releases/latest", token);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(token);
            using var doc = JsonDocument.Parse(json);
            var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "latest";
            string? zipUrl = null;
            string? confUrl = null;
            if (doc.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.GetProperty("name").GetString() ?? "";
                    var url = a.GetProperty("browser_download_url").GetString();
                    if (name.Equals("uosc.zip", StringComparison.OrdinalIgnoreCase)) zipUrl = url;
                    else if (name.Equals("uosc.conf", StringComparison.OrdinalIgnoreCase)) confUrl = url;
                }
            }
            if (string.IsNullOrWhiteSpace(zipUrl))
                throw new InvalidOperationException("Official uosc release did not include uosc.zip.");
            return new PluginReleaseInfo(UoscId, tag, zipUrl, confUrl);
        }

        if (pluginId.Equals(ThumbfastId, StringComparison.OrdinalIgnoreCase))
        {
            using var resp = await http.GetAsync("https://api.github.com/repos/po5/thumbfast/commits/master", token);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(token);
            using var doc = JsonDocument.Parse(json);
            var sha = doc.RootElement.GetProperty("sha").GetString() ?? "master";
            var shortSha = sha.Length >= 12 ? sha[..12] : sha;
            return new PluginReleaseInfo(
                ThumbfastId,
                shortSha,
                $"https://raw.githubusercontent.com/po5/thumbfast/{sha}/thumbfast.lua",
                $"https://raw.githubusercontent.com/po5/thumbfast/{sha}/thumbfast.conf");
        }

        throw new ArgumentException($"Unsupported plugin ID: {pluginId}");
    }

    public async Task<ManagedPluginEntry> InstallOrUpdateUoscAsync(
        PluginReleaseInfo? release = null,
        CancellationToken token = default)
    {
        release ??= await CheckLatestReleaseAsync(UoscId, token);
        var zipBytes = await DownloadBytesCheckedAsync(release.DownloadUrl, token);
        byte[]? confBytes = null;
        if (!string.IsNullOrWhiteSpace(release.SecondaryConfigUrl))
        {
            try { confBytes = await DownloadBytesCheckedAsync(release.SecondaryConfigUrl, token); }
            catch { }
        }
        return InstallUoscFromArchiveBytes(zipBytes, release.Version, release.DownloadUrl, confBytes);
    }

    public ManagedPluginEntry InstallUoscFromArchiveBytes(
        byte[] zipBytes,
        string version,
        string source,
        byte[]? confBytes = null)
    {
        configService.EnsureDirectoryLayout();
        var stageDir = Path.Combine(Path.GetTempPath(), "isuru-uosc-stage-" + Guid.NewGuid().ToString("N"));
        var backupDir = Path.Combine(Path.GetTempPath(), "isuru-uosc-bak-" + Guid.NewGuid().ToString("N"));
        var scriptsUosc = Path.Combine(configService.ManagedConfigDir, "scripts", "uosc");
        var disabledUosc = Path.Combine(configService.ManagedConfigDir, "disabled-scripts", "uosc");
        var fontsDir = Path.Combine(configService.ManagedConfigDir, "fonts");
        bool backedUp = false;

        try
        {
            Directory.CreateDirectory(stageDir);
            ExtractPluginZipSafely(zipBytes, stageDir);

            var stagedMain = Path.Combine(stageDir, "scripts", "uosc", "main.lua");
            if (!File.Exists(stagedMain))
                throw new InvalidOperationException("Staged uosc archive is invalid: missing scripts/uosc/main.lua.");

            // Backup existing installation before touching target
            if (Directory.Exists(scriptsUosc))
            {
                Directory.CreateDirectory(backupDir);
                CopyDirectory(scriptsUosc, Path.Combine(backupDir, "uosc"));
                backedUp = true;
            }

            if (Directory.Exists(scriptsUosc)) Directory.Delete(scriptsUosc, true);
            if (Directory.Exists(disabledUosc)) Directory.Delete(disabledUosc, true);

            CopyDirectory(Path.Combine(stageDir, "scripts", "uosc"), scriptsUosc);

            var stagedFonts = Path.Combine(stageDir, "fonts");
            if (Directory.Exists(stagedFonts))
                CopyDirectory(stagedFonts, fontsDir);

            // Preserve executable bits for uosc ziggy helper binary on Linux if present
            if (!OperatingSystem.IsWindows())
            {
                var binDir = Path.Combine(scriptsUosc, "bin");
                if (Directory.Exists(binDir))
                {
                    foreach (var bin in Directory.EnumerateFiles(binDir, "ziggy-linux*"))
                    {
                        try
                        {
                            File.SetUnixFileMode(bin,
                                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
                        }
                        catch { }
                    }
                }
            }

            var confTarget = Path.Combine(configService.ManagedConfigDir, "script-opts", "uosc.conf");
            if (confBytes is { Length: > 0 } && !File.Exists(confTarget))
                File.WriteAllBytes(confTarget, confBytes);

            var sha = Convert.ToHexString(SHA256.HashData(zipBytes));
            var entry = new ManagedPluginEntry(UoscId, "uosc Modern UI", version, source, scriptsUosc, true, DateTimeOffset.UtcNow, sha);
            var manifest = GetManifest();
            manifest.Upsert(entry);
            manifest.Save(ManifestPath);
            return entry;
        }
        catch
        {
            // Rollback on any staging/activation error
            if (backedUp && Directory.Exists(Path.Combine(backupDir, "uosc")))
            {
                try
                {
                    if (Directory.Exists(scriptsUosc)) Directory.Delete(scriptsUosc, true);
                    CopyDirectory(Path.Combine(backupDir, "uosc"), scriptsUosc);
                }
                catch { }
            }
            throw;
        }
        finally
        {
            if (Directory.Exists(stageDir)) try { Directory.Delete(stageDir, true); } catch { }
            if (Directory.Exists(backupDir)) try { Directory.Delete(backupDir, true); } catch { }
        }
    }

    public async Task<ManagedPluginEntry> InstallOrUpdateThumbfastAsync(
        PluginReleaseInfo? release = null,
        CancellationToken token = default)
    {
        release ??= await CheckLatestReleaseAsync(ThumbfastId, token);
        var luaBytes = await DownloadBytesCheckedAsync(release.DownloadUrl, token);
        byte[]? confBytes = null;
        if (!string.IsNullOrWhiteSpace(release.SecondaryConfigUrl))
        {
            try { confBytes = await DownloadBytesCheckedAsync(release.SecondaryConfigUrl, token); }
            catch { }
        }
        return InstallThumbfastFromBytes(luaBytes, release.Version, release.DownloadUrl, confBytes);
    }

    public ManagedPluginEntry InstallThumbfastFromBytes(
        byte[] luaBytes,
        string version,
        string source,
        byte[]? confBytes = null)
    {
        configService.EnsureDirectoryLayout();
        var text = System.Text.Encoding.UTF8.GetString(luaBytes);
        if (!text.Contains("mp.", StringComparison.Ordinal) || luaBytes.Length < 200)
            throw new InvalidOperationException("Downloaded thumbfast.lua failed validation.");

        var target = Path.Combine(configService.ManagedConfigDir, "scripts", "thumbfast.lua");
        var disabled = Path.Combine(configService.ManagedConfigDir, "disabled-scripts", "thumbfast.lua");
        var backup = target + ".bak";
        bool backedUp = false;

        try
        {
            if (File.Exists(target))
            {
                File.Copy(target, backup, overwrite: true);
                backedUp = true;
            }
            if (File.Exists(disabled)) File.Delete(disabled);

            File.WriteAllBytes(target, luaBytes);
            var confTarget = Path.Combine(configService.ManagedConfigDir, "script-opts", "thumbfast.conf");
            if (confBytes is { Length: > 0 } && !File.Exists(confTarget))
                File.WriteAllBytes(confTarget, confBytes);

            var sha = Convert.ToHexString(SHA256.HashData(luaBytes));
            var entry = new ManagedPluginEntry(ThumbfastId, "thumbfast Thumbnails", version, source, target, true, DateTimeOffset.UtcNow, sha);
            var manifest = GetManifest();
            manifest.Upsert(entry);
            manifest.Save(ManifestPath);
            if (File.Exists(backup)) try { File.Delete(backup); } catch { }
            return entry;
        }
        catch
        {
            if (backedUp && File.Exists(backup))
            {
                try { File.Move(backup, target, overwrite: true); } catch { }
            }
            throw;
        }
    }

    public void SetPluginEnabled(string pluginId, bool enabled)
    {
        configService.EnsureDirectoryLayout();
        var manifest = GetManifest();
        var existing = manifest.Find(pluginId)
            ?? throw new InvalidOperationException($"Plugin '{pluginId}' is not installed.");

        if (pluginId.Equals(UoscId, StringComparison.OrdinalIgnoreCase))
        {
            var active = Path.Combine(configService.ManagedConfigDir, "scripts", "uosc");
            var disabled = Path.Combine(configService.ManagedConfigDir, "disabled-scripts", "uosc");
            if (enabled && Directory.Exists(disabled))
            {
                if (Directory.Exists(active)) Directory.Delete(active, true);
                Directory.Move(disabled, active);
            }
            else if (!enabled && Directory.Exists(active))
            {
                if (Directory.Exists(disabled)) Directory.Delete(disabled, true);
                Directory.Move(active, disabled);
            }
        }
        else if (pluginId.Equals(ThumbfastId, StringComparison.OrdinalIgnoreCase))
        {
            var active = Path.Combine(configService.ManagedConfigDir, "scripts", "thumbfast.lua");
            var disabled = Path.Combine(configService.ManagedConfigDir, "disabled-scripts", "thumbfast.lua");
            if (enabled && File.Exists(disabled))
                File.Move(disabled, active, overwrite: true);
            else if (!enabled && File.Exists(active))
                File.Move(active, disabled, overwrite: true);
        }

        manifest.Upsert(existing with { Enabled = enabled });
        manifest.Save(ManifestPath);
    }

    public void UninstallPlugin(string pluginId)
    {
        var manifest = GetManifest();
        if (pluginId.Equals(UoscId, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var dir in new[]
            {
                Path.Combine(configService.ManagedConfigDir, "scripts", "uosc"),
                Path.Combine(configService.ManagedConfigDir, "disabled-scripts", "uosc")
            })
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }
        else if (pluginId.Equals(ThumbfastId, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var file in new[]
            {
                Path.Combine(configService.ManagedConfigDir, "scripts", "thumbfast.lua"),
                Path.Combine(configService.ManagedConfigDir, "disabled-scripts", "thumbfast.lua")
            })
            {
                if (File.Exists(file)) File.Delete(file);
            }
        }
        manifest.Remove(pluginId);
        manifest.Save(ManifestPath);
    }

    public static void ExtractPluginZipSafely(byte[] zipBytes, string targetDir)
    {
        if (zipBytes.Length > MaxPluginArchiveBytes)
            throw new InvalidOperationException("Plugin archive exceeds safety size limit.");

        using var ms = new MemoryStream(zipBytes, writable: false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        if (zip.Entries.Count > MaxZipEntries)
            throw new InvalidOperationException("Plugin archive contains too many entries.");

        var fullTarget = Path.GetFullPath(targetDir);
        long totalBytes = 0;

        foreach (var entry in zip.Entries)
        {
            var normalized = entry.FullName.Replace('\\', '/');
            if (normalized.StartsWith('/') || normalized.Contains("..", StringComparison.Ordinal) || normalized.Contains(':'))
                throw new InvalidOperationException($"Unsafe archive path rejected: {entry.FullName}");

            var destPath = Path.GetFullPath(Path.Combine(fullTarget, normalized));
            if (!destPath.StartsWith(fullTarget + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                !destPath.Equals(fullTarget, StringComparison.Ordinal))
                throw new InvalidOperationException($"Zip-Slip path rejected: {entry.FullName}");

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destPath);
                continue;
            }

            var ext = Path.GetExtension(entry.Name).ToLowerInvariant();
            if (ext is ".bat" or ".cmd" or ".ps1" or ".sh" or ".vbs" or ".msi" or ".scr")
                throw new InvalidOperationException($"Disallowed script file in plugin archive: {entry.Name}");
            if (!AllowedArchiveExts.Contains(ext) && !normalized.StartsWith("scripts/uosc/bin/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Unexpected file type in plugin archive: {entry.Name}");

            totalBytes += entry.Length;
            if (totalBytes > MaxPluginArchiveBytes * 2)
                throw new InvalidOperationException("Plugin archive exceeded uncompressed safety ceiling.");

            var parent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
            entry.ExtractToFile(destPath, overwrite: true);
        }
    }

    private async Task<byte[]> DownloadBytesCheckedAsync(string url, CancellationToken token)
    {
        if (!Tools.IsWebUrl(url))
            throw new ArgumentException("Invalid plugin download URL.");
        using var resp = await http.GetAsync(url, token);
        resp.EnsureSuccessStatusCode();
        var bytes = await resp.Content.ReadAsByteArrayAsync(token);
        if (bytes.Length == 0 || bytes.Length > MaxPluginArchiveBytes)
            throw new InvalidOperationException("Plugin download size is invalid.");
        return bytes;
    }

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        foreach (var sub in Directory.EnumerateDirectories(sourceDir))
            CopyDirectory(sub, Path.Combine(destDir, Path.GetFileName(sub)));
    }
}
