using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Isuru.VC.Core;

/// <summary>
/// Stores optional user-provided API credentials outside settings.json using Windows DPAPI
/// (CryptProtectData) on Windows and strict 0600 user-only file permissions on Linux.
/// Never exported, never logged, and completely optional.
/// </summary>
public sealed class SecretStore
{
    private readonly string path;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public SecretStore(string? filePath = null)
    {
        path = filePath ?? DefaultPath();
    }

    public static string DefaultPath()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(baseDir, "IsuruVC", "credentials.dat");
    }

    public string? Get(string key)
    {
        var all = ReadAll();
        return all.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val) ? val : null;
    }

    public void Set(string key, string? value)
    {
        var all = ReadAll();
        if (string.IsNullOrWhiteSpace(value))
            all.Remove(key);
        else
            all[key] = value.Trim();
        WriteAll(all);
    }

    public void ClearAll()
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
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

            var tmp = path + ".tmp";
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
