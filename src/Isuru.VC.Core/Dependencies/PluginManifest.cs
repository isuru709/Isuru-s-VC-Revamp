using System.Text.Json;

namespace Isuru.VC.Core.Dependencies;

public sealed record ManagedPluginEntry(
    string PluginId,
    string DisplayName,
    string Version,
    string Source,
    string InstallPath,
    bool Enabled,
    DateTimeOffset InstalledAt,
    string? Sha256 = null);

public sealed class PluginManifest
{
    public List<ManagedPluginEntry> Plugins { get; set; } = [];

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string DefaultPath(string mpvConfigDir)
        => Path.Combine(mpvConfigDir, "plugin-manifest.json");

    public static PluginManifest Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new PluginManifest();
            return JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(path), JsonOptions)
                ?? new PluginManifest();
        }
        catch
        {
            return new PluginManifest();
        }
    }

    public void Save(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }

    public ManagedPluginEntry? Find(string pluginId)
        => Plugins.FirstOrDefault(p => p.PluginId.Equals(pluginId, StringComparison.OrdinalIgnoreCase));

    public void Upsert(ManagedPluginEntry entry)
    {
        Plugins.RemoveAll(p => p.PluginId.Equals(entry.PluginId, StringComparison.OrdinalIgnoreCase));
        Plugins.Add(entry);
    }

    public void Remove(string pluginId)
        => Plugins.RemoveAll(p => p.PluginId.Equals(pluginId, StringComparison.OrdinalIgnoreCase));
}
