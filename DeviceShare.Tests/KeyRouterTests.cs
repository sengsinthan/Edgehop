using DeviceShare.Input;

namespace DeviceShare.Tests;

public sealed class KeyRouterTests
{
    private const uint A = 0x41;
    private const uint Ctrl = 0xA2;

    private readonly KeyRouter _router = new();

    [Theory]
    [InlineData(false, KeyTarget.Local)]
    [InlineData(true, KeyTarget.Remote)]
    public void KeyPressedAndReleased_GoesToCurrentSide(bool remote, KeyTarget expected)
    {
        Assert.Equal(expected, _router.Down(A, remote));
        Assert.Equal(expected, _router.Up(A, remote));
    }

    [Fact]
    public void KeyHeldWhileSwitchingToRemote_IsReleasedLocally()
    {
        // Ctrl held for the hotkey Ctrl+Alt+Shift+→: its release must reach this computer, not the client.
        Assert.Equal(KeyTarget.Local, _router.Down(Ctrl, remote: false));

        Assert.Equal(KeyTarget.Local, _router.Down(Ctrl, remote: true)); // auto-repeat after the switch
        Assert.Equal(KeyTarget.Local, _router.Up(Ctrl, remote: true));
    }

    [Fact]
    public void KeyHeldWhenControlLeaves_IsSwallowed()
    {
        Assert.Equal(KeyTarget.Remote, _router.Down(A, remote: true));

        _router.OnLeave(); // the client released everything

        Assert.Equal(KeyTarget.Swallow, _router.Down(A, remote: false)); // auto-repeat
        Assert.Equal(KeyTarget.Swallow, _router.Up(A, remote: false));

        // The next press is a fresh key and goes to the current side.
        Assert.Equal(KeyTarget.Local, _router.Down(A, remote: false));
    }

    [Fact]
    public void OnLeave_DoesNotAffectLocallyHeldKeys()
    {
        _router.Down(Ctrl, remote: false);

        _router.OnLeave();

        Assert.Equal(KeyTarget.Local, _router.Up(Ctrl, remote: false));
    }

    [Fact]
    public void ReleaseWithoutPress_GoesToCurrentSide()
    {
        // e.g. the key was already down when the hooks were installed.
        Assert.Equal(KeyTarget.Remote, _router.Up(A, remote: true));
        Assert.Equal(KeyTarget.Local, _router.Up(A, remote: false));
    }

    [Fact]
    public void Reset_ForgetsHeldKeys()
    {
        _router.Down(A, remote: true);

        _router.Reset();

        Assert.Equal(KeyTarget.Local, _router.Up(A, remote: false));
    }

    [Fact]
    public void OutOfRangeVirtualKey_GoesToCurrentSide()
    {
        Assert.Equal(KeyTarget.Remote, _router.Down(300, remote: true));
        Assert.Equal(KeyTarget.Local, _router.Up(300, remote: false));
    }
}
