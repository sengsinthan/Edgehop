using System.Net;
using System.Net.Sockets;
using DeviceShare.Config;
using DeviceShare.Network;
using DeviceShare.Security;

namespace DeviceShare.Tests;

/// <summary>
/// End-to-end over real TCP + TLS on 127.0.0.1: a server and a client, each with its own
/// config/certificate directory. Binds to loopback only, so no firewall prompt.
/// </summary>
public sealed class LoopbackConnectionTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);

    private readonly TempDirectory _serverDir = new();
    private readonly TempDirectory _clientDir = new();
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

    private Node StartNode(TempDirectory dir, DeviceRole role, bool start = false)
    {
        var configuration = new ConfigurationManager(dir.Path);
        configuration.Load();
        configuration.Update(c =>
        {
            c.Role = role;
            c.Port = _port;
            c.DisplayName = role == DeviceRole.Server ? "server" : "client";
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
