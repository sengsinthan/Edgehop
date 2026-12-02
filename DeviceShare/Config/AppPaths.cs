namespace DeviceShare.Config;

/// <summary>Well-known on-disk locations. Roaming data holds identity/config; logs stay local.</summary>
public static class AppPaths
{
    public static string DataDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DeviceShare");

    public static string LogDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeviceShare", "logs");
}
