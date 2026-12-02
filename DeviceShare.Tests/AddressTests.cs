using System.Net;
using DeviceShare.Network;

namespace DeviceShare.Tests;

public sealed class AddressTests
{
    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("10.255.255.255")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.254")]
    [InlineData("192.168.1.20")]
    [InlineData("169.254.10.10")]
    [InlineData("127.0.0.1")]
    [InlineData("::ffff:192.168.1.20")]
    public void IsLanAddress_AcceptsPrivateRanges(string address)
    {
        Assert.True(ConnectionManager.IsLanAddress(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("172.15.0.1")]
    [InlineData("172.32.0.1")]
    [InlineData("192.169.0.1")]
    [InlineData("100.64.0.1")]
    [InlineData("fe80::1")]
    [InlineData("::1")]
    public void IsLanAddress_RejectsEverythingElse(string address)
    {
        Assert.False(ConnectionManager.IsLanAddress(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("192.168.1.20", "192.168.1.20", 24850)]
    [InlineData(" 192.168.1.20:30000 ", "192.168.1.20", 30000)]
    [InlineData("desk-pc", "desk-pc", 24850)]
    [InlineData("desk-pc.local:1", "desk-pc.local", 1)]
    public void TryParseEndpoint_AcceptsHostAndOptionalPort(string text, string host, int port)
    {
        Assert.True(ConnectionManager.TryParseEndpoint(text, 24850, out var parsedHost, out var parsedPort));
        Assert.Equal(host, parsedHost);
        Assert.Equal(port, parsedPort);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("192.168.1.20:")]
    [InlineData("192.168.1.20:0")]
    [InlineData("192.168.1.20:65536")]
    [InlineData("192.168.1.20:abc")]
    [InlineData("fe80::1")]
    [InlineData("desk pc")]
    [InlineData(":24850")]
    public void TryParseEndpoint_RejectsInvalidInput(string text)
    {
        Assert.False(ConnectionManager.TryParseEndpoint(text, 24850, out _, out _));
    }
}
