using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using DeviceShare.Config;
using DeviceShare.Logging;
using DeviceShare.Screens;
using DeviceShare.Security;

namespace DeviceShare.Network;

/// <summary>
/// Owns the network side for the configured role. Server: listens and admits one paired client.
/// Client: connects to a server and reconnects with backoff. Publishes <see cref="ConnectionStatus"/>.
/// </summary>
public sealed class ConnectionManager : IAsyncDisposable
{
    private static readonly TimeSpan PairingWindow = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan[] ReconnectDelays =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];

    private readonly ConfigurationManager _configuration;
    private readonly IPAddress _listenAddress;
    private readonly Lock _sync = new();

    private CancellationTokenSource? _runCts;
    private Task _run = Task.CompletedTask;
    private PeerConnection? _active;
    private ConnectionState _state = ConnectionState.Disconnected;
    private string? _message;
    private DateTime? _retryAtUtc;
    private DateTime _pairingWindowUntilUtc;
    private string? _clientAddress;
    private SslStreamCertificateContext? _serverCertificateContext;

    /// <param name="listenAddress">Server bind address. Defaults to all IPv4 interfaces.</param>
    public ConnectionManager(ConfigurationManager configuration, CertificateStore certificate, IPAddress? listenAddress = null)
    {
        _configuration = configuration;
        Certificate = certificate;
        _listenAddress = listenAddress ?? IPAddress.Any;
    }

    /// <summary>Raised on a background thread whenever the status snapshot may have changed.</summary>
    public event Action<ConnectionStatus>? StatusChanged;

    /// <summary>Client: an input message from the server (raised on the connection's read thread, in order).</summary>
    public event Action<Message>? InputReceived;

    /// <summary>A connection that had reached Ready has closed (release held input, return control).</summary>
    public event Action? PeerDisconnected;

    /// <summary>Server: the connected client's monitors, once it has reported them.</summary>
    public IReadOnlyList<ScreenRect>? ActivePeerScreens =>
        Volatile.Read(ref _active) is { State: PeerState.Ready } peer ? peer.PeerScreens : null;

    public string? ActivePeerName =>
        Volatile.Read(ref _active) is { State: PeerState.Ready } peer ? peer.PeerName : null;

    public ConnectionStatus Status
    {
        get
        {
            lock (_sync)
                return BuildStatus();
        }
    }

    internal CertificateStore Certificate { get; }

    internal AppConfig Config => _configuration.Config;

    internal SslStreamCertificateContext ServerCertificateContext =>
        _serverCertificateContext ??= SslStreamCertificateContext.Create(Certificate.Certificate, additionalCertificates: null, offline: true);

    internal bool IsPairingWindowOpen
    {
        get
        {
            lock (_sync)
                return DateTime.UtcNow < _pairingWindowUntilUtc;
        }
    }

    /// <summary>Server: start listening. Client: reconnect to the last server, if there is one.</summary>
    public void Start()
    {
        var config = _configuration.Config;
        if (config.Role == DeviceRole.Server)
            StartLoop(RunServerAsync);
        else if (!string.IsNullOrWhiteSpace(config.LastServerAddress))
            StartLoop(ct => RunClientAsync(config.LastServerAddress, ct));
        else
            SetState(ConnectionState.Disconnected, null);
    }

    /// <summary>Client: (re)connect to <paramref name="address"/> ("host" or "host:port").</summary>
    public async Task ConnectAsync(string address)
    {
        await StopAsync();
        StartLoop(ct => RunClientAsync(address.Trim(), ct));
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task run;
        lock (_sync)
        {
            cts = _runCts;
            run = _run;
            _runCts = null;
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
        SetState(ConnectionState.Disconnected, null);
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    /// <summary>Server: accept a new, unpaired device for the next 2 minutes.</summary>
    public void OpenPairingWindow()
    {
        lock (_sync)
            _pairingWindowUntilUtc = DateTime.UtcNow + PairingWindow;
        Log.Info("Pairing window opened.");
        Publish();
    }

    /// <summary>Server: queue an input message for the connected client. Non-blocking; called from the hook thread.</summary>
    public bool TrySendInput(Message message) => Volatile.Read(ref _active)?.TrySend(message) ?? false;

    /// <summary>Client: report this computer's monitors to the server (on connect and on display changes).</summary>
    public void SendScreenInfo()
    {
        if (_configuration.Config.Role != DeviceRole.Client || Volatile.Read(ref _active) is not { State: PeerState.Ready } peer)
            return;

        var monitors = ScreenManager.GetMonitors().Take(Protocol.MaxMonitors).ToList();
        peer.TrySend(new ScreenInfoMessage(monitors));
        Log.Info($"Sent screens: {string.Join(", ", monitors)}");
    }

    public void ConfirmPairing() => Volatile.Read(ref _active)?.ConfirmPairing();

    public void CancelPairing() => Volatile.Read(ref _active)?.CancelPairing();

    /// <summary>Private IPv4 ranges and loopback. Everything else is refused (LAN only).</summary>
    public static bool IsLanAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;

        Span<byte> b = stackalloc byte[4];
        address.TryWriteBytes(b, out _);
        return b[0] == 10
            || b[0] == 127
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254);
    }

    /// <summary>Parses "host" or "host:port" (IPv4 or DNS name; IPv6 is not supported).</summary>
    public static bool TryParseEndpoint(string text, int defaultPort, out string host, out int port)
    {
        host = "";
        port = defaultPort;
        text = text.Trim();

        var colon = text.LastIndexOf(':');
        if (colon >= 0)
        {
            if (text.IndexOf(':') != colon
                || !int.TryParse(text.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out port)
                || port is < 1 or > 65535)
                return false;
            text = text[..colon];
        }

        if (Uri.CheckHostName(text) is not (UriHostNameType.IPv4 or UriHostNameType.Dns))
            return false;

        host = text;
        return true;
    }

    /// <summary>
    /// This computer's IPv4 LAN addresses, for display. Adapters with a default gateway come first:
    /// those are usually the real network, while virtual adapters (Hyper-V, WSL, VirtualBox) have none.
    /// </summary>
    public static IReadOnlyList<LocalAddress> GetLocalIPv4Addresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n =>
            {
                var properties = n.GetIPProperties();
                var hasGateway = properties.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));

                return properties.UnicastAddresses
                    .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && IsLanAddress(a.Address))
                    .Select(a => new LocalAddress(a.Address.ToString(), n.Name, hasGateway));
            })
            .DistinctBy(a => a.Address)
            .OrderByDescending(a => a.HasGateway)
            .ToList();

    internal bool IsPinned(string fingerprint) => _configuration.FindPairedDevice(fingerprint) is not null;

    /// <summary>
    /// Server: called once a client's Hello is validated. One client at a time; a new connection
    /// from the same device (e.g. reconnecting before the old one timed out) replaces the old one.
    /// </summary>
    internal RejectReason? Admit(PeerConnection peer)
    {
        PeerConnection? replaced = null;
        lock (_sync)
        {
            if (_active is { } current && current != peer && current.State != PeerState.Closed)
            {
                if (current.PeerFingerprint != peer.PeerFingerprint)
                    return RejectReason.Busy;
                replaced = current;
            }

            _active = peer;
        }

        replaced?.Close("Replaced by a new connection from the same computer.");
        Publish();
        return null;
    }

    internal void OnPaired(PeerConnection peer)
    {
        _configuration.AddOrUpdatePairedDevice(new PairedDevice
        {
            DeviceId = peer.PeerDeviceId,
            Name = peer.PeerName,
            CertSha256 = peer.PeerFingerprint,
        });

        lock (_sync)
            _pairingWindowUntilUtc = default;

        Log.Info($"Paired with {peer.PeerName} ({peer.PeerDeviceId}), fingerprint {peer.PeerFingerprint}");
    }

    internal void OnReady(PeerConnection peer)
    {
        var clientAddress = _clientAddress;
        _configuration.Update(config =>
        {
            var index = config.PairedDevices.FindIndex(d => string.Equals(d.CertSha256, peer.PeerFingerprint, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                config.PairedDevices[index] = config.PairedDevices[index] with
                {
                    DeviceId = peer.PeerDeviceId,
                    Name = peer.PeerName,
                    LastAddress = peer.RemoteEndPoint.Address.ToString(),
                };
            }

            if (config.Role == DeviceRole.Client && clientAddress is not null)
                config.LastServerAddress = clientAddress;
        });

        SendScreenInfo();
    }

    internal void OnInputReceived(Message message) => InputReceived?.Invoke(message);

    private void StartLoop(Func<CancellationToken, Task> loop)
    {
        var cts = new CancellationTokenSource();
        lock (_sync)
        {
            _runCts = cts;
            _run = Task.Run(() => loop(cts.Token));
        }
    }

    private async Task RunServerAsync(CancellationToken ct)
    {
        var port = _configuration.Config.Port;
        var listener = new TcpListener(_listenAddress, port);
        try
        {
            listener.Start();
        }
        catch (SocketException ex)
        {
            Log.Error($"Cannot listen on port {port}", ex);
            SetState(ConnectionState.Disconnected, $"Cannot listen on port {port}: {ex.Message}");
            return;
        }

        Log.Info($"Listening on {_listenAddress}:{port}");
        SetState(ConnectionState.Listening, null);

        var peers = new List<Task>();
        try
        {
            while (true)
            {
                var tcp = await listener.AcceptTcpClientAsync(ct);
                var remote = (IPEndPoint)tcp.Client.RemoteEndPoint!;
                if (!IsLanAddress(remote.Address))
                {
                    Log.Warn($"Refused connection from non-LAN address {remote}.");
                    tcp.Dispose();
                    continue;
                }

                tcp.NoDelay = true;
                peers.RemoveAll(t => t.IsCompleted);
                peers.Add(RunPeerAsync(new PeerConnection(tcp, remote, isServer: true, this), ct));
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            listener.Stop();
            await Task.WhenAll(peers);
            Log.Info("Stopped listening.");
        }
    }

    private async Task RunClientAsync(string address, CancellationToken ct)
    {
        if (!TryParseEndpoint(address, _configuration.Config.Port, out var host, out var port))
        {
            SetState(ConnectionState.Disconnected, "Enter an address like 192.168.1.20 or 192.168.1.20:24850.");
            return;
        }

        _clientAddress = address;
        var attempt = 0;

        while (!ct.IsCancellationRequested)
        {
            SetState(ConnectionState.Connecting, null);
            string failure;
            try
            {
                var ip = await ResolveAsync(host, ct);
                if (!IsLanAddress(ip))
                {
                    SetState(ConnectionState.Disconnected, $"{ip} is not a local network address. Only LAN connections are allowed.");
                    return;
                }

                var tcp = await ConnectTcpAsync(ip, port, ct);
                var peer = new PeerConnection(tcp, new IPEndPoint(ip, port), isServer: false, this);
                lock (_sync)
                    _active = peer;

                await RunPeerAsync(peer, ct);

                if (peer.WasReady)
                    attempt = 0;
                if (peer.IsFatal)
                {
                    SetState(ConnectionState.Disconnected, peer.CloseReason);
                    return;
                }

                failure = peer.CloseReason;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is SocketException or TimeoutException)
            {
                failure = Describe(ex, host);
            }

            if (ct.IsCancellationRequested)
                return;

            var delay = ReconnectDelays[Math.Min(attempt, ReconnectDelays.Length - 1)];
            attempt++;
            Log.Info($"Reconnecting to {address} in {delay.TotalSeconds:0} s: {failure}");
            SetState(ConnectionState.Reconnecting, failure, DateTime.UtcNow + delay);

            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task RunPeerAsync(PeerConnection peer, CancellationToken ct)
    {
        peer.Changed += OnPeerChanged;
        try
        {
            await peer.RunAsync(ct);
        }
        finally
        {
            peer.Changed -= OnPeerChanged;
            lock (_sync)
            {
                if (_active == peer)
                    _active = null;
            }

            if (peer.WasReady)
                PeerDisconnected?.Invoke();
            Publish();
        }
    }

    private void OnPeerChanged(PeerConnection peer) => Publish();

    private static async Task<IPAddress> ResolveAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var ip))
            return ip;

        var addresses = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct);
        return addresses.FirstOrDefault() ?? throw new SocketException((int)SocketError.HostNotFound);
    }

    private static async Task<TcpClient> ConnectTcpAsync(IPAddress ip, int port, CancellationToken ct)
    {
        var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            await tcp.ConnectAsync(ip, port, timeout.Token);
            return tcp;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            tcp.Dispose();
            throw new TimeoutException("No response. Check the address, and that the server's firewall allows DeviceShare.");
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private static string Describe(Exception ex, string host) => ex switch
    {
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } =>
            $"Connection refused by {host}. Is DeviceShare running there as server?",
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData } =>
            $"Computer \"{host}\" not found.",
        SocketException { SocketErrorCode: SocketError.TimedOut or SocketError.HostUnreachable or SocketError.NetworkUnreachable } =>
            $"{host} is unreachable. Check the network and the server's firewall.",
        _ => ex.Message,
    };

    private void SetState(ConnectionState state, string? message, DateTime? retryAtUtc = null)
    {
        lock (_sync)
        {
            _state = state;
            _message = message;
            _retryAtUtc = retryAtUtc;
        }

        Publish();
    }

    private void Publish()
    {
        ConnectionStatus status;
        lock (_sync)
            status = BuildStatus();
        StatusChanged?.Invoke(status);
    }

    private ConnectionStatus BuildStatus()
    {
        var role = _configuration.Config.Role;
        DateTime? window = role == DeviceRole.Server && _pairingWindowUntilUtc > DateTime.UtcNow ? _pairingWindowUntilUtc : null;

        return _active switch
        {
            { State: PeerState.Pairing } peer => new ConnectionStatus(role, ConnectionState.Pairing,
                PeerName: peer.PeerName,
                PairingWindowUntilUtc: window,
                PairingCode: peer.PairingCode,
                PairingConfirmedLocally: peer.PairingConfirmedLocally),

            { State: PeerState.Ready } peer => new ConnectionStatus(role, ConnectionState.Connected,
                PeerName: peer.PeerName,
                LatencyMs: peer.LatencyMs,
                PairingWindowUntilUtc: window),

            _ => new ConnectionStatus(role, _state, _message, RetryAtUtc: _retryAtUtc, PairingWindowUntilUtc: window),
        };
    }
}
