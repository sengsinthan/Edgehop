using System.Globalization;

namespace DeviceShare.Logging;

/// <summary>
/// Minimal rolling file log: one file per day, old files pruned on startup.
/// Thread-safe, synchronous. Never call from low-level hook callbacks.
/// </summary>
public static class Log
{
    private static readonly Lock Sync = new();
    private static string? _directory;

    public static string? CurrentFile =>
        _directory is null ? null : Path.Combine(_directory, DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");

    public static void Initialize(string directory, int retainDays = 7)
    {
        Directory.CreateDirectory(directory);
        _directory = directory;

        var cutoff = DateTime.Now.Date.AddDays(-retainDays);
        foreach (var file in Directory.EnumerateFiles(directory, "*.log"))
        {
            try
            {
                if (File.GetLastWriteTime(file) < cutoff)
                    File.Delete(file);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static void Info(string message) => Write("INF", message, null);

    public static void Warn(string message, Exception? ex = null) => Write("WRN", message, ex);

    public static void Error(string message, Exception? ex = null) => Write("ERR", message, ex);

    private static void Write(string level, string message, Exception? ex)
    {
        var path = CurrentFile;
        if (path is null)
            return;

        var line = string.Create(CultureInfo.InvariantCulture,
            $"{DateTime.Now:HH:mm:ss.fff} [{level}] [T{Environment.CurrentManagedThreadId}] {message}{(ex is null ? "" : Environment.NewLine + ex)}{Environment.NewLine}");

        lock (Sync)
        {
            try
            {
                File.AppendAllText(path, line);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
