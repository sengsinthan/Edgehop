using Edgehop.Config;

namespace Edgehop.Tests;

/// <summary>Moving the former name's folders (DeviceShare → Edgehop) on first start.</summary>
public sealed class AppPathsTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void MoveFolder_MovesEverything()
    {
        var from = _dir.File("DeviceShare");
        var to = _dir.File(Path.Combine("new", "Edgehop"));
        Directory.CreateDirectory(Path.Combine(from, "logs"));
        File.WriteAllText(Path.Combine(from, "config.json"), "{}");
        File.WriteAllText(Path.Combine(from, "logs", "20261203.log"), "x");

        Assert.Equal(FolderMove.Moved, AppPaths.MoveFolder(from, to, out var error));

        Assert.Null(error);
        Assert.False(Directory.Exists(from));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(to, "config.json")));
        Assert.True(File.Exists(Path.Combine(to, "logs", "20261203.log")));
    }

    [Fact]
    public void MoveFolder_NothingToMove()
    {
        var to = _dir.File("Edgehop");

        Assert.Equal(FolderMove.NothingToMove, AppPaths.MoveFolder(_dir.File("DeviceShare"), to, out _));
        Assert.False(Directory.Exists(to));
    }

    [Fact]
    public void MoveFolder_TargetExists_LeavesBothAlone()
    {
        var from = _dir.File("DeviceShare");
        var to = _dir.File("Edgehop");
        Directory.CreateDirectory(from);
        Directory.CreateDirectory(to);
        File.WriteAllText(Path.Combine(from, "config.json"), "old");
        File.WriteAllText(Path.Combine(to, "config.json"), "new");

        Assert.Equal(FolderMove.BothExist, AppPaths.MoveFolder(from, to, out _));

        Assert.Equal("old", File.ReadAllText(Path.Combine(from, "config.json")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(to, "config.json")));
    }

    [Fact]
    public void MoveFolder_FileOpen_FailsAndKeepsTheOldFolder()
    {
        var from = _dir.File("DeviceShare");
        var to = _dir.File("Edgehop");
        Directory.CreateDirectory(from);
        var file = Path.Combine(from, "20261203.log");

        using (new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read)) // like a running old version's log
        {
            Assert.Equal(FolderMove.Failed, AppPaths.MoveFolder(from, to, out var error));
            Assert.NotNull(error);
        }

        Assert.True(File.Exists(file));
        Assert.False(Directory.Exists(to));
    }
}
