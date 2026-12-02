using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using DeviceShare.Config;
using DeviceShare.Logging;

namespace DeviceShare.Network;

/// <summary>A server heard on the LAN.</summary>
public sealed record DiscoveredServer(Guid DeviceId, string Name, string Address, int Port, DateTime LastSeenUtc);

/// <summary>
/// LAN discovery over UDP. Server: announces {deviceId, name, port} every 2 s by broadcast on each
/// network. Client: listens and keeps the servers heard in the last 6 s. Discovery only finds
/// computers; trust still comes from pairing (dev-plan.md Phase 5).
/// </summary>
public sealed class DeviceDiscovery : IAsyncDisposable
{
    public const int DefaultPort = 24851;

    internal const int MaxAnnouncementSize = 4 + 1 + 16 + 2 + 1 + Protocol.MaxNameBytes;

    private const uint Magic = 0x52485344; // "DSHR" in little-endian byte order
    private const byte FormatVersion = 1;
    private static readonly TimeSpan AnnounceInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Expiry = TimeSpan.FromSeconds(6);

    private readonly ConfigurationManager _configuration;
    private readonly int _port;
    private readonly IPAddress _listenAddress;
    private readonly IReadOnlyList<IPAddress>? _announceTargets;
    private readonly DiscoveredServerList _servers = new();
    private readonly Lock _sync = new();

    private CancellationTokenSource? _cts;
    private Task _run = Task.CompletedTask;

    /// <param name="listenAddress">Client bind address (tests: loopback). Defaults to all interfaces.</param>
    /// <param name="announceTargets">Server send addresses (tests: loopback). Defaults to each network's broadcast address.</param>
    public DeviceDiscovery(ConfigurationManager configuration, int port = DefaultPort, IPAddress? listenAddress = null,
        IReadOnlyList<IPAddress>? announceTargets = null)
    {
        _configuration = configuration;
        _port = port;
        _listenAddress = listenAddress ?? IPAddress.Any;
        _announceTargets = announceTargets;
    }

    /// <summary>Client: the list of servers changed (raised on a background thread).</summary>
    public event Action? ServersChanged;

    /// <summary>Client: servers heard recently, by name.</summary>
    public IReadOnlyList<DiscoveredServer> Servers
    {
        get
        {
            lock (_sync)
                return _servers.Snapshot();
        }
    }

    /// <summary>Server: start announcing. Client: start listening.</summary>
    public void Start()
    {
        lock (_sync)
        {
            if (_cts is not null)
                return;

            var cts = new CancellationTokenSource();
            _cts = cts;
            _run = _configuration.Config.Role == DeviceRole.Server
                ? Task.Run(() => AnnounceAsync(cts.Token))
                : Task.Run(() => ListenAsync(cts.Token));
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task run;
        lock (_sync)
        {
            cts = _cts;
            run = _run;
            _cts = null;
        }

        if (cts is null)
            return;

        await cts.CancelAsync();
        try
        {
            await run;
        }
        catch (OperationCanceledException) { }

        cts.Dispose();
        lock (_sync)
            _servers.Clear();
        ServersChanged?.Invoke();
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    /// <summary>Writes an announcement: magic, format version, device ID, TCP port, name (UTF-8, ≤ 64 bytes).</summary>
    internal static int Encode(Guid deviceId, string name, int tcpPort, Span<byte> buffer)
    {
        var nameBytes = Protocol.TruncateUtf8(name, Protocol.MaxNameBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, Magic);
        buffer[4] = FormatVersion;
        deviceId.TryWriteBytes(buffer.Slice(5, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer[21..], (ushort)tcpPort);
        buffer[23] = (byte)nameBytes.Length;
        nameBytes.CopyTo(buffer[24..]);
        return 24 + nameBytes.Length;
    }

    /// <summary>Reads an announcement; false for anything malformed (it's unauthenticated LAN traffic).</summary>
    internal static bool TryDecode(ReadOnlySpan<byte> data, out Guid deviceId, out string name, out int tcpPort)
    {
        deviceId = Guid.Empty;
        name = "";
        tcpPort = 0;

        if (data.Length < 24 || BinaryPrimitives.ReadUInt32LittleEndian(data) != Magic || data[4] != FormatVersion)
            return false;

        var nameLength = data[23];
        if (nameLength > Protocol.MaxNameBytes || data.Length != 24 + nameLength)
            return false;

        var id = new Guid(data.Slice(5, 16));
        var port = BinaryPrimitives.ReadUInt16LittleEndian(data[21..]);
        if (id == Guid.Empty || port == 0)
            return false;

        try
        {
            name = PeerConnection.SanitizeName(Protocol.StrictUtf8.GetString(data.Slice(24, nameLength)));
        }
        catch (ArgumentException)
        {
            return false;
        }

        deviceId = id;
        tcpPort = port;
        return true;
    }

    private async Task AnnounceAsync(CancellationToken ct)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        var buffer = new byte[MaxAnnouncementSize];
        var failureLogged = false;
        Log.Info($"Announcing this server on UDP {_port}.");

        try
        {
            while (true)
            {
                var config = _configuration.Config;
                var length = Encode(config.DeviceId, config.DisplayName, config.Port, buffer);

                foreach (var target in _announceTargets ?? GetBroadcastAddresses())
                {
                    try
                    {
                        await udp.SendAsync(buffer.AsMemory(0, length), new IPEndPoint(target, _port), ct);
                    }
                    catch (SocketException ex) when (!failureLogged)
                    {
                        failureLogged = true; // e.g. a network without broadcast; keep trying the others
                        Log.Warn($"Discovery announcement to {target} failed: {ex.Message}");
                    }
                    catch (SocketException) { }
                }

                await Task.Delay(AnnounceInterval, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(_listenAddress, _port));
        }
        catch (SocketException ex)
        {
            Log.Warn($"Discovery unavailable: cannot listen on UDP {_port}: {ex.Message}");
            return;
        }

        Log.Info($"Listening for servers on UDP {_port}.");
        using var pruneTimer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var prune = PruneAsync(pruneTimer, ct);

        try
        {
            while (true)
            {
                UdpReceiveResult result;
                try
                {
                    result = await udp.ReceiveAsync(ct);
                }
                catch (SocketException)
                {
                    continue; // e.g. ICMP port unreachable from an earlier send; keep listening
                }

                var from = result.RemoteEndPoint.Address;
                if (!ConnectionManager.IsLanAddress(from) || !TryDecode(result.Buffer, out var id, out var name, out var port))
                    continue;

                bool changed;
                lock (_sync)
                    changed = _servers.Update(new DiscoveredServer(id, name, from.ToString(), port, DateTime.UtcNow));
                if (changed)
                    ServersChanged?.Invoke();
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            await prune;
        }
    }

    private async Task PruneAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                bool changed;
                lock (_sync)
                    changed = _servers.Prune(DateTime.UtcNow - Expiry);
                if (changed)
                    ServersChanged?.Invoke();
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>The broadcast address of each LAN this computer is on, plus 255.255.255.255.</summary>
    private static List<IPAddress> GetBroadcastAddresses()
    {
        var targets = new List<IPAddress> { IPAddress.Broadcast };
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || !ConnectionManager.IsLanAddress(unicast.Address))
                    continue;

                var address = BinaryPrimitives.ReadUInt32BigEndian(unicast.Address.GetAddressBytes());
                var mask = BinaryPrimitives.ReadUInt32BigEndian(unicast.IPv4Mask.GetAddressBytes());
                var broadcast = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(broadcast, address | ~mask);
                var target = new IPAddress(broadcast);
                if (!targets.Contains(target))
                    targets.Add(target);
            }
        }

        return targets;
    }
}

/// <summary>The servers heard recently, keyed by device ID. Not thread-safe (the owner locks).</summary>
internal sealed class DiscoveredServerList
{
    private readonly Dictionary<Guid, DiscoveredServer> _servers = [];

    /// <summary>Adds or refreshes a server; returns true if the visible list changed (new, renamed or moved).</summary>
    public bool Update(DiscoveredServer server)
    {
        var changed = !_servers.TryGetValue(server.DeviceId, out var old)
            || old.Name != server.Name || old.Address != server.Address || old.Port != server.Port;
        _servers[server.DeviceId] = server;
        return changed;
    }

    /// <summary>Forgets servers last heard before <paramref name="cutoffUtc"/>; returns true if any were removed.</summary>
    public bool Prune(DateTime cutoffUtc)
    {
        var stale = _servers.Values.Where(s => s.LastSeenUtc < cutoffUtc).Select(s => s.DeviceId).ToList();
        foreach (var id in stale)
            _servers.Remove(id);
        return stale.Count > 0;
    }

    public void Clear() => _servers.Clear();

    public IReadOnlyList<DiscoveredServer> Snapshot() =>
        _servers.Values.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(s => s.Address, StringComparer.Ordinal).ToList();
}
