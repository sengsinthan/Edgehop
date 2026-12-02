using DeviceShare.Screens;

namespace DeviceShare.Tests;

/// <summary>Edge detection, mapping between computers and the dwell timer (dev-plan.md Phase 4).</summary>
public sealed class EdgeSwitchingTests
{
    private const int Corner = 10;

    private static readonly ScreenRect Hd = new(0, 0, 1920, 1080);

    // ---- Edge contact: single monitor ----

    [Theory]
    [InlineData(ScreenEdge.Right, 1919, 500, EdgeContact.OnEdge)]
    [InlineData(ScreenEdge.Right, 1960, 500, EdgeContact.Pushing)] // the hook reports positions past the edge
    [InlineData(ScreenEdge.Right, 1918, 500, EdgeContact.None)]
    [InlineData(ScreenEdge.Left, 0, 500, EdgeContact.OnEdge)]
    [InlineData(ScreenEdge.Left, -5, 500, EdgeContact.Pushing)]
    [InlineData(ScreenEdge.Top, 900, -1, EdgeContact.Pushing)]
    [InlineData(ScreenEdge.Bottom, 900, 1079, EdgeContact.OnEdge)]
    [InlineData(ScreenEdge.Bottom, 900, 1100, EdgeContact.Pushing)]
    [InlineData(ScreenEdge.Right, -5, 500, EdgeContact.None)]      // pushing the other edge
    [InlineData(ScreenEdge.Top, 1960, 500, EdgeContact.None)]
    public void SingleMonitor_ClassifiesEachEdge(ScreenEdge edge, int x, int y, EdgeContact expected)
    {
        Assert.Equal(expected, ScreenManager.GetEdgeContact([Hd], edge, x, y, Corner));
    }

    [Theory]
    [InlineData(1960, 0)]     // top corner
    [InlineData(1960, 9)]
    [InlineData(1960, 1070)]  // bottom corner
    [InlineData(1960, 1079)]
    [InlineData(1960, -40)]   // diagonally past the corner
    public void Corners_NeverSwitch(int x, int y)
    {
        Assert.Equal(EdgeContact.None, ScreenManager.GetEdgeContact([Hd], ScreenEdge.Right, x, y, Corner));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(1069)]
    public void JustInsideTheCornerZone_Switches(int y)
    {
        Assert.Equal(EdgeContact.Pushing, ScreenManager.GetEdgeContact([Hd], ScreenEdge.Right, 1960, y, Corner));
    }

    [Fact]
    public void CornerSizeZero_WholeEdgeSwitches()
    {
        Assert.Equal(EdgeContact.Pushing, ScreenManager.GetEdgeContact([Hd], ScreenEdge.Right, 1960, 0, 0));
        Assert.Equal(EdgeContact.Pushing, ScreenManager.GetEdgeContact([Hd], ScreenEdge.Right, 1960, 1079, 0));
    }

    // ---- Edge contact: several monitors ----

    [Fact]
    public void SideBySide_EdgeBetweenOwnMonitorsNeverSwitches()
    {
        ScreenRect[] monitors = [Hd, new(1920, 0, 2560, 1440)];

        // Crossing from the first monitor into the second: pt lands on the second monitor.
        Assert.Equal(EdgeContact.None, ScreenManager.GetEdgeContact(monitors, ScreenEdge.Right, 1925, 500, Corner));
        Assert.Equal(EdgeContact.None, ScreenManager.GetEdgeContact(monitors, ScreenEdge.Right, 1919, 500, Corner));

        // The outer edge of the second monitor switches.
        Assert.Equal(EdgeContact.Pushing, ScreenManager.GetEdgeContact(monitors, ScreenEdge.Right, 4500, 700, Corner));
        Assert.Equal(EdgeContact.Pushing, ScreenManager.GetEdgeContact(monitors, ScreenEdge.Left, -3, 500, Corner));
    }

    [Fact]
    public void SideBySide_TallerNeighbour_UncoveredPartOfItsInnerSideSwitches()
    {
        // The second monitor is taller: below y=1080 nothing lies to its left, so with the client
        // on the left, that part of its left side is a switch edge too.
        ScreenRect[] monitors = [Hd, new(1920, 0, 2560, 1440)];

        Assert.Equal(EdgeContact.Pushing, ScreenManager.GetEdgeContact(monitors, ScreenEdge.Left, 1915, 1300, Corner));
        Assert.Equal(EdgeContact.None, ScreenManager.GetEdgeContact(monitors, ScreenEdge.Left, 1915, 500, Corner));
    }

    [Fact]
    public void Stacked_TopAndBottom_OnlyOuterEdgesSwitch()
    {
        ScreenRect[] monitors = [Hd, new(0, -1440, 2560, 1440)]; // big monitor above the primary

        Assert.Equal(EdgeContact.None, ScreenManager.GetEdgeContact(monitors, ScreenEdge.Top, 900, -1, Corner));
        Assert.Equal(EdgeContact.Pushing, ScreenManager.GetEdgeContact(monitors, ScreenEdge.Top, 900, -1460, Corner));
        Assert.Equal(EdgeContact.Pushing, ScreenManager.GetEdgeContact(monitors, ScreenEdge.Bottom, 900, 1090, Corner));

        // The right side of each monitor is a switch edge for a client on the right.
        Assert.Equal(EdgeContact.Pushing, ScreenManager.GetEdgeContact(monitors, ScreenEdge.Right, 1950, 500, Corner));
        Assert.Equal(EdgeContact.Pushing, ScreenManager.GetEdgeContact(monitors, ScreenEdge.Right, 2600, -700, Corner));
    }

    [Fact]
    public void Offset_OnlyTheUncoveredPartOfAnEdgeSwitches()
    {
        // Second monitor to the right, 400 px lower: the primary's right edge above y=400 is free.
        ScreenRect[] monitors = [Hd, new(1920, 400, 1920, 1080)];

        Assert.Equal(EdgeContact.Pushing, ScreenManager.GetEdgeContact(monitors, ScreenEdge.Right, 1940, 200, Corner));
        Assert.Equal(EdgeContact.None, ScreenManager.GetEdgeContact(monitors, ScreenEdge.Right, 1919, 700, Corner)); // a monitor continues
        Assert.Equal(EdgeContact.Pushing, ScreenManager.GetEdgeContact(monitors, ScreenEdge.Right, 3900, 900, Corner));
    }

    // ---- Mapping ----

    [Theory]
    [InlineData(0, 1080, 1440, 0)]
    [InlineData(1079, 1080, 1440, 1439)]   // last pixel to last pixel
    [InlineData(539, 1080, 1440, 719)]     // middle stays in the middle
    [InlineData(1439, 1440, 1080, 1079)]
    [InlineData(720, 1440, 2160, 1080)]
    [InlineData(2159, 2160, 1080, 1079)]
    [InlineData(-50, 1080, 1440, 0)]       // out of range clamps
    [InlineData(5000, 1080, 1440, 1439)]
    public void MapAlong_IsProportional(int value, int fromLength, int toLength, int expected)
    {
        Assert.Equal(expected, ScreenManager.MapAlong(value, 0, fromLength, 0, toLength));
    }

    [Fact]
    public void MapAlong_HonoursOrigins()
    {
        Assert.Equal(-1440, ScreenManager.MapAlong(0, 0, 1080, -1440, 1440));
        Assert.Equal(-1, ScreenManager.MapAlong(1079, 0, 1080, -1440, 1440));
        Assert.Equal(0, ScreenManager.MapAlong(-1080, -1080, 1080, 0, 1440));
    }

    [Theory]
    [InlineData(1920, 1080, 2560, 1440)]
    [InlineData(2560, 1440, 1920, 1080)]
    [InlineData(1920, 1080, 3840, 2160)]
    [InlineData(3840, 2160, 2560, 1440)]
    [InlineData(2560, 1600, 3840, 2160)] // 150% DPI changes nothing: everything is physical pixels
    public void ServerToClientAndBack_KeepsTheProportionalPosition(int serverWidth, int serverHeight, int clientWidth, int clientHeight)
    {
        ScreenRect[] server = [new(0, 0, serverWidth, serverHeight)];
        ScreenRect[] client = [new(0, 0, clientWidth, clientHeight)];
        var y = serverHeight / 4;

        // Client on the right: enter on its left edge.
        var (cx, cy) = ScreenManager.MapAcrossEdge(server, client, ScreenEdge.Right, serverWidth - 1, y, inset: 0);
        Assert.Equal(0, cx);
        Assert.Equal(ScreenManager.MapAlong(y, 0, serverHeight, 0, clientHeight), cy);

        // Return through the client's left edge: one pixel inside the server's right edge, same height.
        var (sx, sy) = ScreenManager.MapAcrossEdge(client, server, ScreenEdge.Left, cx, cy, inset: 1);
        Assert.Equal(serverWidth - 2, sx);
        Assert.InRange(sy, y - 1, y + 1); // rounding both ways
    }

    [Theory]
    [InlineData(ScreenEdge.Left, 2559, 720)]
    [InlineData(ScreenEdge.Right, 0, 720)]
    [InlineData(ScreenEdge.Top, 1280, 1439)]
    [InlineData(ScreenEdge.Bottom, 1280, 0)]
    public void MapAcrossEdge_EntersOnTheFacingSide(ScreenEdge edge, int expectedX, int expectedY)
    {
        ScreenRect[] server = [Hd];
        ScreenRect[] client = [new(0, 0, 2560, 1440)];
        var (x, y) = edge switch
        {
            ScreenEdge.Left => (0, 540),
            ScreenEdge.Right => (1919, 540),
            ScreenEdge.Top => (960, 0),
            _ => (960, 1079),
        };

        Assert.Equal((expectedX, expectedY), ScreenManager.MapAcrossEdge(server, client, edge, x, y, inset: 0));
    }

    [Fact]
    public void MapAcrossEdge_ClientWithOffsetMonitors_LandsOnAMonitor()
    {
        // Client: a small monitor on the left, starting 600 px down, next to a big one.
        ScreenRect[] client = [new(0, 0, 2560, 1440), new(-1280, 600, 1280, 720)];

        // Entering high up on the client's left side: the bounding box's left column is empty there.
        var (x, y) = ScreenManager.MapAcrossEdge([Hd], client, ScreenEdge.Right, 1919, 100, inset: 0);

        Assert.Contains(client, m => m.Contains(x, y));
        Assert.Equal((-1280, 600), (x, y)); // the nearest point is the top of the small monitor facing the server
    }

    [Fact]
    public void MapAcrossEdge_ServerWithMonitorLeftOfPrimary_UsesWholeBoundingBox()
    {
        ScreenRect[] server = [Hd, new(-1920, 0, 1920, 1080)];
        ScreenRect[] client = [new(0, 0, 1920, 1080)];

        // Client above: x spans both server monitors (-1920..1919) onto the client's 0..1919.
        var (x, y) = ScreenManager.MapAcrossEdge(server, client, ScreenEdge.Top, -1920, 0, inset: 0);
        Assert.Equal((0, 1079), (x, y));

        (x, _) = ScreenManager.MapAcrossEdge(server, client, ScreenEdge.Top, 1919, 0, inset: 0);
        Assert.Equal(1919, x);
    }

    [Fact]
    public void GetBounds_CoversAllMonitors()
    {
        ScreenRect[] monitors = [Hd, new(-2560, -360, 2560, 1440)];

        Assert.Equal(new ScreenRect(-2560, -360, 4480, 1440), ScreenManager.GetBounds(monitors));
    }

    [Theory]
    [InlineData(ScreenEdge.Left, ScreenEdge.Right)]
    [InlineData(ScreenEdge.Right, ScreenEdge.Left)]
    [InlineData(ScreenEdge.Top, ScreenEdge.Bottom)]
    [InlineData(ScreenEdge.Bottom, ScreenEdge.Top)]
    public void Opposite(ScreenEdge edge, ScreenEdge expected)
    {
        Assert.Equal(expected, ScreenManager.Opposite(edge));
    }

    // ---- Dwell ----

    [Fact]
    public void Dwell_SwitchesOnlyAfterContinuousPushForTheDelay()
    {
        var dwell = new EdgeDwell(150);

        for (uint t = 1000; t < 1150; t += 8)
            Assert.False(dwell.Update(EdgeContact.Pushing, t));

        Assert.True(dwell.Update(EdgeContact.Pushing, 1150));
    }

    [Fact]
    public void Dwell_QuickFlickDoesNotSwitch()
    {
        var dwell = new EdgeDwell(150);

        Assert.False(dwell.Update(EdgeContact.Pushing, 1000));
        Assert.False(dwell.Update(EdgeContact.Pushing, 1040));
        Assert.False(dwell.Update(EdgeContact.None, 1050)); // moved away
        Assert.False(dwell.Update(EdgeContact.Pushing, 1160)); // a fresh push starts over
        Assert.False(dwell.Update(EdgeContact.Pushing, 1250));
        Assert.True(dwell.Update(EdgeContact.Pushing, 1310));
    }

    [Fact]
    public void Dwell_MovingAlongTheEdgeNeitherStartsNorCancels()
    {
        var dwell = new EdgeDwell(150);

        Assert.False(dwell.Update(EdgeContact.OnEdge, 1000));
        Assert.False(dwell.Update(EdgeContact.OnEdge, 2000));
        Assert.False(dwell.Update(EdgeContact.Pushing, 2010));
        Assert.False(dwell.Update(EdgeContact.OnEdge, 2060));
        Assert.False(dwell.Update(EdgeContact.Pushing, 2100));
        Assert.True(dwell.Update(EdgeContact.Pushing, 2160));
    }

    [Fact]
    public void Dwell_RestingOnTheEdgeThenNudging_StartsOver()
    {
        var dwell = new EdgeDwell(150);

        Assert.False(dwell.Update(EdgeContact.Pushing, 1000));
        Assert.False(dwell.Update(EdgeContact.Pushing, 1000 + EdgeDwell.MaxPushGapMs + 500)); // long pause: restart at 1600
        Assert.False(dwell.Update(EdgeContact.Pushing, 1680));
        Assert.True(dwell.Update(EdgeContact.Pushing, 1750));
    }

    [Fact]
    public void Dwell_ZeroDelay_SwitchesOnFirstPush()
    {
        Assert.True(new EdgeDwell(0).Update(EdgeContact.Pushing, 5));
    }

    [Fact]
    public void Dwell_ResetsAfterSwitching_AndOnReset()
    {
        var dwell = new EdgeDwell(100);
        dwell.Update(EdgeContact.Pushing, 0);
        Assert.True(dwell.Update(EdgeContact.Pushing, 100));
        Assert.False(dwell.Update(EdgeContact.Pushing, 110)); // starts a new push

        dwell.Reset();
        Assert.False(dwell.Update(EdgeContact.Pushing, 200));
        Assert.True(dwell.Update(EdgeContact.Pushing, 300));
    }

    [Fact]
    public void Dwell_SurvivesTickCountWraparound()
    {
        var dwell = new EdgeDwell(150);

        Assert.False(dwell.Update(EdgeContact.Pushing, uint.MaxValue - 50));
        Assert.False(dwell.Update(EdgeContact.Pushing, uint.MaxValue - 10));
        Assert.False(dwell.Update(EdgeContact.Pushing, 40));
        Assert.True(dwell.Update(EdgeContact.Pushing, 100)); // 151 ms after the start
    }
}
