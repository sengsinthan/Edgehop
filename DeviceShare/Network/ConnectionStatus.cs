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

/// <summary>Connection quality from the heartbeat round-trip time.</summary>
public enum LatencyQuality
{
    Unknown,
    Good,
    Fair,
    Poor,
}

public static class Latency
{
    public const double GoodBelowMs = 5;
    public const double FairBelowMs = 20;

    /// <summary>Good under 5 ms (wired LAN), fair under 20 ms (typical Wi-Fi), poor from 20 ms (noticeable lag).</summary>
    public static LatencyQuality Classify(double? roundTripMs) => roundTripMs switch
    {
        null or < 0 or double.NaN => LatencyQuality.Unknown,
        < GoodBelowMs => LatencyQuality.Good,
        < FairBelowMs => LatencyQuality.Fair,
        _ => LatencyQuality.Poor,
    };

    /// <summary>E.g. "1.2 ms, good", or "" while unknown.</summary>
    public static string Describe(double? roundTripMs) => Classify(roundTripMs) switch
    {
        LatencyQuality.Unknown => "",
        var quality => string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{roundTripMs:0.0} ms, {quality.ToString().ToLowerInvariant()}"),
    };
}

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
