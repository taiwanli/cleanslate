using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CleanSlate.Core;

namespace CleanSlate.App.Services;

/// <summary>Caches the last successful software inventory so the home page can render instantly.</summary>
public sealed class InventoryCacheService
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;

    public InventoryCacheService(string? cachePath = null)
    {
        _path = Path.GetFullPath(cachePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CleanSlate",
            "cache",
            "inventory.json"));
    }

    public string CachePath => _path;

    public IReadOnlyList<SoftwareEntry> Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return [];
            }

            return JsonSerializer.Deserialize<List<SoftwareEntry>>(File.ReadAllText(_path), Json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public void Save(IEnumerable<SoftwareEntry> entries)
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entries.ToList(), Json));
            File.Move(temp, _path, overwrite: true);
        }
        catch
        {
            // cache is best-effort
        }
    }
}