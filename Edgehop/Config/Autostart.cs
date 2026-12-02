using Edgehop.Logging;
using Microsoft.Win32;

namespace Edgehop.Config;

/// <summary>
/// Start with Windows through the per-user Run key (no admin rights, no service). The registry is
/// the source of truth, so a change made elsewhere (Task Manager's Startup apps) shows up here.
/// Started that way, the app goes straight to the tray (<see cref="TrayArgument"/>).
/// </summary>
public static class Autostart
{
    public const string TrayArgument = "--tray";

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Edgehop";

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(ValueName) is string;
    }

    /// <summary>Turns autostart on or off. Returns an error message, or null on success.</summary>
    public static string? SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (enabled)
            {
                if (Environment.ProcessPath is not { } exe)
                    return "Can't find this program's file.";
                key.SetValue(ValueName, BuildCommand(exe));
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            Log.Info($"Start with Windows {(enabled ? "on" : "off")}.");
            return null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            Log.Warn("Changing the Run registry key failed", ex);
            return $"Couldn't change the startup setting: {ex.Message}";
        }
    }

    /// <summary>
    /// Autostart left on by the app under its former name (a Run value named DeviceShare): replaces it
    /// with this program's value, so Windows doesn't start the old program or a deleted file.
    /// </summary>
    public static void MigrateFromFormerName()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key?.GetValue(AppPaths.FormerName) is not string || Environment.ProcessPath is not { } exe)
                return;

            if (key.GetValue(ValueName) is not string)
                key.SetValue(ValueName, BuildCommand(exe));
            key.DeleteValue(AppPaths.FormerName, throwOnMissingValue: false);
            Log.Info($"Start with Windows moved from the {AppPaths.FormerName} entry to {ValueName}.");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            Log.Warn("Moving the former Run registry value failed", ex);
        }
    }

    /// <summary>If autostart is on but points at another copy of the program (it was moved or updated), points it here.</summary>
    public static void RepairPath()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key?.GetValue(ValueName) is not string command || Environment.ProcessPath is not { } exe || IsCommandFor(command, exe))
                return;

            key.SetValue(ValueName, BuildCommand(exe));
            Log.Info($"Start with Windows now points to {exe} (was {command}).");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            Log.Warn("Updating the Run registry key failed", ex);
        }
    }

    /// <summary>The Run value: the quoted program path and <see cref="TrayArgument"/>.</summary>
    internal static string BuildCommand(string exePath) => $"\"{exePath}\" {TrayArgument}";

    /// <summary>Whether a Run value starts <paramref name="exePath"/> (quoted or not, any case).</summary>
    internal static bool IsCommandFor(string command, string exePath)
    {
        var text = command.Trim();
        var program = text.StartsWith('"')
            ? text[1..Math.Max(1, text.IndexOf('"', 1))]
            : text.Split(' ', 2)[0];
        return string.Equals(program, exePath, StringComparison.OrdinalIgnoreCase);
    }
}
