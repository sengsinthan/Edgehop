using System.Buffers.Binary;
using System.Text;
using Edgehop.Config;
using Edgehop.Input;
using Edgehop.Screens;

namespace Edgehop.Network;

public enum MessageType : byte
{
    Hello = 0x01,
    Reject = 0x02,
    PairConfirm = 0x03,
    Ping = 0x04,
    Pong = 0x05,
    ScreenInfo = 0x06,
    Enter = 0x10,
    Leave = 0x11,
    SessionLock = 0x12,
    MouseMove = 0x20,
    MouseButton = 0x21,
    MouseWheel = 0x22,
    Key = 0x30,
    Clipboard = 0x40,
}

public enum MouseButton : byte
{
    Left = 1,
    Right = 2,
    Middle = 3,
    X1 = 4,
    X2 = 5,
}

public enum RejectReason : byte
{
    Version = 1,
    NotPaired = 2,
    Role = 3,
    PairingCancelled = 4,
    Busy = 5,

    /// <summary>The server user disconnected this computer; the client keeps retrying until reconnected (v2).</summary>
    Disconnected = 6,
}

public abstract record Message(MessageType Type);

public sealed record HelloMessage(ushort Version, Guid DeviceId, DeviceRole Role, bool PeerPinned, string Name)
    : Message(MessageType.Hello);

public sealed record RejectMessage(RejectReason Reason) : Message(MessageType.Reject);

public sealed record PairConfirmMessage() : Message(MessageType.PairConfirm);

public sealed record PingMessage(long Timestamp) : Message(MessageType.Ping);

public sealed record PongMessage(long Timestamp) : Message(MessageType.Pong);

/// <summary>Client → server: the client's monitors in physical pixels, primary first.</summary>
public sealed record ScreenInfoMessage(IReadOnlyList<ScreenRect> Monitors) : Message(MessageType.ScreenInfo)
{
    public bool Equals(ScreenInfoMessage? other) => other is not null && Monitors.SequenceEqual(other.Monitors);

    public override int GetHashCode() => Monitors.Count;
}

/// <summary>
/// Server → client: control arrives; place the cursor at (X, Y) in client pixels. v4: the client sets
/// each lock key in <paramref name="Synced"/> to its state in <paramref name="Locks"/> (others are left alone).
/// </summary>
public sealed record EnterMessage(int X, int Y, LockKeys Locks = LockKeys.None, LockKeys Synced = LockKeys.None) : Message(MessageType.Enter);

/// <summary>Server → client: control leaves; release anything still held.</summary>
public sealed record LeaveMessage() : Message(MessageType.Leave);

/// <summary>Server → client (v4): the server's session locked. A client whose user opted in locks too.</summary>
public sealed record SessionLockMessage() : Message(MessageType.SessionLock);

/// <summary>Server → client: absolute cursor position in client pixels.</summary>
public sealed record MouseMoveMessage(int X, int Y) : Message(MessageType.MouseMove);

public sealed record MouseButtonMessage(MouseButton Button, bool Down) : Message(MessageType.MouseButton);

/// <summary>Wheel delta in Windows units (120 = one notch).</summary>
public sealed record MouseWheelMessage(short Delta, bool Horizontal) : Message(MessageType.MouseWheel);

/// <summary>
/// Server → client: a key press or release. The client injects the scan code so its own keyboard
/// layout decides the character; the virtual key is the fallback when there is no usable scan code.
/// </summary>
public sealed record KeyMessage(ushort VirtualKey, ushort ScanCode, bool Up, bool Extended) : Message(MessageType.Key);

public enum ClipboardFormat : byte
{
    /// <summary>UTF-8 text, up to <see cref="Protocol.MaxClipboardTextBytes"/>.</summary>
    Text = 1,

    /// <summary>A PNG image, up to <see cref="Protocol.MaxClipboardImageBytes"/>.</summary>
    Png = 2,
}

/// <summary>
/// Either direction (v4): one piece of a clipboard transfer. <paramref name="Data"/> goes at
/// <paramref name="Offset"/> in a <paramref name="TotalLength"/>-byte item; pieces of one transfer come in
/// order. Sent only by a computer that has clipboard sharing on, and applied only by one that has it on too.
/// </summary>
public sealed record ClipboardMessage(ClipboardFormat Format, uint TransferId, int TotalLength, int Offset, ReadOnlyMemory<byte> Data)
    : Message(MessageType.Clipboard)
{
    public bool Equals(ClipboardMessage? other) =>
        other is not null && Format == other.Format && TransferId == other.TransferId && TotalLength == other.TotalLength
        && Offset == other.Offset && Data.Span.SequenceEqual(other.Data.Span);

    public override int GetHashCode() => HashCode.Combine(Format, TransferId, Offset, Data.Length);
}

/// <summary>Malformed or unexpected data from the peer. The connection is always closed.</summary>
public sealed class ProtocolException(string message) : Exception(message);

/// <summary>
/// Wire format: [length u32][type u8][payload], little-endian. <c>length</c> covers type + payload.
/// See dev-plan.md §3.
/// </summary>
public static class Protocol
{
    public const ushort Version = 4; // v2: RejectReason.Disconnected; v3: Clipboard; v4: SessionLock, lock keys in Enter, chunked clipboard with images
    public const int HeaderSize = 4;
    public const int MaxFrameLength = 64 * 1024; // every frame, clipboard pieces included
    public const int MaxNameBytes = 64;

    /// <summary>Clipboard limits per item: text in UTF-8 bytes, images as PNG bytes.</summary>
    public const int MaxClipboardTextBytes = 1024 * 1024;
    public const int MaxClipboardImageBytes = 8 * 1024 * 1024;

    /// <summary>Data in one Clipboard frame. A large item goes in pieces, so input never waits behind more than one.</summary>
    public const int MaxClipboardChunk = 60 * 1024;

    /// <summary>Length prefix plus type: what a reader needs to validate a frame before reading the rest.</summary>
    public const int FrameHeaderSize = HeaderSize + 1;

    public const int MaxMonitors = 16;

    /// <summary>Largest frame any input or control message produces (ScreenInfo with the maximum monitors). Clipboard pieces are bigger.</summary>
    public const int MaxMessageSize = HeaderSize + 1 + 1 + MaxMonitors * MonitorSize;

    // format u8 + transfer ID u32 + total length u32 + offset u32
    private const int ClipboardFixedSize = 1 + 4 + 4 + 4;

    /// <summary>Largest Clipboard frame (a full piece).</summary>
    public const int MaxClipboardFrameSize = HeaderSize + 1 + ClipboardFixedSize + MaxClipboardChunk;

    // version u16 + deviceId 16 + role u8 + peerPinned u8 + nameLen u8
    private const int HelloFixedSize = 2 + 16 + 1 + 1 + 1;

    // Enter's lock byte: bits 0–1 the state, bits 4–5 which keys to set.
    private const int LockSyncShift = 4;

    // x, y, width, height as i32
    private const int MonitorSize = 16;

    // Sanity limits for monitor geometry from the peer.
    private const int MaxCoordinate = 100_000;
    private const int MaxMonitorSide = 32_767;

    internal static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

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
            ScreenInfoMessage screens => WriteScreenInfo(screens, payload),
            EnterMessage enter => WriteEnter(payload, enter),
            LeaveMessage => 0,
            SessionLockMessage => 0,
            MouseMoveMessage move => WritePoint(payload, move.X, move.Y),
            MouseButtonMessage button => WriteButton(payload, button),
            MouseWheelMessage wheel => WriteWheel(payload, wheel),
            KeyMessage key => WriteKey(payload, key),
            ClipboardMessage clipboard => WriteClipboard(clipboard, payload),
            _ => throw new ArgumentException($"Unsupported message {message.GetType().Name}.", nameof(message)),
        };

        destination[HeaderSize] = (byte)message.Type;
        BinaryPrimitives.WriteUInt32LittleEndian(destination, (uint)(1 + payloadLength));
        return HeaderSize + 1 + payloadLength;
    }

    /// <summary>
    /// Validates a frame's length prefix and returns the body length (type + payload), at most
    /// <see cref="MaxFrameLength"/> for every type.
    /// </summary>
    public static int ReadLength(ReadOnlySpan<byte> header)
    {
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length == 0 || length > MaxFrameLength)
            throw new ProtocolException($"Invalid frame length {length}.");
        return (int)length;
    }

    /// <summary>The size limit of a clipboard item in <paramref name="format"/>.</summary>
    public static int MaxClipboardBytes(ClipboardFormat format) => format == ClipboardFormat.Png ? MaxClipboardImageBytes : MaxClipboardTextBytes;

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
            MessageType.ScreenInfo => ReadScreenInfo(payload),
            MessageType.Enter => ReadEnter(Exact(payload, 9, "Enter")),
            MessageType.Leave => payload.IsEmpty ? new LeaveMessage() : throw new ProtocolException("Leave must have no payload."),
            MessageType.SessionLock => payload.IsEmpty ? new SessionLockMessage() : throw new ProtocolException("SessionLock must have no payload."),
            MessageType.MouseMove => ReadPoint(Exact(payload, 8, "MouseMove"), (x, y) => new MouseMoveMessage(x, y)),
            MessageType.MouseButton => new MouseButtonMessage(
                ReadEnum<MouseButton>(Exact(payload, 2, "MouseButton")[0], "mouse button"),
                ReadFlag(payload[1], "button state")),
            MessageType.MouseWheel => new MouseWheelMessage(
                BinaryPrimitives.ReadInt16LittleEndian(Exact(payload, 3, "MouseWheel")),
                ReadFlag(payload[2], "wheel direction")),
            MessageType.Key => ReadKey(Exact(payload, 5, "Key")),
            MessageType.Clipboard => ReadClipboard(payload),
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

    private static int WriteScreenInfo(ScreenInfoMessage message, Span<byte> payload)
    {
        var monitors = message.Monitors;
        if (monitors.Count is 0 or > MaxMonitors)
            throw new ArgumentException($"ScreenInfo needs 1 to {MaxMonitors} monitors.", nameof(message));

        payload[0] = (byte)monitors.Count;
        for (var i = 0; i < monitors.Count; i++)
        {
            var slot = payload.Slice(1 + i * MonitorSize, MonitorSize);
            BinaryPrimitives.WriteInt32LittleEndian(slot, monitors[i].X);
            BinaryPrimitives.WriteInt32LittleEndian(slot[4..], monitors[i].Y);
            BinaryPrimitives.WriteInt32LittleEndian(slot[8..], monitors[i].Width);
            BinaryPrimitives.WriteInt32LittleEndian(slot[12..], monitors[i].Height);
        }

        return 1 + monitors.Count * MonitorSize;
    }

    private static ScreenInfoMessage ReadScreenInfo(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty || payload[0] is 0 or > MaxMonitors)
            throw new ProtocolException($"ScreenInfo must list 1 to {MaxMonitors} monitors.");

        var count = payload[0];
        Exact(payload, 1 + count * MonitorSize, "ScreenInfo");

        var monitors = new ScreenRect[count];
        for (var i = 0; i < count; i++)
        {
            var slot = payload.Slice(1 + i * MonitorSize, MonitorSize);
            var rect = new ScreenRect(
                BinaryPrimitives.ReadInt32LittleEndian(slot),
                BinaryPrimitives.ReadInt32LittleEndian(slot[4..]),
                BinaryPrimitives.ReadInt32LittleEndian(slot[8..]),
                BinaryPrimitives.ReadInt32LittleEndian(slot[12..]));

            if (Math.Abs(rect.X) > MaxCoordinate || Math.Abs(rect.Y) > MaxCoordinate
                || rect.Width is < 1 or > MaxMonitorSide || rect.Height is < 1 or > MaxMonitorSide)
                throw new ProtocolException($"ScreenInfo has an invalid monitor {rect}.");

            monitors[i] = rect;
        }

        return new ScreenInfoMessage(monitors);
    }

    private static int WritePoint(Span<byte> payload, int x, int y)
    {
        BinaryPrimitives.WriteInt32LittleEndian(payload, x);
        BinaryPrimitives.WriteInt32LittleEndian(payload[4..], y);
        return 8;
    }

    private static Message ReadPoint(ReadOnlySpan<byte> payload, Func<int, int, Message> create) =>
        create(BinaryPrimitives.ReadInt32LittleEndian(payload), BinaryPrimitives.ReadInt32LittleEndian(payload[4..]));

    private static int WriteEnter(Span<byte> payload, EnterMessage enter)
    {
        WritePoint(payload, enter.X, enter.Y);
        payload[8] = (byte)((byte)(enter.Locks & enter.Synced & LockKeys.All) | ((byte)(enter.Synced & LockKeys.All) << LockSyncShift));
        return 9;
    }

    private static EnterMessage ReadEnter(ReadOnlySpan<byte> payload)
    {
        var flags = payload[8];
        var locks = (LockKeys)(flags & 0x0F);
        var synced = (LockKeys)(flags >> LockSyncShift);
        if ((locks & ~LockKeys.All) != 0 || (synced & ~LockKeys.All) != 0 || (locks & ~synced) != 0)
            throw new ProtocolException($"Invalid lock keys 0x{flags:X2} in Enter.");

        return new EnterMessage(BinaryPrimitives.ReadInt32LittleEndian(payload), BinaryPrimitives.ReadInt32LittleEndian(payload[4..]), locks, synced);
    }

    private static int WriteButton(Span<byte> payload, MouseButtonMessage message)
    {
        payload[0] = (byte)message.Button;
        payload[1] = message.Down ? (byte)1 : (byte)0;
        return 2;
    }

    private static int WriteWheel(Span<byte> payload, MouseWheelMessage message)
    {
        BinaryPrimitives.WriteInt16LittleEndian(payload, message.Delta);
        payload[2] = message.Horizontal ? (byte)1 : (byte)0;
        return 3;
    }

    // Key flags: bit 0 = key up, bit 1 = extended key.
    private const byte KeyUpFlag = 0x01;
    private const byte KeyExtendedFlag = 0x02;

    private static int WriteKey(Span<byte> payload, KeyMessage key)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(payload, key.VirtualKey);
        BinaryPrimitives.WriteUInt16LittleEndian(payload[2..], key.ScanCode);
        payload[4] = (byte)((key.Up ? KeyUpFlag : 0) | (key.Extended ? KeyExtendedFlag : 0));
        return 5;
    }

    private static KeyMessage ReadKey(ReadOnlySpan<byte> payload)
    {
        var vk = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        var scan = BinaryPrimitives.ReadUInt16LittleEndian(payload[2..]);
        var flags = payload[4];

        if (vk is 0 or > 254)
            throw new ProtocolException($"Invalid virtual key {vk}.");
        if (scan > 0xFF)
            throw new ProtocolException($"Invalid scan code {scan}.");
        if ((flags & ~(KeyUpFlag | KeyExtendedFlag)) != 0)
            throw new ProtocolException($"Invalid key flags {flags}.");

        return new KeyMessage(vk, scan, (flags & KeyUpFlag) != 0, (flags & KeyExtendedFlag) != 0);
    }

    private static int WriteClipboard(ClipboardMessage message, Span<byte> payload)
    {
        if (ClipboardError(message.Format, message.TotalLength, message.Offset, message.Data.Length) is { } error)
            throw new ArgumentException(error, nameof(message));

        payload[0] = (byte)message.Format;
        BinaryPrimitives.WriteUInt32LittleEndian(payload[1..], message.TransferId);
        BinaryPrimitives.WriteInt32LittleEndian(payload[5..], message.TotalLength);
        BinaryPrimitives.WriteInt32LittleEndian(payload[9..], message.Offset);
        message.Data.Span.CopyTo(payload[ClipboardFixedSize..]);
        return ClipboardFixedSize + message.Data.Length;
    }

    private static ClipboardMessage ReadClipboard(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < ClipboardFixedSize)
            throw new ProtocolException("Clipboard is too short.");

        var format = ReadEnum<ClipboardFormat>(payload[0], "clipboard format");
        var transferId = BinaryPrimitives.ReadUInt32LittleEndian(payload[1..]);
        var total = BinaryPrimitives.ReadInt32LittleEndian(payload[5..]);
        var offset = BinaryPrimitives.ReadInt32LittleEndian(payload[9..]);
        var data = payload[ClipboardFixedSize..];
        if (ClipboardError(format, total, offset, data.Length) is { } error)
            throw new ProtocolException(error);

        return new ClipboardMessage(format, transferId, total, offset, data.ToArray());
    }

    /// <summary>Why a clipboard piece is invalid, or null: a size within the format's limit, and data that fits in it.</summary>
    private static string? ClipboardError(ClipboardFormat format, int total, int offset, int length)
    {
        var max = MaxClipboardBytes(format);
        if (total < 1 || total > max)
            return $"Clipboard {format} must be 1 to {max} bytes, got {total}.";
        if (length < 1 || length > MaxClipboardChunk)
            return $"Clipboard piece must be 1 to {MaxClipboardChunk} bytes, got {length}.";
        if (offset < 0 || offset > total - length)
            return $"Clipboard piece at {offset} (+{length}) is outside {total} bytes.";
        return null;
    }

    private static bool ReadFlag(byte value, string name) => value switch
    {
        0 => false,
        1 => true,
        _ => throw new ProtocolException($"Invalid {name} {value}."),
    };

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
    internal static byte[] TruncateUtf8(string value, int maxBytes)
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
