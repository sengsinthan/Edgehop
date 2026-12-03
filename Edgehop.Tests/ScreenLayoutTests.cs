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
        var contact = ScreenLayout.FindEdge(AbC, A, Hd, 1950, 500, 10, _ => true, out var edge, out var neighbor);

        Assert.Equal(EdgeContact.Pushing, contact);
        Assert.Equal(ScreenEdge.Right, edge);
        Assert.Equal(B, neighbor);
    }

    [Fact]
    public void FindEdge_FromB_RoutesDownToC_AndLeftToTheServer()
    {
        Assert.Equal(EdgeContact.Pushing, ScreenLayout.FindEdge(AbC, B, Hd, 900, 1100, 10, _ => true, out var edge, out var neighbor));
        Assert.Equal((ScreenEdge.Bottom, C), (edge, neighbor));

        Assert.Equal(EdgeContact.Pushing, ScreenLayout.FindEdge(AbC, B, Hd, -5, 500, 10, _ => true, out edge, out neighbor));
        Assert.Equal((ScreenEdge.Left, A), (edge, neighbor));
    }

    [Fact]
    public void FindEdge_FromC_UpGoesToB_OtherSidesLeadNowhere()
    {
        Assert.Equal(EdgeContact.Pushing, ScreenLayout.FindEdge(AbC, C, Hd, 900, -3, 10, _ => true, out _, out var neighbor));
        Assert.Equal(B, neighbor);

        Assert.Equal(EdgeContact.None, ScreenLayout.FindEdge(AbC, C, Hd, -5, 500, 10, _ => true, out _, out _));
        Assert.Equal(EdgeContact.None, ScreenLayout.FindEdge(AbC, C, Hd, 1950, 500, 10, _ => true, out _, out _));
    }

    [Fact]
    public void FindEdge_UnreachableNeighbor_IsIgnored()
    {
        // C is offline: B's bottom edge behaves like a plain screen edge.
        Assert.Equal(EdgeContact.None, ScreenLayout.FindEdge(AbC, B, Hd, 900, 1100, 10, id => id != C, out _, out _));
    }

    [Fact]
    public void FindEdge_OnTheEdgeWithoutPushing_IsOnEdge()
    {
        Assert.Equal(EdgeContact.OnEdge, ScreenLayout.FindEdge(AbC, A, Hd, 1919, 500, 10, _ => true, out _, out var neighbor));
        Assert.Equal(B, neighbor);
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

        Assert.Equal(AbC.OrderBy(l => l.ToString()), links.OrderBy(l => l.ToString()));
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
        var sizes = new Dictionary<Guid, (double, double)> { [A] = (192, 108), [B] = (256, 144), [C] = (192, 108) };

        var tiles = ScreenLayout.Arrange(AbC, A, sizes);

        Assert.Equal(3, tiles.Count);
        Assert.Equal(new LayoutTile(A, 0, 0, 192, 108), tiles[A]);
        Assert.Equal(192, tiles[B].X);
        Assert.Equal(tiles[B].Bottom, tiles[C].Y);
        Assert.Equal(AbC.OrderBy(l => l.ToString()), ScreenLayout.DeriveLinks(tiles.Values.ToList()).OrderBy(l => l.ToString()));
    }

    [Fact]
    public void Arrange_LeavesOutUnreachableComputers()
    {
        var sizes = new Dictionary<Guid, (double, double)> { [A] = (100, 50), [B] = (100, 50), [D] = (100, 50) };

        var tiles = ScreenLayout.Arrange([new(A, ScreenEdge.Right, B), new(B, ScreenEdge.Left, A)], A, sizes);

        Assert.False(tiles.ContainsKey(D));
    }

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
