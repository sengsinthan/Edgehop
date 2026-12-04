using Edgehop.Config;
using Edgehop.Input;
using Edgehop.Network;
using Edgehop.Screens;

namespace Edgehop.Tests;

public sealed class ServerFollowTests
{
    private static readonly Guid ServerId = Guid.NewGuid();
    private static readonly Guid OtherId = Guid.NewGuid();
    private const string Saved = "192.168.1.20";

    private static AppConfig Client(string? saved = Saved, Guid? lastServer = null, bool useLastServer = true) => new()
    {
        Role = DeviceRole.Client,
        LastServerAddress = saved,
        LastServerDeviceId = useLastServer ? lastServer ?? ServerId : null,
        PairedDevices =
        [
            new PairedDevice { DeviceId = ServerId, Name = "Server", CertSha256 = new string('A', 64), LastAddress = "192.168.1.20" },
            new PairedDevice { DeviceId = OtherId, Name = "Other", CertSha256 = new string('B', 64), LastAddress = "192.168.1.30" },
        ],
    };

    private static DiscoveredServer Heard(Guid id, string address, int port = AppConfig.DefaultPort) => new(id, "Server", address, port, DateTime.UtcNow);

    private static FollowTarget? Decide(AppConfig config, ConnectionState state = ConnectionState.Reconnecting, string? current = Saved,
        IReadOnlyCollection<string>? ignored = null, params DiscoveredServer[] heard) =>
        ServerFollow.Decide(config, state, current, heard, ignored ?? []);

    [Fact]
    public void Reconnecting_AndHeardElsewhere_Follows()
    {
        var target = Decide(Client(), heard: [Heard(OtherId, "192.168.1.30"), Heard(ServerId, "192.168.1.42")]);

        Assert.Equal(new FollowTarget(ServerId, "192.168.1.42:24850"), target);
    }

    [Theory]
    [InlineData(ConnectionState.Connected)]
    [InlineData(ConnectionState.Connecting)]
    [InlineData(ConnectionState.Pairing)]
    [InlineData(ConnectionState.Disconnected)]
    [InlineData(ConnectionState.Listening)]
    public void OnlyWhileReconnecting(ConnectionState state)
    {
        Assert.Null(Decide(Client(), state, heard: [Heard(ServerId, "192.168.1.42")]));
    }

    [Fact]
    public void SameAddress_NothingToFollow_ButAnotherPortIs()
    {
        Assert.Null(Decide(Client(), heard: [Heard(ServerId, Saved)]));
        Assert.Equal("192.168.1.20:24900", Decide(Client(), heard: [Heard(ServerId, Saved, 24900)])?.Address);
    }

    [Fact]
    public void SavedWithPort_ComparesThatPort()
    {
        var config = Client("192.168.1.20:24900");

        Assert.Null(Decide(config, current: "192.168.1.20:24900", heard: [Heard(ServerId, Saved, 24900)]));
        Assert.NotNull(Decide(config, current: "192.168.1.20:24900", heard: [Heard(ServerId, Saved)]));
    }

    [Fact]
    public void HostName_IsLeftToDns()
    {
        Assert.Null(Decide(Client("server.local"), current: "server.local", heard: [Heard(ServerId, "192.168.1.42")]));
    }

    [Fact]
    public void AnAddressTheUserTyped_IsNotReplaced()
    {
        Assert.Null(Decide(Client(), current: "192.168.1.99", heard: [Heard(ServerId, "192.168.1.42")]));
    }

    [Fact]
    public void OnlyThePairedServerItConnectsTo()
    {
        Assert.Null(Decide(Client(), heard: [Heard(OtherId, "192.168.1.42"), Heard(Guid.NewGuid(), "192.168.1.43")]));
        Assert.Null(Decide(Client(lastServer: Guid.NewGuid()), heard: [Heard(ServerId, "192.168.1.42")])); // unpaired since
    }

    [Fact]
    public void OldConfig_FindsTheServerByItsLastAddress()
    {
        var config = Client(useLastServer: false);

        Assert.Equal(ServerId, Decide(config, heard: [Heard(ServerId, "192.168.1.42")])?.ServerId);
    }

    [Fact]
    public void OldConfig_TwoPairedAtTheSavedAddress_FollowsNeither()
    {
        var config = Client(useLastServer: false);
        config.PairedDevices = [.. config.PairedDevices.Select(d => d with { LastAddress = Saved })];

        Assert.Null(Decide(config, heard: [Heard(ServerId, "192.168.1.42")]));
    }

    [Fact]
    public void IgnoredAddress_IsNotTriedAgain()
    {
        Assert.Null(Decide(Client(), ignored: ["192.168.1.42:24850"], heard: [Heard(ServerId, "192.168.1.42")]));
    }

    [Fact]
    public void ServerRole_NeverFollows()
    {
        var config = Client();
        config.Role = DeviceRole.Server;

        Assert.Null(Decide(config, heard: [Heard(ServerId, "192.168.1.42")]));
    }

    [Fact]
    public void OldConfig_LoadsWithoutTheNewFields()
    {
        using var dir = new TempDirectory();
        File.WriteAllText(Path.Combine(dir.Path, "config.json"), """{ "Role": "Client", "LastServerAddress": "192.168.1.20" }""");
        var configuration = new ConfigurationManager(dir.Path);
        configuration.Load();

        Assert.Null(configuration.Config.LastServerDeviceId);
        Assert.Equal(EdgeSwitchCondition.Push, configuration.Config.EdgeSwitchCondition);
        Assert.False(configuration.Config.MediaKeysStayHere);
    }

    [Fact]
    public void UnknownEdgeCondition_FallsBackToPush()
    {
        using var dir = new TempDirectory();
        File.WriteAllText(Path.Combine(dir.Path, "config.json"), """{ "EdgeSwitchCondition": 42 }""");
        var configuration = new ConfigurationManager(dir.Path);
        configuration.Load();

        Assert.Equal(EdgeSwitchCondition.Push, configuration.Config.EdgeSwitchCondition);
    }
}

public sealed class EdgeSwitchGateTests
{
    private const EdgeContact Push = EdgeContact.Pushing;
    private const EdgeContact Off = EdgeContact.None;

    private static EdgeSwitchGate Gate(EdgeSwitchCondition condition) => new() { Condition = condition };

    [Theory]
    [InlineData(EdgeSwitchCondition.Push)]
    [InlineData(EdgeSwitchCondition.PushWithCtrl)]
    [InlineData(EdgeSwitchCondition.PushWithAlt)]
    [InlineData(EdgeSwitchCondition.PushWithShift)]
    public void SinglePushConditions_PassTheDwellThrough(EdgeSwitchCondition condition)
    {
        var gate = Gate(condition);

        Assert.False(gate.Pass(false, Push, ScreenEdge.Right, 0));
        Assert.True(gate.Pass(true, Push, ScreenEdge.Right, 150));
    }

    [Theory]
    [InlineData(EdgeSwitchCondition.Push, false, false, false, true)]
    [InlineData(EdgeSwitchCondition.DoublePush, false, false, false, true)]
    [InlineData(EdgeSwitchCondition.PushWithCtrl, false, false, false, false)]
    [InlineData(EdgeSwitchCondition.PushWithCtrl, true, false, false, true)]
    [InlineData(EdgeSwitchCondition.PushWithCtrl, false, true, true, false)]
    [InlineData(EdgeSwitchCondition.PushWithAlt, false, true, false, true)]
    [InlineData(EdgeSwitchCondition.PushWithAlt, true, false, true, false)]
    [InlineData(EdgeSwitchCondition.PushWithShift, false, false, true, true)]
    [InlineData(EdgeSwitchCondition.PushWithShift, true, true, false, false)]
    public void KeyAllows_OnlyTheConditionsKey(EdgeSwitchCondition condition, bool ctrl, bool alt, bool shift, bool expected)
    {
        Assert.Equal(expected, Gate(condition).KeyAllows(ctrl, alt, shift));
    }

    [Fact]
    public void KeyReleasedMidPush_RestartsTheDwell()
    {
        // As InputCapture does: without the key the dwell is reset, so the push starts over when it's pressed again.
        var dwell = new EdgeDwell(150);
        var gate = Gate(EdgeSwitchCondition.PushWithCtrl);
        bool Feed(bool ctrl, uint t)
        {
            if (!gate.KeyAllows(ctrl, false, false))
            {
                dwell.Reset();
                return false;
            }

            return gate.Pass(dwell.Update(Push, t), Push, ScreenEdge.Right, t);
        }

        Assert.False(Feed(true, 0));
        Assert.False(Feed(true, 100));
        Assert.False(Feed(false, 140)); // Ctrl let go just before the delay
        Assert.False(Feed(true, 160));  // pressed again: a new push
        Assert.False(Feed(true, 250));
        Assert.True(Feed(true, 310));
    }

    [Fact]
    public void DoublePush_InTime_Switches()
    {
        var gate = Gate(EdgeSwitchCondition.DoublePush);

        Assert.False(gate.Pass(true, Push, ScreenEdge.Right, 150)); // first push done: armed
        Assert.False(gate.Pass(false, Off, ScreenEdge.Right, 200)); // away from the edge
        Assert.False(gate.Pass(false, Push, ScreenEdge.Right, 400)); // second push starts 250 ms later
        Assert.True(gate.Pass(true, Push, ScreenEdge.Right, 550));
    }

    [Fact]
    public void DoublePush_EasingOffOntoTheEdgePixel_CountsAsLettingGo()
    {
        var gate = Gate(EdgeSwitchCondition.DoublePush);

        gate.Pass(true, Push, ScreenEdge.Left, 150);
        gate.Pass(false, EdgeContact.OnEdge, ScreenEdge.Left, 200);
        gate.Pass(false, Push, ScreenEdge.Left, 300);

        Assert.True(gate.Pass(true, Push, ScreenEdge.Left, 450));
    }

    [Fact]
    public void DoublePush_OnePushHeldLong_NeverSwitches()
    {
        var gate = Gate(EdgeSwitchCondition.DoublePush);

        for (uint t = 150; t <= 3000; t += 150)
            Assert.False(gate.Pass(true, Push, ScreenEdge.Right, t)); // the dwell completes again and again
    }

    [Fact]
    public void DoublePush_TooSlow_ArmsAgain_AndAThirdQuickPushSwitches()
    {
        var gate = Gate(EdgeSwitchCondition.DoublePush);

        gate.Pass(true, Push, ScreenEdge.Right, 150);
        gate.Pass(false, Off, ScreenEdge.Right, 200);
        gate.Pass(false, Push, ScreenEdge.Right, 150 + EdgeSwitchGate.DoublePushWindowMs + 1);
        Assert.False(gate.Pass(true, Push, ScreenEdge.Right, 900)); // too slow: this one only arms

        gate.Pass(false, Off, ScreenEdge.Right, 950);
        gate.Pass(false, Push, ScreenEdge.Right, 1100);
        Assert.True(gate.Pass(true, Push, ScreenEdge.Right, 1250));
    }

    [Fact]
    public void DoublePush_OnAnotherEdge_DoesNotSwitch()
    {
        var gate = Gate(EdgeSwitchCondition.DoublePush);

        gate.Pass(true, Push, ScreenEdge.Right, 150);
        gate.Pass(false, Off, ScreenEdge.Right, 200);
        gate.Pass(false, Push, ScreenEdge.Top, 300);

        Assert.False(gate.Pass(true, Push, ScreenEdge.Top, 450));
    }

    [Fact]
    public void DoublePush_ResetInBetween_StartsOver()
    {
        var gate = Gate(EdgeSwitchCondition.DoublePush);

        gate.Pass(true, Push, ScreenEdge.Right, 150);
        gate.Pass(false, Off, ScreenEdge.Right, 200);
        gate.Reset(); // a drag, a pause, a mode change
        gate.Pass(false, Push, ScreenEdge.Right, 300);

        Assert.False(gate.Pass(true, Push, ScreenEdge.Right, 450));
    }

    [Fact]
    public void DoublePush_WorksAcrossTheTickCountWrap()
    {
        var gate = Gate(EdgeSwitchCondition.DoublePush);
        const uint start = uint.MaxValue - 200;

        gate.Pass(true, Push, ScreenEdge.Right, start);
        gate.Pass(false, Off, ScreenEdge.Right, start + 50);
        gate.Pass(false, Push, ScreenEdge.Right, unchecked(start + 300));

        Assert.True(gate.Pass(true, Push, ScreenEdge.Right, unchecked(start + 450)));
    }
}

public sealed class MediaKeyTests
{
    [Theory]
    [InlineData(0xAD, true)]  // mute
    [InlineData(0xAE, true)]  // volume down
    [InlineData(0xAF, true)]  // volume up
    [InlineData(0xB0, true)]  // next
    [InlineData(0xB1, true)]  // previous
    [InlineData(0xB2, true)]  // stop
    [InlineData(0xB3, true)]  // play/pause
    [InlineData(0xAC, false)] // browser home
    [InlineData(0xB4, false)] // launch mail
    [InlineData(0x41, false)] // A
    public void IsMediaKey(uint vk, bool expected)
    {
        Assert.Equal(expected, KeyRouter.IsMediaKey(vk));
    }

    [Fact]
    public void StayingHere_TheReleaseStillFollowsThePress_AcrossASwitch()
    {
        // InputCapture routes a media key as local while remote (option on); the router keeps its release there.
        var router = new KeyRouter();

        Assert.Equal(KeyTarget.Local, router.Down(0xAF, remote: false)); // volume up, held while control is on a client
        Assert.Equal(KeyTarget.Local, router.Up(0xAF, remote: true));    // even if released where control went
    }

    [Fact]
    public void OptionOff_MediaKeysGoWithControl()
    {
        var router = new KeyRouter();

        Assert.Equal(KeyTarget.Remote, router.Down(0xAF, remote: true));
        Assert.Equal(KeyTarget.Remote, router.Up(0xAF, remote: false));
    }
}
