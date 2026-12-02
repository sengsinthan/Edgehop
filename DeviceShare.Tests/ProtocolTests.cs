using System.Buffers.Binary;
using DeviceShare.Config;
using DeviceShare.Network;

namespace DeviceShare.Tests;

public sealed class ProtocolTests
{
    public static TheoryData<Message> AllMessages() =>
    [
        new HelloMessage(Protocol.Version, Guid.NewGuid(), DeviceRole.Client, true, "DESK-PC"),
        new HelloMessage(Protocol.Version, Guid.NewGuid(), DeviceRole.Server, false, ""),
        new RejectMessage(RejectReason.NotPaired),
        new RejectMessage(RejectReason.Busy),
        new PairConfirmMessage(),
        new PingMessage(long.MaxValue),
        new PongMessage(-1),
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
        var body = new byte[] { (byte)MessageType.Hello, 0x02, 0x00, 0xFF, 0xFF };

        var hello = Assert.IsType<HelloMessage>(Protocol.Read(body));

        Assert.Equal(2, hello.Version);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(Protocol.MaxFrameLength + 1u)]
    [InlineData(uint.MaxValue)]
    public void ReadLength_RejectsInvalidLengths(uint length)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, length);

        Assert.Throws<ProtocolException>(() => Protocol.ReadLength(header));
    }

    [Theory]
    [InlineData(new byte[] { 0x7F })]                                  // unknown type
    [InlineData(new byte[] { (byte)MessageType.Ping, 1, 2, 3 })]      // short Ping
    [InlineData(new byte[] { (byte)MessageType.Reject })]              // missing reason
    [InlineData(new byte[] { (byte)MessageType.Reject, 0 })]           // undefined reason
    [InlineData(new byte[] { (byte)MessageType.Reject, 1, 1 })]        // trailing byte
    [InlineData(new byte[] { (byte)MessageType.PairConfirm, 0 })]      // unexpected payload
    [InlineData(new byte[] { (byte)MessageType.Hello, 1 })]            // truncated version
    [InlineData(new byte[] { (byte)MessageType.Hello, 1, 0, 1, 2 })]   // truncated v1 Hello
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
