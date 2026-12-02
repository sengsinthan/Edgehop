namespace Edgehop.Config;

/// <summary>Well-known on-disk locations. Roaming data holds identity/config; logs stay local.</summary>
public static class AppPaths
{
    /// <summary>The app's name before it became Edgehop. Its folders and Run value are moved on first start.</summary>
    public const string FormerName = "DeviceShare";

    private static readonly string Roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static string DataDirectory { get; private set; } = Path.Combine(Roaming, "Edgehop");

    public static string LogDirectory { get; } = Path.Combine(Local, "Edgehop", "logs");

    /// <summary>
    /// Moves %AppData%\DeviceShare (settings, pairings, certificate) and %LocalAppData%\DeviceShare (logs)
    /// to the new name. If the settings can't be moved, this run keeps using the old folder, so the
    /// pairings still work, and the next start tries again. Call once at startup, before anything uses
    /// these folders (logging included). Returns what happened, for the log once it's running.
    /// </summary>
    public static IReadOnlyList<string> MigrateFromFormerName()
    {
        var messages = new List<string>();
        var oldData = Path.Combine(Roaming, FormerName);
        switch (MoveFolder(oldData, DataDirectory, out var error))
        {
            case FolderMove.Moved:
                messages.Add($"Moved settings from {oldData} to {DataDirectory}.");
                break;
            case FolderMove.BothExist:
                messages.Add($"{oldData} is left over from the former name and is not used ({DataDirectory} exists).");
                break;
            case FolderMove.Failed:
                messages.Add($"Couldn't move {oldData} to {DataDirectory} ({error}). Using the old folder this time.");
                DataDirectory = oldData;
                break;
        }

        var oldLocal = Path.Combine(Local, FormerName);
        var newLocal = Path.GetDirectoryName(LogDirectory)!;
        switch (MoveFolder(oldLocal, newLocal, out error))
        {
            case FolderMove.Moved:
                messages.Add($"Moved logs from {oldLocal} to {newLocal}.");
                break;
            case FolderMove.Failed:
                messages.Add($"Couldn't move {oldLocal} to {newLocal} ({error}).");
                break;
        }

        return messages;
    }

    /// <summary>Renames <paramref name="from"/> to <paramref name="to"/> unless there is nothing to move or the target exists.</summary>
    internal static FolderMove MoveFolder(string from, string to, out string? error)
    {
        error = null;
        if (!Directory.Exists(from))
            return FolderMove.NothingToMove;
        if (Directory.Exists(to))
            return FolderMove.BothExist; // never merge: the target is what the app already uses

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            Directory.Move(from, to);
            return FolderMove.Moved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message; // a file inside is open, e.g. the old version is still running
            return FolderMove.Failed;
        }
    }
}

internal enum FolderMove
{
    NothingToMove,
    Moved,
    BothExist,
    Failed,
}
