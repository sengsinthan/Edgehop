using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Edgehop.Logging;

namespace Edgehop.Network;

/// <summary>
/// Wake-on-LAN (dev-plan.md, Phase 10). While a peer is connected, its network card address is read from this
/// computer's ARP cache (it's on the same network, so it's there) together with the broadcast address of the
/// network it was reached on; both are saved with the paired device. Waking sends the standard magic packet
/// there by UDP. No wire change: the peer never has to say anything.
/// </summary>
public static partial class WakeOnLan
{
    public const int Port = 9; // "discard": the usual Wake-on-LAN port; the network card doesn't care

    // ---- Pure logic (unit tested) ----

    /// <summary>6 × 0xFF, then the address 16 times: 102 bytes.</summary>
    public static byte[] MagicPacket(ReadOnlySpan<byte> mac)
    {
        if (mac.Length != 6)
            throw new ArgumentException("A MAC address has 6 bytes.", nameof(mac));

        var packet = new byte[6 + 16 * 6];
        packet.AsSpan(0, 6).Fill(0xFF);
        for (var i = 0; i < 16; i++)
            mac.CopyTo(packet.AsSpan(6 + i * 6));
        return packet;
    }

    /// <summary>"AA-BB-CC-DD-EE-FF" (or with colons, any case). False for anything else, and for all zeros or all FF.</summary>
    public static bool TryParseMac(string? text, out byte[] mac)
    {
        mac = [];
        var parts = text?.Trim().Split(text.Contains(':') ? ':' : '-');
        if (parts is not { Length: 6 })
            return false;

        var bytes = new byte[6];
        for (var i = 0; i < 6; i++)
        {
            if (parts[i].Length != 2 || !byte.TryParse(parts[i], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out bytes[i]))
                return false;
        }

        if (bytes.All(b => b == 0) || bytes.All(b => b == 0xFF))
            return false;

        mac = bytes;
        return true;
    }

    public static string FormatMac(ReadOnlySpan<byte> mac) => Convert.ToHexString(mac) switch
    {
        { Length: 12 } hex => string.Join('-', Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2))),
        _ => throw new ArgumentException("A MAC address has 6 bytes.", nameof(mac)),
    };

    /// <summary>
    /// The broadcast address of the local network that contains <paramref name="peer"/>, from this computer's
    /// IPv4 addresses and masks; null if the peer isn't on any of them (Wake-on-LAN doesn't cross routers).
    /// </summary>
    public static IPAddress? BroadcastFor(IPAddress peer, IEnumerable<(IPAddress Address, IPAddress Mask)> locals)
    {
        if (peer.AddressFamily != AddressFamily.InterNetwork)
            return null;

        var target = BinaryPrimitives.ReadUInt32BigEndian(peer.GetAddressBytes());
        foreach (var (address, mask) in locals)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork || mask.AddressFamily != AddressFamily.InterNetwork)
                continue;

            var local = BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
            var bits = BinaryPrimitives.ReadUInt32BigEndian(mask.GetAddressBytes());
            if (bits == 0 || (local & bits) != (target & bits))
                continue;

            var broadcast = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(broadcast, local | ~bits);
            return new IPAddress(broadcast);
        }

        return null;
    }

    // ---- Network ----

    /// <summary>
    /// The peer's MAC address and its network's broadcast address, or null if it isn't on a directly attached
    /// network or its address isn't known. Blocks briefly (an ARP request if it isn't cached): call off the UI thread.
    /// </summary>
    public static (string Mac, string Broadcast)? Learn(IPAddress peer)
    {
        if (peer.IsIPv4MappedToIPv6)
            peer = peer.MapToIPv4();
        if (IPAddress.IsLoopback(peer) || BroadcastFor(peer, LocalAddresses()) is not { } broadcast)
            return null;

        Span<byte> mac = stackalloc byte[8];
        var length = (uint)mac.Length;
        var destination = BitConverter.ToUInt32(peer.GetAddressBytes()); // in_addr: network byte order as stored
        int error;
        unsafe
        {
            fixed (byte* buffer = mac)
                error = SendARP(destination, 0, buffer, ref length);
        }

        if (error != 0 || length != 6)
        {
            Log.Info($"No MAC address for {peer} (error {error}); Wake-on-LAN won't be offered for it.");
            return null;
        }

        return (FormatMac(mac[..6]), broadcast.ToString());
    }

    /// <summary>Sends the magic packet to the saved broadcast address and to 255.255.255.255. Returns an error message, or null.</summary>
    public static async Task<string?> SendAsync(string? mac, string? broadcast)
    {
        if (!TryParseMac(mac, out var bytes))
            return "This computer's network address isn't known yet. Connect it once while it's on.";

        var packet = MagicPacket(bytes);
        var targets = new List<IPAddress> { IPAddress.Broadcast };
        if (IPAddress.TryParse(broadcast, out var directed) && !directed.Equals(IPAddress.Broadcast))
            targets.Insert(0, directed);

        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
            foreach (var target in targets)
                await udp.SendAsync(packet, new IPEndPoint(target, Port));
            Log.Info($"Wake-on-LAN packet sent to {mac} via {string.Join(", ", targets)}.");
            return null;
        }
        catch (SocketException ex)
        {
            Log.Warn($"Couldn't send the Wake-on-LAN packet to {mac}.", ex);
            return "Couldn't send the wake-up signal. Check the network connection.";
        }
    }

    private static IEnumerable<(IPAddress, IPAddress)> LocalAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(u => (u.Address, u.IPv4Mask));

    [LibraryImport("iphlpapi.dll")]
    private static unsafe partial int SendARP(uint destIp, uint srcIp, byte* macAddress, ref uint physicalAddressLength);
}
