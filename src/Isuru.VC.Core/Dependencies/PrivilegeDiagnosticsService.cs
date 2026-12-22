using System.Diagnostics;

namespace Isuru.VC.Core.Dependencies;

public sealed record PrivilegeDiagnosticReport(
    string OperatingSystemName,
    bool IsElevated,
    string PrivilegeSummary,
    string DrmPermissionSummary,
    bool HasInaccessibleRenderNodes,
    bool PolkitAvailable,
    string? SafeRepairCommand,
    string SecurityNote);

/// <summary>
/// Diagnoses Windows UAC elevation and Linux user-session + /dev/dri/renderD* permissions.
/// Never runs Linux GUI via sudo, never disables OS security, and never sets 777 device permissions.
/// </summary>
public static class PrivilegeDiagnosticsService
{
    public static PrivilegeDiagnosticReport Inspect()
    {
        bool elevated = Environment.IsPrivilegedProcess;

        if (OperatingSystem.IsWindows())
        {
            return new PrivilegeDiagnosticReport(
                "Windows",
                elevated,
                elevated ? "Elevated (Windows Administrator via UAC)" : "Standard User (UAC not elevated)",
                "Windows GPU access managed by WDDM graphics driver.",
                false,
                false,
                null,
                "Windows startup requests UAC elevation via app.manifest (never bypasses UAC). Private media binaries live inside your user app-data folder with isolated per-process PATH.");
        }

        if (OperatingSystem.IsLinux())
        {
            var nodes = Tools.VaapiRenderNodes();
            var blocked = new List<string>();
            foreach (var n in nodes)
            {
                try
                {
                    using var fs = File.Open(n, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                }
                catch { blocked.Add(n); }
            }

            bool hasPolkit = SystemUtilityResolver.Find("pkexec") != null;
            var user = Environment.UserName;
            var groups = ReadLinuxGroups();
            var drmSummary = nodes.Length == 0
                ? "No /dev/dri/renderD* nodes detected."
                : blocked.Count == 0
                    ? $"Accessible ({nodes.Length}/{nodes.Length} DRM render nodes readable/writable; groups: {groups})"
                    : $"Permission denied on {string.Join(", ", blocked)} (groups: {groups})";

            var repair = blocked.Count > 0 && !string.IsNullOrWhiteSpace(user)
                ? $"sudo usermod -aG render,video {user}  # then log out and log back in (never use chmod 777)"
                : null;

            var privSummary = elevated
                ? "Running as root (NOT recommended for graphical Linux desktop sessions — run as your normal user)"
                : $"Normal graphical user session ({user}) • polkit {(hasPolkit ? "available" : "unavailable")}";

            return new PrivilegeDiagnosticReport(
                "Linux",
                elevated,
                privSummary,
                drmSummary,
                blocked.Count > 0,
                hasPolkit,
                repair,
                "Linux runs in your normal user session so config and private tool files stay owned by your user. Privileged repairs use polkit (pkexec) only when explicitly authorized.");
        }

        return new PrivilegeDiagnosticReport(
            Environment.OSVersion.VersionString,
            elevated,
            elevated ? "Elevated" : "Standard user",
            "N/A",
            false,
            false,
            null,
            "Standard desktop privilege model.");
    }

    private static string ReadLinuxGroups()
    {
        try
        {
            var id = SystemUtilityResolver.Find("id");
            if (id == null) return "unknown";
            using var p = new Process { StartInfo = Tools.StartInfo(id, ["-Gn"]) };
            p.Start();
            var outText = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(2000);
            return string.IsNullOrWhiteSpace(outText) ? "unknown" : outText;
        }
        catch { return "unknown"; }
    }
}
