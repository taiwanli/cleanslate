using System.IO;
using System.Text.Json;

namespace CleanSlate.App.Services;

public sealed class AppSettings
{
    /// <summary>Days to keep quarantine items for manual expiry; 0 means keep forever.</summary>
    public int QuarantineRetentionDays { get; set; } = 30;

    public bool CheckUpdatesOnStartup { get; set; } = true;

    public string? UpdateFeedUrl { get; set; }
}

/// <summary>Local application settings stored under %LOCALAPPDATA%\CleanSlate\settings.json.</summary>
public sealed class AppSettingsService
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _path;

    public AppSettingsService(string? path = null)
    {
        _path = Path.GetFullPath(path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CleanSlate",
            "settings.json"));
        Current = Load();
    }

    public string SettingsPath => _path;

    public AppSettings Current { get; private set; }

    public void Save()
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(Current, Json));
        File.Move(temp, _path, overwrite: true);
    }

    public void Update(Action<AppSettings> change)
    {
        change(Current);
        if (Current.QuarantineRetentionDays < 0)
        {
            Current.QuarantineRetentionDays = 0;
        }

        Save();
    }

    private AppSettings Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return new AppSettings();
            }

            var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_path), Json) ?? new AppSettings();
            if (loaded.QuarantineRetentionDays < 0)
            {
                loaded.QuarantineRetentionDays = 0;
            }

            return loaded;
        }
        catch
        {
            return new AppSettings();
        }
    }
}