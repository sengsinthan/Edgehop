using System.Text;

namespace Edgehop.Network;

/// <summary>One clipboard item as it travels: UTF-8 text or PNG bytes. <see cref="Data"/> is never modified.</summary>
public sealed class ClipboardContent
{
    public ClipboardContent(ClipboardFormat format, byte[] data)
    {
        Format = format;
        Data = data;
    }

    public ClipboardFormat Format { get; }

    public byte[] Data { get; }

    public static ClipboardContent FromText(string text) => new(ClipboardFormat.Text, Encoding.UTF8.GetBytes(text));

    /// <summary>The text, or null if this is an image or not valid UTF-8.</summary>
    public string? GetText()
    {
        if (Format != ClipboardFormat.Text)
            return null;

        try
        {
            return Protocol.StrictUtf8.GetString(Data);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}

/// <summary>
/// Sending side of one clipboard item: hands out its pieces in order, at most
/// <see cref="Protocol.MaxClipboardChunk"/> bytes each. Owned by one connection's send loop.
/// </summary>
internal sealed class OutgoingClipboard
{
    private static uint s_lastId;

    private readonly ClipboardContent _content;
    private int _offset;

    public OutgoingClipboard(ClipboardContent content)
    {
        _content = content;
        TransferId = Interlocked.Increment(ref s_lastId);
    }

    public uint TransferId { get; }

    public bool IsDone => _offset >= _content.Data.Length;

    /// <summary>The next piece, or null once everything was handed out.</summary>
    public ClipboardMessage? Next()
    {
        if (IsDone)
            return null;

        var length = Math.Min(Protocol.MaxClipboardChunk, _content.Data.Length - _offset);
        var message = new ClipboardMessage(_content.Format, TransferId, _content.Data.Length, _offset, _content.Data.AsMemory(_offset, length));
        _offset += length;
        return message;
    }
}

/// <summary>
/// Receiving side: puts the pieces of one transfer at a time back together. A piece that doesn't
/// continue the current transfer exactly (a gap, a different size or format, or a new transfer ID
/// that doesn't start at 0) drops what was collected; a new transfer starting at 0 replaces the old
/// one (the sender moved on to a newer copy). Sizes were already checked by <see cref="Protocol"/>.
/// One per connection, on its read thread.
/// </summary>
internal sealed class ClipboardAssembler
{
    private byte[]? _buffer;
    private ClipboardFormat _format;
    private uint _transferId;
    private int _received;

    /// <summary>Adds a piece. Returns the whole item once its last piece arrived, otherwise null.</summary>
    public ClipboardContent? Add(ClipboardMessage piece)
    {
        if (piece.Offset == 0)
        {
            _buffer = new byte[piece.TotalLength];
            _format = piece.Format;
            _transferId = piece.TransferId;
            _received = 0;
        }
        else if (_buffer is null || piece.TransferId != _transferId || piece.Format != _format
                 || piece.TotalLength != _buffer.Length || piece.Offset != _received)
        {
            Drop();
            return null;
        }

        piece.Data.Span.CopyTo(_buffer.AsSpan(_received));
        _received += piece.Data.Length;
        if (_received < _buffer.Length)
            return null;

        var content = new ClipboardContent(_format, _buffer);
        Drop();
        return content;
    }

    /// <summary>A transfer is partly received.</summary>
    public bool IsCollecting => _buffer is not null;

    private void Drop()
    {
        _buffer = null;
        _received = 0;
    }
}
