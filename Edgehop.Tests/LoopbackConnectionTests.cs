using System.Net;
using System.Net.Sockets;
using Edgehop.Config;
using Edgehop.Network;
using Edgehop.Security;

namespace Edgehop.Tests;

/// <summary>
/// End-to-end over real TCP + TLS on 127.0.0.1: a server and a client, each with its own
/// config/certificate directory. Binds to loopback only, so no firewall prompt.
/// </summary>
public sealed class LoopbackConnectionTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);

    private readonly TempDirectory _serverDir = new();
    private readonly TempDirectory _clientDir = new();
    private readonly TempDirectory _secondClientDir = new();
    private readonly List<Node> _nodes = [];
    private readonly int _port = GetFreePort();

    private string ServerAddress => $"127.0.0.1:{_port}";

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var node in _nodes)
            await node.DisposeAsync();
        _serverDir.Dispose();
        _clientDir.Dispose();
        _secondClientDir.Dispose();
    }

    [Fact]
    public async Task UnpairedClient_IsRejected_AndDoesNotRetry()
    {
        var server = StartNode(_serverDir, DeviceRole.Server);
        await WaitFor(server, s => s.State == ConnectionState.Listening);
        var client = StartNode(_clientDir, DeviceRole.Client);

        await client.Connections.ConnectAsync(ServerAddress);
        var status = await WaitFor(client, s => s is { State: ConnectionState.Disconnected, Message: not null });

        Assert.Contains("Not paired", status.Message);
        Assert.Empty(server.Configuration.Config.PairedDevices);
        Assert.Empty(client.Configuration.Config.PairedDevices);
    }

    [Fact]
    public async Task Pairing_ThenRestart_ReconnectsWithoutPairing()
    {
        var server = StartNode(_serverDir, DeviceRole.Server);
        await WaitFor(server, s => s.State == ConnectionState.Listening);
        server.Connections.OpenPairingWindow();

        var client = StartNode(_clientDir, DeviceRole.Client);
        await client.Connections.ConnectAsync(ServerAddress);

        var serverPairing = await WaitFor(server, s => s.State == ConnectionState.Pairing);
        var clientPairing = await WaitFor(client, s => s.State == ConnectionState.Pairing);
        Assert.Equal(serverPairing.PairingCode, clientPairing.PairingCode);
        Assert.Equal("client", serverPairing.PeerName);
        Assert.Equal("server", clientPairing.PeerName);

        server.Connections.ConfirmPairing();
        client.Connections.ConfirmPairing();

        await WaitFor(server, s => s.State == ConnectionState.Connected);
        await WaitFor(client, s => s is { State: ConnectionState.Connected, LatencyMs: not null });

        Assert.NotNull(server.Configuration.FindPairedDevice(client.Certificate.Fingerprint));
        Assert.NotNull(client.Configuration.FindPairedDevice(server.Certificate.Fingerprint));
        Assert.Equal(ServerAddress, client.Configuration.Config.LastServerAddress);
        Assert.Null(server.Connections.Status.PairingWindowUntilUtc);

        // Restart both: the client reconnects to its last server without pairing.
        await server.DisposeAsync();
        await client.DisposeAsync();

        var server2 = StartNode(_serverDir, DeviceRole.Server);
        await WaitFor(server2, s => s.State == ConnectionState.Listening);
        var client2 = StartNode(_clientDir, DeviceRole.Client, start: true);

        await WaitFor(client2, s => s.State == ConnectionState.Connected);
        await WaitFor(server2, s => s.State == ConnectionState.Connected);
    }

    [Fact]
    public async Task CancelledPairing_DisconnectsClient_AndPairsNothing()
    {
        var server = StartNode(_serverDir, DeviceRole.Server);
        await WaitFor(server, s => s.State == ConnectionState.Listening);
        server.Connections.OpenPairingWindow();

        var client = StartNode(_clientDir, DeviceRole.Client);
        await client.Connections.ConnectAsync(ServerAddress);
        await WaitFor(server, s => s.State == ConnectionState.Pairing);
        await WaitFor(client, s => s.State == ConnectionState.Pairing);

        client.Connections.ConfirmPairing();
        server.Connections.CancelPairing();

        var status = await WaitFor(client, s => s is { State: ConnectionState.Disconnected, Message: not null });
        Assert.Contains("cancelled", status.Message);
        await WaitFor(server, s => s.State == ConnectionState.Listening);
        Assert.Empty(server.Configuration.Config.PairedDevices);
        Assert.Empty(client.Configuration.Config.PairedDevices);
    }

    [Fact]
    public async Task ServerStops_ClientKeepsReconnecting()
    {
        var server = StartNode(_serverDir, DeviceRole.Server);
        await WaitFor(server, s => s.State == ConnectionState.Listening);
        server.Connections.OpenPairingWindow();
        var client = StartNode(_clientDir, DeviceRole.Client);
        await client.Connections.ConnectAsync(ServerAddress);
        await WaitFor(server, s => s.State == ConnectionState.Pairing);
        await WaitFor(client, s => s.State == ConnectionState.Pairing);
        server.Connections.ConfirmPairing();
        client.Connections.ConfirmPairing();
        await WaitFor(client, s => s.State == ConnectionState.Connected);

        await server.Connections.StopAsync();

        var status = await WaitFor(client, s => s.State == ConnectionState.Reconnecting);
        Assert.NotNull(status.RetryAtUtc);

        server.Connections.Start();
        await WaitFor(client, s => s.State == ConnectionState.Connected);
    }

    [Fact]
    public async Task ConnectedClient_ReportsScreens_AndReceivesInputInOrder()
    {
        var (server, client) = await PairAndConnectAsync();

        // The client reports its monitors as soon as it's connected.
        var clientId = client.Configuration.Config.DeviceId;
        await WaitFor(server, _ => server.Connections.GetClientScreens(clientId) is not null);
        Assert.Equal(Screens.ScreenManager.GetMonitors()[0], server.Connections.GetClientScreens(clientId)![0]);

        var received = new List<Message>();
        var gotLeave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Connections.InputReceived += message =>
        {
            lock (received)
                received.Add(message);
            if (message is LeaveMessage)
                gotLeave.TrySetResult();
        };

        Message[] sent =
        [
            new EnterMessage(100, 200),
            new MouseButtonMessage(MouseButton.Left, true),
            new MouseWheelMessage(-120, false),
            new MouseButtonMessage(MouseButton.Left, false),
            new KeyMessage(0xA2, 0x1D, Up: false, Extended: false),
            new KeyMessage(0x43, 0x2E, Up: false, Extended: false),
            new KeyMessage(0x43, 0x2E, Up: true, Extended: false),
            new KeyMessage(0xA2, 0x1D, Up: true, Extended: false),
            new LeaveMessage(),
        ];
        foreach (var message in sent)
            Assert.True(server.Connections.TrySendInput(clientId, message));

        await gotLeave.Task.WaitAsync(WaitTimeout);
        lock (received)
            Assert.Equal(sent, received);
    }

    [Fact]
    public async Task ConsecutiveMouseMoves_AreCoalesced_LatestPositionWins()
    {
        var (server, client) = await PairAndConnectAsync();
        var clientId = client.Configuration.Config.DeviceId;

        var moves = new List<MouseMoveMessage>();
        var gotLeave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Connections.InputReceived += message =>
        {
            if (message is MouseMoveMessage move)
                lock (moves)
                    moves.Add(move);
            else if (message is LeaveMessage)
                gotLeave.TrySetResult();
        };

        for (var i = 1; i <= 2000; i++)
            server.Connections.TrySendInput(clientId, new MouseMoveMessage(i, i));
        server.Connections.TrySendInput(clientId, new LeaveMessage());

        await gotLeave.Task.WaitAsync(WaitTimeout);
        lock (moves)
        {
            Assert.InRange(moves.Count, 1, 2000);
            Assert.Equal(new MouseMoveMessage(2000, 2000), moves[^1]);
            Assert.Equal(moves.OrderBy(m => m.X), moves); // never out of order
        }
    }

    [Fact]
    public async Task ServerStops_ClientRaisesPeerDisconnected()
    {
        var (server, client) = await PairAndConnectAsync();
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Connections.PeerDisconnected += _ => disconnected.TrySetResult();

        await server.Connections.StopAsync();

        await disconnected.Task.WaitAsync(WaitTimeout);
    }

    // ---- Several clients (Phase 5) ----

    [Fact]
    public async Task TwoClients_ConnectAtOnce_EachGetsItsOwnInput_AndIsPlacedInTheLayout()
    {
        var (server, first) = await PairAndConnectAsync();
        var second = await PairAnotherClientAsync(server, _secondClientDir, "second");
        var firstId = first.Configuration.Config.DeviceId;
        var secondId = second.Configuration.Config.DeviceId;

        await WaitFor(server, s => s.ConnectedPeers.Count == 2);
        await WaitFor(server, _ => server.Connections.IsClientReachable(firstId) && server.Connections.IsClientReachable(secondId));

        var firstGot = new TaskCompletionSource<Message>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondGot = new TaskCompletionSource<Message>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Connections.InputReceived += m => firstGot.TrySetResult(m);
        second.Connections.InputReceived += m => secondGot.TrySetResult(m);

        Assert.True(server.Connections.TrySendInput(firstId, new EnterMessage(1, 1)));
        Assert.True(server.Connections.TrySendInput(secondId, new EnterMessage(2, 2)));

        Assert.Equal(new EnterMessage(1, 1), await firstGot.Task.WaitAsync(WaitTimeout));
        Assert.Equal(new EnterMessage(2, 2), await secondGot.Task.WaitAsync(WaitTimeout));

        // Placed on the first free sides of the server: right, then left.
        var layout = server.Configuration.Config.Layout.ToArray();
        var serverId = server.Configuration.Config.DeviceId;
        Assert.Equal(firstId, Screens.ScreenLayout.Neighbor(layout, serverId, Screens.ScreenEdge.Right));
        Assert.Equal(secondId, Screens.ScreenLayout.Neighbor(layout, serverId, Screens.ScreenEdge.Left));
        Assert.Equal([firstId, secondId], server.Connections.GetReachableClients().OrderBy(id => id == firstId ? 0 : 1));
    }

    [Fact]
    public async Task DisconnectedClient_KeepsRetrying_UntilReconnected()
    {
        var (server, client) = await PairAndConnectAsync();
        var clientId = client.Configuration.Config.DeviceId;
        var lost = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Connections.PeerDisconnected += id => lost.TrySetResult(id);

        server.Connections.DisconnectClient(clientId);

        Assert.Equal(clientId, await lost.Task.WaitAsync(WaitTimeout));
        var status = await WaitFor(client, s => s is { State: ConnectionState.Reconnecting, Message: not null } && s.Message.Contains("disconnected"));
        Assert.Contains("server disconnected this computer", status.Message);
        Assert.True(server.Connections.IsBlocked(clientId));

        server.Connections.ReconnectClient(clientId);

        await WaitFor(client, s => s.State == ConnectionState.Connected);
        Assert.False(server.Connections.IsBlocked(clientId));
    }

    [Fact]
    public async Task UnpairedClient_IsDroppedAndRefused()
    {
        var (server, client) = await PairAndConnectAsync();
        var clientId = client.Configuration.Config.DeviceId;

        await server.Connections.UnpairAsync(clientId);

        var status = await WaitFor(client, s => s is { State: ConnectionState.Disconnected, Message: not null });
        Assert.Contains("Not paired", status.Message);
        Assert.Empty(server.Configuration.Config.PairedDevices);
        Assert.Empty(server.Configuration.Config.Layout);
    }

    [Fact]
    public async Task ClientUnpairsServer_StopsConnecting()
    {
        var (server, client) = await PairAndConnectAsync();

        await client.Connections.UnpairAsync(server.Configuration.Config.DeviceId);

        Assert.Equal(ConnectionState.Disconnected, client.Connections.Status.State);
        Assert.Empty(client.Configuration.Config.PairedDevices);
        Assert.Null(client.Configuration.Config.LastServerAddress);
        await WaitFor(server, s => s.ConnectedPeers.Count == 0);
    }

    [Fact]
    public async Task SecondPairing_WhileOneIsInProgress_IsBusy()
    {
        var server = StartNode(_serverDir, DeviceRole.Server);
        await WaitFor(server, s => s.State == ConnectionState.Listening);
        server.Connections.OpenPairingWindow();

        var first = StartNode(_clientDir, DeviceRole.Client);
        await first.Connections.ConnectAsync(ServerAddress);
        await WaitFor(server, s => s.State == ConnectionState.Pairing);

        var second = StartNode(_secondClientDir, DeviceRole.Client, name: "second");
        await second.Connections.ConnectAsync(ServerAddress);

        var status = await WaitFor(second, s => s is { State: ConnectionState.Reconnecting, Message: not null });
        Assert.Contains("busy", status.Message);
        Assert.Equal("client", server.Connections.Status.PeerName); // the first pairing goes on
    }

    // ---- Phase 6: clipboard, reconnect ----

    [Fact]
    public async Task Clipboard_TravelsBothWays_WithTheSendersId()
    {
        var (server, client) = await PairAndConnectAsync();
        var serverId = server.Configuration.Config.DeviceId;
        var clientId = client.Configuration.Config.DeviceId;
        var atClient = new TaskCompletionSource<(Guid, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var atServer = new TaskCompletionSource<(Guid, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Connections.ClipboardReceived += (from, content) => atClient.TrySetResult((from, content.GetText()));
        server.Connections.ClipboardReceived += (from, content) => atServer.TrySetResult((from, content.GetText()));

        server.Connections.SendClipboard("from the server");
        client.Connections.SendClipboard("from the client ✓");

        Assert.Equal((serverId, "from the server"), await atClient.Task.WaitAsync(WaitTimeout));
        Assert.Equal((clientId, "from the client ✓"), await atServer.Task.WaitAsync(WaitTimeout));
    }

    [Fact]
    public async Task Clipboard_1MBText_ArrivesWhole()
    {
        var (server, client) = await PairAndConnectAsync();
        var text = string.Concat(Enumerable.Repeat("é", Protocol.MaxClipboardTextBytes / 2)); // exactly 1 MB of UTF-8
        var gotText = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Connections.ClipboardReceived += (_, content) => gotText.TrySetResult(content.GetText());

        server.Connections.SendClipboard(text);

        Assert.Equal(text, await gotText.Task.WaitAsync(WaitTimeout));
    }

    [Fact]
    public async Task Clipboard_8MBImage_InputQueuedBehindItArrivesFirst()
    {
        var (server, client) = await PairAndConnectAsync();
        var clientId = client.Configuration.Config.DeviceId;
        await WaitFor(server, _ => server.Connections.IsClientReachable(clientId));
        var image = new byte[Protocol.MaxClipboardImageBytes];
        new Random(42).NextBytes(image);

        var order = new List<string>();
        var gotImage = new TaskCompletionSource<ClipboardContent>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Connections.ClipboardReceived += (_, content) =>
        {
            lock (order)
                order.Add("image");
            gotImage.TrySetResult(content);
        };
        client.Connections.InputReceived += m =>
        {
            lock (order)
                order.Add(m.Type.ToString());
        };

        server.Connections.SendClipboard(new ClipboardContent(ClipboardFormat.Png, image));
        Assert.True(server.Connections.TrySendInput(clientId, new MouseMoveMessage(5, 5)));
        Assert.True(server.Connections.TrySendInput(clientId, new LeaveMessage()));

        var received = await gotImage.Task.WaitAsync(WaitTimeout);
        Assert.Equal(ClipboardFormat.Png, received.Format);
        Assert.Equal(image, received.Data);
        lock (order)
            Assert.Equal(["MouseMove", "Leave", "image"], order); // the input went out between the first pieces
        Assert.Equal(ConnectionState.Connected, client.Connections.Status.State);
    }

    [Fact]
    public async Task Clipboard_NewerCopy_ReplacesOneStillBeingSent()
    {
        var (server, client) = await PairAndConnectAsync();
        var received = new List<ClipboardContent>();
        var gotText = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Connections.ClipboardReceived += (_, content) =>
        {
            lock (received)
                received.Add(content);
            if (content.Format == ClipboardFormat.Text)
                gotText.TrySetResult();
        };

        server.Connections.SendClipboard(new ClipboardContent(ClipboardFormat.Png, new byte[Protocol.MaxClipboardImageBytes]));
        server.Connections.SendClipboard("newer");

        await gotText.Task.WaitAsync(WaitTimeout);
        await Task.Delay(300); // nothing more arrives: the image was dropped, not finished later
        lock (received)
            Assert.Equal("newer", Assert.Single(received).GetText());
        Assert.Equal(ConnectionState.Connected, client.Connections.Status.State);
    }

    [Fact]
    public async Task Clipboard_FromTheServer_SkipsTheClientItCameFrom()
    {
        var (server, first) = await PairAndConnectAsync();
        var second = await PairAnotherClientAsync(server, _secondClientDir, "second");
        await WaitFor(server, s => s.ConnectedPeers.Count == 2);
        var firstGot = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondGot = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Connections.ClipboardReceived += (_, content) => firstGot.TrySetResult(content.GetText());
        second.Connections.ClipboardReceived += (_, content) => secondGot.TrySetResult(content.GetText());

        server.Connections.SendClipboard("relayed", except: first.Configuration.Config.DeviceId);
        Assert.Equal("relayed", await secondGot.Task.WaitAsync(WaitTimeout));
        server.Connections.SendClipboard("to all");

        Assert.Equal("to all", await firstGot.Task.WaitAsync(WaitTimeout)); // the first text never reached it
    }

    // ---- Phase 11: protocol v4 ----

    [Fact]
    public async Task SessionLock_ReachesTheClient()
    {
        var (server, client) = await PairAndConnectAsync();
        var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Connections.SessionLockReceived += () => locked.TrySetResult();

        server.Connections.SendSessionLock();

        await locked.Task.WaitAsync(WaitTimeout);
    }

    [Fact]
    public async Task Version3Peer_IsRejectedWithVersion()
    {
        var server = StartNode(_serverDir, DeviceRole.Server);
        await WaitFor(server, s => s.State == ConnectionState.Listening);
        using var certificate = CertificateStore.LoadOrCreate(_clientDir.Path, "old client");

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, _port);
        await using var ssl = new System.Net.Security.SslStream(tcp.GetStream());
        await ssl.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions
        {
            TargetHost = "Edgehop",
            LocalCertificateSelectionCallback = (_, _, _, _, _) => certificate.Certificate,
            RemoteCertificateValidationCallback = (_, _, _, _) => true,
        });

        // A version 3 Hello: version, device ID, role, pinned, name (the same layout v4 uses).
        var frame = new byte[Protocol.MaxMessageSize];
        var written = Protocol.Write(new HelloMessage(3, Guid.NewGuid(), DeviceRole.Client, false, "old"), frame);
        await ssl.WriteAsync(frame.AsMemory(0, written));

        var header = new byte[Protocol.FrameHeaderSize];
        await ssl.ReadExactlyAsync(header).AsTask().WaitAsync(WaitTimeout);
        var body = new byte[Protocol.ReadLength(header)];
        body[0] = header[Protocol.HeaderSize];
        await ssl.ReadExactlyAsync(body.AsMemory(1)).AsTask().WaitAsync(WaitTimeout);

        Assert.Equal(new RejectMessage(RejectReason.Version), Protocol.Read(body));
    }

    [Fact]
    public async Task RetryNow_CutsTheReconnectWaitShort()
    {
        var server = StartNode(_serverDir, DeviceRole.Server);
        await WaitFor(server, s => s.State == ConnectionState.Listening);
        await server.Connections.StopAsync(); // nothing listens: every attempt fails at once

        var client = StartNode(_clientDir, DeviceRole.Client);
        await client.Connections.ConnectAsync(ServerAddress);
        // Two failures in: the next wait is 5 s.
        var waiting = await WaitFor(client, s => s is { State: ConnectionState.Reconnecting, RetryAtUtc: { } at } && at - DateTime.UtcNow > TimeSpan.FromSeconds(3));

        server.Connections.Start();
        await WaitFor(server, s => s.State == ConnectionState.Listening);
        server.Connections.OpenPairingWindow();
        client.Connections.RetryNow();

        // Reaching the server at all proves the retry happened before the 5 s wait was over.
        await WaitFor(client, s => s.State == ConnectionState.Pairing)
            .WaitAsync(waiting.RetryAtUtc!.Value - DateTime.UtcNow - TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Client_FollowsItsServer_ToTheAddressDiscoveryHears()
    {
        var (server, client) = await PairAndConnectAsync();
        var serverId = server.Configuration.Config.DeviceId;
        Assert.Equal(serverId, client.Configuration.Config.LastServerDeviceId);

        // The saved address stops working (the server "moved"): discovery hears it at the right one.
        var stale = $"127.0.0.1:{GetFreePort()}";
        client.Configuration.Update(c => c.LastServerAddress = stale);
        client.Connections.DiscoveredServers = () => [new DiscoveredServer(serverId, "server", "127.0.0.1", _port, DateTime.UtcNow)];
        await client.Connections.ConnectAsync(stale);
        await WaitFor(client, s => s.State == ConnectionState.Reconnecting);

        client.Connections.OnServersHeard();

        await WaitFor(client, s => s.State == ConnectionState.Connected);
        Assert.Equal(ServerAddress, client.Configuration.Config.LastServerAddress);
    }

    [Fact]
    public async Task FollowedAddress_ThatIsNotThePairedServer_NeverPairs_AndIsIgnored()
    {
        var (server, client) = await PairAndConnectAsync();
        var serverId = server.Configuration.Config.DeviceId;
        await server.DisposeAsync();
        await WaitFor(client, s => s.State == ConnectionState.Reconnecting);

        // Someone else announces the paired server's ID, with pairing open.
        var impostorPort = GetFreePort();
        var impostor = StartNode(_secondClientDir, DeviceRole.Server, name: "impostor", port: impostorPort);
        await WaitFor(impostor, s => s.State == ConnectionState.Listening);
        impostor.Connections.OpenPairingWindow();
        var sawPairing = false;
        client.Connections.StatusChanged += s => sawPairing |= s.State == ConnectionState.Pairing;
        client.Connections.DiscoveredServers = () => [new DiscoveredServer(serverId, "server", "127.0.0.1", impostorPort, DateTime.UtcNow)];

        client.Connections.OnServersHeard();

        var status = await WaitFor(client, s => s is { State: ConnectionState.Reconnecting, Message: not null } && s.Message.Contains("certificate", StringComparison.Ordinal));
        Assert.Contains("paired server", status.Message);
        Assert.False(sawPairing);
        Assert.Equal(ServerAddress, client.Configuration.Config.LastServerAddress);

        // The real server comes back at the saved address: the client returns to it, never to the impostor.
        var back = StartNode(_serverDir, DeviceRole.Server);
        await WaitFor(back, s => s.State == ConnectionState.Listening);
        client.Connections.RetryNow();
        await WaitFor(client, s => s.State == ConnectionState.Connected);
        Assert.Equal("server", client.Connections.Status.PeerName);
        Assert.False(sawPairing);
        Assert.Equal(ServerAddress, client.Configuration.Config.LastServerAddress);
    }

    private async Task<Node> PairAnotherClientAsync(Node server, TempDirectory dir, string name)
    {
        server.Connections.OpenPairingWindow();
        var client = StartNode(dir, DeviceRole.Client, name: name);
        await client.Connections.ConnectAsync(ServerAddress);
        await WaitFor(server, s => s.State == ConnectionState.Pairing && s.PeerName == name);
        await WaitFor(client, s => s.State == ConnectionState.Pairing);
        server.Connections.ConfirmPairing();
        client.Connections.ConfirmPairing();
        await WaitFor(client, s => s.State == ConnectionState.Connected);
        return client;
    }

    private async Task<(Node Server, Node Client)> PairAndConnectAsync()
    {
        var server = StartNode(_serverDir, DeviceRole.Server);
        await WaitFor(server, s => s.State == ConnectionState.Listening);
        server.Connections.OpenPairingWindow();

        var client = StartNode(_clientDir, DeviceRole.Client);
        await client.Connections.ConnectAsync(ServerAddress);
        await WaitFor(server, s => s.State == ConnectionState.Pairing);
        await WaitFor(client, s => s.State == ConnectionState.Pairing);
        server.Connections.ConfirmPairing();
        client.Connections.ConfirmPairing();

        await WaitFor(server, s => s.State == ConnectionState.Connected);
        await WaitFor(client, s => s.State == ConnectionState.Connected);
        return (server, client);
    }

    private Node StartNode(TempDirectory dir, DeviceRole role, bool start = false, string? name = null, int? port = null)
    {
        var configuration = new ConfigurationManager(dir.Path);
        configuration.Load();
        configuration.Update(c =>
        {
            c.Role = role;
            c.Port = port ?? _port;
            c.DisplayName = name ?? (role == DeviceRole.Server ? "server" : "client");
        });

        var certificate = CertificateStore.LoadOrCreate(dir.Path, configuration.Config.DisplayName);
        var node = new Node(configuration, certificate, new ConnectionManager(configuration, certificate, IPAddress.Loopback));
        _nodes.Add(node);

        if (role == DeviceRole.Server || start)
            node.Connections.Start();
        return node;
    }

    private static async Task<ConnectionStatus> WaitFor(Node node, Func<ConnectionStatus, bool> predicate)
    {
        var tcs = new TaskCompletionSource<ConnectionStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(ConnectionStatus status)
        {
            if (predicate(status))
                tcs.TrySetResult(status);
        }

        node.Connections.StatusChanged += OnChanged;
        try
        {
            var current = node.Connections.Status;
            if (predicate(current))
                return current;
            return await tcs.Task.WaitAsync(WaitTimeout);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"Timed out; last status: {node.Connections.Status}");
        }
        finally
        {
            node.Connections.StatusChanged -= OnChanged;
        }
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed record Node(ConfigurationManager Configuration, CertificateStore Certificate, ConnectionManager Connections)
        : IAsyncDisposable
    {
        private bool _disposed;

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;
            _disposed = true;
            await Connections.DisposeAsync();
            Certificate.Dispose();
        }
    }
}
