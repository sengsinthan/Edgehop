using DeviceShare.Config;

namespace DeviceShare.Network;

public enum ConnectionState
{
    Disconnected,
    Listening,
    Connecting,
    Reconnecting,
    Pairing,
    Connected,
}

/// <summary>Immutable snapshot of the connection for the UI.</summary>
public sealed record ConnectionStatus(
    DeviceRole Role,
    ConnectionState State,
    string? Message = null,
    string? PeerName = null,
    double? LatencyMs = null,
    DateTime? RetryAtUtc = null,
    DateTime? PairingWindowUntilUtc = null,
    string? PairingCode = null,
    bool PairingConfirmedLocally = false);
