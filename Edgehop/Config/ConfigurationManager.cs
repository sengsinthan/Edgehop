using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Edgehop.Logging;
using Edgehop.Screens;

namespace Edgehop.Config;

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

            if (!Enum.IsDefined(config.EdgeSwitchCondition))
            {
                config.EdgeSwitchCondition = EdgeSwitchCondition.Push;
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

            var badSpeeds = config.PairedDevices.Count(d => !IsSpeed(d.PointerSpeed, AppConfig.MinPointerSpeed, AppConfig.MaxPointerSpeed)
                                                            || !IsSpeed(d.WheelSpeed, AppConfig.MinWheelSpeed, AppConfig.MaxWheelSpeed));
            if (badSpeeds > 0)
            {
                Log.Warn($"Reset {badSpeeds} invalid pointer or scroll speeds in config to 1.");
                config.PairedDevices = [.. config.PairedDevices.Select(d => d with
                {
                    PointerSpeed = IsSpeed(d.PointerSpeed, AppConfig.MinPointerSpeed, AppConfig.MaxPointerSpeed) ? d.PointerSpeed : 1,
                    WheelSpeed = IsSpeed(d.WheelSpeed, AppConfig.MinWheelSpeed, AppConfig.MaxWheelSpeed) ? d.WheelSpeed : 1,
                })];
                changed = true;
            }

            config.NoSwitchApps = [.. (config.NoSwitchApps ?? []).Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim())];

            changed |= RepairLayout(config);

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
        config.PairedDevices =
        [
            .. config.PairedDevices.Where(d =>
                d.DeviceId != device.DeviceId && !string.Equals(d.CertSha256, device.CertSha256, StringComparison.OrdinalIgnoreCase)),
            device,
        ]);

    /// <summary>Removes a paired device (its pin) and takes it out of the layout. Returns the removed entry.</summary>
    public PairedDevice? RemovePairedDevice(Guid deviceId)
    {
        PairedDevice? removed = null;
        Update(config =>
        {
            removed = config.PairedDevices.Find(d => d.DeviceId == deviceId);
            config.PairedDevices = [.. config.PairedDevices.Where(d => d.DeviceId != deviceId)];
            config.Layout = ScreenLayout.RemoveDevice(config.Layout, deviceId);
        });

        if (removed is not null)
            Log.Info($"Unpaired {removed.Name} ({deviceId}).");
        return removed;
    }

    /// <summary>
    /// Server: puts a paired client that isn't in the layout yet on the first free side. Returns
    /// whether the layout changed. (A device unpaired meanwhile stays out.)
    /// </summary>
    public bool PlaceInLayout(Guid deviceId)
    {
        var changed = false;
        Update(config =>
        {
            if (!config.PairedDevices.Exists(d => d.DeviceId == deviceId))
                return;

            var placed = ScreenLayout.PlaceNew(config.Layout, config.DeviceId, deviceId);
            changed = placed.Count != config.Layout.Count;
            config.Layout = placed;
        });
        return changed;
    }

    /// <summary>Replaces the layout. Returns an error message (and changes nothing) if it isn't valid.</summary>
    public string? SetLayout(IReadOnlyList<LayoutLink> links, Func<Guid, string> name)
    {
        if (ScreenLayout.Validate(links, name) is { } error)
            return error;

        Update(config => config.Layout = [.. links]);
        Log.Info($"Layout saved: {links.Count / 2} connections between computers.");
        return null;
    }

    /// <summary>Server: remembers a client's screen size for the layout editor (also while it's offline).</summary>
    public void UpdateScreenSize(string certSha256, int width, int height) => Update(config =>
        ReplacePairedDevice(config, certSha256, d => d with { ScreenWidth = width, ScreenHeight = height }));

    /// <summary>
    /// For use inside <see cref="Update"/>: changes the entry with this certificate, if any. The list
    /// is replaced, never changed in place, because the UI reads it without the lock.
    /// </summary>
    public static void ReplacePairedDevice(AppConfig config, string certSha256, Func<PairedDevice, PairedDevice> change)
    {
        var index = config.PairedDevices.FindIndex(d => string.Equals(d.CertSha256, certSha256, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            return;

        List<PairedDevice> devices = [.. config.PairedDevices];
        devices[index] = change(devices[index]);
        config.PairedDevices = devices;
    }

    /// <summary>Drops links to computers that are no longer paired; clears a layout that doesn't validate.</summary>
    private static bool RepairLayout(AppConfig config)
    {
        config.Layout ??= [];
        var known = config.PairedDevices.Select(d => d.DeviceId).Append(config.DeviceId).ToHashSet();
        var removed = config.Layout.RemoveAll(l => !known.Contains(l.From) || !known.Contains(l.To) || !Enum.IsDefined(l.Edge));
        if (removed > 0)
            Log.Warn($"Removed {removed} layout links to unknown computers.");

        if (ScreenLayout.Validate(config.Layout, id => id.ToString()) is { } error)
        {
            Log.Warn($"Layout in config is invalid ({error}); starting with an empty layout.");
            config.Layout = [];
            return true;
        }

        return removed > 0;
    }

    /// <summary>Server: sets a client's pointer and scroll speed (clamped to the allowed range).</summary>
    public void SetClientSpeeds(Guid deviceId, double pointer, double wheel) => Update(config =>
    {
        var device = config.PairedDevices.Find(d => d.DeviceId == deviceId);
        if (device is not null)
        {
            ReplacePairedDevice(config, device.CertSha256, d => d with
            {
                PointerSpeed = Math.Clamp(pointer, AppConfig.MinPointerSpeed, AppConfig.MaxPointerSpeed),
                WheelSpeed = Math.Clamp(wheel, AppConfig.MinWheelSpeed, AppConfig.MaxWheelSpeed),
            });
        }
    });

    /// <summary>Remembers where to send a peer's Wake-on-LAN packet. Saves only if something changed.</summary>
    public void SetWakeAddress(string certSha256, string mac, string broadcast)
    {
        lock (_sync)
        {
            var device = Config.PairedDevices.Find(d => string.Equals(d.CertSha256, certSha256, StringComparison.OrdinalIgnoreCase));
            if (device is null || (device.MacAddress == mac && device.WakeBroadcast == broadcast))
                return;

            ReplacePairedDevice(Config, certSha256, d => d with { MacAddress = mac, WakeBroadcast = broadcast });
            SaveCore();
        }
    }

    private static bool IsSpeed(double value, double min, double max) => double.IsFinite(value) && value >= min && value <= max;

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
