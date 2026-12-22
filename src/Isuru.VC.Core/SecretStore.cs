using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Isuru.VC.Core;

/// <summary>
/// Stores optional user-provided API credentials outside settings.json:
/// - Windows: DPAPI encrypted (CryptProtectData, current-user scope).
/// - Linux: Freedesktop Secret Service via 'secret-tool' when available, with an explicit
///   0600 owner-only plaintext file fallback (honestly labeled as restricted file, not encrypted).
/// Never exported, never written to settings.json, and never logged.
/// </summary>
public sealed class SecretStore
{
    private readonly string path;
    private readonly bool allowLinuxKeyring;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public SecretStore(string? filePath = null, bool allowLinuxKeyring = true)
    {
        path = filePath ?? DefaultPath();
        // When tests pass a custom file path, stay isolated to that file instead of touching system keyring.
        this.allowLinuxKeyring = allowLinuxKeyring && filePath == null && OperatingSystem.IsLinux();
    }

    public string StorageBackendDescription
    {
        get
        {
            if (OperatingSystem.IsWindows()) return "Windows DPAPI (encrypted)";
            if (allowLinuxKeyring && Tools.Find("secret-tool") != null)
                return "Linux Secret Service keyring (0600 restricted file fallback)";
            return "Linux restricted file (0600 owner-only plaintext — not encrypted)";
        }
    }

    public static string DefaultPath()
        => Path.Combine(AppConstants.DefaultAppDataDirectory(), "credentials.dat");

    public string? Get(string key)
    {
        if (allowLinuxKeyring && TryReadLinuxKeyring(key) is { } krVal)
            return krVal;
        var all = ReadAll();
        return all.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val) ? val : null;
    }

    public void Set(string key, string? value)
    {
        if (allowLinuxKeyring)
        {
            if (string.IsNullOrWhiteSpace(value))
                TryClearLinuxKeyring(key);
            else if (TryWriteLinuxKeyring(key, value.Trim()))
            {
                // Remove plaintext fallback entry if stored in Secret Service
                var fallback = ReadAll();
                if (fallback.Remove(key)) WriteAll(fallback);
                return;
            }
        }

        var all = ReadAll();
        if (string.IsNullOrWhiteSpace(value))
            all.Remove(key);
        else
            all[key] = value.Trim();
        WriteAll(all);
    }

    public void ClearAll()
    {
        if (allowLinuxKeyring)
        {
            TryClearLinuxKeyring("opensubtitles_api_key");
            TryClearLinuxKeyring("opensubtitles_user");
            TryClearLinuxKeyring("opensubtitles_pass");
            TryClearLinuxKeyring("subdl_api_key");
        }
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    private static string? TryReadLinuxKeyring(string key)
    {
        var tool = Tools.Find("secret-tool");
        if (tool == null) return null;
        try
        {
            using var p = new Process { StartInfo = Tools.StartInfo(tool, ["lookup", "application", "isuru-vc", "key", key]) };
            p.Start();
            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrTask = p.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                Task.WhenAll(p.WaitForExitAsync(timeout.Token), stdoutTask, stderrTask).WaitAsync(timeout.Token).GetAwaiter().GetResult();
                var stdout = stdoutTask.GetAwaiter().GetResult();
                return p.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout) ? stdout.Trim() : null;
            }
            catch (OperationCanceledException) { Tools.Kill(p); return null; }
        }
        catch { return null; }
    }

    private static bool TryWriteLinuxKeyring(string key, string value)
    {
        var tool = Tools.Find("secret-tool");
        if (tool == null) return false;
        try
        {
            var psi = Tools.StartInfo(tool, ["store", $"--label=Isuru VC ({key})", "application", "isuru-vc", "key", key]);
            psi.RedirectStandardInput = true;
            using var p = new Process { StartInfo = psi };
            p.Start();
            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrTask = p.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(2500));
            try
            {
                p.StandardInput.WriteAsync(value.AsMemory(), timeout.Token).GetAwaiter().GetResult();
                p.StandardInput.Close();
                Task.WhenAll(p.WaitForExitAsync(timeout.Token), stdoutTask, stderrTask).WaitAsync(timeout.Token).GetAwaiter().GetResult();
                return p.ExitCode == 0;
            }
            catch (OperationCanceledException) { Tools.Kill(p); return false; }
        }
        catch { return false; }
    }

    private static void TryClearLinuxKeyring(string key)
    {
        var tool = Tools.Find("secret-tool");
        if (tool == null) return;
        try
        {
            using var p = new Process { StartInfo = Tools.StartInfo(tool, ["clear", "application", "isuru-vc", "key", key]) };
            p.Start();
            if (!p.WaitForExit(2000)) Tools.Kill(p);
        }
        catch { }
    }

    private Dictionary<string, string> ReadAll()
    {
        try
        {
            if (!File.Exists(path)) return new(StringComparer.Ordinal);
            var raw = File.ReadAllBytes(path);
            if (raw.Length == 0) return new(StringComparer.Ordinal);

            byte[] plain;
            if (OperatingSystem.IsWindows())
                plain = UnprotectWindows(raw);
            else
                plain = raw;

            var json = Encoding.UTF8.GetString(plain);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions)
                ?? new(StringComparer.Ordinal);
        }
        catch
        {
            return new(StringComparer.Ordinal);
        }
    }

    private void WriteAll(Dictionary<string, string> dict)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(dict, JsonOptions));
            var outBytes = OperatingSystem.IsWindows() ? ProtectWindows(jsonBytes) : jsonBytes;

            var tmp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(tmp, outBytes);
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
                catch { }
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        ref DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        ref DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[] ProtectWindows(byte[] plain)
    {
        var input = new DataBlob { cbData = plain.Length, pbData = Marshal.AllocHGlobal(plain.Length) };
        var output = new DataBlob();
        try
        {
            Marshal.Copy(plain, 0, input.pbData, plain.Length);
            if (!CryptProtectData(ref input, "IsuruVC", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x1, ref output))
                throw new InvalidOperationException("Windows DPAPI CryptProtectData failed.");
            var res = new byte[output.cbData];
            Marshal.Copy(output.pbData, res, 0, output.cbData);
            return res;
        }
        finally
        {
            Marshal.FreeHGlobal(input.pbData);
            if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
        }
    }

    private static byte[] UnprotectWindows(byte[] encrypted)
    {
        var input = new DataBlob { cbData = encrypted.Length, pbData = Marshal.AllocHGlobal(encrypted.Length) };
        var output = new DataBlob();
        try
        {
            Marshal.Copy(encrypted, 0, input.pbData, encrypted.Length);
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x1, ref output))
                throw new InvalidOperationException("Windows DPAPI CryptUnprotectData failed.");
            var res = new byte[output.cbData];
            Marshal.Copy(output.pbData, res, 0, output.cbData);
            return res;
        }
        finally
        {
            Marshal.FreeHGlobal(input.pbData);
            if (output.pbData != IntPtr.Zero) LocalFree(output.pbData);
        }
    }
}
