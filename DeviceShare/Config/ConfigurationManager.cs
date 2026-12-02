using System.Text.Json;
using DeviceShare.Logging;

namespace DeviceShare.Config;

/// <summary>Loads, repairs and saves <see cref="AppConfig"/> as JSON.</summary>
public sealed class ConfigurationManager
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _path;

    public ConfigurationManager(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "config.json");
    }

    public AppConfig Config { get; private set; } = new();

    public string FilePath => _path;

    /// <summary>
    /// Loads the config, creating it on first run. A corrupt file is moved aside
    /// (config.json.bad) and replaced with defaults. Missing or invalid values are repaired.
    /// </summary>
    public void Load()
    {
        AppConfig? loaded = null;

        if (File.Exists(_path))
        {
            try
            {
                loaded = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(_path), JsonOptions);
            }
            catch (JsonException ex)
            {
                Log.Warn($"Config file is corrupt, recreating: {_path}", ex);
                File.Move(_path, _path + ".bad", overwrite: true);
            }
        }

        var config = loaded ?? new AppConfig();
        var changed = loaded is null;

        if (config.DeviceId == Guid.Empty)
        {
            config.DeviceId = Guid.NewGuid();
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(config.DisplayName))
        {
            config.DisplayName = Environment.MachineName;
            changed = true;
        }

        if (config.Port is < 1 or > 65535)
        {
            Log.Warn($"Invalid port {config.Port} in config, using {AppConfig.DefaultPort}.");
            config.Port = AppConfig.DefaultPort;
            changed = true;
        }

        Config = config;
        if (changed)
            Save();
    }

    /// <summary>Writes atomically (temp file + move) so a crash never leaves a half-written config.</summary>
    public void Save()
    {
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(Config, JsonOptions));
        File.Move(temp, _path, overwrite: true);
    }
}
