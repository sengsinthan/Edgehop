using System.Net;
using System.Net.Sockets;
using DeviceShare.Config;
using DeviceShare.Network;

namespace DeviceShare.Tests;

public sealed class DeviceDiscoveryTests : IDisposable
{
    private readonly TempDirectory _serverDir = new();
    private readonly TempDirectory _clientDir = new();

    public void Dispose()
    {
        _serverDir.Dispose();
        _clientDir.Dispose();
    }

    // ---- Announcement format ----

    [Theory]
    [InlineData("DESK-PC", 24850)]
    [InlineData("", 1)]
    [InlineData("Büro-Rechner 日本", 65535)]
    public void Encode_ThenDecode_RoundTrips(string name, int port)
    {
        var id = Guid.NewGuid();
        var buffer = new byte[DeviceDiscovery.MaxAnnouncementSize];

        var length = DeviceDiscovery.Encode(id, name, port, buffer);

        Assert.True(DeviceDiscovery.TryDecode(buffer.AsSpan(0, length), out var decodedId, out var decodedName, out var decodedPort));
        Assert.Equal(id, decodedId);
        Assert.Equal(name.Length == 0 ? "Unknown device" : name, decodedName);
        Assert.Equal(port, decodedPort);
    }

    [Fact]
    public void Encode_LongName_IsTruncatedToFit()
    {
        var buffer = new byte[DeviceDiscovery.MaxAnnouncementSize];

        var length = DeviceDiscovery.Encode(Guid.NewGuid(), new string('x', 200), 24850, buffer);

        Assert.Equal(DeviceDiscovery.MaxAnnouncementSize, length);
        Assert.True(DeviceDiscovery.TryDecode(buffer.AsSpan(0, length), out _, out var name, out _));
        Assert.Equal(Protocol.MaxNameBytes, name.Length);
    }

    public static TheoryData<string, byte[]> MalformedAnnouncements()
    {
        var good = Valid();
        return new TheoryData<string, byte[]>
        {
            { "empty", [] },
            { "too short", good[..20] },
            { "bad magic", With(good, 0, (byte)'X') },
            { "other format version", With(good, 4, 2) },
            { "empty device id", WithRange(good, 5, new byte[16]) },
            { "port 0", WithRange(good, 21, [0, 0]) },
            { "name length too big", With(good, 23, 65) },
            { "name length mismatch", With(good, 23, 3) },
            { "trailing byte", [.. good, 0] },
            { "invalid UTF-8", With(good, good.Length - 1, 0xFF) },
        };
    }

    [Theory]
    [MemberData(nameof(MalformedAnnouncements))]
    public void TryDecode_RejectsMalformedAnnouncements(string why, byte[] data)
    {
        Assert.False(DeviceDiscovery.TryDecode(data, out _, out _, out _), why);
    }

    // ---- List of servers heard ----

    [Fact]
    public void ServerList_ReportsChanges_AndExpiresSilentServers()
    {
        var list = new DiscoveredServerList();
        var id = Guid.NewGuid();
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        Assert.True(list.Update(new DiscoveredServer(id, "A", "10.0.0.5", 24850, t0)));               // new
        Assert.False(list.Update(new DiscoveredServer(id, "A", "10.0.0.5", 24850, t0.AddSeconds(2)))); // just heard again
        Assert.True(list.Update(new DiscoveredServer(id, "A", "10.0.0.9", 24850, t0.AddSeconds(4))));  // moved

        Assert.False(list.Prune(t0.AddSeconds(3)));  // heard at t0+4
        Assert.True(list.Prune(t0.AddSeconds(5)));
        Assert.Empty(list.Snapshot());
    }

    [Fact]
    public void ServerList_SnapshotIsSortedByName()
    {
        var list = new DiscoveredServerList();
        var now = DateTime.UtcNow;
        list.Update(new DiscoveredServer(Guid.NewGuid(), "zeta", "10.0.0.1", 1, now));
        list.Update(new DiscoveredServer(Guid.NewGuid(), "Alpha", "10.0.0.2", 1, now));

        Assert.Equal(["Alpha", "zeta"], list.Snapshot().Select(s => s.Name));
    }

    // ---- Over UDP on loopback ----

    [Fact]
    public async Task Client_HearsTheServer_AndForgetsItWhenStopped()
    {
        var port = GetFreeUdpPort();
        var serverConfig = Config(_serverDir, DeviceRole.Server, "server-pc");
        var clientConfig = Config(_clientDir, DeviceRole.Client, "client-pc");

        await using var client = new DeviceDiscovery(clientConfig, port, listenAddress: IPAddress.Loopback);
        await using var server = new DeviceDiscovery(serverConfig, port, announceTargets: [IPAddress.Loopback]);
        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ServersChanged += () =>
        {
            if (client.Servers.Count > 0)
                heard.TrySetResult();
        };

        client.Start();
        server.Start();
        await heard.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var found = Assert.Single(client.Servers);
        Assert.Equal(serverConfig.Config.DeviceId, found.DeviceId);
        Assert.Equal("server-pc", found.Name);
        Assert.Equal("127.0.0.1", found.Address);
        Assert.Equal(serverConfig.Config.Port, found.Port);

        await client.StopAsync();
        Assert.Empty(client.Servers);
    }

    private static ConfigurationManager Config(TempDirectory dir, DeviceRole role, string name)
    {
        var configuration = new ConfigurationManager(dir.Path);
        configuration.Load();
        configuration.Update(c =>
        {
            c.Role = role;
            c.DisplayName = name;
        });
        return configuration;
    }

    private static int GetFreeUdpPort()
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
    }

    private static byte[] Valid()
    {
        var buffer = new byte[DeviceDiscovery.MaxAnnouncementSize];
        var length = DeviceDiscovery.Encode(Guid.NewGuid(), "PC", 24850, buffer);
        return buffer[..length];
    }

    private static byte[] With(byte[] data, int index, byte value)
    {
        var copy = (byte[])data.Clone();
        copy[index] = value;
        return copy;
    }

    private static byte[] WithRange(byte[] data, int index, byte[] values)
    {
        var copy = (byte[])data.Clone();
        values.CopyTo(copy, index);
        return copy;
    }
}
