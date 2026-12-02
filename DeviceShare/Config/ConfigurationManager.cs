using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DeviceShare.Logging;

namespace DeviceShare.Config;

/// <summary>
/// Loads, repairs and saves <see cref="AppConfig"/> as JSON. Thread-safe for changes made through
/// <see cref="Update"/> and the paired-device methods; read scalar settings via <see cref="Config"/>.
/// </summary>
public sealed partial class ConfigurationManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly Lock _sync = new();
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
        lock (_sync)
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

            if (!Enum.IsDefined(config.Role))
            {
                config.Role = DeviceRole.Server;
                changed = true;
            }

            if (!Enum.IsDefined(config.ClientEdge))
            {
                config.ClientEdge = Screens.ScreenEdge.Right;
                changed = true;
            }

            if (config.SwitchDelayMs is < 0 or > AppConfig.MaxSwitchDelayMs)
            {
                Log.Warn($"Invalid switch delay {config.SwitchDelayMs} ms in config, using {AppConfig.DefaultSwitchDelayMs}.");
                config.SwitchDelayMs = AppConfig.DefaultSwitchDelayMs;
                changed = true;
            }

            if (config.CornerSize is < 0 or > AppConfig.MaxCornerSize)
            {
                Log.Warn($"Invalid corner size {config.CornerSize} in config, using {AppConfig.DefaultCornerSize}.");
                config.CornerSize = AppConfig.DefaultCornerSize;
                changed = true;
            }

            config.PairedDevices ??= [];
            var invalid = config.PairedDevices.RemoveAll(d => d is null || d.DeviceId == Guid.Empty || !IsFingerprint(d.CertSha256));
            if (invalid > 0)
            {
                Log.Warn($"Removed {invalid} invalid paired device entries from config.");
                changed = true;
            }

            Config = config;
            if (changed)
                SaveCore();
        }
    }

    /// <summary>Applies a change and saves, atomically with respect to other changes.</summary>
    public void Update(Action<AppConfig> change)
    {
        lock (_sync)
        {
            change(Config);
            SaveCore();
        }
    }

    public void Save()
    {
        lock (_sync)
            SaveCore();
    }

    public PairedDevice? FindPairedDevice(string certSha256)
    {
        lock (_sync)
            return Config.PairedDevices.Find(d => string.Equals(d.CertSha256, certSha256, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Adds a device, replacing any entry with the same device ID or certificate.</summary>
    public void AddOrUpdatePairedDevice(PairedDevice device) => Update(config =>
    {
        config.PairedDevices.RemoveAll(d =>
            d.DeviceId == device.DeviceId || string.Equals(d.CertSha256, device.CertSha256, StringComparison.OrdinalIgnoreCase));
        config.PairedDevices.Add(device);
    });

    private static bool IsFingerprint(string? value) => value is not null && FingerprintRegex().IsMatch(value);

    /// <summary>Writes atomically (temp file + move) so a crash never leaves a half-written config.</summary>
    private void SaveCore()
    {
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(Config, JsonOptions));
        File.Move(temp, _path, overwrite: true);
    }

    [GeneratedRegex("^[0-9A-Fa-f]{64}$")]
    private static partial Regex FingerprintRegex();
}
