using System.Net;
using System.Net.Sockets;
using Edgehop.Config;

namespace Edgehop.Network;

/// <summary>Where a client should try its server instead of the saved address.</summary>
public sealed record FollowTarget(Guid ServerId, string Address);

/// <summary>
/// Client: decides whether to follow the paired server to the address discovery hears it at, when the
/// saved address stopped working (a new DHCP lease, Wi-Fi to cable). Discovery is unauthenticated, so
/// this only picks where to try: the pinned certificate still decides who the server is
/// (dev-plan.md, Phase 14).
/// </summary>
public static class ServerFollow
{
    /// <param name="state">The client's connection state: following happens only while reconnecting.</param>
    /// <param name="currentAddress">The address the client loop is trying: following replaces only the saved one, which used to work.</param>
    /// <param name="ignored">Followed addresses that didn't lead to the paired server (for now, or this session).</param>
    public static FollowTarget? Decide(AppConfig config, ConnectionState state, string? currentAddress, IReadOnlyList<DiscoveredServer> servers,
        IReadOnlyCollection<string> ignored)
    {
        if (config.Role != DeviceRole.Client || state != ConnectionState.Reconnecting)
            return null;

        // A host name already follows the server through DNS; only an IP address goes stale.
        if (config.LastServerAddress is not { } saved || currentAddress != saved
            || !ConnectionManager.TryParseEndpoint(saved, config.Port, out var host, out var port)
            || !IPAddress.TryParse(host, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            return null;

        if (FollowedServer(config, host) is not { } serverId)
            return null;

        var heard = servers.FirstOrDefault(s => s.DeviceId == serverId);
        if (heard is null || (heard.Address == host && heard.Port == port))
            return null;

        var address = Endpoint(heard.Address, heard.Port);
        return ignored.Contains(address) ? null : new FollowTarget(serverId, address);
    }

    public static string Endpoint(string address, int port) => FormattableString.Invariant($"{address}:{port}");

    /// <summary>
    /// The paired server this client connects to: the one it last connected to, or (a config from before
    /// 1.7.0) the only paired device last seen at the saved address.
    /// </summary>
    internal static Guid? FollowedServer(AppConfig config, string savedHost)
    {
        if (config.LastServerDeviceId is { } id)
            return config.PairedDevices.Exists(d => d.DeviceId == id) ? id : null;

        var matches = config.PairedDevices.Where(d => d.LastAddress == savedHost).Take(2).ToList();
        return matches.Count == 1 ? matches[0].DeviceId : null;
    }
}
