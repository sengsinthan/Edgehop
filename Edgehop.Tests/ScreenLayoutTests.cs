using Edgehop.Screens;

namespace Edgehop.Tests;

/// <summary>Layout links: derivation from the editor, validation, placement and multi-computer edge routing.</summary>
public sealed class ScreenLayoutTests
{
    private static readonly Guid A = new("aaaaaaaa-0000-0000-0000-000000000000"); // server
    private static readonly Guid B = new("bbbbbbbb-0000-0000-0000-000000000000");
    private static readonly Guid C = new("cccccccc-0000-0000-0000-000000000000");
    private static readonly Guid D = new("dddddddd-0000-0000-0000-000000000000");

    private static readonly ScreenRect[] Hd = [new(0, 0, 1920, 1080)];

    /// <summary>A | B, with C below B.</summary>
    private static readonly LayoutLink[] AbC =
    [
        new(A, ScreenEdge.Right, B), new(B, ScreenEdge.Left, A),
        new(B, ScreenEdge.Bottom, C), new(C, ScreenEdge.Top, B),
    ];

    private static string Name(Guid id) => id == A ? "A" : id == B ? "B" : id == C ? "C" : "D";

    // ---- Lookup ----

    [Fact]
    public void Neighbor_FindsTheLinkedComputer()
    {
        Assert.Equal(B, ScreenLayout.Neighbor(AbC, A, ScreenEdge.Right));
        Assert.Equal(C, ScreenLayout.Neighbor(AbC, B, ScreenEdge.Bottom));
        Assert.Null(ScreenLayout.Neighbor(AbC, A, ScreenEdge.Left));
        Assert.Null(ScreenLayout.Neighbor(AbC, C, ScreenEdge.Bottom));
    }

    // ---- Multi-computer edge routing ----

    [Fact]
    public void FindEdge_FromServer_PushingRight_GoesToB()
    {
        var contact = ScreenLayout.FindEdge(AbC, A, Hd, 1950, 500, 10, _ => Hd, out var link);

        Assert.Equal(EdgeContact.Pushing, contact);
        Assert.Equal(ScreenEdge.Right, link.Edge);
        Assert.Equal(B, link.To);
    }

    [Fact]
    public void FindEdge_FromB_RoutesDownToC_AndLeftToTheServer()
    {
        Assert.Equal(EdgeContact.Pushing, ScreenLayout.FindEdge(AbC, B, Hd, 900, 1100, 10, _ => Hd, out var link));
        Assert.Equal((ScreenEdge.Bottom, C), (link.Edge, link.To));

        Assert.Equal(EdgeContact.Pushing, ScreenLayout.FindEdge(AbC, B, Hd, -5, 500, 10, _ => Hd, out link));
        Assert.Equal((ScreenEdge.Left, A), (link.Edge, link.To));
    }

    [Fact]
    public void FindEdge_FromC_UpGoesToB_OtherSidesLeadNowhere()
    {
        Assert.Equal(EdgeContact.Pushing, ScreenLayout.FindEdge(AbC, C, Hd, 900, -3, 10, _ => Hd, out var link));
        Assert.Equal(B, link.To);

        Assert.Equal(EdgeContact.None, ScreenLayout.FindEdge(AbC, C, Hd, -5, 500, 10, _ => Hd, out _));
        Assert.Equal(EdgeContact.None, ScreenLayout.FindEdge(AbC, C, Hd, 1950, 500, 10, _ => Hd, out _));
    }

    [Fact]
    public void FindEdge_UnreachableNeighbor_IsIgnored()
    {
        // C is offline: B's bottom edge behaves like a plain screen edge.
        Assert.Equal(EdgeContact.None, ScreenLayout.FindEdge(AbC, B, Hd, 900, 1100, 10, id => id != C ? Hd : null, out _));
    }

    [Fact]
    public void FindEdge_OnTheEdgeWithoutPushing_IsOnEdge()
    {
        Assert.Equal(EdgeContact.OnEdge, ScreenLayout.FindEdge(AbC, A, Hd, 1919, 500, 10, _ => Hd, out var link));
        Assert.Equal(B, link.To);
    }

    /// <summary>The server has its main monitor with a second one above; the client is a single 1080p screen.</summary>
    private static readonly ScreenRect[] StackedServer = [new(0, 0, 1920, 1200), new(0, -1080, 1920, 1080)];

    [Theory]
    [InlineData(0, 500, EdgeContact.Pushing)]
    [InlineData(0, 1150, EdgeContact.None)]      // the main monitor reaches below the client: a wall there
    [InlineData(0, -500, EdgeContact.None)]      // the monitor above has nothing beside it
    [InlineData(-1080, -500, EdgeContact.Pushing)] // client beside the upper monitor instead
    [InlineData(-1080, 500, EdgeContact.None)]
    public void FindEdge_SwitchesOnlyWhereTheNeighboursMonitorFacesTheEdge(int offset, int y, EdgeContact expected)
    {
        LayoutLink[] links = [new(A, ScreenEdge.Right, B, offset), new(B, ScreenEdge.Left, A, -offset)];

        Assert.Equal(expected, ScreenLayout.FindEdge(links, A, StackedServer, 1950, y, 10, id => id == A ? StackedServer : Hd, out var link));
        if (expected != EdgeContact.None)
            Assert.Equal(offset, link.Offset);
    }

    [Fact]
    public void FindEdge_Return_UsesTheReverseOffset()
    {
        LayoutLink[] links = [new(A, ScreenEdge.Right, B, -1080), new(B, ScreenEdge.Left, A, 1080)];

        // From anywhere on the client's left edge: it faces the server's upper monitor.
        Assert.Equal(EdgeContact.Pushing, ScreenLayout.FindEdge(links, B, Hd, -5, 500, 10, id => id == A ? StackedServer : Hd, out var link));
        Assert.Equal((A, 1080), (link.To, link.Offset));
    }

    // ---- Validation ----

    [Fact]
    public void Validate_AcceptsAConsistentLayout()
    {
        Assert.Null(ScreenLayout.Validate(AbC, Name));
        Assert.Null(ScreenLayout.Validate([], Name));
    }

    [Fact]
    public void Validate_RejectsTwoComputersOnOneSide()
    {
        LayoutLink[] links =
        [
            new(A, ScreenEdge.Right, B), new(B, ScreenEdge.Left, A),
            new(A, ScreenEdge.Right, C), new(C, ScreenEdge.Left, A),
        ];

        Assert.Equal("A has more than one computer on its right side. Keep one per side.", ScreenLayout.Validate(links, Name));
    }

    [Fact]
    public void Validate_RejectsMissingReverseAndSelfLinks()
    {
        Assert.NotNull(ScreenLayout.Validate([new(A, ScreenEdge.Right, B)], Name));
        Assert.NotNull(ScreenLayout.Validate([new(A, ScreenEdge.Right, B), new(B, ScreenEdge.Top, A)], Name));
        Assert.NotNull(ScreenLayout.Validate([new(A, ScreenEdge.Right, A), new(A, ScreenEdge.Left, A)], Name));
    }

    [Fact]
    public void Validate_OffsetsMustBeNegatedInReverse()
    {
        Assert.Null(ScreenLayout.Validate([new(A, ScreenEdge.Right, B, 120), new(B, ScreenEdge.Left, A, -120)], Name));
        Assert.Equal("The layout is inconsistent around A.",
            ScreenLayout.Validate([new(A, ScreenEdge.Right, B, 120), new(B, ScreenEdge.Left, A, 120)], Name));
    }

    // ---- Layout → links ----

    [Fact]
    public void DeriveLinks_ABesideBWithCBelowB()
    {
        LayoutTile[] tiles =
        [
            new(A, 0, 0, 192, 108),
            new(B, 192, 20, 256, 144),
            new(C, 220, 164, 192, 108),
        ];

        var links = ScreenLayout.DeriveLinks(tiles);

        // B's top is 20 below A's, C's left 28 right of B's (scale 1: editor units are pixels).
        LayoutLink[] expected =
        [
            new(A, ScreenEdge.Right, B, 20), new(B, ScreenEdge.Left, A, -20),
            new(B, ScreenEdge.Bottom, C, 28), new(C, ScreenEdge.Top, B, -28),
        ];
        Assert.Equal(expected.OrderBy(l => l.ToString()), links.OrderBy(l => l.ToString()));
    }

    [Theory]
    [InlineData(108, 0)]       // beside the main monitor, tops lined up
    [InlineData(0, -1080)]     // beside the upper monitor
    [InlineData(120, 120)]     // bottoms of client and main monitor lined up (1200 − 1080)
    [InlineData(112.04, 40)]   // rounds to whole pixels (40.4)
    public void DeriveLinks_OffsetIsInPixels_BetweenPrimaryMonitors(double clientY, int expectedOffset)
    {
        // Scale 0.1: the stacked server is 192 × 228 with its origin (main monitor) 108 down; the client 192 × 108.
        var server = new LayoutTile(A, 0, 0, 192, 228, 0, 108);
        var client = new LayoutTile(B, 192, clientY, 192, 108);

        var links = ScreenLayout.DeriveLinks([server, client], scale: 0.1);

        Assert.Contains(new LayoutLink(A, ScreenEdge.Right, B, expectedOffset), links);
        Assert.Contains(new LayoutLink(B, ScreenEdge.Left, A, -expectedOffset), links);
    }

    [Fact]
    public void DeriveLinks_StackedAndSideBySide()
    {
        LayoutTile[] tiles = [new(A, 0, 0, 100, 50), new(B, 0, -50, 100, 50), new(C, -80, 0, 80, 50)];

        var links = ScreenLayout.DeriveLinks(tiles);

        Assert.Contains(new LayoutLink(A, ScreenEdge.Top, B), links);
        Assert.Contains(new LayoutLink(B, ScreenEdge.Bottom, A), links);
        Assert.Contains(new LayoutLink(A, ScreenEdge.Left, C), links);
        Assert.Contains(new LayoutLink(C, ScreenEdge.Right, A), links);
        Assert.Equal(4, links.Count); // B and C touch only at a corner
    }

    [Fact]
    public void DeriveLinks_NotTouching_NoLinks()
    {
        LayoutTile[] tiles = [new(A, 0, 0, 100, 50), new(B, 110, 0, 100, 50), new(C, 0, 52, 100, 50)];

        Assert.Empty(ScreenLayout.DeriveLinks(tiles));
    }

    [Fact]
    public void DeriveLinks_TwoComputersOnOneSide_FailValidation()
    {
        LayoutTile[] tiles = [new(A, 0, 0, 100, 100), new(B, 100, 0, 100, 50), new(C, 100, 50, 100, 50)];

        var links = ScreenLayout.DeriveLinks(tiles);

        Assert.NotNull(ScreenLayout.Validate(links, Name));
    }

    // ---- Placing a new computer ----

    [Fact]
    public void PlaceNew_FillsServerSidesFirst_RightLeftTopBottom()
    {
        var links = ScreenLayout.PlaceNew([], A, B);
        Assert.Equal(B, ScreenLayout.Neighbor(links.ToArray(), A, ScreenEdge.Right));
        Assert.Equal(A, ScreenLayout.Neighbor(links.ToArray(), B, ScreenEdge.Left));

        links = ScreenLayout.PlaceNew(links, A, C);
        Assert.Equal(C, ScreenLayout.Neighbor(links.ToArray(), A, ScreenEdge.Left));

        links = ScreenLayout.PlaceNew(links, A, D);
        Assert.Equal(D, ScreenLayout.Neighbor(links.ToArray(), A, ScreenEdge.Top));
        Assert.Null(ScreenLayout.Validate(links, Name));
    }

    [Fact]
    public void PlaceNew_ServerFull_UsesANeighbour()
    {
        var e = Guid.NewGuid();
        var links = new List<LayoutLink>();
        foreach (var id in new[] { B, C, D, e })
            links = ScreenLayout.PlaceNew(links, A, id);

        var f = Guid.NewGuid();
        links = ScreenLayout.PlaceNew(links, A, f);

        Assert.Equal(f, ScreenLayout.Neighbor(links.ToArray(), B, ScreenEdge.Right)); // B is right of A; its right side is free
        Assert.Null(ScreenLayout.Validate(links, _ => "x"));
    }

    [Fact]
    public void PlaceNew_AlreadyPlaced_Unchanged()
    {
        Assert.Equal(AbC, ScreenLayout.PlaceNew(AbC, A, C));
        Assert.Equal(AbC, ScreenLayout.PlaceNew(AbC, A, A));
    }

    [Fact]
    public void RemoveDevice_DropsItsLinksBothWays()
    {
        var links = ScreenLayout.RemoveDevice(AbC, C);

        Assert.Equal([new(A, ScreenEdge.Right, B), new(B, ScreenEdge.Left, A)], links);
    }

    // ---- Editor showing connected computers only ----

    [Fact]
    public void KeepHidden_KeepsLinksOfHiddenComputers()
    {
        // C is offline: the editor shows A | B, unchanged.
        var edited = new LayoutLink[] { new(A, ScreenEdge.Right, B), new(B, ScreenEdge.Left, A) };

        var links = ScreenLayout.KeepHidden(AbC, edited, new HashSet<Guid> { A, B });

        Assert.Equal(AbC.OrderBy(l => l.ToString()), links.OrderBy(l => l.ToString()));
        Assert.Null(ScreenLayout.Validate(links, Name));
    }

    [Fact]
    public void KeepHidden_DropsHiddenLinkWhoseSideIsNowTaken()
    {
        // C is offline below B; D (connected) is now placed below B in the editor.
        var edited = new LayoutLink[]
        {
            new(A, ScreenEdge.Right, B), new(B, ScreenEdge.Left, A),
            new(B, ScreenEdge.Bottom, D), new(D, ScreenEdge.Top, B),
        };

        var links = ScreenLayout.KeepHidden(AbC, edited, new HashSet<Guid> { A, B, D });

        Assert.Equal(edited.OrderBy(l => l.ToString()), links.OrderBy(l => l.ToString()));
        Assert.Null(ScreenLayout.Validate(links, Name));
    }

    [Fact]
    public void KeepHidden_DropsLinksBetweenShownComputers()
    {
        // B moved away from A in the editor: the saved A | B link goes, C below B stays.
        var links = ScreenLayout.KeepHidden(AbC, [], new HashSet<Guid> { A, B });

        Assert.Equal([new(B, ScreenEdge.Bottom, C), new(C, ScreenEdge.Top, B)], links);
    }

    // ---- Links → editor rectangles ----

    [Fact]
    public void Arrange_ThenDerive_GivesTheSameLinks()
    {
        var shapes = Shapes((A, 192, 108), (B, 256, 144), (C, 192, 108));

        var tiles = ScreenLayout.Arrange(AbC, A, shapes);

        Assert.Equal(3, tiles.Count);
        Assert.Equal(new LayoutTile(A, 0, 0, 192, 108), tiles[A]);
        Assert.Equal((192, 0), (tiles[B].X, tiles[B].Y)); // offset 0: tops lined up
        Assert.Equal((192, tiles[B].Bottom), (tiles[C].X, tiles[C].Y));
        Assert.Equal(AbC.OrderBy(l => l.ToString()), ScreenLayout.DeriveLinks(tiles.Values.ToList()).OrderBy(l => l.ToString()));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1080)]
    [InlineData(120)]
    [InlineData(-37)]
    public void Arrange_PlacesAtTheOffset_AndDeriveGivesItBack(int offset)
    {
        // Scale 0.1, the stacked server with its origin 108 down.
        var shapes = new Dictionary<Guid, LayoutTile> { [A] = new(A, 0, 0, 192, 228, 0, 108), [B] = new(B, 0, 0, 192, 108) };
        LayoutLink[] links = [new(A, ScreenEdge.Right, B, offset), new(B, ScreenEdge.Left, A, -offset)];

        var tiles = ScreenLayout.Arrange(links, A, shapes, scale: 0.1);

        Assert.Equal(192, tiles[B].X);
        Assert.Equal(108 + offset * 0.1, tiles[B].Y, 6);
        Assert.Equal(links.OrderBy(l => l.ToString()), ScreenLayout.DeriveLinks(tiles.Values.ToList(), scale: 0.1).OrderBy(l => l.ToString()));
    }

    [Fact]
    public void Arrange_LeavesOutUnreachableComputers()
    {
        var shapes = Shapes((A, 100, 50), (B, 100, 50), (D, 100, 50));

        var tiles = ScreenLayout.Arrange([new(A, ScreenEdge.Right, B), new(B, ScreenEdge.Left, A)], A, shapes);

        Assert.False(tiles.ContainsKey(D));
    }

    private static Dictionary<Guid, LayoutTile> Shapes(params (Guid Id, double Width, double Height)[] sizes) =>
        sizes.ToDictionary(s => s.Id, s => new LayoutTile(s.Id, 0, 0, s.Width, s.Height));

    // ---- Snapping ----

    [Fact]
    public void Snap_DroppedNearTheRightSide_TouchesIt()
    {
        var a = new LayoutTile(A, 0, 0, 100, 50);
        var b = new LayoutTile(B, 112, 23, 100, 50);

        var snapped = ScreenLayout.Snap(b, [a], 30, 10);

        Assert.Equal(100, snapped.X);
        Assert.Equal(23, snapped.Y);
        Assert.Single(ScreenLayout.DeriveLinks([a, snapped]), l => l.From == A);
    }

    [Fact]
    public void Snap_AlignsCloseEnds()
    {
        var a = new LayoutTile(A, 0, 0, 100, 50);

        Assert.Equal(0, ScreenLayout.Snap(new LayoutTile(B, 105, 6, 100, 50), [a], 30, 10).Y);  // tops align
        Assert.Equal(0, ScreenLayout.Snap(new LayoutTile(B, 4, 58, 100, 50), [a], 30, 10).X);   // lefts align
    }

    [Fact]
    public void Snap_LinesUpPrimaryMonitors()
    {
        // The stacked server's main monitor starts 108 down; the client's top lands 4 below it.
        var server = new LayoutTile(A, 0, 0, 192, 228, 0, 108);

        var snapped = ScreenLayout.Snap(new LayoutTile(B, 196, 112, 192, 108), [server], 30, 10);

        Assert.Equal((192, 108), (snapped.X, snapped.Y));
    }

    [Fact]
    public void Snap_KeepsSomeOverlapAlongTheSide()
    {
        var a = new LayoutTile(A, 0, 0, 100, 50);

        var snapped = ScreenLayout.Snap(new LayoutTile(B, 110, 45, 100, 50), [a], 30, 10);

        Assert.Equal(100, snapped.X);
        Assert.Equal(40, snapped.Y); // pulled up so 10 units of the side are shared
    }

    [Fact]
    public void Snap_FarFromEverything_Unchanged()
    {
        var b = new LayoutTile(B, 300, 300, 100, 50);

        Assert.Equal(b, ScreenLayout.Snap(b, [new LayoutTile(A, 0, 0, 100, 50)], 30, 10));
    }

    [Fact]
    public void Overlaps_TouchingIsFine_CoveringIsNot()
    {
        var a = new LayoutTile(A, 0, 0, 100, 50);

        Assert.False(ScreenLayout.Overlaps(new LayoutTile(B, 100, 0, 100, 50), [a]));
        Assert.True(ScreenLayout.Overlaps(new LayoutTile(B, 90, 10, 100, 50), [a]));
        Assert.False(ScreenLayout.Overlaps(a, [a])); // itself
    }
}
