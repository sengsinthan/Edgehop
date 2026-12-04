using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Edgehop.Config;
using Edgehop.Logging;
using Edgehop.Network;

namespace Edgehop.UI;

public enum ClipboardDecision
{
    Ignore,
    Send,
    TooLarge,
}

/// <summary>
/// Decides what clipboard content to send and to apply. Remembers the last item synced in either
/// direction (text itself, an image by the SHA-256 of its PNG), so writing a received item (which
/// raises a clipboard change here too) is never sent back, and the same item isn't sent twice.
/// </summary>
internal sealed class ClipboardFilter
{
    private string? _last;

    /// <summary>The local clipboard changed to <paramref name="text"/> (null if it holds no text).</summary>
    public ClipboardDecision OnLocalChange(string? text) =>
        string.IsNullOrEmpty(text) ? OnLocalChange((ClipboardContent?)null) : OnLocalChange(ClipboardContent.FromText(text));

    /// <summary>The local clipboard changed to <paramref name="content"/> (null if it holds nothing to share).</summary>
    public ClipboardDecision OnLocalChange(ClipboardContent? content)
    {
        if (content is null || content.Data.Length == 0)
        {
            _last = null; // something else was copied: the next received item is new again
            return ClipboardDecision.Ignore;
        }

        var key = KeyOf(content);
        if (key == _last)
            return ClipboardDecision.Ignore;

        _last = key; // also when too large: warn once, not on every change notification
        return content.Data.Length > Protocol.MaxClipboardBytes(content.Format) ? ClipboardDecision.TooLarge : ClipboardDecision.Send;
    }

    /// <summary>Text arrived from another computer. Returns whether to put it on the local clipboard.</summary>
    public bool OnReceived(string text) => text.Length > 0 && OnReceived(ClipboardContent.FromText(text));

    /// <summary>An item arrived from another computer. Returns whether to put it on the local clipboard.</summary>
    public bool OnReceived(ClipboardContent content)
    {
        var key = KeyOf(content);
        if (content.Data.Length == 0 || key == _last)
            return false;

        _last = key;
        return true;
    }

    /// <summary>Writing a received item failed: the clipboard didn't change, so don't treat it as synced.</summary>
    public void Forget() => _last = null;

    private static string KeyOf(ClipboardContent content) => content.Format == ClipboardFormat.Text
        ? "t:" + (content.GetText() ?? Convert.ToHexString(SHA256.HashData(content.Data)))
        : "i:" + Convert.ToHexString(SHA256.HashData(content.Data));
}

/// <summary>PNG helpers for clipboard images (no dependency beyond WPF's own codecs).</summary>
internal static class PngData
{
    private static ReadOnlySpan<byte> Signature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Images with more pixels than this aren't put on the clipboard (a small PNG can unpack to gigabytes).</summary>
    public const long MaxPixels = 64L * 1024 * 1024;

    /// <summary>
    /// The PNG in <paramref name="data"/> up to the end of its IEND chunk, or null if it isn't one.
    /// Clipboard memory can be longer than what was put there, so an image read back after writing it
    /// would otherwise hash differently and be sent back.
    /// </summary>
    public static byte[]? Trim(byte[] data)
    {
        if (data.Length < Signature.Length || !data.AsSpan(0, Signature.Length).SequenceEqual(Signature))
            return null;

        var position = Signature.Length;
        while (position <= data.Length - 12) // length, type, (data), CRC
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position));
            if (length > int.MaxValue || position + 12L + length > data.Length)
                return null;

            var isEnd = data.AsSpan(position + 4, 4).SequenceEqual("IEND"u8);
            position += 12 + (int)length;
            if (isEnd)
                return position == data.Length ? data : data[..position];
        }

        return null;
    }

    public static byte[] Encode(BitmapSource image)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}

/// <summary>
/// Clipboard sharing (opt-in, <see cref="AppConfig.ShareClipboard"/>): text, and images as PNG
/// (<see cref="AppConfig.ShareClipboardImages"/>). Listens for clipboard changes with
/// <c>AddClipboardFormatListener</c> on a message-only window and sends new content to the connected
/// computers; puts content received from them on the clipboard. The server also passes a client's
/// content on to its other clients. UI thread only (the clipboard needs an STA thread).
/// </summary>
public sealed partial class ClipboardSync : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private const string PngFormat = "PNG"; // the registered format browsers, Office and the Snipping Tool use
    private static readonly nint HWND_MESSAGE = -3;

    private readonly ConfigurationManager _configuration;
    private readonly ConnectionManager _connections;
    private readonly Dispatcher _dispatcher;
    private readonly ClipboardFilter _filter = new();
    private HwndSource? _window;
    private int _changes; // counts clipboard changes, so a slow image encode doesn't send an outdated copy

    public ClipboardSync(ConfigurationManager configuration, ConnectionManager connections, Dispatcher dispatcher)
    {
        _configuration = configuration;
        _connections = connections;
        _dispatcher = dispatcher;
    }

    /// <summary>Raised on the UI thread with a short message for the user.</summary>
    public event Action<string>? Notice;

    public void Start()
    {
        _window = new HwndSource(new HwndSourceParameters("Edgehop clipboard") { ParentWindow = HWND_MESSAGE, WindowStyle = 0 });
        _window.AddHook(WndProc);
        if (!AddClipboardFormatListener(_window.Handle))
            Log.Warn($"Listening for clipboard changes failed (error {Marshal.GetLastPInvokeError()}).");

        _connections.ClipboardReceived += OnReceived;
    }

    public void Dispose()
    {
        _connections.ClipboardReceived -= OnReceived;
        if (_window is not null)
        {
            RemoveClipboardFormatListener(_window.Handle);
            _window.Dispose();
            _window = null;
        }
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE)
        {
            _ = OnLocalChangeAsync();
            handled = true;
        }

        return 0;
    }

    private async Task OnLocalChangeAsync()
    {
        var change = ++_changes;
        var config = _configuration.Config;
        if (!config.ShareClipboard)
            return;

        try
        {
            ClipboardContent? content;
            if (ReadText() is { Length: > 0 } text)
            {
                content = ClipboardContent.FromText(text);
            }
            else if (!config.ShareClipboardImages)
            {
                content = null;
            }
            else if (ReadPng() is { } png)
            {
                content = new ClipboardContent(ClipboardFormat.Png, png);
            }
            else if (ReadBitmap() is { } bitmap)
            {
                // A screenshot (Print Screen) is only a bitmap: encode it off the UI thread.
                var encoded = await Task.Run(() => PngData.Encode(bitmap));
                if (change != _changes)
                    return; // copied again meanwhile; that change handles it
                content = new ClipboardContent(ClipboardFormat.Png, encoded);
            }
            else
            {
                content = null;
            }

            switch (_filter.OnLocalChange(content))
            {
                case ClipboardDecision.Send:
                    _connections.SendClipboard(content!);
                    break;
                case ClipboardDecision.TooLarge when content!.Format == ClipboardFormat.Text:
                    Log.Info("Copied text is over 1 MB: not shared.");
                    Notice?.Invoke("The copied text is over 1 MB, so it wasn't shared.");
                    break;
                case ClipboardDecision.TooLarge:
                    Log.Info($"Copied image is {content!.Data.Length / (1024 * 1024)} MB as PNG: not shared.");
                    Notice?.Invoke("The copied image is over 8 MB, so it wasn't shared.");
                    break;
            }
        }
        catch (Exception ex) when (ex is ExternalException or IOException or NotSupportedException or InvalidOperationException or ArgumentException or OutOfMemoryException)
        {
            Log.Warn("Reading the clipboard failed", ex);
        }
    }

    /// <summary>On a network thread: hand over to the UI thread, which owns the clipboard.</summary>
    private void OnReceived(Guid from, ClipboardContent content) => _dispatcher.InvokeAsync(() =>
    {
        var config = _configuration.Config;
        if (!config.ShareClipboard || (content.Format == ClipboardFormat.Png && !config.ShareClipboardImages) || !_filter.OnReceived(content))
            return;

        if (!Write(content))
        {
            _filter.Forget();
            return;
        }

        // Star topology: clients only talk to the server, which passes the item on.
        if (config.Role == DeviceRole.Server)
            _connections.SendClipboard(content, except: from);
    });

    /// <summary>The clipboard's text, or null if it holds none. Retries briefly while another app has it open.</summary>
    private static string? ReadText() =>
        Retry(() => Clipboard.ContainsText(TextDataFormat.UnicodeText) ? Clipboard.GetText(TextDataFormat.UnicodeText) : null);

    /// <summary>The PNG another program put on the clipboard, trimmed to the image itself, or null.</summary>
    private static byte[]? ReadPng() => Retry(() =>
    {
        if (!Clipboard.ContainsData(PngFormat))
            return null;

        var data = Clipboard.GetData(PngFormat) switch
        {
            MemoryStream memory => memory.ToArray(),
            Stream stream => ReadAll(stream),
            byte[] bytes => bytes,
            _ => null,
        };
        return data is null ? null : PngData.Trim(data);
    });

    /// <summary>A bitmap on the clipboard (e.g. from Print Screen), frozen so another thread can encode it, or null.</summary>
    private static BitmapSource? ReadBitmap() => Retry(() =>
    {
        if (!Clipboard.ContainsImage() || Clipboard.GetImage() is not { } image)
            return null;
        image.Freeze();
        return image;
    });

    private static T? Retry<T>(Func<T?> read) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return read();
            }
            catch (ExternalException ex) when (attempt < 5)
            {
                Log.Info($"Clipboard busy (attempt {attempt}): {ex.Message}");
                Thread.Sleep(20);
            }
        }
    }

    private static byte[] ReadAll(Stream stream)
    {
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private bool Write(ClipboardContent content)
    {
        try
        {
            if (content.Format == ClipboardFormat.Text)
            {
                if (content.GetText() is not { Length: > 0 } text)
                    return false;
                Clipboard.SetDataObject(text, copy: true); // WPF retries while another app has the clipboard open
                return true;
            }

            // Both the PNG itself (keeps transparency) and a bitmap, so every program can paste it.
            var frame = BitmapDecoder.Create(new MemoryStream(content.Data), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.Default).Frames[0];
            if ((long)frame.PixelWidth * frame.PixelHeight > PngData.MaxPixels)
            {
                Log.Info($"Received image is {frame.PixelWidth}×{frame.PixelHeight} pixels: too large to paste, ignored.");
                return false;
            }

            var data = new DataObject();
            data.SetData(PngFormat, new MemoryStream(content.Data), autoConvert: false);
            data.SetImage(frame);
            Clipboard.SetDataObject(data, copy: true);
            return true;
        }
        catch (Exception ex) when (ex is ExternalException or IOException or NotSupportedException or InvalidOperationException or ArgumentException or FileFormatException or OutOfMemoryException)
        {
            Log.Warn("Writing the clipboard failed", ex);
            return false;
        }
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AddClipboardFormatListener(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveClipboardFormatListener(nint hwnd);
}
