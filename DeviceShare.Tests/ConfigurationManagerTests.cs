using DeviceShare.Config;

namespace DeviceShare.Tests;

public sealed class ConfigurationManagerTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void FirstLoad_CreatesFileWithDefaults()
    {
        var manager = new ConfigurationManager(_dir.Path);

        manager.Load();

        Assert.True(File.Exists(manager.FilePath));
        Assert.NotEqual(Guid.Empty, manager.Config.DeviceId);
        Assert.Equal(Environment.MachineName, manager.Config.DisplayName);
        Assert.Equal(AppConfig.DefaultPort, manager.Config.Port);
    }

    [Fact]
    public void SecondLoad_ReusesSameIdentity()
    {
        var first = new ConfigurationManager(_dir.Path);
        first.Load();

        var second = new ConfigurationManager(_dir.Path);
        second.Load();

        Assert.Equal(first.Config.DeviceId, second.Config.DeviceId);
        Assert.Equal(first.Config.DisplayName, second.Config.DisplayName);
    }

    [Fact]
    public void Save_PersistsChanges()
    {
        var manager = new ConfigurationManager(_dir.Path);
        manager.Load();
        manager.Config.DisplayName = "Desk PC";
        manager.Config.Port = 30000;
        manager.Save();

        var reloaded = new ConfigurationManager(_dir.Path);
        reloaded.Load();

        Assert.Equal("Desk PC", reloaded.Config.DisplayName);
        Assert.Equal(30000, reloaded.Config.Port);
        Assert.False(File.Exists(manager.FilePath + ".tmp"));
    }

    [Fact]
    public void CorruptFile_IsMovedAsideAndReplaced()
    {
        File.WriteAllText(_dir.File("config.json"), "{ not json");
        var manager = new ConfigurationManager(_dir.Path);

        manager.Load();

        Assert.True(File.Exists(_dir.File("config.json.bad")));
        Assert.NotEqual(Guid.Empty, manager.Config.DeviceId);
        Assert.Equal(AppConfig.DefaultPort, manager.Config.Port);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(70000)]
    public void InvalidPort_IsResetToDefault(int port)
    {
        File.WriteAllText(_dir.File("config.json"),
            $$"""{ "DeviceId": "{{Guid.NewGuid()}}", "DisplayName": "X", "Port": {{port}} }""");
        var manager = new ConfigurationManager(_dir.Path);

        manager.Load();

        Assert.Equal(AppConfig.DefaultPort, manager.Config.Port);
    }

    [Fact]
    public void EdgeSettings_DefaultWhenMissing()
    {
        File.WriteAllText(_dir.File("config.json"), $$"""{ "DeviceId": "{{Guid.NewGuid()}}", "DisplayName": "X" }""");
        var manager = new ConfigurationManager(_dir.Path);

        manager.Load();

        Assert.Equal(Screens.ScreenEdge.Right, manager.Config.ClientEdge);
        Assert.Equal(AppConfig.DefaultSwitchDelayMs, manager.Config.SwitchDelayMs);
        Assert.Equal(AppConfig.DefaultCornerSize, manager.Config.CornerSize);
    }

    [Fact]
    public void EdgeSettings_AreKept()
    {
        File.WriteAllText(_dir.File("config.json"),
            $$"""{ "DeviceId": "{{Guid.NewGuid()}}", "DisplayName": "X", "ClientEdge": "Top", "SwitchDelayMs": 0, "CornerSize": 40 }""");
        var manager = new ConfigurationManager(_dir.Path);

        manager.Load();

        Assert.Equal(Screens.ScreenEdge.Top, manager.Config.ClientEdge);
        Assert.Equal(0, manager.Config.SwitchDelayMs);
        Assert.Equal(40, manager.Config.CornerSize);
    }

    [Theory]
    [InlineData("0", 150, 10)]
    [InlineData("9", -1, -1)]
    [InlineData("\"Right\"", AppConfig.MaxSwitchDelayMs + 1, AppConfig.MaxCornerSize + 1)]
    public void InvalidEdgeSettings_AreResetToDefaults(string edge, int delay, int corner)
    {
        File.WriteAllText(_dir.File("config.json"),
            $$"""{ "DeviceId": "{{Guid.NewGuid()}}", "DisplayName": "X", "ClientEdge": {{edge}}, "SwitchDelayMs": {{delay}}, "CornerSize": {{corner}} }""");
        var manager = new ConfigurationManager(_dir.Path);

        manager.Load();

        Assert.Equal(Screens.ScreenEdge.Right, manager.Config.ClientEdge);
        Assert.Equal(AppConfig.DefaultSwitchDelayMs, manager.Config.SwitchDelayMs);
        Assert.Equal(AppConfig.DefaultCornerSize, manager.Config.CornerSize);
    }

    [Fact]
    public void AddOrUpdatePairedDevice_ReplacesSameDeviceOrCertificate()
    {
        var manager = new ConfigurationManager(_dir.Path);
        manager.Load();
        var id = Guid.NewGuid();
        var oldCert = new string('A', 64);
        var newCert = new string('B', 64);

        manager.AddOrUpdatePairedDevice(new PairedDevice { DeviceId = id, Name = "Old", CertSha256 = oldCert });
        manager.AddOrUpdatePairedDevice(new PairedDevice { DeviceId = id, Name = "New", CertSha256 = newCert });

        var reloaded = new ConfigurationManager(_dir.Path);
        reloaded.Load();
        var device = Assert.Single(reloaded.Config.PairedDevices);
        Assert.Equal("New", device.Name);
        Assert.Null(reloaded.FindPairedDevice(oldCert));
        Assert.NotNull(reloaded.FindPairedDevice(newCert.ToLowerInvariant()));
    }

    [Fact]
    public void InvalidPairedDevices_AreRemovedOnLoad()
    {
        File.WriteAllText(_dir.File("config.json"), $$"""
            {
              "DeviceId": "{{Guid.NewGuid()}}",
              "Role": "Client",
              "PairedDevices": [
                { "DeviceId": "{{Guid.NewGuid()}}", "Name": "ok", "CertSha256": "{{new string('C', 64)}}" },
                { "DeviceId": "{{Guid.NewGuid()}}", "Name": "bad cert", "CertSha256": "XYZ" },
                { "DeviceId": "{{Guid.Empty}}", "Name": "no id", "CertSha256": "{{new string('D', 64)}}" }
              ]
            }
            """);
        var manager = new ConfigurationManager(_dir.Path);

        manager.Load();

        Assert.Equal(DeviceRole.Client, manager.Config.Role);
        Assert.Equal("ok", Assert.Single(manager.Config.PairedDevices).Name);
    }

    [Fact]
    public void MissingValues_AreFilledIn()
    {
        File.WriteAllText(_dir.File("config.json"), """{ "Port": 25000 }""");
        var manager = new ConfigurationManager(_dir.Path);

        manager.Load();

        Assert.NotEqual(Guid.Empty, manager.Config.DeviceId);
        Assert.Equal(Environment.MachineName, manager.Config.DisplayName);
        Assert.Equal(25000, manager.Config.Port);
    }
}
