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
