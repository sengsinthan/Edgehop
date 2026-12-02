namespace DeviceShare.Config;

/// <summary>Persisted application settings (config.json). Grows phase by phase.</summary>
public sealed class AppConfig
{
    public const int DefaultPort = 24850;

    public Guid DeviceId { get; set; }

    public string DisplayName { get; set; } = "";

    public int Port { get; set; } = DefaultPort;
}
