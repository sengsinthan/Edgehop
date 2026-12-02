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

/// <summary>A connected peer (server: each client; client: the server).</summary>
public sealed record PeerStatus(Guid DeviceId, string Name, string Address, double? LatencyMs);

/// <summary>
/// Immutable snapshot of the connection for the UI. <see cref="State"/> summarises: Pairing while a
/// pairing is in progress (its peer in <see cref="PeerName"/>), Connected if any peer is connected.
/// </summary>
public sealed record ConnectionStatus(
    DeviceRole Role,
    ConnectionState State,
    string? Message = null,
    string? PeerName = null,
    double? LatencyMs = null,
    DateTime? RetryAtUtc = null,
    DateTime? PairingWindowUntilUtc = null,
    string? PairingCode = null,
    bool PairingConfirmedLocally = false,
    IReadOnlyList<PeerStatus>? Peers = null)
{
    public IReadOnlyList<PeerStatus> ConnectedPeers => Peers ?? [];
}
