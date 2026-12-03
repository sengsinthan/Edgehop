using Edgehop.Screens;

namespace Edgehop.Tests;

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

    // ---- Mapping (one to one, at the link's offset) ----

    private static readonly ScreenRect[] StackedServer = [new(0, 0, 1920, 1200), new(0, -1080, 1920, 1080)]; // main below, one above

    [Theory]
    [InlineData(1920, 1080, 2560, 1440)]
    [InlineData(2560, 1440, 1920, 1080)]
    [InlineData(2560, 1600, 3840, 2160)] // 150% DPI changes nothing: everything is physical pixels
    public void ServerToClientAndBack_KeepsTheSameHeight(int serverWidth, int serverHeight, int clientWidth, int clientHeight)
    {
        ScreenRect[] server = [new(0, 0, serverWidth, serverHeight)];
        ScreenRect[] client = [new(0, 0, clientWidth, clientHeight)];
        const int y = 300;

        // Client on the right: enter on its left edge, same y.
        Assert.Equal((0, y), ScreenManager.MapAcrossEdge(server, client, ScreenEdge.Right, serverWidth + 20, y, offset: 0, inset: 0));

        // Return through the client's left edge: one pixel inside the server's right edge, same y.
        Assert.Equal((serverWidth - 2, y), ScreenManager.MapAcrossEdge(client, server, ScreenEdge.Left, -5, y, offset: 0, inset: 1));
    }

    [Fact]
    public void Offset_ShiftsThePositionAlongTheSide_BothWays()
    {
        ScreenRect[] client = [new(0, 0, 2560, 1440)];
        var link = new LayoutLink(Guid.Empty, ScreenEdge.Right, Guid.Empty, Offset: 200); // client's top at server y=200

        Assert.Equal((0, 300), ScreenManager.MapAcrossEdge([Hd], client, ScreenEdge.Right, 1919, 500, link.Offset, inset: 0));
        Assert.Equal((1918, 500), ScreenManager.MapAcrossEdge(client, [Hd], ScreenEdge.Left, 0, 300, link.Reversed().Offset, inset: 1));
    }

    [Fact]
    public void StackedServer_ClientBesideTheMainMonitor_TopsLineUp()
    {
        ScreenRect[] client = [Hd];

        // Offset 0: the client's top lines up with the main monitor's top, not with the monitor above it.
        Assert.Equal((0, 100), ScreenManager.MapAcrossEdge(StackedServer, client, ScreenEdge.Right, 1919, 100, offset: 0, inset: 0));
        Assert.Equal((1918, 100), ScreenManager.MapAcrossEdge(client, StackedServer, ScreenEdge.Left, 0, 100, offset: 0, inset: 1));

        // Beside the upper monitor instead: offset -1080.
        Assert.Equal((0, 80), ScreenManager.MapAcrossEdge(StackedServer, client, ScreenEdge.Right, 1919, -1000, offset: -1080, inset: 0));
        Assert.Equal((1918, -1000), ScreenManager.MapAcrossEdge(client, StackedServer, ScreenEdge.Left, 0, 80, offset: 1080, inset: 1));
    }

    [Theory]
    [InlineData(ScreenEdge.Left, 2559, 540)]
    [InlineData(ScreenEdge.Right, 0, 540)]
    [InlineData(ScreenEdge.Top, 960, 1439)]
    [InlineData(ScreenEdge.Bottom, 960, 0)]
    public void MapAcrossEdge_EntersOnTheFacingSide(ScreenEdge edge, int expectedX, int expectedY)
    {
        ScreenRect[] client = [new(0, 0, 2560, 1440)];
        var (x, y) = edge switch
        {
            ScreenEdge.Left => (0, 540),
            ScreenEdge.Right => (1919, 540),
            ScreenEdge.Top => (960, 0),
            _ => (960, 1079),
        };

        Assert.Equal((expectedX, expectedY), ScreenManager.MapAcrossEdge([Hd], client, edge, x, y, offset: 0, inset: 0));
    }

    [Fact]
    public void TryEnter_PicksTheMonitorFacingTheOtherComputer()
    {
        // Client: a small monitor on the left, from y=600 down, next to a big one.
        ScreenRect[] client = [new(0, 0, 2560, 1440), new(-1280, 600, 1280, 720)];

        Assert.True(ScreenManager.TryEnter(client, ScreenEdge.Right, 700, 0, out var x, out var y));
        Assert.Equal((-1280, 700), (x, y)); // the small one is outermost on the left

        Assert.True(ScreenManager.TryEnter(client, ScreenEdge.Right, 100, 0, out x, out y));
        Assert.Equal((0, 100), (x, y)); // above the small one, the big one faces the server
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1080)]
    [InlineData(5000)]
    public void TryEnter_NothingThere_IsFalse(int along)
    {
        Assert.False(ScreenManager.TryEnter([Hd], ScreenEdge.Right, along, 0, out _, out _));
    }

    [Fact]
    public void MapAcrossEdge_WhereNothingFaces_LandsOnTheNearestMonitor()
    {
        Assert.Equal((0, 1079), ScreenManager.MapAcrossEdge(StackedServer, [Hd], ScreenEdge.Right, 1919, 1150, offset: 0, inset: 0));
        Assert.Equal((0, 0), ScreenManager.MapAcrossEdge(StackedServer, [Hd], ScreenEdge.Right, 1919, -500, offset: 0, inset: 0));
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
