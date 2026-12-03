using System.Globalization;
using System.Runtime.InteropServices;

namespace Edgehop.Screens;

/// <summary>
/// <see cref="To"/> lies beyond <see cref="From"/>'s <see cref="Edge"/>: moving the cursor across
/// that edge of <see cref="From"/>'s screens moves control to <see cref="To"/>. A layout stores every
/// link in both directions (B right of A ⇔ A left of B, with the offset negated).
/// </summary>
/// <param name="Offset">
/// Where <see cref="To"/>'s origin (the top-left of its primary monitor) lies along the shared side, in
/// <see cref="From"/>'s pixels: y for Left/Right, x for Top/Bottom. A point at y on <see cref="From"/>'s right
/// edge enters <see cref="To"/> at y − Offset. 0 (also for layouts saved before offsets existed) lines up
/// the two primary monitors' top (or left) sides.
/// </param>
public readonly record struct LayoutLink(Guid From, ScreenEdge Edge, Guid To, int Offset = 0)
{
    /// <summary>The same link seen from <see cref="To"/>: opposite side, negated offset.</summary>
    public LayoutLink Reversed() => new(To, ScreenManager.Opposite(Edge), From, -Offset);
}

/// <summary>
/// A computer's rectangle in the layout editor (editor units, not pixels): the bounding box of its monitors.
/// <see cref="OriginX"/>/<see cref="OriginY"/> is where its own (0,0), the primary monitor's top-left, lies
/// inside the rectangle, so links can carry real pixel offsets.
/// </summary>
public readonly record struct LayoutTile(Guid Id, double X, double Y, double Width, double Height, double OriginX = 0, double OriginY = 0)
{
    public double Right => X + Width;

    public double Bottom => Y + Height;
}

/// <summary>
/// The arrangement of computers as a list of <see cref="LayoutLink"/>s (spec: "a simple list of
/// (device, edge, neighbour) links"), plus the pure logic around it: lookup and edge routing (hook
/// thread, allocation-free), validation, deriving links from the editor's rectangles, placing a new
/// computer, and arranging rectangles from links.
/// </summary>
public static class ScreenLayout
{
    private static readonly ScreenEdge[] PlacementOrder = [ScreenEdge.Right, ScreenEdge.Left, ScreenEdge.Top, ScreenEdge.Bottom];

    /// <summary>The computer beyond <paramref name="device"/>'s <paramref name="edge"/>, if any.</summary>
    public static Guid? Neighbor(ReadOnlySpan<LayoutLink> links, Guid device, ScreenEdge edge)
    {
        foreach (var link in links)
        {
            if (link.From == device && link.Edge == edge)
                return link.To;
        }

        return null;
    }

    /// <summary>
    /// Multi-computer edge routing: classifies a requested cursor position on <paramref name="device"/>
    /// (with <paramref name="monitors"/>) against every edge of it that leads to a reachable neighbour,
    /// and reports the strongest contact (a push wins over merely touching an edge). An edge leads on only
    /// where a monitor of the neighbour faces it (<see cref="LayoutLink.Offset"/>); elsewhere it's a wall.
    /// <paramref name="screensOf"/> gives a computer's monitors, or null if it can't be reached.
    /// Allocation-free when <paramref name="screensOf"/> is a cached delegate.
    /// </summary>
    public static EdgeContact FindEdge(
        ReadOnlySpan<LayoutLink> links, Guid device, ReadOnlySpan<ScreenRect> monitors, int x, int y, int cornerSize,
        Func<Guid, ScreenRect[]?> screensOf, out LayoutLink found)
    {
        found = default;
        var best = EdgeContact.None;

        foreach (var link in links)
        {
            if (link.From != device)
                continue;

            var contact = ScreenManager.GetEdgeContact(monitors, link.Edge, x, y, cornerSize);
            if (contact <= best || screensOf(link.To) is not { } neighbor)
                continue;

            var (cx, cy) = ScreenManager.Clamp(monitors, x, y);
            var along = (link.Edge is ScreenEdge.Left or ScreenEdge.Right ? cy : cx) - link.Offset;
            if (!ScreenManager.TryEnter(neighbor, link.Edge, along, 0, out _, out _))
                continue;

            best = contact;
            found = link;
            if (contact == EdgeContact.Pushing)
                break;
        }

        return best;
    }

    /// <summary>
    /// Returns null if the links form a valid layout, otherwise a message for the user: no
    /// computer next to itself, at most one neighbour per side, and every link has its reverse
    /// (same two computers, opposite side, negated offset).
    /// </summary>
    public static string? Validate(IReadOnlyList<LayoutLink> links, Func<Guid, string> name)
    {
        var sides = new HashSet<(Guid, ScreenEdge)>();
        foreach (var link in links)
        {
            if (link.From == link.To)
                return $"{name(link.From)} can't be next to itself.";

            if (!sides.Add((link.From, link.Edge)))
                return $"{name(link.From)} has more than one computer on its {Describe(link.Edge)} side. Keep one per side.";

            if (!links.Contains(link.Reversed()))
                return $"The layout is inconsistent around {name(link.From)}.";
        }

        return null;
    }

    /// <summary>
    /// Links between rectangles that touch along a side (within <paramref name="tolerance"/>, with
    /// a real overlap along it: touching only at a corner doesn't count). Both directions. The offset
    /// is the distance between the two origins along the side, converted to pixels with
    /// <paramref name="scale"/> (editor units per pixel); rounding is symmetric, so the two directions stay negated.
    /// </summary>
    public static List<LayoutLink> DeriveLinks(IReadOnlyList<LayoutTile> tiles, double scale = 1, double tolerance = 0.5)
    {
        var links = new List<LayoutLink>();
        foreach (var a in tiles)
        {
            foreach (var b in tiles)
            {
                if (a.Id == b.Id)
                    continue;

                var verticalOverlap = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y);
                var horizontalOverlap = Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X);
                var offsetY = Pixels(b.Y + b.OriginY - (a.Y + a.OriginY), scale);
                var offsetX = Pixels(b.X + b.OriginX - (a.X + a.OriginX), scale);

                if (verticalOverlap > tolerance && Math.Abs(b.X - a.Right) <= tolerance)
                    links.Add(new LayoutLink(a.Id, ScreenEdge.Right, b.Id, offsetY));
                else if (verticalOverlap > tolerance && Math.Abs(a.X - b.Right) <= tolerance)
                    links.Add(new LayoutLink(a.Id, ScreenEdge.Left, b.Id, offsetY));
                else if (horizontalOverlap > tolerance && Math.Abs(b.Y - a.Bottom) <= tolerance)
                    links.Add(new LayoutLink(a.Id, ScreenEdge.Bottom, b.Id, offsetX));
                else if (horizontalOverlap > tolerance && Math.Abs(a.Y - b.Bottom) <= tolerance)
                    links.Add(new LayoutLink(a.Id, ScreenEdge.Top, b.Id, offsetX));
            }
        }

        return links;
    }

    private static int Pixels(double units, double scale) => (int)Math.Round(units / scale, MidpointRounding.AwayFromZero);

    /// <summary>
    /// Adds <paramref name="device"/> on the first free side, trying the server first (right,
    /// left, top, bottom), then the computers next to it, nearest first. Unchanged if the device
    /// is already placed or no side is free.
    /// </summary>
    public static List<LayoutLink> PlaceNew(IReadOnlyList<LayoutLink> links, Guid server, Guid device)
    {
        var result = links.ToList();
        if (device == server || result.Any(l => l.From == device))
            return result;

        var visited = new HashSet<Guid> { server };
        var queue = new Queue<Guid>([server]);
        while (queue.TryDequeue(out var host))
        {
            foreach (var edge in PlacementOrder)
            {
                if (Neighbor(CollectionsMarshal.AsSpan(result), host, edge) is not null)
                    continue;

                var link = new LayoutLink(host, edge, device); // offset 0: primary monitors lined up
                result.Add(link);
                result.Add(link.Reversed());
                return result;
            }

            foreach (var link in result.Where(l => l.From == host))
            {
                if (visited.Add(link.To))
                    queue.Enqueue(link.To);
            }
        }

        return result;
    }

    /// <summary>
    /// The editor shows only the computers in <paramref name="shown"/>. Its <paramref name="edited"/>
    /// links, plus each <paramref name="saved"/> link to or from a hidden computer whose sides
    /// are still free on both ends. A side the editor has filled wins over a hidden neighbour.
    /// </summary>
    public static List<LayoutLink> KeepHidden(IReadOnlyList<LayoutLink> saved, IReadOnlyList<LayoutLink> edited, IReadOnlySet<Guid> shown)
    {
        var taken = edited.Select(l => (l.From, l.Edge)).ToHashSet();
        var result = edited.ToList();
        result.AddRange(saved.Where(l =>
            (!shown.Contains(l.From) || !shown.Contains(l.To))
            && !taken.Contains((l.From, l.Edge))
            && !taken.Contains((l.To, ScreenManager.Opposite(l.Edge)))));
        return result;
    }

    public static List<LayoutLink> RemoveDevice(IReadOnlyList<LayoutLink> links, Guid device) =>
        links.Where(l => l.From != device && l.To != device).ToList();

    /// <summary>
    /// Rectangles for the editor: <paramref name="root"/> at (0,0), each linked computer placed
    /// against the side it's linked on, at its offset (pixels × <paramref name="scale"/>). <paramref name="shapes"/>
    /// gives each computer's size and origin (their X and Y are ignored). Computers that can't be reached
    /// (or would overlap one already placed) are left out.
    /// </summary>
    public static Dictionary<Guid, LayoutTile> Arrange(
        IReadOnlyList<LayoutLink> links, Guid root, IReadOnlyDictionary<Guid, LayoutTile> shapes, double scale = 1)
    {
        var placed = new Dictionary<Guid, LayoutTile>();
        if (!shapes.TryGetValue(root, out var rootShape))
            return placed;

        placed[root] = rootShape with { Id = root, X = 0, Y = 0 };
        var queue = new Queue<Guid>([root]);
        while (queue.TryDequeue(out var id))
        {
            var p = placed[id];
            foreach (var link in links.Where(l => l.From == id))
            {
                if (placed.ContainsKey(link.To) || !shapes.TryGetValue(link.To, out var shape))
                    continue;

                // Along the side, the neighbour's origin lies Offset pixels from this computer's origin.
                var y = p.Y + p.OriginY + link.Offset * scale - shape.OriginY;
                var x = p.X + p.OriginX + link.Offset * scale - shape.OriginX;
                var (tx, ty) = link.Edge switch
                {
                    ScreenEdge.Right => (p.Right, y),
                    ScreenEdge.Left => (p.X - shape.Width, y),
                    ScreenEdge.Top => (x, p.Y - shape.Height),
                    _ => (x, p.Bottom),
                };
                var tile = shape with { Id = link.To, X = tx, Y = ty };

                if (Overlaps(tile, placed.Values))
                    continue;

                placed[link.To] = tile;
                queue.Enqueue(link.To);
            }
        }

        return placed;
    }

    /// <summary>
    /// Editor drag-and-drop: moves <paramref name="moving"/> against the nearest side of another
    /// rectangle if one is within <paramref name="distance"/>, keeping at least
    /// <paramref name="minOverlap"/> of shared side and aligning ends that are close. Otherwise unchanged.
    /// </summary>
    public static LayoutTile Snap(LayoutTile moving, IReadOnlyList<LayoutTile> others, double distance, double minOverlap)
    {
        var best = moving;
        var bestDistance = distance;
        var align = distance / 2;

        foreach (var o in others)
        {
            if (o.Id == moving.Id)
                continue;

            var y = AlignAlong(moving.Y, moving.Height, moving.OriginY, o.Y, o.Height, o.OriginY, minOverlap, align);
            var x = AlignAlong(moving.X, moving.Width, moving.OriginX, o.X, o.Width, o.OriginX, minOverlap, align);

            foreach (var (cx, cy) in (ReadOnlySpan<(double, double)>)
                     [(o.Right, y), (o.X - moving.Width, y), (x, o.Bottom), (x, o.Y - moving.Height)])
            {
                var d = Math.Sqrt((cx - moving.X) * (cx - moving.X) + (cy - moving.Y) * (cy - moving.Y));
                if (d <= bestDistance)
                {
                    bestDistance = d;
                    best = moving with { X = cx, Y = cy };
                }
            }
        }

        return best;
    }

    /// <summary>True if <paramref name="tile"/> covers part of any other rectangle (touching is fine).</summary>
    public static bool Overlaps(LayoutTile tile, IEnumerable<LayoutTile> others, double tolerance = 0.5) =>
        others.Any(o => o.Id != tile.Id
            && Math.Min(tile.Right, o.Right) - Math.Max(tile.X, o.X) > tolerance
            && Math.Min(tile.Bottom, o.Bottom) - Math.Max(tile.Y, o.Y) > tolerance);

    public static string Describe(ScreenEdge edge) => edge.ToString().ToLower(CultureInfo.InvariantCulture);

    /// <summary>
    /// Position along a side: keeps some overlap with the other rectangle and snaps to the closest of
    /// starts, ends or origins (primary monitors) lined up, if one is close.
    /// </summary>
    private static double AlignAlong(
        double position, double length, double origin, double otherStart, double otherLength, double otherOrigin, double minOverlap, double align)
    {
        var low = otherStart - length + Math.Min(minOverlap, Math.Min(length, otherLength));
        var high = otherStart + otherLength - Math.Min(minOverlap, Math.Min(length, otherLength));
        var p = Math.Max(low, Math.Min(high, position));

        var best = p;
        var bestDistance = double.PositiveInfinity;
        foreach (var candidate in (ReadOnlySpan<double>)[otherStart, otherStart + otherLength - length, otherStart + otherOrigin - origin])
        {
            var distance = Math.Abs(p - candidate);
            if (distance <= align && distance < bestDistance) // on a tie the earlier one wins: starts, then ends
                (best, bestDistance) = (candidate, distance);
        }

        return best;
    }
}
