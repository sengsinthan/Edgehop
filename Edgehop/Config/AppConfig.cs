using Edgehop.Screens;

namespace Edgehop.Config;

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

    /// <summary>Replaced on every change, never changed in place: the UI enumerates it without a lock.</summary>
    public List<PairedDevice> PairedDevices { get; set; } = [];

    /// <summary>
    /// Server only: where the computers sit relative to each other, as links in both directions
    /// (this computer is <see cref="DeviceId"/>). Edited in the layout editor; a newly connected
    /// client is placed on the first free side.
    /// </summary>
    public List<LayoutLink> Layout { get; set; } = [];

    /// <summary>
    /// Send this computer's copied text to connected computers and accept theirs. Off by default:
    /// the clipboard often holds passwords. Text only flows between computers that both have it on.
    /// </summary>
    public bool ShareClipboard { get; set; }

    /// <summary>Ask GitHub once a day whether a newer version is out (the only internet traffic).</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>"Skip this version": the update version ("1.2.0") not to offer again.</summary>
    public string? SkippedUpdateVersion { get; set; }

    /// <summary>The version that ran last ("1.1.0"), to say "Edgehop was updated" once after an upgrade.</summary>
    public string? LastRunVersion { get; set; }

    /// <summary>How long (ms) the cursor must push against a switch edge before control moves.</summary>
    public int SwitchDelayMs { get; set; } = DefaultSwitchDelayMs;

    /// <summary>Pixels at each end of a switch edge that never switch (screen corners).</summary>
    public int CornerSize { get; set; } = DefaultCornerSize;

    /// <summary>Show this computer's name for a moment when the mouse and keyboard arrive here.</summary>
    public bool ShowSwitchLabel { get; set; } = true;

    /// <summary>Also draw a shrinking ring around the cursor when they arrive, so it's easy to find.</summary>
    public bool HighlightCursor { get; set; }

    /// <summary>
    /// Server: the paired computers in numbered order (by name), as shown in the device list. Computer N
    /// is reached with Ctrl+Alt+Shift+N (1–<see cref="MaxHotkeyNumber"/>). Offline computers keep their numbers.
    /// </summary>
    public IReadOnlyList<PairedDevice> NumberedClients() =>
        PairedDevices.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(d => d.DeviceId).ToList();

    /// <summary>The highest Ctrl+Alt+Shift+digit hotkey: one per client a server can have.</summary>
    public const int MaxHotkeyNumber = 8;

    public const int DefaultSwitchDelayMs = 150;
    public const int MaxSwitchDelayMs = 2000;
    public const int DefaultCornerSize = 10;
    public const int MaxCornerSize = 500;
}

/// <summary>A trusted peer. Trust is the pinned certificate fingerprint; the rest is bookkeeping.</summary>
public sealed record PairedDevice
{
    public Guid DeviceId { get; init; }

    public string Name { get; init; } = "";

    /// <summary>SHA-256 of the peer's certificate, uppercase hex.</summary>
    public string CertSha256 { get; init; } = "";

    public string? LastAddress { get; init; }

    /// <summary>Server only: size in pixels of the client's screens (bounding box) when last seen; 0 if unknown.</summary>
    public int ScreenWidth { get; init; }

    public int ScreenHeight { get; init; }
}
