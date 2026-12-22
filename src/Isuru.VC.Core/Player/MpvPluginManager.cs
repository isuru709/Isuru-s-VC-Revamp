using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Isuru.VC.Core.Dependencies;

namespace Isuru.VC.Core.Player;

public sealed record PluginReleaseInfo(
    string PluginId,
    string Version,
    string DownloadUrl,
    string? SecondaryConfigUrl = null,
    string? ExpectedSha256 = null);

public sealed class MpvPluginManager
{
    public const string UoscId = "uosc";
    public const string ThumbfastId = "thumbfast";

    private const long DefaultMaxPluginArchiveBytes = 40 * 1024 * 1024;
    private const int MaxZipEntries = 400;

    public static readonly IReadOnlySet<string> ApprovedPluginHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "raw.githubusercontent.com"
    };

    private static readonly HashSet<string> AllowedArchiveExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".lua", ".conf", ".ttf", ".otf", ".json", ".txt", ".md", ".svg", ".png", ".exe", ".bin", ""
    };

    private readonly MpvConfigurationService configService;
    private readonly HttpClient http;
    private readonly long maxDownloadBytes;

    public MpvPluginManager(MpvConfigurationService configService, HttpMessageHandler? handler = null, long maxDownloadBytes = DefaultMaxPluginArchiveBytes)
    {
        this.configService = configService;
        this.maxDownloadBytes = maxDownloadBytes > 0 ? maxDownloadBytes : DefaultMaxPluginArchiveBytes;
        http = handler != null
            ? new HttpClient(handler)
            : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        http.Timeout = TimeSpan.FromSeconds(45);
        http.DefaultRequestHeaders.Add("User-Agent", AppConstants.UserAgent);
    }

    public string ManifestPath => PluginManifest.DefaultPath(configService.ManagedConfigDir);

    public PluginManifest GetManifest() => PluginManifest.Load(ManifestPath);

    public static bool IsApprovedPluginUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) &&
           u.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
           ApprovedPluginHosts.Contains(u.Host);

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
            string? expectedSha = null;
            if (doc.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.GetProperty("name").GetString() ?? "";
                    var url = a.GetProperty("browser_download_url").GetString();
                    if (name.Equals("uosc.zip", StringComparison.OrdinalIgnoreCase))
                    {
                        zipUrl = url;
                        if (a.TryGetProperty("digest", out var digProp) && digProp.GetString() is { } dig &&
                            dig.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        {
                            expectedSha = dig["sha256:".Length..].ToLowerInvariant();
                        }
                    }
                    else if (name.Equals("uosc.conf", StringComparison.OrdinalIgnoreCase))
                    {
                        confUrl = url;
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(zipUrl))
                throw new InvalidOperationException("Official uosc release did not include uosc.zip.");
            return new PluginReleaseInfo(UoscId, tag, zipUrl, confUrl, expectedSha);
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
        if (!string.IsNullOrWhiteSpace(release.ExpectedSha256))
        {
            var actual = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
            if (!string.Equals(actual, release.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("uosc archive SHA-256 did not match upstream published digest.");
        }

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

        // Preserve user's disabled preference across updates!
        var prevManifest = GetManifest();
        var prevEntry = prevManifest.Find(UoscId);
        bool keepEnabled = prevEntry == null || prevEntry.Enabled;
        var targetUosc = keepEnabled ? scriptsUosc : disabledUosc;
        bool backedUp = false;

        try
        {
            Directory.CreateDirectory(stageDir);
            ExtractPluginZipSafely(zipBytes, stageDir, maxDownloadBytes);

            var stagedMain = Path.Combine(stageDir, "scripts", "uosc", "main.lua");
            if (!File.Exists(stagedMain))
                throw new InvalidOperationException("Staged uosc archive is invalid: missing scripts/uosc/main.lua.");

            // Backup existing active or disabled installation before touching target
            var existingDir = Directory.Exists(scriptsUosc) ? scriptsUosc : (Directory.Exists(disabledUosc) ? disabledUosc : null);
            if (existingDir != null)
            {
                Directory.CreateDirectory(backupDir);
                CopyDirectory(existingDir, Path.Combine(backupDir, "uosc"));
                backedUp = true;
            }

            if (Directory.Exists(scriptsUosc)) Directory.Delete(scriptsUosc, true);
            if (Directory.Exists(disabledUosc)) Directory.Delete(disabledUosc, true);

            CopyDirectory(Path.Combine(stageDir, "scripts", "uosc"), targetUosc);

            var stagedFonts = Path.Combine(stageDir, "fonts");
            if (Directory.Exists(stagedFonts))
                CopyDirectory(stagedFonts, fontsDir);

            // Preserve executable bits for platform-appropriate uosc ziggy helper binary on Linux
            if (!OperatingSystem.IsWindows())
            {
                var binDir = Path.Combine(targetUosc, "bin");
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
            var entry = new ManagedPluginEntry(UoscId, "uosc Modern UI", version, source, targetUosc, keepEnabled, DateTimeOffset.UtcNow, sha);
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
                    if (Directory.Exists(targetUosc)) Directory.Delete(targetUosc, true);
                    CopyDirectory(Path.Combine(backupDir, "uosc"), targetUosc);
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
        if (!string.IsNullOrWhiteSpace(release.ExpectedSha256))
        {
            var actual = Convert.ToHexString(SHA256.HashData(luaBytes)).ToLowerInvariant();
            if (!string.Equals(actual, release.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("thumbfast.lua SHA-256 did not match upstream published digest.");
        }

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

        var prevEntry = GetManifest().Find(ThumbfastId);
        bool keepEnabled = prevEntry == null || prevEntry.Enabled;
        var activePath = Path.Combine(configService.ManagedConfigDir, "scripts", "thumbfast.lua");
        var disabledPath = Path.Combine(configService.ManagedConfigDir, "disabled-scripts", "thumbfast.lua");
        var target = keepEnabled ? activePath : disabledPath;
        var backup = target + ".bak";
        bool backedUp = false;

        try
        {
            if (File.Exists(target))
            {
                File.Copy(target, backup, overwrite: true);
                backedUp = true;
            }
            if (keepEnabled && File.Exists(disabledPath)) File.Delete(disabledPath);
            if (!keepEnabled && File.Exists(activePath)) File.Delete(activePath);

            File.WriteAllBytes(target, luaBytes);
            var confTarget = Path.Combine(configService.ManagedConfigDir, "script-opts", "thumbfast.conf");
            if (confBytes is { Length: > 0 } && !File.Exists(confTarget))
                File.WriteAllBytes(confTarget, confBytes);

            var sha = Convert.ToHexString(SHA256.HashData(luaBytes));
            var entry = new ManagedPluginEntry(ThumbfastId, "thumbfast Thumbnails", version, source, target, keepEnabled, DateTimeOffset.UtcNow, sha);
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

    public static void ExtractPluginZipSafely(byte[] zipBytes, string targetDir, long maxArchiveBytes = DefaultMaxPluginArchiveBytes)
    {
        if (zipBytes.Length > maxArchiveBytes)
            throw new InvalidOperationException("Plugin archive exceeds safety size limit.");

        using var ms = new MemoryStream(zipBytes, writable: false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        if (zip.Entries.Count > MaxZipEntries)
            throw new InvalidOperationException("Plugin archive contains too many entries.");

        var fullTarget = Path.GetFullPath(targetDir);
        long totalBytes = 0;

        foreach (var entry in zip.Entries)
        {
            // Reject Unix symlinks stored in ZIP external attributes (0120000)
            if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidOperationException($"Symbolic link rejected in plugin archive: {entry.FullName}");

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
            if (totalBytes > maxArchiveBytes * 2)
                throw new InvalidOperationException("Plugin archive exceeded uncompressed safety ceiling.");

            var parent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
            entry.ExtractToFile(destPath, overwrite: true);
        }
    }

    public async Task<byte[]> DownloadBytesCheckedAsync(string url, CancellationToken token)
    {
        var currentUrl = url;
        HttpResponseMessage? resp = null;
        try
        {
            for (int redirects = 0; redirects < 5; redirects++)
            {
                if (!IsApprovedPluginUrl(currentUrl))
                    throw new InvalidOperationException($"Plugin URL must use HTTPS on an approved GitHub host: {currentUrl}");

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

            if (resp == null) throw new IOException("No response received.");
            resp.EnsureSuccessStatusCode();

            if (resp.Content.Headers.ContentLength is { } len && len > maxDownloadBytes)
                throw new InvalidOperationException($"Plugin download size ({len} bytes) exceeds safety limit ({maxDownloadBytes} bytes).");

            // Stream with strict byte ceiling BEFORE loading complete payload into memory!
            await using var stream = await resp.Content.ReadAsStreamAsync(token);
            using var ms = new MemoryStream();
            var buf = new byte[16384];
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buf, token)) > 0)
            {
                total += read;
                if (total > maxDownloadBytes)
                    throw new InvalidOperationException($"Plugin download exceeded streaming safety limit ({maxDownloadBytes} bytes).");
                ms.Write(buf, 0, read);
            }

            if (total == 0)
                throw new InvalidOperationException("Plugin download was empty.");
            return ms.ToArray();
        }
        finally
        {
            resp?.Dispose();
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
}
