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
    public static bool IsLinuxRoot() => OperatingSystem.IsLinux() && Environment.IsPrivilegedProcess;

    public static async Task<(bool Ok, string Message)> RepairLinuxRenderGroupMembershipAsync(CancellationToken token = default)
    {
        if (!OperatingSystem.IsLinux())
            return (false, "DRM render/video group membership applies to Linux only.");

        var report = Inspect();
        if (!report.HasInaccessibleRenderNodes)
            return (true, "All detected /dev/dri/renderD* nodes are already readable and writable by your current user.");

        var user = Environment.UserName;
        if (string.IsNullOrWhiteSpace(user) || !user.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.'))
            return (false, "Could not safely determine current Linux username.");

        var pkexec = SystemUtilityResolver.Find("pkexec");
        var usermod = File.Exists("/usr/sbin/usermod") ? "/usr/sbin/usermod" : File.Exists("/sbin/usermod") ? "/sbin/usermod" : null;
        if (pkexec == null || usermod == null)
            return (false, $"Polkit/usermod unavailable. Run manually: sudo usermod -aG render,video {user} (then sign out and sign back in).");

        var psi = new ProcessStartInfo(pkexec)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(usermod);
        psi.ArgumentList.Add("-aG");
        psi.ArgumentList.Add("render,video");
        psi.ArgumentList.Add(user);

        using var p = new Process { StartInfo = psi };
        p.Start();
        var errTask = p.StandardError.ReadToEndAsync();
        using var reg = token.Register(() => Tools.Kill(p));
        await p.WaitForExitAsync(token);
        var err = (await errTask).Trim();
        if (p.ExitCode == 0)
            return (true, $"Added '{user}' to the 'render' and 'video' groups. Sign out and sign back in for the new group permissions to take effect.");
        if (p.ExitCode is 126 or 127)
            return (false, "Authorization was cancelled or denied.");
        return (false, $"Failed to update group membership (exit {p.ExitCode}): {err}");
    }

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
