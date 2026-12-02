using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using DeviceShare.Config;
using DeviceShare.Logging;
using DeviceShare.Network;

namespace DeviceShare.UI;

public enum ClipboardDecision
{
    Ignore,
    Send,
    TooLarge,
}

/// <summary>
/// Decides what clipboard text to send and to apply. Remembers the last text synced in either
/// direction, so writing received text (which raises a clipboard change here too) is never sent
/// back, and the same text isn't sent twice.
/// </summary>
internal sealed class ClipboardFilter
{
    private string? _last;

    /// <summary>The local clipboard changed to <paramref name="text"/> (null if it holds no text).</summary>
    public ClipboardDecision OnLocalChange(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            _last = null; // e.g. an image: the next received text is new again
            return ClipboardDecision.Ignore;
        }

        if (text == _last)
            return ClipboardDecision.Ignore;

        _last = text; // also when too large: warn once, not on every change notification
        return Encoding.UTF8.GetByteCount(text) > Protocol.MaxClipboardBytes ? ClipboardDecision.TooLarge : ClipboardDecision.Send;
    }

    /// <summary>Text arrived from another computer. Returns whether to put it on the local clipboard.</summary>
    public bool OnReceived(string text)
    {
        if (text.Length == 0 || text == _last)
            return false;

        _last = text;
        return true;
    }

    /// <summary>Writing received text failed: the clipboard didn't change, so don't treat that text as synced.</summary>
    public void Forget() => _last = null;
}

/// <summary>
/// Clipboard text sharing (opt-in, <see cref="AppConfig.ShareClipboard"/>). Listens for clipboard
/// changes with <c>AddClipboardFormatListener</c> on a message-only window and sends new text to
/// the connected computers; puts text received from them on the clipboard. The server also passes
/// a client's text on to its other clients. UI thread only (the clipboard needs an STA thread).
/// </summary>
public sealed partial class ClipboardSync : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private static readonly nint HWND_MESSAGE = -3;

    private readonly ConfigurationManager _configuration;
    private readonly ConnectionManager _connections;
    private readonly Dispatcher _dispatcher;
    private readonly ClipboardFilter _filter = new();
    private HwndSource? _window;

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
        _window = new HwndSource(new HwndSourceParameters("DeviceShare clipboard") { ParentWindow = HWND_MESSAGE, WindowStyle = 0 });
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
            OnLocalChange();
            handled = true;
        }

        return 0;
    }

    private void OnLocalChange()
    {
        if (!_configuration.Config.ShareClipboard)
            return;

        var text = ReadText();
        switch (_filter.OnLocalChange(text))
        {
            case ClipboardDecision.Send:
                _connections.SendClipboard(text!);
                break;
            case ClipboardDecision.TooLarge:
                Log.Info("Copied text is over 1 MB: not shared.");
                Notice?.Invoke("The copied text is over 1 MB, so it wasn't shared.");
                break;
        }
    }

    /// <summary>On a network thread: hand over to the UI thread, which owns the clipboard.</summary>
    private void OnReceived(Guid from, string text) => _dispatcher.InvokeAsync(() =>
    {
        if (!_configuration.Config.ShareClipboard || !_filter.OnReceived(text))
            return;

        if (!WriteText(text))
        {
            _filter.Forget();
            return;
        }

        // Star topology: clients only talk to the server, which passes the text on.
        if (_configuration.Config.Role == DeviceRole.Server)
            _connections.SendClipboard(text, except: from);
    });

    /// <summary>The clipboard's text, or null if it holds none. Retries briefly while another app has it open.</summary>
    private static string? ReadText()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return Clipboard.ContainsText(TextDataFormat.UnicodeText) ? Clipboard.GetText(TextDataFormat.UnicodeText) : null;
            }
            catch (ExternalException ex) when (attempt < 5)
            {
                Log.Info($"Clipboard busy (attempt {attempt}): {ex.Message}");
                Thread.Sleep(20);
            }
            catch (ExternalException ex)
            {
                Log.Warn("Reading the clipboard failed", ex);
                return null;
            }
        }
    }

    private static bool WriteText(string text)
    {
        try
        {
            Clipboard.SetDataObject(text, copy: true); // WPF retries while another app has the clipboard open
            return true;
        }
        catch (ExternalException ex)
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
