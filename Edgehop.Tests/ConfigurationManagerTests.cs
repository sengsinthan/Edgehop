using Edgehop.Config;

namespace Edgehop.Tests;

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

        Assert.Equal(AppConfig.DefaultSwitchDelayMs, manager.Config.SwitchDelayMs);
        Assert.Equal(AppConfig.DefaultCornerSize, manager.Config.CornerSize);
        Assert.Empty(manager.Config.Layout);
    }

    [Fact]
    public void EdgeSettings_AreKept_AndThePhase4ClientEdgeIsIgnored()
    {
        File.WriteAllText(_dir.File("config.json"),
            $$"""{ "DeviceId": "{{Guid.NewGuid()}}", "DisplayName": "X", "ClientEdge": "Top", "SwitchDelayMs": 0, "CornerSize": 40 }""");
        var manager = new ConfigurationManager(_dir.Path);

        manager.Load();

        Assert.Equal(0, manager.Config.SwitchDelayMs);
        Assert.Equal(40, manager.Config.CornerSize);
    }

    [Theory]
    [InlineData(-1, -1)]
    [InlineData(AppConfig.MaxSwitchDelayMs + 1, AppConfig.MaxCornerSize + 1)]
    public void InvalidEdgeSettings_AreResetToDefaults(int delay, int corner)
    {
        File.WriteAllText(_dir.File("config.json"),
            $$"""{ "DeviceId": "{{Guid.NewGuid()}}", "DisplayName": "X", "SwitchDelayMs": {{delay}}, "CornerSize": {{corner}} }""");
        var manager = new ConfigurationManager(_dir.Path);

        manager.Load();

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

    // ---- Layout ----

    [Fact]
    public void Layout_PlaceSaveAndReload()
    {
        var manager = LoadedWithClients(out var b, out var c);

        Assert.True(manager.PlaceInLayout(b));
        Assert.True(manager.PlaceInLayout(c));
        Assert.False(manager.PlaceInLayout(b)); // already placed

        var reloaded = new ConfigurationManager(_dir.Path);
        reloaded.Load();
        var server = reloaded.Config.DeviceId;
        Assert.Equal(b, Screens.ScreenLayout.Neighbor(reloaded.Config.Layout.ToArray(), server, Screens.ScreenEdge.Right));
        Assert.Equal(c, Screens.ScreenLayout.Neighbor(reloaded.Config.Layout.ToArray(), server, Screens.ScreenEdge.Left));
    }

    [Fact]
    public void Layout_OffsetsSaveAndReload_AndOldLinksWithoutOneMeanZero()
    {
        var server = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        File.WriteAllText(_dir.File("config.json"), $$"""
            { "DeviceId": "{{server}}", "DisplayName": "S",
              "PairedDevices": [ { "DeviceId": "{{b}}", "Name": "B", "CertSha256": "{{new string('A', 64)}}" },
                                 { "DeviceId": "{{c}}", "Name": "C", "CertSha256": "{{new string('B', 64)}}" } ],
              "Layout": [ { "From": "{{server}}", "Edge": "Right", "To": "{{b}}" }, { "From": "{{b}}", "Edge": "Left", "To": "{{server}}" } ] }
            """);
        var manager = new ConfigurationManager(_dir.Path);
        manager.Load();

        Assert.Equal([new(server, Screens.ScreenEdge.Right, b), new(b, Screens.ScreenEdge.Left, server)], manager.Config.Layout);

        Assert.Null(manager.SetLayout(
            [new(server, Screens.ScreenEdge.Right, b, -1080), new(b, Screens.ScreenEdge.Left, server, 1080),
             new(server, Screens.ScreenEdge.Left, c, 60), new(c, Screens.ScreenEdge.Right, server, -60)],
            id => id.ToString()));

        var reloaded = new ConfigurationManager(_dir.Path);
        reloaded.Load();
        Assert.Contains(new Screens.LayoutLink(server, Screens.ScreenEdge.Right, b, -1080), reloaded.Config.Layout);
        Assert.Contains(new Screens.LayoutLink(c, Screens.ScreenEdge.Right, server, -60), reloaded.Config.Layout);
    }

    [Fact]
    public void SetLayout_RejectsAnInvalidLayout_AndKeepsTheOldOne()
    {
        var manager = LoadedWithClients(out var b, out var c);
        manager.PlaceInLayout(b);
        var server = manager.Config.DeviceId;

        var error = manager.SetLayout(
            [new(server, Screens.ScreenEdge.Right, b), new(b, Screens.ScreenEdge.Left, server), new(server, Screens.ScreenEdge.Right, c), new(c, Screens.ScreenEdge.Left, server)],
            id => id.ToString());

        Assert.NotNull(error);
        Assert.Equal(2, manager.Config.Layout.Count);
    }

    [Fact]
    public void RemovePairedDevice_TakesItOutOfTheLayout()
    {
        var manager = LoadedWithClients(out var b, out var c);
        manager.PlaceInLayout(b);
        manager.PlaceInLayout(c);

        var removed = manager.RemovePairedDevice(b);

        Assert.Equal(b, removed?.DeviceId);
        Assert.DoesNotContain(manager.Config.PairedDevices, d => d.DeviceId == b);
        Assert.DoesNotContain(manager.Config.Layout, l => l.From == b || l.To == b);
        Assert.Equal(2, manager.Config.Layout.Count); // c stays
        Assert.Null(manager.RemovePairedDevice(b));
    }

    [Fact]
    public void Layout_LinksToUnknownComputers_AreRemovedOnLoad()
    {
        var server = Guid.NewGuid();
        var paired = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        File.WriteAllText(_dir.File("config.json"), $$"""
            {
              "DeviceId": "{{server}}",
              "PairedDevices": [ { "DeviceId": "{{paired}}", "Name": "B", "CertSha256": "{{new string('C', 64)}}" } ],
              "Layout": [
                { "From": "{{server}}", "Edge": "Right", "To": "{{paired}}" },
                { "From": "{{paired}}", "Edge": "Left", "To": "{{server}}" },
                { "From": "{{server}}", "Edge": "Top", "To": "{{stranger}}" },
                { "From": "{{stranger}}", "Edge": "Bottom", "To": "{{server}}" }
              ]
            }
            """);
        var manager = new ConfigurationManager(_dir.Path);

        manager.Load();

        Assert.Equal(2, manager.Config.Layout.Count);
        Assert.DoesNotContain(manager.Config.Layout, l => l.To == stranger || l.From == stranger);
    }

    [Fact]
    public void Layout_InvalidOnLoad_IsCleared()
    {
        var server = Guid.NewGuid();
        var paired = Guid.NewGuid();
        File.WriteAllText(_dir.File("config.json"), $$"""
            {
              "DeviceId": "{{server}}",
              "PairedDevices": [ { "DeviceId": "{{paired}}", "Name": "B", "CertSha256": "{{new string('C', 64)}}" } ],
              "Layout": [ { "From": "{{server}}", "Edge": "Right", "To": "{{paired}}" } ]
            }
            """);
        var manager = new ConfigurationManager(_dir.Path);

        manager.Load();

        Assert.Empty(manager.Config.Layout); // the reverse link is missing
    }

    [Fact]
    public void UpdateScreenSize_IsRemembered()
    {
        var manager = LoadedWithClients(out var b, out _);
        var cert = manager.Config.PairedDevices.First(d => d.DeviceId == b).CertSha256;

        manager.UpdateScreenSize(cert, 2560, 1440);

        var reloaded = new ConfigurationManager(_dir.Path);
        reloaded.Load();
        var device = reloaded.Config.PairedDevices.First(d => d.DeviceId == b);
        Assert.Equal((2560, 1440), (device.ScreenWidth, device.ScreenHeight));
    }

    [Fact]
    public void PairedDeviceChanges_ReplaceTheList_SoReadersEnumeratingItDontThrow()
    {
        var manager = LoadedWithClients(out var b, out _);
        var cert = manager.Config.PairedDevices.First(d => d.DeviceId == b).CertSha256;
        var before = manager.Config.PairedDevices;
        var countBefore = before.Count;

        using var reading = before.GetEnumerator();
        reading.MoveNext();
        manager.UpdateScreenSize(cert, 2560, 1440);
        manager.AddOrUpdatePairedDevice(new PairedDevice { DeviceId = Guid.NewGuid(), Name = "D", CertSha256 = new string('D', 64) });
        manager.RemovePairedDevice(b);

        reading.MoveNext(); // would throw "Collection was modified" if changed in place
        Assert.Equal(countBefore, before.Count);
        Assert.NotSame(before, manager.Config.PairedDevices);
    }

    private ConfigurationManager LoadedWithClients(out Guid b, out Guid c)
    {
        var manager = new ConfigurationManager(_dir.Path);
        manager.Load();
        b = Guid.NewGuid();
        c = Guid.NewGuid();
        manager.AddOrUpdatePairedDevice(new PairedDevice { DeviceId = b, Name = "B", CertSha256 = new string('B', 64) });
        manager.AddOrUpdatePairedDevice(new PairedDevice { DeviceId = c, Name = "C", CertSha256 = new string('C', 64) });
        return manager;
    }
}
