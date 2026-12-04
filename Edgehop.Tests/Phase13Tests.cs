using Edgehop.Config;
using Edgehop.Network;
using Edgehop.Screens;
using Edgehop.UI;

namespace Edgehop.Tests;

public sealed class TraySwitchMenuTests
{
    private static readonly Guid Alpha = Guid.NewGuid();
    private static readonly Guid Bravo = Guid.NewGuid();
    private static readonly Guid Charlie = Guid.NewGuid();

    private static AppConfig Server(params (Guid Id, string Name)[] devices) => new()
    {
        Role = DeviceRole.Server,
        PairedDevices = [.. devices.Select(d => new PairedDevice { DeviceId = d.Id, Name = d.Name, CertSha256 = new string('A', 64) })],
    };

    [Fact]
    public void Server_ListsPairedComputers_NumberedByName()
    {
        var config = Server((Charlie, "charlie"), (Alpha, "Alpha"), (Bravo, "bravo"));

        var items = TrayIcon.BuildSwitchItems(config, [Alpha, Bravo, Charlie]);

        Assert.Equal(["1  Alpha", "2  bravo", "3  charlie"], items.Select(i => i.Text));
        Assert.Equal([1, 2, 3], items.Select(i => i.Number));
        Assert.Equal(["Ctrl+Alt+Shift+1", "Ctrl+Alt+Shift+2", "Ctrl+Alt+Shift+3"], items.Select(i => i.Shortcut));
        Assert.All(items, i => Assert.True(i.Enabled));
    }

    [Fact]
    public void Offline_IsGreyedOut_AndKeepsItsNumber()
    {
        var config = Server((Alpha, "Alpha"), (Bravo, "Bravo"));

        var items = TrayIcon.BuildSwitchItems(config, [Bravo]);

        Assert.Equal(new TraySwitchItem(1, "1  Alpha (offline)", "Ctrl+Alt+Shift+1", false), items[0]);
        Assert.Equal(new TraySwitchItem(2, "2  Bravo", "Ctrl+Alt+Shift+2", true), items[1]);
    }

    [Fact]
    public void NumbersAbove8_HaveNoShortcut()
    {
        var config = Server([.. Enumerable.Range(1, 9).Select(i => (Guid.NewGuid(), $"PC{i}"))]);

        var items = TrayIcon.BuildSwitchItems(config, []);

        Assert.Equal("Ctrl+Alt+Shift+8", items[7].Shortcut);
        Assert.Null(items[8].Shortcut);
        Assert.Equal(9, items[8].Number);
    }

    [Fact]
    public void Ampersand_IsShownNotUsedAsAShortcutLetter()
    {
        var items = TrayIcon.BuildSwitchItems(Server((Alpha, "R&D")), [Alpha]);

        Assert.Equal("1  R&&D", items[0].Text);
    }

    [Fact]
    public void Client_OrNothingPaired_HasNoMenu()
    {
        var client = Server((Alpha, "Server"));
        client.Role = DeviceRole.Client;

        Assert.Empty(TrayIcon.BuildSwitchItems(client, [Alpha]));
        Assert.Empty(TrayIcon.BuildSwitchItems(Server(), []));
    }
}

public sealed class DiagnosticsTests
{
    private const string Fingerprint = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";

    private static readonly Guid ServerId = Guid.NewGuid();
    private static readonly Guid LaptopId = Guid.NewGuid();
    private static readonly Guid DeskId = Guid.NewGuid();

    private static AppConfig ServerConfig() => new()
    {
        DeviceId = ServerId,
        DisplayName = "SERVER",
        Role = DeviceRole.Server,
        PairedDevices =
        [
            new PairedDevice { DeviceId = LaptopId, Name = "Laptop", CertSha256 = Fingerprint, LastAddress = "192.168.1.20", PointerSpeed = 1.5, MacAddress = "00-11-22-33-44-55" },
            new PairedDevice { DeviceId = DeskId, Name = "Desk", CertSha256 = Fingerprint, ScreenWidth = 1920, ScreenHeight = 1080 },
        ],
        Layout = [new LayoutLink(ServerId, ScreenEdge.Right, LaptopId, 120), new LayoutLink(LaptopId, ScreenEdge.Left, ServerId, -120)],
    };

    private static DiagnosticsPeers Peers(bool laptopOnline = true) => new(
        new ConnectionStatus(DeviceRole.Server, laptopOnline ? ConnectionState.Connected : ConnectionState.Listening,
            Peers: laptopOnline ? [new PeerStatus(LaptopId, "Laptop", "192.168.1.20", 1.2)] : []),
        laptopOnline ? [LaptopId] : [],
        [DeskId],
        laptopOnline ? new Dictionary<Guid, ScreenRect[]> { [LaptopId] = [new ScreenRect(0, 0, 2560, 1600)] } : new Dictionary<Guid, ScreenRect[]>());

    [Fact]
    public void Format_HasEverySection_InOrder()
    {
        var text = Diagnostics.Format(new DateTime(2026, 12, 4, 10, 0, 0),
        [
            new DiagnosticsSection("Edgehop", ["Version: 1.6.0"]),
            new DiagnosticsSection("Log (end of today's)", ["a", "b"]),
        ]);

        Assert.StartsWith("Edgehop diagnostics, 2026-12-04 10:00:00", text);
        Assert.Contains("\n== Edgehop ==\nVersion: 1.6.0\n", text);
        Assert.Contains("\n== Log (end of today's) ==\na\nb\n", text);
        Assert.True(text.IndexOf("== Edgehop ==", StringComparison.Ordinal) < text.IndexOf("== Log", StringComparison.Ordinal));
    }

    [Fact]
    public void FailedSection_ReportsItsErrorOnOneLine_AndTheRestStillGoesOut()
    {
        var failed = Diagnostics.Section("Screens", () => throw new InvalidOperationException("no monitors"));
        var fine = Diagnostics.Section("Settings", () => ["ok"]);

        var text = Diagnostics.Format(DateTime.Now, [failed, fine]);

        Assert.Equal("InvalidOperationException: no monitors", failed.Error);
        Assert.Contains("== Screens ==\n(couldn't collect: InvalidOperationException: no monitors)\n", text);
        Assert.Contains("== Settings ==\nok\n", text);
    }

    [Fact]
    public void Section_CatchesErrorsWhileEnumerating()
    {
        static IEnumerable<string> Lines()
        {
            yield return "first";
            throw new IOException("disk gone");
        }

        Assert.Equal("IOException: disk gone", Diagnostics.Section("Log", Lines).Error);
    }

    [Theory]
    [InlineData("fingerprint " + Fingerprint, "fingerprint 01234567…")]
    [InlineData("Paired with X, fingerprint " + Fingerprint + ".", "Paired with X, fingerprint 01234567….")]
    [InlineData("guid 6f9619ff-8b86-d011-b42d-00c04fc964ff stays", "guid 6f9619ff-8b86-d011-b42d-00c04fc964ff stays")]
    [InlineData("63 hex 0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDE stays", "63 hex 0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDE stays")]
    public void Shorten_CutsFingerprintsOnly(string line, string expected)
    {
        Assert.Equal(expected, Diagnostics.Shorten(line));
    }

    [Fact]
    public void Format_ShortensFingerprintsInEveryLine()
    {
        var text = Diagnostics.Format(DateTime.Now, [new DiagnosticsSection("Log", [$"Loaded device certificate {Fingerprint}"])]);

        Assert.DoesNotContain(Fingerprint, text);
        Assert.Contains("Loaded device certificate 01234567…", text);
    }

    [Fact]
    public void Computers_Server_NumberedWithStateSpeedAndShortFingerprint()
    {
        var lines = Diagnostics.ComputerLines(ServerConfig(), Peers()).ToList();
        var text = string.Join("\n", lines);

        Assert.Equal("1. Desk: offline (last address unknown), disconnected by the user", lines[0]);
        Assert.Equal("2. Laptop: online at 192.168.1.20, 1.2 ms, good", lines[2]);
        Assert.Contains("pointer speed 1.5, scroll speed 1.0, wake address known", lines[3]);
        Assert.Contains("fingerprint 01234567…", lines[3]);
        Assert.DoesNotContain(Fingerprint, text);
    }

    [Fact]
    public void Computers_ConnectedWithoutScreens_SaysSo()
    {
        var peers = Peers() with { Reachable = [] };

        Assert.Contains(Diagnostics.ComputerLines(ServerConfig(), peers), l => l.EndsWith("no screens reported yet", StringComparison.Ordinal));
    }

    [Fact]
    public void Computers_NonePaired()
    {
        Assert.Equal(["None paired."], Diagnostics.ComputerLines(new AppConfig { Role = DeviceRole.Client }, Peers(false)));
    }

    [Fact]
    public void Screens_ListClientsAndTheLayoutByName()
    {
        var lines = Diagnostics.ScreenLines(ServerConfig(), [new ScreenRect(0, 0, 1920, 1080)], Peers()).ToList();

        Assert.StartsWith("This computer: ", lines[0]);
        Assert.Equal("Desk: not connected (last seen 1920×1080)", lines[1]);
        Assert.StartsWith("Laptop: ", lines[2]);
        Assert.Contains("Layout: Laptop is right of this computer, offset 120", lines);
        Assert.Contains("Layout: this computer is left of Laptop, offset -120", lines);
    }

    [Fact]
    public void Network_ReportsTheFirewallProblem()
    {
        var firewall = new FirewallResult(FirewallVerdict.Blocked, FirewallProfiles.Domain, FirewallProtocol.Tcp, 24850);
        var status = new ConnectionStatus(DeviceRole.Server, ConnectionState.Listening);

        var lines = Diagnostics.NetworkLines(ServerConfig(), status, firewall, FirewallProfiles.Domain | FirewallProfiles.Public,
            [new LocalAddress("192.168.1.10", "Ethernet", true)]).ToList();

        Assert.Contains("Firewall: Blocked on domain networks (TCP 24850)", lines);
        Assert.Contains("Active network types: Domain, Public", lines);
        Assert.Contains("Address: 192.168.1.10 on Ethernet", lines);
    }

    [Fact]
    public void Settings_DifferByRole()
    {
        var server = Diagnostics.SettingsLines(ServerConfig(), remote: false, paused: false, guardReason: "game.exe confines the cursor").ToList();
        var client = Diagnostics.SettingsLines(new AppConfig { Role = DeviceRole.Client, LockWithServer = true }, false, false, null).ToList();

        Assert.Contains(server, l => l.Contains("edges paused: game.exe confines the cursor", StringComparison.Ordinal));
        Assert.Contains("Caps Lock follows: yes, Num Lock follows: yes", server);
        Assert.Contains("Lock with the server: yes", client);
        Assert.DoesNotContain(client, l => l.StartsWith("Caps Lock", StringComparison.Ordinal));
    }

    [Fact]
    public void Log_LastLinesOnly()
    {
        using var dir = new TempDirectory();
        var path = dir.File("today.log");
        File.WriteAllLines(path, Enumerable.Range(1, 250).Select(i => $"line {i}"));

        var lines = Diagnostics.LogLinesOf(path).ToList();

        Assert.Equal(Diagnostics.LogLines, lines.Count);
        Assert.Equal("line 51", lines[0]);
        Assert.Equal("line 250", lines[^1]);
    }

    [Fact]
    public void Log_ReadWhileTheLoggerHasItOpen()
    {
        using var dir = new TempDirectory();
        var path = dir.File("today.log");
        using var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        writer.Write("still writing\n"u8);
        writer.Flush();

        Assert.Equal(["still writing"], Diagnostics.LogLinesOf(path));
    }

    [Fact]
    public void Log_MissingOrEmpty()
    {
        using var dir = new TempDirectory();
        File.WriteAllText(dir.File("empty.log"), "");

        Assert.Equal(["(no log today)"], Diagnostics.LogLinesOf(dir.File("none.log")));
        Assert.Equal(["(no log today)"], Diagnostics.LogLinesOf(null));
        Assert.Equal(["(the log is empty)"], Diagnostics.LogLinesOf(dir.File("empty.log")));
    }
}
