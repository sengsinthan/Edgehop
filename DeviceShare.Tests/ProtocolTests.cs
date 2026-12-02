using System.Buffers.Binary;
using DeviceShare.Config;
using DeviceShare.Network;
using DeviceShare.Screens;

namespace DeviceShare.Tests;

public sealed class ProtocolTests
{
    public static TheoryData<Message> AllMessages() =>
    [
        new HelloMessage(Protocol.Version, Guid.NewGuid(), DeviceRole.Client, true, "DESK-PC"),
        new HelloMessage(Protocol.Version, Guid.NewGuid(), DeviceRole.Server, false, ""),
        new RejectMessage(RejectReason.NotPaired),
        new RejectMessage(RejectReason.Busy),
        new RejectMessage(RejectReason.Disconnected),
        new PairConfirmMessage(),
        new PingMessage(long.MaxValue),
        new PongMessage(-1),
        new ScreenInfoMessage([new ScreenRect(0, 0, 1920, 1080), new ScreenRect(-2560, -200, 2560, 1440)]),
        new ScreenInfoMessage(Enumerable.Range(0, Protocol.MaxMonitors).Select(i => new ScreenRect(i * 100, 0, 100, 100)).ToList()),
        new EnterMessage(-1920, 540),
        new LeaveMessage(),
        new MouseMoveMessage(int.MaxValue, int.MinValue),
        new MouseButtonMessage(MouseButton.Left, true),
        new MouseButtonMessage(MouseButton.X2, false),
        new MouseWheelMessage(-120, false),
        new MouseWheelMessage(240, true),
        new KeyMessage(0x41, 0x1E, Up: false, Extended: false),
        new KeyMessage(0xA3, 0x1D, Up: true, Extended: true),
        new KeyMessage(0xE8, 0, Up: true, Extended: false),
        new ClipboardMessage("héllo\r\n\tworld 🙂"),
    ];

    [Theory]
    [MemberData(nameof(AllMessages))]
    public void Write_ThenRead_RoundTrips(Message message)
    {
        var buffer = new byte[Protocol.MaxMessageSize];

        var written = Protocol.Write(message, buffer);
        var length = Protocol.ReadLength(buffer);

        Assert.Equal(written, Protocol.HeaderSize + length);
        Assert.Equal(message, Protocol.Read(buffer.AsSpan(Protocol.HeaderSize, length)));
    }

    [Fact]
    public void Hello_LongName_IsTruncatedWithoutSplittingCharacters()
    {
        var name = new string('é', 40); // 2 bytes each = 80 bytes
        var hello = new HelloMessage(Protocol.Version, Guid.NewGuid(), DeviceRole.Client, false, name);

        var decoded = (HelloMessage)RoundTrip(hello);

        Assert.Equal(new string('é', Protocol.MaxNameBytes / 2), decoded.Name);
    }

    [Fact]
    public void Hello_OtherVersion_DecodesVersionOnly()
    {
        var body = new byte[] { (byte)MessageType.Hello, 0x09, 0x00, 0xFF, 0xFF };

        var hello = Assert.IsType<HelloMessage>(Protocol.Read(body));

        Assert.Equal(9, hello.Version);
    }

    [Theory]
    [InlineData(0u, MessageType.Key)]
    [InlineData(Protocol.MaxFrameLength + 1u, MessageType.Key)]
    [InlineData(Protocol.MaxFrameLength + 1u, MessageType.ScreenInfo)]
    [InlineData(uint.MaxValue, MessageType.Key)]
    [InlineData(0u, MessageType.Clipboard)]
    [InlineData(Protocol.MaxClipboardFrameLength + 1u, MessageType.Clipboard)]
    [InlineData(uint.MaxValue, MessageType.Clipboard)]
    public void ReadLength_RejectsInvalidLengths(uint length, MessageType type)
    {
        Assert.Throws<ProtocolException>(() => Protocol.ReadLength(Header(length, type)));
    }

    [Fact]
    public void ReadLength_OnlyClipboardMayExceedTheRegularLimit()
    {
        Assert.Equal(Protocol.MaxClipboardFrameLength, Protocol.ReadLength(Header(Protocol.MaxClipboardFrameLength, MessageType.Clipboard)));
        Assert.Equal(Protocol.MaxFrameLength, Protocol.ReadLength(Header(Protocol.MaxFrameLength, MessageType.Key)));
    }

    [Fact]
    public void Clipboard_LargestText_RoundTrips()
    {
        var text = string.Concat(Enumerable.Repeat("é", Protocol.MaxClipboardBytes / 2)); // exactly 1 MB of UTF-8
        var message = new ClipboardMessage(text);
        var buffer = new byte[Protocol.GetFrameSize(message)];

        var written = Protocol.Write(message, buffer);

        Assert.Equal(buffer.Length, written);
        var length = Protocol.ReadLength(buffer);
        Assert.Equal(Protocol.MaxClipboardFrameLength, length);
        Assert.Equal(message, Protocol.Read(buffer.AsSpan(Protocol.HeaderSize, length)));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)] // stands for one byte over the limit
    public void Clipboard_EmptyOrTooLongText_IsNotWritten(string? text)
    {
        var message = new ClipboardMessage(text ?? new string('x', Protocol.MaxClipboardBytes + 1));
        var buffer = new byte[Protocol.MaxClipboardFrameLength + 16];

        Assert.Throws<ArgumentException>(() => Protocol.Write(message, buffer));
    }

    private static byte[] Header(uint length, MessageType type)
    {
        var header = new byte[Protocol.FrameHeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header, length);
        header[Protocol.HeaderSize] = (byte)type;
        return header;
    }

    [Theory]
    [InlineData(new byte[] { 0x7F })]                                  // unknown type
    [InlineData(new byte[] { (byte)MessageType.Ping, 1, 2, 3 })]      // short Ping
    [InlineData(new byte[] { (byte)MessageType.Reject })]              // missing reason
    [InlineData(new byte[] { (byte)MessageType.Reject, 0 })]           // undefined reason
    [InlineData(new byte[] { (byte)MessageType.Reject, 7 })]           // undefined reason
    [InlineData(new byte[] { (byte)MessageType.Reject, 1, 1 })]        // trailing byte
    [InlineData(new byte[] { (byte)MessageType.PairConfirm, 0 })]      // unexpected payload
    [InlineData(new byte[] { (byte)MessageType.Hello, 1 })]            // truncated version
    [InlineData(new byte[] { (byte)MessageType.Hello, 3, 0, 1, 2 })]   // truncated v3 (current) Hello
    [InlineData(new byte[] { (byte)MessageType.ScreenInfo })]          // missing count
    [InlineData(new byte[] { (byte)MessageType.ScreenInfo, 0 })]       // zero monitors
    [InlineData(new byte[] { (byte)MessageType.ScreenInfo, 17 })]      // too many monitors
    [InlineData(new byte[] { (byte)MessageType.ScreenInfo, 1, 0, 0 })] // truncated monitor
    [InlineData(new byte[] { (byte)MessageType.Enter, 1, 2, 3 })]      // short Enter
    [InlineData(new byte[] { (byte)MessageType.Leave, 0 })]            // unexpected payload
    [InlineData(new byte[] { (byte)MessageType.MouseMove, 0, 0, 0, 0, 0, 0, 0 })]
    [InlineData(new byte[] { (byte)MessageType.MouseButton, 0, 1 })]   // undefined button
    [InlineData(new byte[] { (byte)MessageType.MouseButton, 6, 1 })]   // undefined button
    [InlineData(new byte[] { (byte)MessageType.MouseButton, 1, 2 })]   // invalid down flag
    [InlineData(new byte[] { (byte)MessageType.MouseWheel, 120, 0, 2 })] // invalid direction
    [InlineData(new byte[] { (byte)MessageType.MouseWheel, 120, 0 })]  // short wheel
    [InlineData(new byte[] { (byte)MessageType.Key, 0x41, 0, 0x1E, 0 })]       // short key
    [InlineData(new byte[] { (byte)MessageType.Key, 0, 0, 0x1E, 0, 0 })]       // virtual key 0
    [InlineData(new byte[] { (byte)MessageType.Key, 0xFF, 0, 0x1E, 0, 0 })]    // virtual key 255
    [InlineData(new byte[] { (byte)MessageType.Key, 0x41, 1, 0x1E, 0, 0 })]    // virtual key > 255
    [InlineData(new byte[] { (byte)MessageType.Key, 0x41, 0, 0x00, 1, 0 })]    // scan code > 0xFF
    [InlineData(new byte[] { (byte)MessageType.Key, 0x41, 0, 0x1E, 0, 4 })]    // unknown flag
    [InlineData(new byte[] { (byte)MessageType.Clipboard })]                  // empty clipboard text
    [InlineData(new byte[] { (byte)MessageType.Clipboard, 0x41, 0xC3 })]      // clipboard: truncated UTF-8
    [InlineData(new byte[] { (byte)MessageType.Clipboard, 0xFF })]            // clipboard: invalid UTF-8
    public void Read_RejectsMalformedBodies(byte[] body)
    {
        Assert.Throws<ProtocolException>(() => Protocol.Read(body));
    }

    [Fact]
    public void Read_RejectsEmptyBody()
    {
        Assert.Throws<ProtocolException>(() => Protocol.Read([]));
    }

    [Theory]
    [InlineData(18, 0)]    // role 0
    [InlineData(18, 9)]    // role 9
    [InlineData(19, 2)]    // pinned flag 2
    [InlineData(20, 65)]   // name length > max
    [InlineData(20, 3)]    // name length doesn't match payload
    public void Read_RejectsInvalidHelloFields(int payloadOffset, byte value)
    {
        var body = HelloBody(name: "AB");
        body[1 + payloadOffset] = value;

        Assert.Throws<ProtocolException>(() => Protocol.Read(body));
    }

    [Fact]
    public void Read_RejectsHelloWithEmptyDeviceId()
    {
        var body = HelloBody(name: "AB");
        Array.Clear(body, 1 + 2, 16);

        Assert.Throws<ProtocolException>(() => Protocol.Read(body));
    }

    [Fact]
    public void Read_RejectsHelloWithInvalidUtf8Name()
    {
        var body = HelloBody(name: "AB");
        body[^1] = 0xFF;

        Assert.Throws<ProtocolException>(() => Protocol.Read(body));
    }

    [Theory]
    [InlineData(0, 0, 0, 1080)]          // zero width
    [InlineData(0, 0, 1920, -1)]         // negative height
    [InlineData(0, 0, 40000, 1080)]      // absurd width
    [InlineData(200_000, 0, 1920, 1080)] // absurd position
    public void Read_RejectsInvalidMonitorGeometry(int x, int y, int width, int height)
    {
        var body = new byte[2 + 16];
        body[0] = (byte)MessageType.ScreenInfo;
        body[1] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(2), x);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(6), y);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(10), width);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(14), height);

        Assert.Throws<ProtocolException>(() => Protocol.Read(body));
    }

    private static Message RoundTrip(Message message)
    {
        var buffer = new byte[Protocol.MaxMessageSize];
        Protocol.Write(message, buffer);
        return Protocol.Read(buffer.AsSpan(Protocol.HeaderSize, Protocol.ReadLength(buffer)));
    }

    private static byte[] HelloBody(string name)
    {
        var buffer = new byte[Protocol.MaxMessageSize];
        var written = Protocol.Write(new HelloMessage(Protocol.Version, Guid.NewGuid(), DeviceRole.Client, false, name), buffer);
        return buffer[Protocol.HeaderSize..written];
    }
}
