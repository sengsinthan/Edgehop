using System.Net;
using Edgehop.Config;
using Edgehop.Input;
using Edgehop.Network;
using Edgehop.Screens;

namespace Edgehop.Tests;

public sealed class MotionScalerTests
{
    private static (int X, int Y) Sum(MotionScaler scaler, int count, int dx, int dy)
    {
        var (x, y) = (0, 0);
        for (var i = 0; i < count; i++)
        {
            var (sx, sy) = scaler.Scale(dx, dy);
            (x, y) = (x + sx, y + sy);
        }

        return (x, y);
    }

    [Fact]
    public void SpeedOne_PassesDeltasThrough()
    {
        var scaler = new MotionScaler();

        Assert.Equal((7, -3), scaler.Scale(7, -3));
    }

    [Fact]
    public void Faster_AddsUpExactly_CarryingTheFraction()
    {
        var scaler = new MotionScaler { Factor = 1.5 };

        Assert.Equal((15, -15), Sum(scaler, 10, 1, -1)); // 1.5 per event: 1, 2, 1, 2, …
    }

    [Fact]
    public void Slower_LosesNoMovement_EvenOnePixelAtATime()
    {
        var scaler = new MotionScaler { Factor = 0.5 };

        Assert.Equal((0, 0), scaler.Scale(1, 1));
        Assert.Equal((1, 1), scaler.Scale(1, 1));
        Assert.Equal((50, 0), Sum(scaler, 100, 1, 0));
    }

    [Fact]
    public void ChangingDirection_DropsTheLeftoverFromTheOtherWay()
    {
        var scaler = new MotionScaler { Factor = 0.5 };
        scaler.Scale(1, 0); // half a pixel to the right, carried

        Assert.Equal((0, 0), scaler.Scale(-1, 0)); // not 0.5 - 0.5 = 0 by luck: the carry was dropped
        Assert.Equal((-1, 0), scaler.Scale(-1, 0));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidFactor_MeansOne(double factor)
    {
        Assert.Equal(1, new MotionScaler { Factor = factor }.Factor);
    }

    [Fact]
    public void SettingTheFactor_DropsTheLeftover()
    {
        var scaler = new MotionScaler { Factor = 0.5 };
        scaler.Scale(1, 0);

        scaler.Factor = 0.5;

        Assert.Equal((0, 0), scaler.Scale(1, 0));
    }

    [Theory]
    [InlineData(5, 7, 7)]
    [InlineData(1, 0, 1)]   // slowed to nothing: still one pixel of push
    [InlineData(-1, 0, -1)]
    [InlineData(0, 0, 0)]
    public void PushDelta_IsAtLeastOnePixelInTheRawDirection(int raw, int scaled, int expected)
    {
        Assert.Equal(expected, MotionScaler.PushDelta(raw, scaled));
    }

    [Fact]
    public void FasterCursor_StillStopsExactlyOnTheEdgePixel()
    {
        var cursor = new VirtualCursor([new ScreenRect(0, 0, 1920, 1080)], 1910, 500);
        var scaler = new MotionScaler { Factor = 2 };

        var (dx, dy) = scaler.Scale(25, 0);
        cursor.Move(dx, dy);

        Assert.Equal(1919, cursor.X);
    }
}

public sealed class SpeedConfigTests : IDisposable
{
    private const string Fingerprint = "AABBCCDDEEFF00112233445566778899AABBCCDDEEFF00112233445566778899";
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private ConfigurationManager LoadWithClient(string extra)
    {
        var id = Guid.NewGuid();
        File.WriteAllText(_dir.File("config.json"),
            $$"""{ "DeviceId": "{{Guid.NewGuid()}}", "DisplayName": "S", "PairedDevices": [ { "DeviceId": "{{id}}", "Name": "C", "CertSha256": "{{Fingerprint}}"{{extra}} } ] }""");
        var manager = new ConfigurationManager(_dir.Path);
        manager.Load();
        return manager;
    }

    [Fact]
    public void OlderConfig_WithoutSpeeds_MeansSpeedOne()
    {
        var device = LoadWithClient("").Config.PairedDevices.Single();

        Assert.Equal(1, device.PointerSpeed);
        Assert.Equal(1, device.WheelSpeed);
        Assert.Null(device.MacAddress);
    }

    [Theory]
    [InlineData("0.1", "1")]
    [InlineData("9", "1")]
    [InlineData("-1", "1")]
    [InlineData("1.5", "1.5")]
    public void InvalidSpeeds_AreResetToOne_OnLoad(string speed, string expected)
    {
        var device = LoadWithClient($$""", "PointerSpeed": {{speed}}, "WheelSpeed": {{speed}}""").Config.PairedDevices.Single();

        Assert.Equal(double.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), device.PointerSpeed);
        Assert.Equal(double.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), device.WheelSpeed);
    }

    [Fact]
    public void SetClientSpeeds_ClampsToTheAllowedRange_AndSaves()
    {
        var manager = LoadWithClient("");
        var id = manager.Config.PairedDevices.Single().DeviceId;

        manager.SetClientSpeeds(id, 5, 0.1);

        var reloaded = new ConfigurationManager(_dir.Path);
        reloaded.Load();
        var device = reloaded.Config.PairedDevices.Single();
        Assert.Equal(AppConfig.MaxPointerSpeed, device.PointerSpeed);
        Assert.Equal(AppConfig.MinWheelSpeed, device.WheelSpeed);
    }

    [Fact]
    public void SetWakeAddress_IsSaved_AndSavesNothingWhenUnchanged()
    {
        var manager = LoadWithClient("");
        manager.SetWakeAddress(Fingerprint, "AA-BB-CC-DD-EE-FF", "192.168.1.255");
        var written = File.GetLastWriteTimeUtc(manager.FilePath);
        File.SetLastWriteTimeUtc(manager.FilePath, written.AddMinutes(-5));

        manager.SetWakeAddress(Fingerprint, "AA-BB-CC-DD-EE-FF", "192.168.1.255");

        Assert.Equal(written.AddMinutes(-5), File.GetLastWriteTimeUtc(manager.FilePath));
        Assert.Equal("AA-BB-CC-DD-EE-FF", manager.Config.PairedDevices.Single().MacAddress);
        Assert.Equal("192.168.1.255", manager.Config.PairedDevices.Single().WakeBroadcast);
    }
}

public sealed class ForegroundWatchTests
{
    private static readonly ScreenRect Screen = new(0, 0, 1920, 1080);
    private static readonly ScreenRect Desktop = new(0, 0, 3840, 1080); // two monitors side by side

    private static ForegroundInfo App(string? exe = "game.exe", ScreenRect? window = null, ScreenRect? clip = null, string? className = "GameWindow",
        bool own = false) =>
        new(exe, className, window ?? new ScreenRect(100, 100, 800, 600), Screen, clip ?? Desktop, Desktop, own);

    private static string? Decide(ForegroundInfo info, bool confined = true, bool fullScreen = false, params string[] apps) =>
        ForegroundWatch.Decide(info, confined, fullScreen, apps);

    [Fact]
    public void OrdinaryWindow_DoesntPauseAnything()
    {
        Assert.Null(Decide(App(), fullScreen: true));
    }

    [Fact]
    public void ConfinedCursor_PausesTheEdges_NamingTheProgram()
    {
        Assert.Equal("game.exe confines the cursor", Decide(App(clip: Screen)));
        Assert.Null(Decide(App(clip: Screen), confined: false));
        Assert.Equal("The program in front confines the cursor", Decide(App(exe: null, clip: Screen)));
    }

    [Fact]
    public void FullScreen_PausesOnlyWhenTurnedOn()
    {
        var fullScreen = App(window: Screen);

        Assert.Null(Decide(fullScreen)); // off by default: full-screen video would block it too
        Assert.Equal("game.exe is full screen", Decide(fullScreen, fullScreen: true));
        Assert.Equal("game.exe is full screen", Decide(App(window: new ScreenRect(-8, -8, 1936, 1096)), fullScreen: true)); // bigger counts too
    }

    [Fact]
    public void MaximizedWindow_IsNotFullScreen_TheTaskbarStaysVisible()
    {
        Assert.Null(Decide(App(window: new ScreenRect(-8, -8, 1936, 1040)), fullScreen: true));
    }

    [Theory]
    [InlineData("Progman")]
    [InlineData("WorkerW")]
    [InlineData("Shell_TrayWnd")]
    public void TheDesktopAndTaskbar_AreNeverFullScreenPrograms(string className)
    {
        Assert.Null(Decide(App(exe: "explorer.exe", window: Screen, className: className), fullScreen: true));
    }

    [Theory]
    [InlineData("game.exe")]
    [InlineData("GAME")]
    [InlineData(" Game.EXE ")]
    public void ListedProgram_PausesTheEdges_WithOrWithoutExe(string listed)
    {
        Assert.Equal("game.exe is in front", Decide(App(), confined: false, fullScreen: false, listed));
        Assert.Null(Decide(App(exe: "other.exe"), confined: false, fullScreen: false, listed));
    }

    [Fact]
    public void EdgehopsOwnWindow_NeverPauses()
    {
        Assert.Null(Decide(App(clip: Screen, window: Screen, own: true), fullScreen: true));
    }

    [Fact]
    public void ParseAppList_SplitsOnCommasSemicolonsAndLines_KeepingSpacesInNames()
    {
        Assert.Equal(["game.exe", "My Game.exe", "other"], ForegroundWatch.ParseAppList(" game.exe, My Game.exe;\nother ; GAME.EXE , ,"));
    }

    [Fact]
    public void IsConfined_IsAnyClipSmallerThanTheDesktop()
    {
        Assert.False(ForegroundWatch.IsConfined(Desktop, Desktop));
        Assert.True(ForegroundWatch.IsConfined(Screen, Desktop));
        Assert.True(ForegroundWatch.IsConfined(new ScreenRect(1, 0, 3839, 1080), Desktop));
    }
}

public sealed class WakeOnLanTests
{
    private static readonly byte[] Mac = [0xAA, 0xBB, 0xCC, 0x01, 0x02, 0x03];

    [Fact]
    public void MagicPacket_Is6TimesFF_ThenTheAddress16Times()
    {
        var packet = WakeOnLan.MagicPacket(Mac);

        Assert.Equal(102, packet.Length);
        Assert.All(packet[..6], b => Assert.Equal(0xFF, b));
        for (var i = 0; i < 16; i++)
            Assert.Equal(Mac, packet[(6 + i * 6)..(12 + i * 6)]);
    }

    [Fact]
    public void MagicPacket_NeedsSixBytes()
    {
        Assert.Throws<ArgumentException>(() => WakeOnLan.MagicPacket([1, 2, 3]));
    }

    [Theory]
    [InlineData("AA-BB-CC-01-02-03")]
    [InlineData("aa:bb:cc:01:02:03")]
    [InlineData(" AA-bb-CC-01-02-03 ")]
    public void TryParseMac_AcceptsDashesOrColons(string text)
    {
        Assert.True(WakeOnLan.TryParseMac(text, out var mac));
        Assert.Equal(Mac, mac);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("AA-BB-CC-01-02")]
    [InlineData("AA-BB-CC-01-02-03-04")]
    [InlineData("AA-BB-CC-01-02-GG")]
    [InlineData("AABBCC010203")]
    [InlineData("A-BB-CC-01-02-03")]
    [InlineData("00-00-00-00-00-00")]
    [InlineData("FF-FF-FF-FF-FF-FF")]
    public void TryParseMac_RejectsAnythingElse(string? text)
    {
        Assert.False(WakeOnLan.TryParseMac(text, out _));
    }

    [Fact]
    public void FormatMac_IsUppercaseWithDashes()
    {
        Assert.Equal("AA-BB-CC-01-02-03", WakeOnLan.FormatMac(Mac));
    }

    [Theory]
    [InlineData("192.168.1.42", "192.168.1.255")]
    [InlineData("10.225.239.241", "10.225.239.255")]
    [InlineData("10.225.240.167", "10.225.243.255")] // the /22 network
    [InlineData("172.20.0.5", null)]                  // not on any of this computer's networks
    public void BroadcastFor_IsTheBroadcastOfTheNetworkContainingThePeer(string peer, string? expected)
    {
        (IPAddress, IPAddress)[] locals =
        [
            (IPAddress.Parse("192.168.1.10"), IPAddress.Parse("255.255.255.0")),
            (IPAddress.Parse("10.225.240.160"), IPAddress.Parse("255.255.252.0")),
            (IPAddress.Parse("10.225.239.7"), IPAddress.Parse("255.255.255.0")),
        ];

        Assert.Equal(expected, WakeOnLan.BroadcastFor(IPAddress.Parse(peer), locals)?.ToString());
    }

    [Fact]
    public void BroadcastFor_IgnoresIPv6()
    {
        Assert.Null(WakeOnLan.BroadcastFor(IPAddress.IPv6Loopback, [(IPAddress.Parse("192.168.1.10"), IPAddress.Parse("255.255.255.0"))]));
    }
}
