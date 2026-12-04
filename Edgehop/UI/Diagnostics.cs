using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Edgehop.Config;
using Edgehop.Network;
using Edgehop.Screens;

namespace Edgehop.UI;

/// <summary>One part of the report: its lines, or why they couldn't be collected.</summary>
public sealed record DiagnosticsSection(string Title, IReadOnlyList<string> Lines, string? Error = null);

/// <summary>What the report needs to know about the connections, collected on the UI thread.</summary>
/// <param name="Reachable">Server: the clients control can move to now.</param>
/// <param name="Blocked">Server: the clients the user disconnected.</param>
/// <param name="ClientScreens">Server: each connected client's reported monitors.</param>
public sealed record DiagnosticsPeers(
    ConnectionStatus Status, IReadOnlyCollection<Guid> Reachable, IReadOnlyCollection<Guid> Blocked, IReadOnlyDictionary<Guid, ScreenRect[]> ClientScreens);

/// <summary>
/// The Copy diagnostics report (dev-plan.md, Phase 13): plain text for a support question, with no keys,
/// no clipboard contents and no full fingerprints. Each section is built by a pure function from what
/// was collected, so the layout is unit-tested; a section that fails to collect reports its error on one
/// line and the rest of the report still goes out.
/// </summary>
public static partial class Diagnostics
{
    public const int LogLines = 200;
    private const int ShortHexLength = 8;

    /// <summary>Runs <paramref name="collect"/>; any exception becomes the section's error line.</summary>
    public static DiagnosticsSection Section(string title, Func<IEnumerable<string>> collect)
    {
        try
        {
            return new DiagnosticsSection(title, collect().ToList());
        }
        catch (Exception ex)
        {
            return new DiagnosticsSection(title, [], $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    public static string Format(DateTime now, IEnumerable<DiagnosticsSection> sections)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"Edgehop diagnostics, {now:yyyy-MM-dd HH:mm:ss zzz}").Append('\n');
        foreach (var section in sections)
        {
            text.Append('\n').Append("== ").Append(section.Title).Append(" ==").Append('\n');
            if (section.Error is not null)
                text.Append("(couldn't collect: ").Append(section.Error).Append(")\n");
            foreach (var line in section.Lines)
                text.Append(Shorten(line)).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>Every run of 64 hex digits (a SHA-256 fingerprint) cut to its first 8, enough to compare with the other side.</summary>
    public static string Shorten(string text) => FingerprintPattern().Replace(text, m => m.Value[..ShortHexLength] + "…");

    [GeneratedRegex("(?<![0-9A-Fa-f])[0-9A-Fa-f]{64}(?![0-9A-Fa-f])")]
    private static partial Regex FingerprintPattern();

    public static IEnumerable<string> EdgehopLines(Version? version, string? path, bool elevated, bool autostart) =>
    [
        $"Version: {version?.ToString(3) ?? "development build"}",
        $"Protocol: {Protocol.Version}",
        $"Installed at: {path ?? "unknown"}",
        $"Runs elevated: {YesNo(elevated)}" + (elevated ? "" : " (input can't reach programs running as administrator)"),
        $"Starts with Windows: {YesNo(autostart)}",
    ];

    public static IEnumerable<string> WindowsLines(Version osVersion, Version dotnet, bool perMonitorV2) =>
    [
        $"Windows: {osVersion}",
        $".NET: {dotnet}",
        $"Per-monitor DPI aware (V2): {YesNo(perMonitorV2)}",
    ];

    /// <param name="firewall">A fresh check for this role's port, or null if it couldn't run.</param>
    public static IEnumerable<string> NetworkLines(AppConfig config, ConnectionStatus status, FirewallResult? firewall, FirewallProfiles activeNetworks,
        IEnumerable<LocalAddress> addresses)
    {
        yield return $"Role: {config.Role}";
        yield return Invariant($"Ports: TCP {config.Port} (connections), UDP {DeviceDiscovery.DefaultPort} (finding servers)");
        yield return $"State: {status.State}{(status.Message is { Length: > 0 } message ? $" ({message})" : "")}";
        if (config.Role == DeviceRole.Client)
            yield return $"Last server address: {config.LastServerAddress ?? "none"}";

        yield return $"Active network types: {(activeNetworks == FirewallProfiles.None ? "unknown" : activeNetworks.ToString())}";
        yield return firewall switch
        {
            null => "Firewall: not checked",
            { IsProblem: false } => Invariant($"Firewall: {firewall.Verdict} ({FirewallCheck.ProtocolName(firewall.Protocol)} {firewall.Port})"),
            _ => Invariant($"Firewall: {firewall.Verdict} on {FirewallCheck.NetworkNames(firewall.Profiles)} ({FirewallCheck.ProtocolName(firewall.Protocol)} {firewall.Port})")
                 + (firewall.BlockingRule is { } rule ? $", rule \"{rule}\"" : ""),
        };

        foreach (var address in addresses)
            yield return $"Address: {address.Address} on {address.InterfaceName}{(address.HasGateway ? "" : " (no gateway)")}";
    }

    /// <summary>Server: the clients, numbered as in the device list. Client: the paired servers.</summary>
    public static IEnumerable<string> ComputerLines(AppConfig config, DiagnosticsPeers peers)
    {
        var devices = config.Role == DeviceRole.Server ? config.NumberedClients() : config.PairedDevices;
        if (devices.Count == 0)
        {
            yield return "None paired.";
            yield break;
        }

        for (var i = 0; i < devices.Count; i++)
        {
            var device = devices[i];
            var online = peers.Status.ConnectedPeers.FirstOrDefault(p => p.DeviceId == device.DeviceId);
            var state = online is not null
                ? $"online at {online.Address}" + (Latency.Describe(online.LatencyMs) is { Length: > 0 } latency ? $", {latency}" : "")
                : $"offline (last address {device.LastAddress ?? "unknown"})";
            if (config.Role == DeviceRole.Server && online is not null && !peers.Reachable.Contains(device.DeviceId))
                state += ", no screens reported yet";
            if (peers.Blocked.Contains(device.DeviceId))
                state += ", disconnected by the user";

            var number = config.Role == DeviceRole.Server ? Invariant($"{i + 1}. ") : "";
            yield return $"{number}{device.Name}: {state}";
            yield return Invariant($"   device {device.DeviceId}, fingerprint {Short(device.CertSha256)}, ") +
                         (config.Role == DeviceRole.Server ? Invariant($"pointer speed {device.PointerSpeed:0.0}, scroll speed {device.WheelSpeed:0.0}, ") : "") +
                         $"wake address {(device.MacAddress is null ? "unknown" : "known")}";
        }
    }

    public static IEnumerable<string> ScreenLines(AppConfig config, IReadOnlyList<ScreenRect> local, DiagnosticsPeers peers)
    {
        yield return $"This computer: {string.Join(", ", local)}";
        if (config.Role != DeviceRole.Server)
            yield break;

        foreach (var device in config.NumberedClients())
        {
            yield return peers.ClientScreens.TryGetValue(device.DeviceId, out var screens)
                ? $"{device.Name}: {string.Join(", ", screens)}"
                : Invariant($"{device.Name}: not connected (last seen {device.ScreenWidth}×{device.ScreenHeight})");
        }

        if (config.Layout.Count == 0)
        {
            yield return "Layout: empty";
            yield break;
        }

        string NameOf(Guid id) => id == config.DeviceId ? "this computer"
            : config.PairedDevices.Find(d => d.DeviceId == id)?.Name ?? id.ToString();
        foreach (var link in config.Layout)
            yield return Invariant($"Layout: {NameOf(link.To)} is {link.Edge.ToString().ToLowerInvariant()} of {NameOf(link.From)}, offset {link.Offset}");
    }

    /// <param name="guardReason">Server: why the edges don't switch right now, if they don't.</param>
    public static IEnumerable<string> SettingsLines(AppConfig config, bool remote, bool paused, string? guardReason)
    {
        if (config.Role == DeviceRole.Server)
        {
            yield return $"Now: {(paused ? "switching paused" : remote ? "the mouse and keyboard are on a client" : "the mouse and keyboard are here")}" +
                         (guardReason is null ? "" : $"; edges paused: {guardReason}");
            yield return Invariant($"Switch delay: {config.SwitchDelayMs} ms, corners: {config.CornerSize} px");
            yield return $"Switch at the edges: {config.EdgeSwitchCondition}, volume and media keys stay here: {YesNo(config.MediaKeysStayHere)}";
            yield return $"Pause while a game holds the cursor: {YesNo(config.PauseWhenCursorConfined)}, while full screen: {YesNo(config.PauseInFullScreen)}";
            yield return $"Programs that never switch: {(config.NoSwitchApps.Count == 0 ? "none" : string.Join(", ", config.NoSwitchApps))}";
            yield return $"Caps Lock follows: {YesNo(config.SyncCapsLock)}, Num Lock follows: {YesNo(config.SyncNumLock)}";
        }
        else
        {
            yield return $"Lock with the server: {YesNo(config.LockWithServer)}";
        }

        yield return $"Share the clipboard: {YesNo(config.ShareClipboard)}, images: {YesNo(config.ShareClipboardImages)}";
        yield return $"Switch label: {YesNo(config.ShowSwitchLabel)}, highlight the cursor: {YesNo(config.HighlightCursor)}";
        yield return $"Check for updates: {YesNo(config.CheckForUpdates)}" + (config.SkippedUpdateVersion is { } skipped ? $", skipped {skipped}" : "");
    }

    /// <summary>The last <paramref name="count"/> lines of the log file, read while the logger may still be writing to it.</summary>
    public static IEnumerable<string> LogLinesOf(string? path, int count = LogLines)
    {
        if (path is null || !File.Exists(path))
            return ["(no log today)"];

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var tail = new Queue<string>(count);
        while (reader.ReadLine() is { } line)
        {
            if (tail.Count == count)
                tail.Dequeue();
            tail.Enqueue(line);
        }

        return tail.Count == 0 ? ["(the log is empty)"] : tail;
    }

    private static string Short(string fingerprint) =>
        fingerprint.Length > ShortHexLength ? fingerprint[..ShortHexLength] + "…" : fingerprint;

    private static string YesNo(bool value) => value ? "yes" : "no";

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
