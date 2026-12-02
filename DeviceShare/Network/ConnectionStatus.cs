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

/// <summary>One of this computer's LAN addresses and the network adapter it belongs to.</summary>
public sealed record LocalAddress(string Address, string InterfaceName, bool HasGateway);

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
