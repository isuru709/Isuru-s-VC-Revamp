using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Isuru.VC.Core.Capabilities;

public static class HardwareDetector
{
    private static readonly Dictionary<string, string> PciVendorNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["0x8086"] = "Intel",
        ["0x10de"] = "NVIDIA",
        ["0x1002"] = "AMD",
        ["0x1022"] = "AMD"
    };

    public static async Task<HardwareEnvironment> DetectAsync(CancellationToken token)
    {
        if (OperatingSystem.IsLinux())
            return await DetectLinuxAsync(token);
        if (OperatingSystem.IsWindows())
            return await DetectWindowsAsync(token);
        return new HardwareEnvironment(
            Environment.OSVersion.VersionString,
            [],
            false, false, false,
            false, false, false, false,
            "generic-cpu");
    }

    private static async Task<HardwareEnvironment> DetectLinuxAsync(CancellationToken token)
    {
        var gpus = new List<GpuDeviceInfo>();
        var lspciMap = await ReadLspciMapAsync(token);

        // 1. Inspect /sys/class/drm/renderD* and map PCI bus + vendor IDs
        if (Directory.Exists("/sys/class/drm"))
        {
            foreach (var renderPath in Directory.EnumerateDirectories("/sys/class/drm", "renderD*").OrderBy(p => p, StringComparer.Ordinal))
            {
                var nodeName = Path.GetFileName(renderPath);
                var devNode = $"/dev/dri/{nodeName}";
                var vendorHex = TryReadText(Path.Combine(renderPath, "device", "vendor"))?.Trim() ?? "";
                var deviceHex = TryReadText(Path.Combine(renderPath, "device", "device"))?.Trim() ?? "";
                var uevent = TryReadText(Path.Combine(renderPath, "device", "uevent")) ?? "";
                var pciSlot = Regex.Match(uevent, @"PCI_SLOT_NAME=([^\s]+)").Groups[1].Value;
                var driverName = Regex.Match(uevent, @"DRIVER=([^\s]+)").Groups[1].Value;

                var vendor = MapVendor(vendorHex, driverName);
                var friendlyName = ResolveLspciName(lspciMap, pciSlot)
                    ?? $"{vendor} GPU ({vendorHex}:{deviceHex})".Trim();

                gpus.Add(new GpuDeviceInfo(vendor, friendlyName, string.IsNullOrWhiteSpace(pciSlot) ? $"{vendorHex}:{deviceHex}" : pciSlot, devNode, string.IsNullOrWhiteSpace(driverName) ? null : driverName));
            }
        }

        // 2. Also inspect lspci for GPUs that may not expose a DRM render node (e.g., proprietary NVIDIA without render node)
        foreach (var (slot, desc) in lspciMap)
        {
            if (gpus.Any(g => string.Equals(g.PciId, slot, StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(g.PciId, "0000:" + slot, StringComparison.OrdinalIgnoreCase)))
                continue;
            var vendor = InferVendorFromText(desc);
            if (vendor != "Unknown")
                gpus.Add(new GpuDeviceInfo(vendor, desc, slot, null, null));
        }

        bool hasNvidiaSmi = false;
        if (Tools.Find("nvidia-smi") is { } nvsmi)
        {
            var res = await RunOptionalToolAsync(nvsmi, ["--query-gpu=name", "--format=csv,noheader"], token);
            if (res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.Stdout))
            {
                hasNvidiaSmi = true;
                foreach (var line in res.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!gpus.Any(g => g.Vendor == "NVIDIA" && g.Name.Contains(line, StringComparison.OrdinalIgnoreCase)))
                        gpus.Add(new GpuDeviceInfo("NVIDIA", line, null, null, "nvidia"));
                }
            }
        }

        bool hasVainfo = Tools.Find("vainfo") != null;
        bool hasIntelRuntime = Directory.Exists("/usr/lib/x86_64-linux-gnu/dri") &&
            (File.Exists("/usr/lib/x86_64-linux-gnu/dri/iHD_drv_video.so") ||
             File.Exists("/usr/lib/x86_64-linux-gnu/dri/i965_drv_video.so") ||
             File.Exists("/usr/lib/x86_64-linux-gnu/libmfxhw64.so.1") ||
             File.Exists("/usr/lib/x86_64-linux-gnu/libvpl.so.2"));
        bool hasAmdRuntime = Directory.Exists("/usr/lib/x86_64-linux-gnu/dri") &&
            (File.Exists("/usr/lib/x86_64-linux-gnu/dri/radeonsi_drv_video.so") ||
             File.Exists("/usr/lib/x86_64-linux-gnu/libamfrt64.so.1"));

        bool hasNvidia = hasNvidiaSmi || gpus.Any(g => g.Vendor == "NVIDIA");
        bool hasAmd = gpus.Any(g => g.Vendor == "AMD");
        bool hasIntel = gpus.Any(g => g.Vendor == "Intel");

        var sig = $"linux|{string.Join(';', gpus.Select(g => $"{g.Vendor}:{g.PciId}:{g.RenderNode}:{g.DriverHint}"))}|nv:{hasNvidiaSmi}|va:{hasVainfo}|im:{hasIntelRuntime}|am:{hasAmdRuntime}";
        return new HardwareEnvironment("Linux", gpus, hasNvidia, hasAmd, hasIntel, hasNvidiaSmi, hasVainfo, hasIntelRuntime, hasAmdRuntime, sig);
    }

    private static async Task<HardwareEnvironment> DetectWindowsAsync(CancellationToken token)
    {
        var gpus = new List<GpuDeviceInfo>();
        // Use PowerShell Get-CimInstance without introducing Windows-only managed package dependencies into Core.
        var ps = Tools.Find("powershell") ?? Tools.Find("pwsh");
        if (ps != null)
        {
            var res = await RunOptionalToolAsync(ps,
                ["-NoProfile", "-Command", "Get-CimInstance Win32_VideoController | ForEach-Object { $_.Name + '|' + $_.PNPDeviceID + '|' + $_.DriverVersion }"],
                token);
            if (res.ExitCode == 0)
            {
                foreach (var line in res.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var parts = line.Split('|');
                    var name = parts[0].Trim();
                    var pnp = parts.Length > 1 ? parts[1].Trim() : null;
                    var drv = parts.Length > 2 ? parts[2].Trim() : null;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var vendor = InferVendorFromText(name + " " + pnp);
                    gpus.Add(new GpuDeviceInfo(vendor, name, pnp, null, drv));
                }
            }
        }

        bool hasNvidiaSmi = false;
        if (Tools.Find("nvidia-smi") is { } nvsmi)
        {
            var res = await RunOptionalToolAsync(nvsmi, ["--query-gpu=name", "--format=csv,noheader"], token);
            hasNvidiaSmi = res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.Stdout);
        }

        bool hasNvidia = hasNvidiaSmi || gpus.Any(g => g.Vendor == "NVIDIA");
        bool hasAmd = gpus.Any(g => g.Vendor == "AMD");
        bool hasIntel = gpus.Any(g => g.Vendor == "Intel");
        var sig = $"windows|{string.Join(';', gpus.Select(g => $"{g.Vendor}:{g.Name}:{g.DriverHint}"))}|nv:{hasNvidiaSmi}";
        return new HardwareEnvironment("Windows", gpus, hasNvidia, hasAmd, hasIntel, hasNvidiaSmi, false, hasIntel, hasAmd, sig);
    }

    private static async Task<Dictionary<string, string>> ReadLspciMapAsync(CancellationToken token)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lspci = Tools.Find("lspci");
        if (lspci == null) return map;

        var res = await RunOptionalToolAsync(lspci, ["-D"], token);
        if (res.ExitCode != 0) return map;

        foreach (var line in res.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var m = Regex.Match(line, @"^([0-9a-fA-F:\.]+)\s+(VGA compatible controller|3D controller|Display controller):\s+(.+)$");
            if (m.Success)
                map[m.Groups[1].Value.Trim()] = m.Groups[3].Value.Trim();
        }
        return map;
    }

    private static string? ResolveLspciName(Dictionary<string, string> map, string pciSlot)
    {
        if (string.IsNullOrWhiteSpace(pciSlot)) return null;
        if (map.TryGetValue(pciSlot, out var exact)) return exact;
        foreach (var (slot, name) in map)
        {
            if (slot.EndsWith(pciSlot, StringComparison.OrdinalIgnoreCase) || pciSlot.EndsWith(slot, StringComparison.OrdinalIgnoreCase))
                return name;
        }
        return null;
    }

    private static string MapVendor(string vendorHex, string driver)
    {
        if (PciVendorNames.TryGetValue(vendorHex, out var v)) return v;
        return InferVendorFromText(driver);
    }

    public static string InferVendorFromText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "Unknown";
        if (text.Contains("nvidia", StringComparison.OrdinalIgnoreCase) || text.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase)) return "NVIDIA";
        if (text.Contains("amd", StringComparison.OrdinalIgnoreCase) || text.Contains("radeon", StringComparison.OrdinalIgnoreCase) || text.Contains("ati", StringComparison.OrdinalIgnoreCase) || text.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase)) return "AMD";
        if (text.Contains("intel", StringComparison.OrdinalIgnoreCase) || text.Contains("i915", StringComparison.OrdinalIgnoreCase) || text.Contains("xe", StringComparison.OrdinalIgnoreCase) || text.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase)) return "Intel";
        return "Unknown";
    }

    private static string? TryReadText(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch { return null; }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunOptionalToolAsync(string exe, string[] args, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var p = new Process { StartInfo = Tools.StartInfo(exe, args) };
            p.Start();
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            using var reg = cts.Token.Register(() => Tools.Kill(p));
            await p.WaitForExitAsync(cts.Token);
            return (p.ExitCode, await stdout, await stderr);
        }
        catch
        {
            return (-1, "", "");
        }
    }
}
