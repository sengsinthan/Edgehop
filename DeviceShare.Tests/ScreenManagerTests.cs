using DeviceShare.Screens;

namespace DeviceShare.Tests;

public sealed class ScreenManagerTests
{
    private static readonly ScreenRect Primary = new(0, 0, 1920, 1080);

    [Theory]
    [InlineData(0, 800)]
    [InlineData(0, 1366)]
    [InlineData(0, 1920)]
    [InlineData(0, 2560)]
    [InlineData(0, 3840)]
    [InlineData(-1920, 5760)]   // monitor to the left of the primary
    [InlineData(-2560, 10240)]
    public void ToAbsolute_LandsOnEveryPixel_WhetherWindowsTruncatesOrRounds(int origin, int size)
    {
        for (var pixel = origin; pixel < origin + size; pixel++)
        {
            var n = ScreenManager.ToAbsolute(pixel, origin, size);

            Assert.InRange(n, 0, 65535);
            Assert.Equal(pixel - origin, (int)((long)n * size / 65536));                       // truncating
            Assert.Equal(pixel - origin, (int)Math.Round((double)n * size / 65536, MidpointRounding.AwayFromZero)); // rounding
        }
    }

    [Fact]
    public void ToAbsolute_ClampsOutOfRangePixels()
    {
        Assert.Equal(0, ScreenManager.ToAbsolute(-50, 0, 1920));
        Assert.Equal(ScreenManager.ToAbsolute(1919, 0, 1920), ScreenManager.ToAbsolute(5000, 0, 1920));
    }

    [Fact]
    public void Clamp_PointOnMonitor_IsUnchanged()
    {
        Assert.Equal((100, 200), ScreenManager.Clamp([Primary], 100, 200));
    }

    [Theory]
    [InlineData(2500, 500, 1919, 500)]
    [InlineData(-10, -10, 0, 0)]
    [InlineData(500, 1080, 500, 1079)]
    public void Clamp_PointOutside_MovesToNearestEdge(int x, int y, int expectedX, int expectedY)
    {
        Assert.Equal((expectedX, expectedY), ScreenManager.Clamp([Primary], x, y));
    }

    [Fact]
    public void Clamp_GapBetweenOffsetMonitors_PicksNearestMonitor()
    {
        // Second monitor to the right, starting 200 px lower: (1925, 100) is in the gap above it.
        ScreenRect[] monitors = [Primary, new(1920, 200, 1920, 1080)];

        Assert.Equal((1919, 100), ScreenManager.Clamp(monitors, 1925, 100)); // 6 px to the primary vs 100 px down
        Assert.Equal((2500, 200), ScreenManager.Clamp(monitors, 2500, 150)); // only the second monitor is close
    }

    [Fact]
    public void VirtualCursor_StartsClamped()
    {
        var cursor = new VirtualCursor([Primary], 5000, -5);

        Assert.Equal((1919, 0), (cursor.X, cursor.Y));
    }

    [Fact]
    public void VirtualCursor_Move_ReportsChangesAndStopsAtEdges()
    {
        var cursor = new VirtualCursor([Primary], 1900, 500);

        Assert.True(cursor.Move(10, 0));
        Assert.Equal((1910, 500), (cursor.X, cursor.Y));

        Assert.True(cursor.Move(100, 0));
        Assert.Equal((1919, 500), (cursor.X, cursor.Y));

        Assert.False(cursor.Move(50, 0)); // pinned at the right edge
    }

    [Fact]
    public void VirtualCursor_CrossesBetweenAdjacentMonitors()
    {
        var cursor = new VirtualCursor([Primary, new(1920, 0, 2560, 1440)], 1910, 1000);

        // Moving right and down leaves the primary and continues onto the taller second monitor.
        Assert.True(cursor.Move(100, 300));
        Assert.Equal((2010, 1300), (cursor.X, cursor.Y));

        // Moving back left at y=1300 can't re-enter the primary (only 1080 tall): it stops at the
        // second monitor's left edge instead of jumping up onto the primary.
        Assert.True(cursor.Move(-500, 0));
        Assert.Equal((1920, 1300), (cursor.X, cursor.Y));
    }

    [Fact]
    public void VirtualCursor_LargeJumpIntoGap_StopsAtCurrentMonitorEdge()
    {
        // Second monitor to the right, offset 200 px down. Jumping right into the gap above it stays on the primary.
        var cursor = new VirtualCursor([Primary, new(1920, 200, 1920, 1080)], 1500, 100);

        Assert.True(cursor.Move(800, 0));
        Assert.Equal((1919, 100), (cursor.X, cursor.Y));

        // Lower down, the same jump lands on the second monitor.
        cursor = new VirtualCursor([Primary, new(1920, 200, 1920, 1080)], 1500, 500);
        Assert.True(cursor.Move(800, 0));
        Assert.Equal((2300, 500), (cursor.X, cursor.Y));
    }

    [Fact]
    public void VirtualCursor_RequiresAMonitor()
    {
        Assert.Throws<ArgumentException>(() => new VirtualCursor([], 0, 0));
    }

    [Fact]
    public void GetMonitors_ReturnsPrimaryFirst()
    {
        var monitors = ScreenManager.GetMonitors();

        Assert.NotEmpty(monitors);
        Assert.Equal(0, monitors[0].X);
        Assert.Equal(0, monitors[0].Y);
    }
}
