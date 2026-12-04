using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using Edgehop.Config;
using Edgehop.Logging;
using Edgehop.Screens;
using Edgehop.Security;

namespace Edgehop.Network;

public enum PeerState
{
    Authenticating,
    Handshake,
    Pairing,
    Ready,
    Closed,
}

/// <summary>
/// One TLS connection to a peer: mutual TLS, Hello exchange, pairing, heartbeat, and framed
/// send/receive. The client sends Hello first; the server answers with Hello or Reject.
/// See dev-plan.md §3.4. Owned and driven by <see cref="ConnectionManager"/>.
/// </summary>
public sealed class PeerConnection
{
    private static readonly TimeSpan TlsTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PairingTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(1);
    private const long HeartbeatTimeoutMs = 3000;
    private const string TlsTargetHost = "Edgehop";

    private readonly TcpClient _tcp;
    private readonly bool _isServer;
    private readonly ConnectionManager _owner;
    private readonly Channel<Message> _outgoing = Channel.CreateUnbounded<Message>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _header = new byte[Protocol.FrameHeaderSize];
    private readonly byte[] _readBuffer = new byte[Protocol.MaxFrameLength];
    private readonly Lock _sync = new();
    private readonly ClipboardAssembler _clipboardIn = new();
    private OutgoingClipboard? _clipboardQueued; // the newest item to send; the send loop takes it over

    private SslStream? _ssl;
    private Task _sendLoop = Task.CompletedTask;
    private volatile PeerState _state = PeerState.Authenticating;
    private string? _closeReason;
    private long _lastReceivedTicks;
    private long _latencyMicroseconds = -1;
    private bool _localConfirmed;
    private bool _remoteConfirmed;
    private bool _pairingCompleted;

    /// <param name="requiredServer">
    /// Client, at an address discovery announced: only this paired server, by its pinned certificate, is
    /// accepted. Anything else is closed without ever offering to pair (anyone can announce a device ID).
    /// </param>
    public PeerConnection(TcpClient tcp, IPEndPoint remoteEndPoint, bool isServer, ConnectionManager owner, Guid? requiredServer = null)
    {
        _tcp = tcp;
        RemoteEndPoint = remoteEndPoint;
        _isServer = isServer;
        _owner = owner;
        RequiredServer = requiredServer;
    }

    /// <summary>Client: the paired server this connection must reach (a followed address), or null for any paired one.</summary>
    public Guid? RequiredServer { get; }

    /// <summary>Raised (on an I/O thread) when state, pairing confirmation or latency changes.</summary>
    public event Action<PeerConnection>? Changed;

    public IPEndPoint RemoteEndPoint { get; }

    public PeerState State => _state;

    public string PeerFingerprint { get; private set; } = "";

    public Guid PeerDeviceId { get; private set; }

    public string PeerName { get; private set; } = "";

    public string? PairingCode { get; private set; }

    /// <summary>Server only: the client's monitors from its latest ScreenInfo (replaced, never modified).</summary>
    public ScreenRect[]? PeerScreens { get; private set; }

    public bool PairingConfirmedLocally
    {
        get
        {
            lock (_sync)
                return _localConfirmed;
        }
    }

    public double? LatencyMs
    {
        get
        {
            var micros = Interlocked.Read(ref _latencyMicroseconds);
            return micros < 0 ? null : micros / 1000.0;
        }
    }

    /// <summary>Why the connection ended (first reason wins). Empty while open.</summary>
    public string CloseReason => Volatile.Read(ref _closeReason) ?? "";

    /// <summary>The connection ended for a reason that retrying won't fix (not paired, wrong role, ...).</summary>
    public bool IsFatal { get; private set; }

    /// <summary>The connection ended because the two computers speak different protocol versions (either side noticed).</summary>
    public bool IsVersionMismatch { get; private set; }

    /// <summary>The connection reached <see cref="PeerState.Ready"/> at some point.</summary>
    public bool WasReady { get; private set; }

    /// <summary>
    /// Ready and not closing. A closed connection stays <see cref="PeerState.Ready"/> for up to 2 s
    /// while it drains (see <see cref="Close"/>); it no longer counts as connected.
    /// </summary>
    public bool IsReady => _state == PeerState.Ready && !IsClosing;

    public bool IsClosing => Volatile.Read(ref _closeReason) is not null;

    /// <summary>Runs the connection until it closes. Never throws; see <see cref="CloseReason"/>.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var stopRegistration = cancellationToken.Register(() => Close("Stopped."));
        var ct = _cts.Token;

        try
        {
            await AuthenticateAsync(ct);
            _sendLoop = SendLoopAsync(ct);

            await HandshakeAsync(ct);
            if (!IsClosing)
                _ = HeartbeatLoopAsync(ct);

            // Also runs after a Close: it drains until the peer closes (see Close).
            await ReadLoopAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // Closed or stopped; the reason is already recorded.
        }
        catch (TimeoutException ex)
        {
            Close(ex.Message);
        }
        catch (ProtocolException ex)
        {
            Log.Warn($"Protocol violation from {RemoteEndPoint}: {ex.Message}");
            Close($"Invalid data from the other computer: {ex.Message}");
        }
        catch (AuthenticationException ex)
        {
            Close($"Secure connection failed: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            Close("Connection lost.");
        }
        catch (Exception ex)
        {
            Log.Error($"Unexpected error on connection {RemoteEndPoint}", ex);
            Close($"Unexpected error: {ex.Message}");
        }
        finally
        {
            Close("Connection closed.");
            _outgoing.Writer.TryComplete();
            await Task.WhenAny(_sendLoop, Task.Delay(1000));
            await _cts.CancelAsync();
            _ssl?.Dispose();
            _tcp.Dispose();
            _cts.Dispose();

            Log.Info($"Connection {RemoteEndPoint} ({(PeerName.Length > 0 ? PeerName : "unknown")}) closed: {CloseReason}");
            SetState(PeerState.Closed);
        }
    }

    /// <summary>
    /// Closes the connection, optionally telling the peer why. Safe to call from any thread, any
    /// number of times; only the first reason is kept.
    /// </summary>
    public void Close(string reason, RejectReason? reject = null, bool fatal = false)
    {
        if (Interlocked.CompareExchange(ref _closeReason, reason, null) is not null)
            return;

        IsFatal = fatal;
        if (reject is { } r)
            _outgoing.Writer.TryWrite(new RejectMessage(r));
        _outgoing.Writer.TryComplete();

        // Graceful close: flush our last message (e.g. Reject), then half-close and keep reading
        // until the peer closes too. Closing a socket with unread data makes Windows send a TCP
        // reset, which can discard the Reject before the peer reads it. Force-close after 1 s.
        var sendLoop = _sendLoop;
        _ = Task.Run(async () =>
        {
            await Task.WhenAny(sendLoop, Task.Delay(1000));
            try
            {
                _tcp.Client.Shutdown(SocketShutdown.Send);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }

            await Task.Delay(1000);
            try
            {
                await _cts.CancelAsync();
            }
            catch (ObjectDisposedException) { }
        });

        // Right away, not after the drain: the owner stops sending to it and releases held input.
        Changed?.Invoke(this);
    }

    public void ConfirmPairing()
    {
        bool complete;
        lock (_sync)
        {
            if (_state != PeerState.Pairing || _localConfirmed || IsClosing)
                return;
            _localConfirmed = true;
            complete = _remoteConfirmed;

            // The other computer hasn't confirmed: it waits for this. Queued inside the lock, so it
            // goes out before anything sent on Ready, whichever thread completes the pairing.
            if (!complete)
                Send(new PairConfirmMessage());
        }

        Log.Info($"Pairing with {PeerName} confirmed locally.");
        Changed?.Invoke(this);
        if (complete)
            CompletePairing(sendConfirm: true);
    }

    public void CancelPairing()
    {
        if (_state == PeerState.Pairing)
            Close("Pairing cancelled.", RejectReason.PairingCancelled, fatal: true);
    }

    /// <summary>Queues a message once the connection is Ready. Non-blocking; safe from the hook thread.</summary>
    internal bool TrySend(Message message) =>
        _state == PeerState.Ready && !IsClosing && _outgoing.Writer.TryWrite(message);

    /// <summary>
    /// Queues a clipboard item once the connection is Ready. It goes out in pieces between input
    /// messages; a newer item replaces one still being sent (the receiver drops the unfinished one).
    /// </summary>
    internal bool TrySendClipboard(ClipboardContent content)
    {
        if (_state != PeerState.Ready || IsClosing)
            return false;

        Volatile.Write(ref _clipboardQueued, new OutgoingClipboard(content));
        return _outgoing.Writer.TryWrite(WakeMessage.Instance);
    }

    private void Send(Message message) => _outgoing.Writer.TryWrite(message);

    /// <summary>Wakes the send loop for a queued clipboard item; never written to the wire.</summary>
    private sealed record WakeMessage() : Message(MessageType.Clipboard)
    {
        public static readonly WakeMessage Instance = new();
    }

    private async Task AuthenticateAsync(CancellationToken ct)
    {
        _ssl = new SslStream(_tcp.GetStream(), leaveInnerStreamOpen: false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TlsTimeout);

        try
        {
            if (_isServer)
            {
                await _ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificateContext = _owner.ServerCertificateContext,
                    ClientCertificateRequired = true,
                    RemoteCertificateValidationCallback = CapturePeerCertificate,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                }, timeout.Token);
            }
            else
            {
                var certificate = _owner.Certificate.Certificate;
                await _ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = TlsTargetHost,
                    LocalCertificateSelectionCallback = (_, _, _, _, _) => certificate,
                    RemoteCertificateValidationCallback = CapturePeerCertificate,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                }, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Secure connection timed out.");
        }

        if (PeerFingerprint.Length == 0)
            throw new AuthenticationException("The other computer sent no certificate.");
    }

    /// <summary>
    /// Self-signed certificates never chain to a trusted root, so the TLS layer accepts any
    /// certificate and records its fingerprint. Trust is decided by the pin check in
    /// <see cref="HandshakeAsync"/>; until then only handshake/pairing messages are accepted.
    /// </summary>
    private bool CapturePeerCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null)
            return false;

        PeerFingerprint = CertificateStore.GetFingerprint(certificate);
        return true;
    }

    private async Task HandshakeAsync(CancellationToken ct)
    {
        SetState(PeerState.Handshake);

        var config = _owner.Config;
        var pin = _owner.FindPin(PeerFingerprint);
        var pinned = pin is not null;
        var localRole = _isServer ? DeviceRole.Server : DeviceRole.Client;

        // A followed address (discovery, unauthenticated) must present the paired server's certificate
        // before this computer says anything about itself.
        if (RequiredServer is { } requiredServer && pin?.DeviceId != requiredServer)
        {
            Close($"{RemoteEndPoint} claimed to be the paired server, but its certificate doesn't match.", RejectReason.NotPaired, fatal: true);
            return;
        }

        if (!_isServer)
            Send(new HelloMessage(Protocol.Version, config.DeviceId, localRole, pinned, config.DisplayName));

        var message = await ReadMessageAsync(HelloTimeout, ct);
        if (message is RejectMessage reject)
        {
            HandlePeerReject(reject.Reason);
            return;
        }

        if (message is not HelloMessage hello)
            throw new ProtocolException($"Expected Hello, got {message.Type}.");

        if (hello.Version != Protocol.Version)
        {
            IsVersionMismatch = true;
            Close($"The other computer runs an incompatible version (protocol {hello.Version}, this computer {Protocol.Version}). Update both.",
                RejectReason.Version, fatal: true);
            return;
        }

        if (hello.Role == localRole)
        {
            Close(_isServer
                    ? "A computer set as server tried to connect. Set it to client."
                    : "The other computer is set as a client. Set it to server.",
                RejectReason.Role, fatal: true);
            return;
        }

        PeerDeviceId = hello.DeviceId;
        PeerName = SanitizeName(hello.Name);
        var bothPinned = pinned && hello.PeerPinned;

        // The device ID is only a claim; the pinned certificate is the identity. A paired device
        // must not pose as another one (and take its connection, its layout slot or its input).
        if (bothPinned && pin!.DeviceId != hello.DeviceId)
        {
            Close($"{PeerName} sent a device ID that doesn't match its pairing. Unpair it and pair again.",
                RejectReason.NotPaired, fatal: true);
            return;
        }

        if (RequiredServer is { } required && !(bothPinned && pin!.DeviceId == required))
        {
            Close($"{RemoteEndPoint} claimed to be the paired server, but its certificate doesn't match.", RejectReason.NotPaired, fatal: true);
            return;
        }

        if (_isServer)
        {
            if (!bothPinned && !_owner.IsPairingWindowOpen)
            {
                Close($"Rejected unpaired device {PeerName} (pairing not open).", RejectReason.NotPaired);
                return;
            }

            if (_owner.Admit(this, needsPairing: !bothPinned) is { } refused)
            {
                Close(refused == RejectReason.Disconnected
                        ? $"Rejected {PeerName}: disconnected by the user."
                        : $"Rejected {PeerName}: busy (pairing another computer, or {ConnectionManager.MaxClients} already connected).",
                    refused);
                return;
            }

            Send(new HelloMessage(Protocol.Version, config.DeviceId, localRole, pinned, config.DisplayName));
        }

        Interlocked.Exchange(ref _lastReceivedTicks, Environment.TickCount64);

        if (bothPinned)
            BecomeReady();
        else
            BeginPairing(ct);
    }

    private void BeginPairing(CancellationToken ct)
    {
        PairingCode = Security.PairingCode.Compute(_owner.Certificate.Fingerprint, PeerFingerprint);
        Log.Info($"Pairing with {PeerName} ({RemoteEndPoint}), fingerprint {PeerFingerprint}");
        SetState(PeerState.Pairing);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(PairingTimeout, ct);
                if (_state == PeerState.Pairing)
                    Close("Pairing timed out.", RejectReason.PairingCancelled, fatal: true);
            }
            catch (OperationCanceledException) { }
        }, CancellationToken.None);
    }

    private void OnRemoteConfirmed()
    {
        bool complete;
        lock (_sync)
        {
            _remoteConfirmed = true;
            complete = _localConfirmed; // our PairConfirm was already queued in ConfirmPairing
        }

        if (complete)
            CompletePairing(sendConfirm: false);
    }

    /// <param name="sendConfirm">
    /// This computer confirmed last. The other one becomes Ready as soon as it reads our PairConfirm
    /// and may send ScreenInfo, clipboard or input at once, so pin and become Ready before sending it.
    /// </param>
    private void CompletePairing(bool sendConfirm)
    {
        lock (_sync)
        {
            if (_pairingCompleted || _state != PeerState.Pairing || IsClosing)
                return;
            _pairingCompleted = true;
        }

        _owner.OnPaired(this);
        BecomeReady(sendConfirm ? new PairConfirmMessage() : null);
    }

    /// <param name="first">Sent before anything <see cref="ConnectionManager.OnReady"/> sends.</param>
    private void BecomeReady(Message? first = null)
    {
        WasReady = true;
        Log.Info($"Connected to {PeerName} ({RemoteEndPoint})");
        SetState(PeerState.Ready);
        if (first is not null)
            Send(first);
        _owner.OnReady(this);
    }

    private void HandlePeerReject(RejectReason reason)
    {
        if (reason == RejectReason.Version)
            IsVersionMismatch = true;

        var (text, fatal) = reason switch
        {
            RejectReason.NotPaired => ("Not paired. On the server click \"Pair new device\", then connect again.", true),
            RejectReason.Version => ("The other computer runs an incompatible version. Update both.", true),
            RejectReason.Role => ("Both computers have the same role. Set one as server and one as client.", true),
            RejectReason.PairingCancelled => ("Pairing was cancelled or timed out.", true),
            RejectReason.Busy => ("The server is busy (too many computers, or pairing another one). Retrying…", false),
            RejectReason.Disconnected => ("The server disconnected this computer. It reconnects when the server allows it again.", false),
            _ => ($"Rejected ({reason}).", true),
        };

        Close(text, fatal: fatal);
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        while (true)
        {
            var message = await ReadMessageAsync(ct);
            if (IsClosing)
                continue; // draining until the peer closes; ignore everything

            switch (message)
            {
                case PingMessage ping:
                    Send(new PongMessage(ping.Timestamp));
                    break;

                case PongMessage pong:
                    UpdateLatency(pong.Timestamp);
                    break;

                case PairConfirmMessage when _state == PeerState.Pairing:
                    OnRemoteConfirmed();
                    break;

                case RejectMessage reject:
                    HandlePeerReject(reject.Reason);
                    return;

                case ScreenInfoMessage screens when _isServer && _state == PeerState.Ready:
                    PeerScreens = [.. screens.Monitors];
                    Log.Info($"{PeerName} screens: {string.Join(", ", screens.Monitors)}");
                    _owner.OnScreensReceived(this);
                    Changed?.Invoke(this);
                    break;

                case EnterMessage or LeaveMessage or MouseMoveMessage or MouseButtonMessage or MouseWheelMessage or KeyMessage
                    when !_isServer && _state == PeerState.Ready:
                    _owner.OnInputReceived(message);
                    break;

                case SessionLockMessage when !_isServer && _state == PeerState.Ready:
                    _owner.OnSessionLockReceived();
                    break;

                case ClipboardMessage clipboard when _state == PeerState.Ready:
                    var collecting = _clipboardIn.IsCollecting;
                    if (_clipboardIn.Add(clipboard) is { } content)
                        _owner.OnClipboardReceived(this, content);
                    else if (collecting && !_clipboardIn.IsCollecting && clipboard.Offset != 0)
                        Log.Info($"Dropped an unfinished clipboard transfer from {PeerName} (pieces out of order).");
                    break;

                default:
                    throw new ProtocolException($"Unexpected {message.Type} while {_state}.");
            }
        }
    }

    private async Task SendLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        var pieceFrame = new byte[Protocol.MaxClipboardFrameSize];
        OutgoingClipboard? clipboard = null; // the item being sent, one piece per round
        try
        {
            // Wait only when idle: while a clipboard item is going out, every round sends what's queued, then one piece.
            while (clipboard is not null || await _outgoing.Reader.WaitToReadAsync(ct))
            {
                // Batch everything queued into one TLS write. Mouse positions are absolute, so of
                // consecutive moves only the latest matters; order with other messages is kept.
                var used = 0;
                MouseMoveMessage? pendingMove = null;
                while (used <= buffer.Length - 2 * Protocol.MaxMessageSize && _outgoing.Reader.TryRead(out var message))
                {
                    if (message is WakeMessage)
                        continue;

                    if (message is MouseMoveMessage move)
                    {
                        pendingMove = move;
                        continue;
                    }

                    if (pendingMove is not null)
                    {
                        used += Protocol.Write(pendingMove, buffer.AsSpan(used));
                        pendingMove = null;
                    }

                    used += Protocol.Write(message, buffer.AsSpan(used));
                }

                if (pendingMove is not null)
                    used += Protocol.Write(pendingMove, buffer.AsSpan(used));

                if (used > 0)
                    await _ssl!.WriteAsync(buffer.AsMemory(0, used), ct);

                // A newer copy replaces the item being sent. Closing: only the last messages (e.g. Reject) still go out.
                if (Interlocked.Exchange(ref _clipboardQueued, null) is { } newer)
                    clipboard = newer;
                if (IsClosing)
                    clipboard = null;

                if (clipboard?.Next() is { } piece)
                {
                    var written = Protocol.Write(piece, pieceFrame);
                    await _ssl!.WriteAsync(pieceFrame.AsMemory(0, written), ct);
                    if (clipboard.IsDone)
                        clipboard = null;
                }

                await _ssl!.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            Close("Connection lost.");
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(HeartbeatInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (Environment.TickCount64 - Interlocked.Read(ref _lastReceivedTicks) > HeartbeatTimeoutMs)
                {
                    Close("Connection lost (no response from the other computer).");
                    return;
                }

                Send(new PingMessage(Stopwatch.GetTimestamp()));
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task<Message> ReadMessageAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        try
        {
            return await ReadMessageAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The other computer did not respond.");
        }
    }

    private async Task<Message> ReadMessageAsync(CancellationToken ct)
    {
        // Every frame fits the 64 KB buffer: large clipboard items come in pieces (v4).
        await _ssl!.ReadExactlyAsync(_header.AsMemory(), ct);
        var length = Protocol.ReadLength(_header);
        _readBuffer[0] = _header[Protocol.HeaderSize];
        await _ssl.ReadExactlyAsync(_readBuffer.AsMemory(1, length - 1), ct);

        Interlocked.Exchange(ref _lastReceivedTicks, Environment.TickCount64);
        return Protocol.Read(_readBuffer.AsSpan(0, length));
    }

    private void UpdateLatency(long sentTimestamp)
    {
        // The timestamp is our own, echoed back; ignore nonsense from a misbehaving peer.
        var elapsed = Stopwatch.GetElapsedTime(sentTimestamp);
        if (elapsed < TimeSpan.Zero || elapsed > TimeSpan.FromSeconds(10))
            return;

        Interlocked.Exchange(ref _latencyMicroseconds, (long)(elapsed.TotalMilliseconds * 1000));
        Changed?.Invoke(this);
    }

    private void SetState(PeerState state)
    {
        _state = state;
        Changed?.Invoke(this);
    }

    internal static string SanitizeName(string name)
    {
        var clean = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length > 0 ? clean : "Unknown device";
    }
}
