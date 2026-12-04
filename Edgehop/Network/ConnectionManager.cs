using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using Edgehop.Config;
using Edgehop.Logging;
using Edgehop.Screens;
using Edgehop.Security;

namespace Edgehop.Network;

/// <summary>
/// Owns the network side for the configured role. Server: listens and admits paired clients
/// (several at once, one pairing at a time). Client: connects to a server and reconnects with
/// backoff. Publishes <see cref="ConnectionStatus"/>.
/// </summary>
public sealed class ConnectionManager : IAsyncDisposable
{
    public const int MaxClients = 8;

    private static readonly TimeSpan PairingWindow = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan[] ReconnectDelays =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];

    private readonly ConfigurationManager _configuration;
    private readonly IPAddress _listenAddress;
    private readonly Lock _sync = new();

    private CancellationTokenSource? _runCts;
    private Task _run = Task.CompletedTask;

    // Client: the connection to the server.
    private PeerConnection? _active;
    private Guid _serverDeviceId;

    // Server: every admitted connection, a snapshot of the Ready ones for the hook thread
    // (replaced, never mutated, so it can be read without a lock), and the clients the user
    // disconnected (refused until reconnected; this session only).
    private readonly List<PeerConnection> _peers = [];
    private PeerConnection[] _ready = [];
    private readonly HashSet<Guid> _blocked = [];

    // Client: cancelled by RetryNow to cut the reconnect wait short (replaced each time; no timers, so never disposed).
    private CancellationTokenSource _retryNow = new();

    private ConnectionState _state = ConnectionState.Disconnected;
    private string? _message;
    private DateTime? _retryAtUtc;
    private DateTime _pairingWindowUntilUtc;
    private string? _clientAddress;
    private SslStreamCertificateContext? _serverCertificateContext;

    // Client: followed addresses that didn't lead to the paired server, and until when they're skipped (this session only).
    private readonly Dictionary<string, DateTime> _ignoredFollow = new(StringComparer.Ordinal);
    private static readonly TimeSpan FollowRetryAfterFailure = TimeSpan.FromMinutes(1);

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

    /// <summary>A connection that had reached Ready has closed (release held input, return control). Carries the peer's device ID.</summary>
    public event Action<Guid>? PeerDisconnected;

    /// <summary>Server: a client is Ready (and placed in the layout if it wasn't). Carries its device ID.</summary>
    public event Action<Guid>? PeerReady;

    /// <summary>A whole clipboard item from a connected peer (raised on its read thread). Carries the sender's device ID.</summary>
    public event Action<Guid, ClipboardContent>? ClipboardReceived;

    /// <summary>Client: the server's session locked (raised on the connection's read thread).</summary>
    public event Action? SessionLockReceived;

    /// <summary>Server: a connected client reported its monitors (again, after a display change). Carries its device ID.</summary>
    public event Action<Guid>? ScreensReceived;

    /// <summary>Client: the server runs a different protocol version, so connecting stopped (raised on a background thread).</summary>
    public event Action? VersionMismatch;

    public ConnectionStatus Status
    {
        get
        {
            lock (_sync)
                return BuildStatus();
        }
    }

    /// <summary>Client: the servers discovery hears now, so a server that moved can be followed (set by the app).</summary>
    public Func<IReadOnlyList<DiscoveredServer>>? DiscoveredServers { get; set; }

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
        lock (_sync)
            _blocked.Clear();
        SetState(ConnectionState.Disconnected, null);
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    /// <summary>
    /// Client: if waiting to reconnect, try now and start the backoff over (the network came back,
    /// or the computer woke up). Does nothing otherwise. Safe from any thread.
    /// </summary>
    public void RetryNow()
    {
        Wake();
    }

    /// <summary>
    /// Client: discovery heard the servers change. If the saved server stopped answering and is now heard at
    /// another address, cut the reconnect wait short so the loop follows it (dev-plan.md, Phase 14). Safe from any thread.
    /// </summary>
    public void OnServersHeard()
    {
        if (DecideFollow() is not null)
            Wake();
    }

    private FollowTarget? DecideFollow()
    {
        if (DiscoveredServers is not { } servers)
            return null;

        ConnectionState state;
        string? current;
        string[] ignored;
        lock (_sync)
        {
            state = _state;
            current = _clientAddress;
            var now = DateTime.UtcNow;
            ignored = [.. _ignoredFollow.Where(p => p.Value > now).Select(p => p.Key)];
        }

        return ServerFollow.Decide(_configuration.Config, state, current, servers(), ignored);
    }

    private void Wake()
    {
        CancellationTokenSource wake;
        lock (_sync)
        {
            wake = _retryNow;
            _retryNow = new CancellationTokenSource();
        }

        wake.Cancel();
    }

    /// <summary>Sends clipboard text (1 byte to 1 MB of UTF-8); see <see cref="SendClipboard(ClipboardContent, Guid)"/>.</summary>
    public void SendClipboard(string text, Guid except = default) => SendClipboard(ClipboardContent.FromText(text), except);

    /// <summary>
    /// Sends a clipboard item, in pieces between input messages. Server: to every connected client
    /// except <paramref name="except"/> (the one it came from). Client: to the server. It must be within
    /// the format's limit (<see cref="Protocol.MaxClipboardBytes"/>).
    /// </summary>
    public void SendClipboard(ClipboardContent content, Guid except = default)
    {
        if (content.Data.Length is 0 || content.Data.Length > Protocol.MaxClipboardBytes(content.Format))
            throw new ArgumentException($"A clipboard {content.Format} must be 1 to {Protocol.MaxClipboardBytes(content.Format)} bytes.", nameof(content));

        if (_configuration.Config.Role == DeviceRole.Server)
        {
            foreach (var peer in Volatile.Read(ref _ready))
            {
                if (peer.PeerDeviceId != except)
                    peer.TrySendClipboard(content);
            }
        }
        else
        {
            PeerConnection? active;
            lock (_sync)
                active = _active;
            active?.TrySendClipboard(content);
        }
    }

    /// <summary>Server: tells every connected client that this session locked (a client that opted in locks too).</summary>
    public void SendSessionLock()
    {
        if (_configuration.Config.Role != DeviceRole.Server)
            return;

        foreach (var peer in Volatile.Read(ref _ready))
            peer.TrySend(new SessionLockMessage());
    }

    /// <summary>Server: accept a new, unpaired device for the next 2 minutes.</summary>
    public void OpenPairingWindow()
    {
        lock (_sync)
            _pairingWindowUntilUtc = DateTime.UtcNow + PairingWindow;
        Log.Info("Pairing window opened.");
        Publish();
    }

    // ---- Server: clients, for the hook thread (lock-free, allocation-free) ----

    /// <summary>Server: queues an input message for a connected client. Non-blocking; called from the hook thread.</summary>
    public bool TrySendInput(Guid deviceId, Message message) => FindReady(deviceId)?.TrySend(message) ?? false;

    /// <summary>Server: a connected client's monitors, once it has reported them. Do not modify.</summary>
    public ScreenRect[]? GetClientScreens(Guid deviceId) => FindReady(deviceId)?.PeerScreens;

    /// <summary>Server: the client is connected and has reported its monitors, so control can move there.</summary>
    public bool IsClientReachable(Guid deviceId) => FindReady(deviceId)?.PeerScreens is not null;

    public string? GetClientName(Guid deviceId) => FindReady(deviceId)?.PeerName;

    /// <summary>Server: the reachable clients, by name (for the hotkey that cycles through them).</summary>
    public IReadOnlyList<Guid> GetReachableClients() =>
        Volatile.Read(ref _ready).Where(p => p.PeerScreens is not null).OrderBy(p => p.PeerName, StringComparer.CurrentCultureIgnoreCase)
            .Select(p => p.PeerDeviceId).ToList();

    private PeerConnection? FindReady(Guid deviceId)
    {
        foreach (var peer in Volatile.Read(ref _ready))
        {
            if (peer.PeerDeviceId == deviceId && peer.IsReady)
                return peer;
        }

        return null;
    }

    // ---- Device management ----

    /// <summary>Server: drops a client and refuses it until <see cref="ReconnectClient"/> (it keeps retrying).</summary>
    public void DisconnectClient(Guid deviceId)
    {
        List<PeerConnection> peers;
        lock (_sync)
        {
            _blocked.Add(deviceId);
            peers = _peers.Where(p => p.PeerDeviceId == deviceId).ToList();
        }

        foreach (var peer in peers)
            peer.Close($"{peer.PeerName} disconnected by the user.", RejectReason.Disconnected);
        Log.Info($"Disconnected client {deviceId}.");
        Publish();
    }

    /// <summary>Server: lets a disconnected client back in; it reconnects on its next retry (within 10 s).</summary>
    public void ReconnectClient(Guid deviceId)
    {
        lock (_sync)
            _blocked.Remove(deviceId);
        Log.Info($"Allowed client {deviceId} to reconnect.");
        Publish();
    }

    public bool IsBlocked(Guid deviceId)
    {
        lock (_sync)
            return _blocked.Contains(deviceId);
    }

    /// <summary>
    /// Forgets a paired device (removes its pin) and drops its connection. Server: the client is
    /// refused as not paired. Client: stops connecting to that server.
    /// </summary>
    public async Task UnpairAsync(Guid deviceId)
    {
        _configuration.RemovePairedDevice(deviceId);

        if (_configuration.Config.Role == DeviceRole.Server)
        {
            List<PeerConnection> peers;
            lock (_sync)
            {
                _blocked.Remove(deviceId);
                peers = _peers.Where(p => p.PeerDeviceId == deviceId).ToList();
            }

            foreach (var peer in peers)
                peer.Close($"{peer.PeerName} was unpaired.", RejectReason.NotPaired, fatal: true);
        }
        else if (_serverDeviceId == deviceId)
        {
            await StopAsync();
            _configuration.Update(c => c.LastServerAddress = null);
        }

        Publish();
    }

    /// <summary>Client: report this computer's monitors to the server (on connect and on display changes).</summary>
    public void SendScreenInfo()
    {
        if (_configuration.Config.Role != DeviceRole.Client || Volatile.Read(ref _active) is not { State: PeerState.Ready } peer)
            return;

        var monitors = ScreenManager.GetMonitors().Take(Protocol.MaxMonitors).ToList();
        peer.TrySend(new ScreenInfoMessage(monitors));
        Log.Info($"Sent screens: {string.Join(", ", monitors)}");
    }

    public void ConfirmPairing() => PairingPeer()?.ConfirmPairing();

    public void CancelPairing() => PairingPeer()?.CancelPairing();

    private PeerConnection? PairingPeer()
    {
        lock (_sync)
            return _configuration.Config.Role == DeviceRole.Server ? _peers.Find(p => p.State == PeerState.Pairing && !p.IsClosing) : _active;
    }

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

    internal PairedDevice? FindPin(string fingerprint) => _configuration.FindPairedDevice(fingerprint);

    /// <summary>
    /// Server: called once a client's Hello is validated. A new connection from the same device
    /// (e.g. reconnecting before the old one timed out) replaces the old one. Refuses a device the
    /// user disconnected, a second pairing while one is in progress, and more than
    /// <see cref="MaxClients"/> clients.
    /// </summary>
    internal RejectReason? Admit(PeerConnection peer, bool needsPairing)
    {
        List<PeerConnection> replaced;
        lock (_sync)
        {
            if (_blocked.Contains(peer.PeerDeviceId))
                return RejectReason.Disconnected;

            // The device ID is only trusted once the pin check vouched for it (no pairing needed):
            // an unpaired stranger claiming a client's ID must not drop that client.
            var others = _peers.Where(p => p != peer && p.State != PeerState.Closed && !p.IsClosing).ToList();
            replaced = others.Where(p => p.PeerFingerprint == peer.PeerFingerprint || (!needsPairing && p.PeerDeviceId == peer.PeerDeviceId)).ToList();
            others.RemoveAll(replaced.Contains);

            if (needsPairing && others.Any(p => p.State == PeerState.Pairing))
                return RejectReason.Busy;
            if (others.Count >= MaxClients)
                return RejectReason.Busy;

            _peers.Add(peer);
        }

        foreach (var old in replaced)
            old.Close("Replaced by a new connection from the same computer.");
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
            ConfigurationManager.ReplacePairedDevice(config, peer.PeerFingerprint, d => d with
            {
                DeviceId = peer.PeerDeviceId,
                Name = peer.PeerName,
                LastAddress = peer.RemoteEndPoint.Address.ToString(),
            });

            if (config.Role == DeviceRole.Client && clientAddress is not null)
            {
                config.LastServerAddress = clientAddress;
                config.LastServerDeviceId = peer.PeerDeviceId;
            }
        });

        // For Wake-on-LAN later: its network card address, while it's reachable (off this thread: ARP may wait).
        var fingerprint = peer.PeerFingerprint;
        var address = peer.RemoteEndPoint.Address;
        _ = Task.Run(() =>
        {
            try
            {
                if (WakeOnLan.Learn(address) is { } wake)
                    _configuration.SetWakeAddress(fingerprint, wake.Mac, wake.Broadcast);
            }
            catch (Exception ex) when (ex is NetworkInformationException or IOException or UnauthorizedAccessException)
            {
                Log.Info($"Couldn't learn the Wake-on-LAN address of {address}: {ex.Message}");
            }
        });

        if (_configuration.Config.Role == DeviceRole.Server)
        {
            UpdateReadySnapshot();
            if (_configuration.PlaceInLayout(peer.PeerDeviceId))
                Log.Info($"Placed {peer.PeerName} in the layout.");
            PeerReady?.Invoke(peer.PeerDeviceId);
        }
        else
        {
            _serverDeviceId = peer.PeerDeviceId;
            SendScreenInfo();
        }
    }

    /// <summary>Server: a client reported its monitors; remember the size for the layout editor.</summary>
    internal void OnScreensReceived(PeerConnection peer)
    {
        if (peer.PeerScreens is not { Length: > 0 } screens)
            return;

        var bounds = ScreenManager.GetBounds(screens);
        _configuration.UpdateScreenSize(peer.PeerFingerprint, bounds.Width, bounds.Height);
        ScreensReceived?.Invoke(peer.PeerDeviceId);
    }

    internal void OnInputReceived(Message message) => InputReceived?.Invoke(message);

    internal void OnClipboardReceived(PeerConnection peer, ClipboardContent content) => ClipboardReceived?.Invoke(peer.PeerDeviceId, content);

    internal void OnSessionLockReceived() => SessionLockReceived?.Invoke();

    private void StartLoop(Func<CancellationToken, Task> loop)
    {
        var cts = new CancellationTokenSource();
        lock (_sync)
        {
            // Never two loops. Overlapping calls (a double-clicked Connect) can find one already
            // running here, after their StopAsync found none: stop it before starting this one.
            var previous = _runCts;
            var previousRun = _run;
            _runCts = cts;
            _run = Task.Run(async () =>
            {
                if (previous is not null)
                {
                    await previous.CancelAsync();
                    try
                    {
                        await previousRun;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.Error("Connection loop failed", ex);
                    }
                    catch (OperationCanceledException) { }

                    previous.Dispose();
                }

                await loop(cts.Token);
            });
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
                TcpClient tcp;
                IPEndPoint remote;
                try
                {
                    tcp = await listener.AcceptTcpClientAsync(ct);
                }
                catch (SocketException ex)
                {
                    // E.g. a connection reset while it waited in the backlog. Keep listening.
                    Log.Warn($"Accepting a connection failed: {ex.SocketErrorCode}");
                    await Task.Delay(100, ct);
                    continue;
                }

                try
                {
                    remote = (IPEndPoint)tcp.Client.RemoteEndPoint!;
                    tcp.NoDelay = true;
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                    tcp.Dispose(); // already gone
                    continue;
                }

                if (!IsLanAddress(remote.Address))
                {
                    Log.Warn($"Refused connection from non-LAN address {remote}.");
                    tcp.Dispose();
                    continue;
                }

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

        lock (_sync)
            _clientAddress = address;
        var attempt = 0;

        while (!ct.IsCancellationRequested)
        {
            // The saved server stopped answering and discovery hears it elsewhere: try there, as that server only.
            var follow = DecideFollow();
            var tryHost = host;
            var tryPort = port;
            if (follow is not null && TryParseEndpoint(follow.Address, port, out var followHost, out var followPort))
            {
                Log.Info($"The server moved to {follow.Address}; connecting there.");
                (tryHost, tryPort) = (followHost, followPort);
                lock (_sync)
                    _clientAddress = follow.Address; // saved as the new address once it's Ready
            }
            else
            {
                follow = null;
            }

            SetState(ConnectionState.Connecting, null);
            string failure;
            PeerConnection? peer = null;
            try
            {
                var ip = await ResolveAsync(tryHost, ct);
                if (!IsLanAddress(ip))
                {
                    if (follow is null)
                    {
                        SetState(ConnectionState.Disconnected, $"{ip} is not a local network address. Only LAN connections are allowed.");
                        return;
                    }

                    throw new SocketException((int)SocketError.AddressNotAvailable);
                }

                var tcp = await ConnectTcpAsync(ip, tryPort, ct);
                peer = new PeerConnection(tcp, new IPEndPoint(ip, tryPort), isServer: false, this, follow?.ServerId);
                lock (_sync)
                    _active = peer;

                await RunPeerAsync(peer, ct);

                if (peer.WasReady)
                    attempt = 0;
                if (peer.IsFatal && (follow is null || peer.WasReady))
                {
                    SetState(ConnectionState.Disconnected, peer.CloseReason);
                    if (peer.IsVersionMismatch)
                        VersionMismatch?.Invoke();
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
                failure = Describe(ex, tryHost);
            }

            if (follow is not null)
            {
                if (peer is { WasReady: true })
                {
                    // It was the paired server: its new address is the saved one from now on.
                    (host, port, address) = (tryHost, tryPort, follow.Address);
                }
                else
                {
                    // Not the paired server (anyone can announce its ID), or not reachable: back to the saved address.
                    var identityFailed = peer is { IsFatal: true };
                    Log.Info($"Following the server to {follow.Address} didn't work: {failure}");
                    lock (_sync)
                    {
                        _ignoredFollow[follow.Address] = identityFailed ? DateTime.MaxValue : DateTime.UtcNow + FollowRetryAfterFailure;
                        _clientAddress = address;
                    }
                }
            }

            if (ct.IsCancellationRequested)
                return;

            var delay = ReconnectDelays[Math.Min(attempt, ReconnectDelays.Length - 1)];
            attempt++;
            Log.Info($"Reconnecting to {address} in {delay.TotalSeconds:0} s: {failure}");

            CancellationTokenSource wake;
            lock (_sync)
                wake = _retryNow;
            SetState(ConnectionState.Reconnecting, failure, DateTime.UtcNow + delay);

            try
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, wake.Token);
                await Task.Delay(delay, wait.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Log.Info("Retrying now (network changed or the computer woke up).");
                attempt = 0;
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
                _peers.Remove(peer);
            }

            UpdateReadySnapshot();
            if (peer.WasReady)
                PeerDisconnected?.Invoke(peer.PeerDeviceId);
            Publish();
        }
    }

    private void OnPeerChanged(PeerConnection peer)
    {
        UpdateReadySnapshot(); // before publishing, so "Connected" means input can be sent
        Publish();

        // Closing a Ready connection: release held input and return control now, not after the
        // drain (up to 2 s more). Raised again when it has closed; the handlers are idempotent.
        if (peer.WasReady && peer.State == PeerState.Ready && peer.IsClosing)
            PeerDisconnected?.Invoke(peer.PeerDeviceId);
    }

    private void UpdateReadySnapshot()
    {
        lock (_sync)
            Volatile.Write(ref _ready, _peers.Where(p => p.IsReady).ToArray());
    }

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
            throw new TimeoutException("No response. Check the address, and that the server's firewall allows Edgehop.");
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
            $"Connection refused by {host}. Is Edgehop running there as server?",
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

        var candidates = role == DeviceRole.Server ? _peers : (_active is { } a ? [a] : []);
        var ready = candidates.Where(p => p.IsReady).ToList();
        var peers = ready.Select(p => new PeerStatus(p.PeerDeviceId, p.PeerName, p.RemoteEndPoint.Address.ToString(), p.LatencyMs)).ToList();

        if (candidates.Find(p => p.State == PeerState.Pairing && !p.IsClosing) is { } pairing)
        {
            return new ConnectionStatus(role, ConnectionState.Pairing,
                PeerName: pairing.PeerName,
                PairingWindowUntilUtc: window,
                PairingCode: pairing.PairingCode,
                PairingConfirmedLocally: pairing.PairingConfirmedLocally,
                Peers: peers);
        }

        if (ready.Count > 0)
        {
            return new ConnectionStatus(role, ConnectionState.Connected,
                PeerName: string.Join(", ", ready.Select(p => p.PeerName)),
                LatencyMs: ready.Count == 1 ? ready[0].LatencyMs : null,
                PairingWindowUntilUtc: window,
                Peers: peers);
        }

        return new ConnectionStatus(role, _state, _message, RetryAtUtc: _retryAtUtc, PairingWindowUntilUtc: window, Peers: peers);
    }
}
