using DeviceShare.Config;
using DeviceShare.Network;
using DeviceShare.UI;

namespace DeviceShare.Tests;

public sealed class LatencyTests
{
    [Theory]
    [InlineData(null, LatencyQuality.Unknown)]
    [InlineData(-1.0, LatencyQuality.Unknown)]
    [InlineData(double.NaN, LatencyQuality.Unknown)]
    [InlineData(0.0, LatencyQuality.Good)]
    [InlineData(4.99, LatencyQuality.Good)]
    [InlineData(5.0, LatencyQuality.Fair)]
    [InlineData(19.99, LatencyQuality.Fair)]
    [InlineData(20.0, LatencyQuality.Poor)]
    [InlineData(250.0, LatencyQuality.Poor)]
    public void Classify_UsesThe5And20MsThresholds(double? ms, LatencyQuality expected)
    {
        Assert.Equal(expected, Latency.Classify(ms));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData(1.234, "1.2 ms, good")]
    [InlineData(12.0, "12.0 ms, fair")]
    [InlineData(31.06, "31.1 ms, poor")]
    public void Describe_ShowsTimeAndQuality(double? ms, string expected)
    {
        Assert.Equal(expected, Latency.Describe(ms));
    }
}

public sealed class ClipboardFilterTests
{
    [Fact]
    public void NewText_IsSent_ButTheSameTextAgainIsNot()
    {
        var filter = new ClipboardFilter();

        Assert.Equal(ClipboardDecision.Send, filter.OnLocalChange("a"));
        Assert.Equal(ClipboardDecision.Ignore, filter.OnLocalChange("a"));
        Assert.Equal(ClipboardDecision.Send, filter.OnLocalChange("b"));
    }

    [Fact]
    public void ReceivedText_IsApplied_AndItsEchoIsNotSentBack()
    {
        var filter = new ClipboardFilter();

        Assert.True(filter.OnReceived("from B"));
        // Writing it to the clipboard raises a clipboard change here: that must not go back out.
        Assert.Equal(ClipboardDecision.Ignore, filter.OnLocalChange("from B"));
    }

    [Fact]
    public void TextSentFromHere_IsNotAppliedAgain_WhenItComesBack()
    {
        var filter = new ClipboardFilter();
        filter.OnLocalChange("mine");

        Assert.False(filter.OnReceived("mine"));
        Assert.False(filter.OnReceived(""));
    }

    [Fact]
    public void CopyingTheSameTextAgain_AfterOtherText_IsSent()
    {
        var filter = new ClipboardFilter();
        filter.OnLocalChange("x");
        filter.OnReceived("y");

        Assert.Equal(ClipboardDecision.Send, filter.OnLocalChange("x"));
    }

    [Fact]
    public void NonText_ClearsTheMemory_SoTheSameTextCanArriveAgain()
    {
        var filter = new ClipboardFilter();
        filter.OnReceived("t");

        Assert.Equal(ClipboardDecision.Ignore, filter.OnLocalChange(null)); // e.g. an image was copied
        Assert.True(filter.OnReceived("t"));
    }

    [Fact]
    public void FailedWrite_IsForgotten()
    {
        var filter = new ClipboardFilter();
        filter.OnReceived("t");

        filter.Forget();

        Assert.Equal(ClipboardDecision.Send, filter.OnLocalChange("t"));
    }

    [Fact]
    public void TextOver1MB_IsReportedOnce_NotSent()
    {
        var filter = new ClipboardFilter();
        var big = new string('x', Protocol.MaxClipboardBytes + 1);

        Assert.Equal(ClipboardDecision.TooLarge, filter.OnLocalChange(big));
        Assert.Equal(ClipboardDecision.Ignore, filter.OnLocalChange(big));
        Assert.Equal(ClipboardDecision.Send, filter.OnLocalChange(new string('é', Protocol.MaxClipboardBytes / 2)));
    }
}

public sealed class AutostartTests
{
    private const string Exe = @"C:\Program Files\DeviceShare\DeviceShare.exe";

    [Fact]
    public void Command_QuotesThePath_AndStartsInTheTray()
    {
        Assert.Equal($"\"{Exe}\" --tray", Autostart.BuildCommand(Exe));
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\DeviceShare\\DeviceShare.exe\" --tray", true)]
    [InlineData("\"c:\\program files\\deviceshare\\DEVICESHARE.EXE\"", true)]
    [InlineData("  \"C:\\Program Files\\DeviceShare\\DeviceShare.exe\" --tray  ", true)]
    [InlineData("\"D:\\Old\\DeviceShare.exe\" --tray", false)]
    [InlineData("C:\\Tools\\DeviceShare.exe --tray", false)]
    [InlineData("\"C:\\Program Files\\DeviceShare\\DeviceShare.exe", false)] // unterminated quote
    [InlineData("", false)]
    public void IsCommandFor_ComparesTheProgramPath(string command, bool expected)
    {
        Assert.Equal(expected, Autostart.IsCommandFor(command, Exe));
    }

    [Fact]
    public void IsCommandFor_UnquotedPath()
    {
        Assert.True(Autostart.IsCommandFor(@"C:\Tools\DeviceShare.exe --tray", @"C:\Tools\DeviceShare.exe"));
    }
}

public sealed class TrayIconTests
{
    [Theory]
    [InlineData(ConnectionState.Listening, false, false, TrayState.Idle)]
    [InlineData(ConnectionState.Reconnecting, false, false, TrayState.Idle)]
    [InlineData(ConnectionState.Connected, false, false, TrayState.Connected)]
    [InlineData(ConnectionState.Connected, true, false, TrayState.Remote)]
    [InlineData(ConnectionState.Connected, true, true, TrayState.Paused)]
    [InlineData(ConnectionState.Disconnected, false, true, TrayState.Paused)]
    public void State_PausedThenRemoteThenConnected(ConnectionState state, bool remote, bool paused, TrayState expected)
    {
        Assert.Equal(expected, TrayIcon.GetState(state, remote, paused));
    }

    [Fact]
    public void Tooltip_IsCutTo127Characters()
    {
        Assert.Equal("short", TrayIcon.Truncate("short"));

        var cut = TrayIcon.Truncate(new string('a', 200));

        Assert.Equal(127, cut.Length);
        Assert.EndsWith("…", cut);
    }
}
