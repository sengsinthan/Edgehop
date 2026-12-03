using Edgehop.Config;
using Edgehop.Input;
using Edgehop.Network;
using Edgehop.Screens;
using Edgehop.UI;

namespace Edgehop.Tests;

public sealed class FirewallCheckTests
{
    private const string Exe = @"C:\Users\me\AppData\Local\Programs\Edgehop\Edgehop.exe";
    private const int Port = 24850;
    private const FirewallProfiles Domain = FirewallProfiles.Domain;
    private const FirewallProfiles Private = FirewallProfiles.Private;
    private const FirewallProfiles Public = FirewallProfiles.Public;

    // What the Windows prompt creates when only "Private networks" is ticked: allow there, block elsewhere.
    private static FirewallRule PromptAllow(FirewallProfiles profiles) =>
        new("edgehop.exe", Exe.ToLowerInvariant(), Inbound: true, Allow: true, Enabled: true, profiles, Protocol: 6, LocalPorts: "*", Service: null);

    private static FirewallRule PromptBlock(FirewallProfiles profiles) => PromptAllow(profiles) with { Allow = false };

    private static FirewallSnapshot Snapshot(FirewallProfiles active, params FirewallRule[] rules) =>
        new(active, Enabled: FirewallProfiles.All, BlockAllInbound: 0, DefaultAllowInbound: 0, ManagedByPolicy: false, rules);

    private static FirewallResult Evaluate(FirewallSnapshot snapshot, FirewallProtocol protocol = FirewallProtocol.Tcp) =>
        FirewallCheck.Evaluate(snapshot, Exe, protocol, Port);

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("*", true)]
    [InlineData("24850", true)]
    [InlineData("80, 24850", true)]
    [InlineData("24000-25000", true)]
    [InlineData("24850-24850", true)]
    [InlineData("24851", false)]
    [InlineData("1-24849,24851-65535", false)]
    [InlineData("RPC", false)]
    [InlineData("RPC-EPMap,Teredo", false)]
    [InlineData("abc-def", false)]
    public void PortMatches_ListsRangesAndAny(string? localPorts, bool expected)
    {
        Assert.Equal(expected, FirewallCheck.PortMatches(localPorts, Port));
    }

    [Fact]
    public void ProgramMatches_IgnoresCase_AndExpandsEnvironmentVariables()
    {
        Assert.True(FirewallCheck.ProgramMatches(Exe.ToLowerInvariant(), Exe));
        Assert.False(FirewallCheck.ProgramMatches(@"C:\Other\Edgehop.exe", Exe));

        var systemRoot = Environment.GetEnvironmentVariable("SystemRoot")!;
        Assert.True(FirewallCheck.ProgramMatches(@"%SystemRoot%\notepad.exe", Path.Combine(systemRoot, "notepad.exe")));
    }

    [Fact]
    public void Applies_NeedsAnEnabledInboundRule_ForThisProfileProtocolAndPort()
    {
        var rule = PromptAllow(Private);
        Assert.True(FirewallCheck.Applies(rule, Private, Exe, FirewallProtocol.Tcp, Port));

        Assert.False(FirewallCheck.Applies(rule, Domain, Exe, FirewallProtocol.Tcp, Port));
        Assert.False(FirewallCheck.Applies(rule with { Enabled = false }, Private, Exe, FirewallProtocol.Tcp, Port));
        Assert.False(FirewallCheck.Applies(rule with { Inbound = false }, Private, Exe, FirewallProtocol.Tcp, Port));
        Assert.False(FirewallCheck.Applies(rule, Private, Exe, FirewallProtocol.Udp, Port));
        Assert.False(FirewallCheck.Applies(rule with { Service = "Dnscache" }, Private, Exe, FirewallProtocol.Tcp, Port));
        Assert.False(FirewallCheck.Applies(rule with { LocalPorts = "80" }, Private, Exe, FirewallProtocol.Tcp, Port));

        Assert.True(FirewallCheck.Applies(rule with { Protocol = 256 }, Private, Exe, FirewallProtocol.Udp, Port)); // any protocol
        Assert.True(FirewallCheck.Applies(rule with { Program = null }, Private, Exe, FirewallProtocol.Tcp, Port)); // any program
        Assert.True(FirewallCheck.Applies(rule with { Service = "*" }, Private, Exe, FirewallProtocol.Tcp, Port));
    }

    [Fact]
    public void AllowedOnTheActiveNetwork_IsAllowed()
    {
        var result = Evaluate(Snapshot(Private, PromptAllow(Private), PromptBlock(Domain | Public)));

        Assert.Equal(FirewallVerdict.Allowed, result.Verdict);
        Assert.False(result.IsProblem);
    }

    [Fact]
    public void PromptBlockRule_OnADomainNetwork_IsBlocked_AndFixable()
    {
        // The case that was reported: the prompt's answer covered other network types, the PC was on a domain network.
        var result = Evaluate(Snapshot(Domain, PromptAllow(Private), PromptBlock(Domain | Public)));

        Assert.Equal(FirewallVerdict.Blocked, result.Verdict);
        Assert.Equal(Domain, result.Profiles);
        Assert.True(result.CanFix);
        Assert.False(result.OnPublicNetwork);
    }

    [Fact]
    public void BlockRule_WinsOverAnAllowRule()
    {
        var result = Evaluate(Snapshot(Private, PromptAllow(FirewallProfiles.All), PromptBlock(Private)));

        Assert.Equal(FirewallVerdict.Blocked, result.Verdict);
    }

    [Fact]
    public void NoRuleAtAll_IsNotAllowed_AndFixable()
    {
        var result = Evaluate(Snapshot(Private));

        Assert.Equal(FirewallVerdict.NotAllowed, result.Verdict);
        Assert.True(result.CanFix);
    }

    [Fact]
    public void StoreAppRules_DontCount_EvenThoughTheyNameNoProgramAndAllowEveryPort()
    {
        // Found on a real PC: "Xbox", "Microsoft Teams" and others are like this, limited by their owner instead.
        var storeApp = new FirewallRule("Xbox", null, true, Allow: true, true, FirewallProfiles.All, 256, null, null, ForStoreApp: true);

        Assert.Equal(FirewallVerdict.NotAllowed, Evaluate(Snapshot(Domain, storeApp)).Verdict);
        Assert.Equal(FirewallVerdict.Allowed, Evaluate(Snapshot(Domain, storeApp with { ForStoreApp = false })).Verdict);
    }

    [Fact]
    public void BlockForEveryProgram_IsNamed_AndNotFixable()
    {
        var adminRule = new FirewallRule("Block 24850", null, true, Allow: false, true, FirewallProfiles.All, 6, "24850", null);
        var result = Evaluate(Snapshot(Private, PromptAllow(Private), adminRule));

        Assert.Equal(FirewallVerdict.BlockedByRule, result.Verdict);
        Assert.Equal("Block 24850", result.BlockingRule);
        Assert.False(result.CanFix);
    }

    [Fact]
    public void BlockAllInbound_TrumpsRules()
    {
        var snapshot = Snapshot(Private, PromptAllow(Private)) with { BlockAllInbound = Private };

        Assert.Equal(FirewallVerdict.BlockAll, Evaluate(snapshot).Verdict);
        Assert.False(Evaluate(snapshot).CanFix);
    }

    [Fact]
    public void GroupPolicy_WithNoAllowRule_IsManagedByPolicy_AndNotFixable()
    {
        var snapshot = Snapshot(Domain) with { ManagedByPolicy = true };

        Assert.Equal(FirewallVerdict.ManagedByPolicy, Evaluate(snapshot).Verdict);
        Assert.False(Evaluate(snapshot).CanFix);
    }

    [Fact]
    public void FirewallOff_OrDefaultAllow_IsAllowed()
    {
        Assert.Equal(FirewallVerdict.Allowed, Evaluate(Snapshot(Domain) with { Enabled = Private | Public }).Verdict);
        Assert.Equal(FirewallVerdict.Allowed, Evaluate(Snapshot(Domain) with { DefaultAllowInbound = Domain }).Verdict);
    }

    [Fact]
    public void SeveralActiveNetworks_ReportsEveryFailingOne_AndTheWorstVerdict()
    {
        // Ethernet on the domain, Wi-Fi public; allowed on private only.
        var result = Evaluate(Snapshot(Domain | Public, PromptAllow(Private), PromptBlock(Public)));

        Assert.Equal(Domain | Public, result.Profiles);
        Assert.Equal(FirewallVerdict.Blocked, result.Verdict); // blocked on public beats not allowed on domain
        Assert.True(result.CanFix);
        Assert.True(result.OnPublicNetwork);
    }

    [Fact]
    public void PublicNetworkOnly_IsNotFixable_TheNetworkShouldBePrivate()
    {
        var result = Evaluate(Snapshot(Public, PromptAllow(Private), PromptBlock(Domain | Public)));

        Assert.True(result.IsProblem);
        Assert.False(result.CanFix);
        Assert.True(result.OnPublicNetwork);
    }

    [Fact]
    public void Udp_IsCheckedForTheClientsDiscoveryPort()
    {
        var udp = PromptAllow(Private) with { Protocol = 17 };

        Assert.Equal(FirewallVerdict.Allowed, Evaluate(Snapshot(Private, udp), FirewallProtocol.Udp).Verdict);
        Assert.Equal(FirewallVerdict.NotAllowed, Evaluate(Snapshot(Private, udp), FirewallProtocol.Tcp).Verdict);
    }

    [Fact]
    public void NarrowBlockRule_KeepsOnlyPublic_AndLeavesOtherRulesAlone()
    {
        Assert.Equal(Public, FirewallCheck.NarrowBlockRule(PromptBlock(Domain | Public), Exe, FirewallProtocol.Tcp, Port));
        Assert.Equal(FirewallProfiles.None, FirewallCheck.NarrowBlockRule(PromptBlock(Domain), Exe, FirewallProtocol.Tcp, Port)); // disabled

        Assert.Null(FirewallCheck.NarrowBlockRule(PromptBlock(Public), Exe, FirewallProtocol.Tcp, Port));      // public stays blocked
        Assert.Null(FirewallCheck.NarrowBlockRule(PromptAllow(Domain), Exe, FirewallProtocol.Tcp, Port));      // not a block rule
        Assert.Null(FirewallCheck.NarrowBlockRule(PromptBlock(Domain) with { Program = null }, Exe, FirewallProtocol.Tcp, Port)); // every program
        Assert.Null(FirewallCheck.NarrowBlockRule(PromptBlock(Domain) with { Program = @"C:\Other.exe" }, Exe, FirewallProtocol.Tcp, Port));
        Assert.Null(FirewallCheck.NarrowBlockRule(PromptBlock(Domain) with { Enabled = false }, Exe, FirewallProtocol.Tcp, Port));
    }

    [Theory]
    [InlineData(FirewallProtocol.Tcp, 24850, "--fix-firewall tcp 24850")]
    [InlineData(FirewallProtocol.Udp, 24851, "--fix-firewall udp 24851")]
    public void FixArguments_RoundTrip(FirewallProtocol protocol, int port, string expected)
    {
        var text = FirewallCheck.FixArguments(protocol, port);

        Assert.Equal(expected, text);
        Assert.True(FirewallCheck.TryParseFixArguments(text.Split(' '), out var parsedProtocol, out var parsedPort));
        Assert.Equal(protocol, parsedProtocol);
        Assert.Equal(port, parsedPort);
    }

    [Theory]
    [InlineData()]
    [InlineData("--tray")]
    [InlineData("--fix-firewall", "tcp")]
    [InlineData("--fix-firewall", "icmp", "24850")]
    [InlineData("--fix-firewall", "tcp", "0")]
    [InlineData("--fix-firewall", "tcp", "65536")]
    [InlineData("--fix-firewall", "tcp", "-1")]
    [InlineData("--fix-firewall", "tcp", "24850", "extra")]
    public void TryParseFixArguments_RejectsAnythingElse(params string[] args)
    {
        Assert.False(FirewallCheck.TryParseFixArguments(args, out _, out _));
    }

    [Fact]
    public void RuleName_NamesProtocolAndPort()
    {
        Assert.Equal("Edgehop (TCP 24850)", FirewallCheck.RuleName(FirewallProtocol.Tcp, 24850));
        Assert.Equal("Edgehop (UDP 24851)", FirewallCheck.RuleName(FirewallProtocol.Udp, 24851));
    }

    [Theory]
    [InlineData(FirewallProfiles.None, "this network")]
    [InlineData(FirewallProfiles.Domain, "domain networks")]
    [InlineData(FirewallProfiles.Domain | FirewallProfiles.Public, "domain and public networks")]
    [InlineData(FirewallProfiles.All, "domain, private and public networks")]
    public void NetworkNames_ReadNaturally(FirewallProfiles profiles, string expected)
    {
        Assert.Equal(expected, FirewallCheck.NetworkNames(profiles));
    }

    [Fact]
    public void Describe_SaysWhatIsBlocked_AndWhatHelps()
    {
        var (title, detail) = FirewallCheck.Describe(new FirewallResult(FirewallVerdict.Blocked, Domain, FirewallProtocol.Tcp, Port));
        Assert.Equal("Windows Firewall blocks Edgehop on domain networks", title);
        Assert.Contains("Fix allows Edgehop on TCP port 24850", detail);
        Assert.DoesNotContain("Public", detail);

        (title, detail) = FirewallCheck.Describe(new FirewallResult(FirewallVerdict.NotAllowed, Public, FirewallProtocol.Udp, 24851));
        Assert.Equal("Windows Firewall blocks finding servers on public networks", title);
        Assert.Contains("set it to Private", detail);
        Assert.DoesNotContain("Fix", detail);

        (_, detail) = FirewallCheck.Describe(new FirewallResult(FirewallVerdict.BlockedByRule, Private, FirewallProtocol.Tcp, Port, "Block 24850"));
        Assert.Contains("\"Block 24850\"", detail);
    }
}

public sealed class ClientHotkeyTests
{
    [Theory]
    [InlineData(0x31u, 1)]
    [InlineData(0x35u, 5)]
    [InlineData(0x38u, 8)]
    [InlineData(0x39u, 0)] // 9: there are at most 8 clients
    [InlineData(0x30u, 0)] // 0
    [InlineData(0x61u, 0)] // numpad 1: not a hotkey (with Shift and Num Lock it isn't even a digit)
    [InlineData(0x27u, 0)] // →
    public void HotkeyNumber_IsTopRowDigitsOneToEight(uint vk, int expected)
    {
        Assert.Equal(expected, InputCapture.HotkeyNumber(vk));
    }

    [Fact]
    public void NumberedClients_AreSortedByNameIgnoringCase_WithTiesInAStableOrder()
    {
        var first = new Guid("00000000-0000-0000-0000-000000000001");
        var second = new Guid("00000000-0000-0000-0000-000000000002");
        var config = new AppConfig
        {
            PairedDevices =
            [
                new PairedDevice { DeviceId = Guid.NewGuid(), Name = "laptop" },
                new PairedDevice { DeviceId = second, Name = "Desk" },
                new PairedDevice { DeviceId = Guid.NewGuid(), Name = "Build-PC" },
                new PairedDevice { DeviceId = first, Name = "desk" },
            ],
        };

        var numbered = config.NumberedClients();

        Assert.Equal(["Build-PC", "desk", "Desk", "laptop"], numbered.Select(d => d.Name));
        Assert.Equal(first, numbered[1].DeviceId);
        Assert.Equal(second, numbered[2].DeviceId);
    }

    [Fact]
    public void NumberedClients_DontChangeWhenAComputerIsOffline()
    {
        // Numbering comes from the paired list, not from who is connected, so it is the same either way.
        var config = new AppConfig
        {
            PairedDevices = [new PairedDevice { DeviceId = Guid.NewGuid(), Name = "B" }, new PairedDevice { DeviceId = Guid.NewGuid(), Name = "A" }],
        };

        Assert.Equal(config.NumberedClients().Select(d => d.DeviceId), config.NumberedClients().Select(d => d.DeviceId));
        Assert.Equal("A", config.NumberedClients()[0].Name);
    }
}

public sealed class SwitchOverlayTests
{
    private static readonly ScreenRect Primary = new(0, 0, 1920, 1080);
    private static readonly ScreenRect Left = new(-2560, -200, 2560, 1440);

    [Fact]
    public void Label_IsCentredBelowTheCursor()
    {
        Assert.Equal((860, 568), SwitchOverlay.PlaceLabel(Primary, 960, 540, 200, 60, gap: 28));
    }

    [Fact]
    public void Label_GoesAboveTheCursor_WhenThereIsNoRoomBelow()
    {
        Assert.Equal((860, 962), SwitchOverlay.PlaceLabel(Primary, 960, 1050, 200, 60, gap: 28));
    }

    [Theory]
    [InlineData(5, 540, 0)]       // left edge: kept on screen
    [InlineData(1915, 540, 1720)] // right edge
    public void Label_StaysOnTheMonitor(int x, int y, int expectedLeft)
    {
        Assert.Equal(expectedLeft, SwitchOverlay.PlaceLabel(Primary, x, y, 200, 60, gap: 28).Left);
    }

    [Fact]
    public void Label_LargerThanTheMonitor_StartsAtItsCorner()
    {
        Assert.Equal((0, 0), SwitchOverlay.PlaceLabel(new ScreenRect(0, 0, 100, 40), 50, 20, 200, 60, gap: 28));
    }

    [Fact]
    public void MonitorAt_FindsTheContainingMonitor_OrTheNearest()
    {
        ScreenRect[] monitors = [Primary, Left];

        Assert.Equal(Primary, SwitchOverlay.MonitorAt(monitors, 100, 100));
        Assert.Equal(Left, SwitchOverlay.MonitorAt(monitors, -10, 1200));
        Assert.Equal(Left, SwitchOverlay.MonitorAt(monitors, -3000, 0)); // off to the left: nearest
        Assert.Equal(Primary, SwitchOverlay.MonitorAt(monitors, 5000, 500));
        Assert.Equal(new ScreenRect(0, 0, 1, 1), SwitchOverlay.MonitorAt([], 0, 0));
    }
}
