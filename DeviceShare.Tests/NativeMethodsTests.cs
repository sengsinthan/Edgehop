using System.Runtime.InteropServices;
using static DeviceShare.Input.NativeMethods;

namespace DeviceShare.Tests;

/// <summary>Struct layouts must match Win32 exactly, or SendInput/hooks silently misbehave.</summary>
public sealed class NativeMethodsTests
{
    private static readonly bool Is64Bit = IntPtr.Size == 8;

    [Fact]
    public void Input_HasWin32Size()
    {
        Assert.Equal(Is64Bit ? 40 : 28, Marshal.SizeOf<INPUT>());
    }

    [Fact]
    public void MouseHookStruct_HasWin32Size()
    {
        Assert.Equal(Is64Bit ? 32 : 24, Marshal.SizeOf<MSLLHOOKSTRUCT>());
    }

    [Fact]
    public void KeyboardHookStruct_HasWin32Size()
    {
        Assert.Equal(Is64Bit ? 24 : 20, Marshal.SizeOf<KBDLLHOOKSTRUCT>());
    }

    [Fact]
    public void Msg_HasWin32Size()
    {
        Assert.Equal(Is64Bit ? 48 : 32, Marshal.SizeOf<MSG>());
    }

    [Fact]
    public void MonitorInfo_HasWin32Size()
    {
        Assert.Equal(40, Marshal.SizeOf<MONITORINFO>());
    }
}
