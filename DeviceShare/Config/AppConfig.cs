namespace DeviceShare.Config;

/// <summary>Server = has the physical mouse/keyboard and controls others. Client = is controlled.</summary>
public enum DeviceRole : byte
{
    Server = 1,
    Client = 2,
}

/// <summary>Persisted application settings (config.json). Grows phase by phase.</summary>
public sealed class AppConfig
{
    public const int DefaultPort = 24850;

    public Guid DeviceId { get; set; }

    public string DisplayName { get; set; } = "";

    public int Port { get; set; } = DefaultPort;

    public DeviceRole Role { get; set; } = DeviceRole.Server;

    /// <summary>Client only: the server address last connected to successfully (host or host:port).</summary>
    public string? LastServerAddress { get; set; }

    public List<PairedDevice> PairedDevices { get; set; } = [];
}

/// <summary>A trusted peer. Trust is the pinned certificate fingerprint; the rest is bookkeeping.</summary>
public sealed record PairedDevice
{
    public Guid DeviceId { get; init; }

    public string Name { get; init; } = "";

    /// <summary>SHA-256 of the peer's certificate, uppercase hex.</summary>
    public string CertSha256 { get; init; } = "";

    public string? LastAddress { get; init; }
}
