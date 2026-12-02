using DeviceShare.Input;
using DeviceShare.Network;
using static DeviceShare.Input.NativeMethods;

namespace DeviceShare.Tests;

public sealed class InputInjectorTests
{
    [Fact]
    public void Key_WithScanCode_IsInjectedByScanCode()
    {
        var (vk, scan, flags) = InputInjector.BuildKeyInput(new KeyMessage(0x41, 0x1E, Up: false, Extended: false)); // A

        Assert.Equal(0, vk);
        Assert.Equal(0x1E, scan);
        Assert.Equal(KEYEVENTF_SCANCODE, flags);
    }

    [Fact]
    public void ExtendedKeyRelease_SetsExtendedAndKeyUp()
    {
        var (_, scan, flags) = InputInjector.BuildKeyInput(new KeyMessage(0xA3, 0x1D, Up: true, Extended: true)); // right Ctrl

        Assert.Equal(0x1D, scan);
        Assert.Equal(KEYEVENTF_SCANCODE | KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP, flags);
    }

    [Fact]
    public void Key_WithoutScanCode_FallsBackToVirtualKey()
    {
        var (vk, scan, flags) = InputInjector.BuildKeyInput(new KeyMessage(0xAF, 0, Up: false, Extended: true)); // volume up

        Assert.Equal(0xAF, vk);
        Assert.Equal(0, scan);
        Assert.Equal(KEYEVENTF_EXTENDEDKEY, flags);
    }

    [Fact]
    public void Pause_UsesVirtualKey_SoItDoesNotToggleNumLock()
    {
        var (vk, scan, flags) = InputInjector.BuildKeyInput(new KeyMessage(VK_PAUSE, 0x45, Up: false, Extended: false));

        Assert.Equal(VK_PAUSE, vk);
        Assert.Equal(0, scan);
        Assert.Equal(0u, flags);
    }

    [Fact]
    public void NumLock_UsesExtendedScanCode()
    {
        // The hook reports NumLock as scan 0x45 with the extended flag; injecting that gives NumLock.
        var (vk, scan, flags) = InputInjector.BuildKeyInput(new KeyMessage(0x90, 0x45, Up: false, Extended: true));

        Assert.Equal(0, vk);
        Assert.Equal(0x45, scan);
        Assert.Equal(KEYEVENTF_SCANCODE | KEYEVENTF_EXTENDEDKEY, flags);
    }
}
