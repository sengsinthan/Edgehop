using System.Buffers.Binary;
using System.Text;
using DeviceShare.Config;

namespace DeviceShare.Network;

public enum MessageType : byte
{
    Hello = 0x01,
    Reject = 0x02,
    PairConfirm = 0x03,
    Ping = 0x04,
    Pong = 0x05,
}

public enum RejectReason : byte
{
    Version = 1,
    NotPaired = 2,
    Role = 3,
    PairingCancelled = 4,
    Busy = 5,
}

public abstract record Message(MessageType Type);

public sealed record HelloMessage(ushort Version, Guid DeviceId, DeviceRole Role, bool PeerPinned, string Name)
    : Message(MessageType.Hello);

public sealed record RejectMessage(RejectReason Reason) : Message(MessageType.Reject);

public sealed record PairConfirmMessage() : Message(MessageType.PairConfirm);

public sealed record PingMessage(long Timestamp) : Message(MessageType.Ping);

public sealed record PongMessage(long Timestamp) : Message(MessageType.Pong);

/// <summary>Malformed or unexpected data from the peer. The connection is always closed.</summary>
public sealed class ProtocolException(string message) : Exception(message);

/// <summary>
/// Wire format: [length u32][type u8][payload], little-endian. <c>length</c> covers type + payload.
/// See dev-plan.md §3.
/// </summary>
public static class Protocol
{
    public const ushort Version = 1;
    public const int HeaderSize = 4;
    public const int MaxFrameLength = 64 * 1024;
    public const int MaxNameBytes = 64;

    /// <summary>Largest frame any current message produces (Hello with a max-length name).</summary>
    public const int MaxMessageSize = HeaderSize + 1 + HelloFixedSize + MaxNameBytes;

    // version u16 + deviceId 16 + role u8 + peerPinned u8 + nameLen u8
    private const int HelloFixedSize = 2 + 16 + 1 + 1 + 1;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Writes a complete frame (length prefix included). Returns the number of bytes written.</summary>
    public static int Write(Message message, Span<byte> destination)
    {
        var payload = destination[(HeaderSize + 1)..];
        var payloadLength = message switch
        {
            HelloMessage hello => WriteHello(hello, payload),
            RejectMessage reject => WriteByte(payload, (byte)reject.Reason),
            PairConfirmMessage => 0,
            PingMessage ping => WriteInt64(payload, ping.Timestamp),
            PongMessage pong => WriteInt64(payload, pong.Timestamp),
            _ => throw new ArgumentException($"Unsupported message {message.GetType().Name}.", nameof(message)),
        };

        destination[HeaderSize] = (byte)message.Type;
        BinaryPrimitives.WriteUInt32LittleEndian(destination, (uint)(1 + payloadLength));
        return HeaderSize + 1 + payloadLength;
    }

    /// <summary>Validates the 4-byte length prefix and returns the body length (type + payload).</summary>
    public static int ReadLength(ReadOnlySpan<byte> header)
    {
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length is 0 or > MaxFrameLength)
            throw new ProtocolException($"Invalid frame length {length}.");
        return (int)length;
    }

    /// <summary>Decodes a frame body (type + payload). Throws <see cref="ProtocolException"/> on anything invalid.</summary>
    public static Message Read(ReadOnlySpan<byte> body)
    {
        if (body.IsEmpty)
            throw new ProtocolException("Empty frame.");

        var payload = body[1..];
        return (MessageType)body[0] switch
        {
            MessageType.Hello => ReadHello(payload),
            MessageType.Reject => new RejectMessage(ReadEnum<RejectReason>(Exact(payload, 1, "Reject")[0], "reject reason")),
            MessageType.PairConfirm => payload.IsEmpty ? new PairConfirmMessage() : throw new ProtocolException("PairConfirm must have no payload."),
            MessageType.Ping => new PingMessage(BinaryPrimitives.ReadInt64LittleEndian(Exact(payload, 8, "Ping"))),
            MessageType.Pong => new PongMessage(BinaryPrimitives.ReadInt64LittleEndian(Exact(payload, 8, "Pong"))),
            var type => throw new ProtocolException($"Unknown message type 0x{(byte)type:X2}."),
        };
    }

    private static int WriteHello(HelloMessage hello, Span<byte> payload)
    {
        var name = TruncateUtf8(hello.Name, MaxNameBytes);

        BinaryPrimitives.WriteUInt16LittleEndian(payload, hello.Version);
        hello.DeviceId.TryWriteBytes(payload[2..18]);
        payload[18] = (byte)hello.Role;
        payload[19] = hello.PeerPinned ? (byte)1 : (byte)0;
        payload[20] = (byte)name.Length;
        name.CopyTo(payload[HelloFixedSize..]);
        return HelloFixedSize + name.Length;
    }

    /// <summary>
    /// Only the leading version field is guaranteed across protocol versions. For a different
    /// version the rest is not parsed, so the caller can reject it with a clear reason.
    /// </summary>
    private static HelloMessage ReadHello(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 2)
            throw new ProtocolException("Hello is too short.");

        var version = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        if (version != Version)
            return new HelloMessage(version, Guid.Empty, default, false, "");

        if (payload.Length < HelloFixedSize)
            throw new ProtocolException("Hello is too short.");

        var deviceId = new Guid(payload[2..18]);
        if (deviceId == Guid.Empty)
            throw new ProtocolException("Hello has an empty device ID.");

        var role = ReadEnum<DeviceRole>(payload[18], "role");
        var pinned = payload[19] switch
        {
            0 => false,
            1 => true,
            _ => throw new ProtocolException("Hello has an invalid pinned flag."),
        };

        var nameLength = payload[20];
        if (nameLength > MaxNameBytes || payload.Length != HelloFixedSize + nameLength)
            throw new ProtocolException("Hello has an invalid name length.");

        string name;
        try
        {
            name = StrictUtf8.GetString(payload.Slice(HelloFixedSize, nameLength));
        }
        catch (DecoderFallbackException)
        {
            throw new ProtocolException("Hello name is not valid UTF-8.");
        }

        return new HelloMessage(version, deviceId, role, pinned, name);
    }

    private static ReadOnlySpan<byte> Exact(ReadOnlySpan<byte> payload, int length, string name) =>
        payload.Length == length ? payload : throw new ProtocolException($"{name} payload must be {length} bytes, got {payload.Length}.");

    private static T ReadEnum<T>(byte value, string name) where T : struct, Enum
    {
        var result = (T)Enum.ToObject(typeof(T), value);
        return Enum.IsDefined(result) ? result : throw new ProtocolException($"Invalid {name} {value}.");
    }

    private static int WriteByte(Span<byte> payload, byte value)
    {
        payload[0] = value;
        return 1;
    }

    private static int WriteInt64(Span<byte> payload, long value)
    {
        BinaryPrimitives.WriteInt64LittleEndian(payload, value);
        return 8;
    }

    /// <summary>UTF-8 bytes of <paramref name="value"/>, cut to at most <paramref name="maxBytes"/> without splitting a character.</summary>
    private static byte[] TruncateUtf8(string value, int maxBytes)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length <= maxBytes)
            return bytes;

        var length = maxBytes;
        while (length > 0 && (bytes[length] & 0xC0) == 0x80) // step back off continuation bytes
            length--;
        return bytes[..length];
    }
}
