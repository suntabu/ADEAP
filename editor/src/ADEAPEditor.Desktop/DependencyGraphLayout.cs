using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;

namespace AdeapEditor.Desktop;

internal sealed record DependencyGraphLayout(
    IReadOnlyList<DependencyNodePlacement> Nodes,
    IReadOnlyList<DependencyEdgePlacement> Edges,
    Size Size)
{
    internal const double EdgeButtonWidth = 23;
    internal const double EdgeButtonHeight = 20;
    private const double Margin = 26;
    private const double NodeWidth = 180;
    private const double NodeHeight = 57;
    private const double ColumnGap = 98;
    private const double RowGap = 24;

    internal static DependencyGraphLayout Create(IReadOnlyList<EditorDependencyNode> nodes,
        IReadOnlyList<EditorDependencyEdge> edges)
    {
        if (nodes.Count == 0) return new([], [], default);

        var vertices = nodes.ToDictionary(node => node.Key, node => new Vertex(node), StringComparer.Ordinal);
        var links = new List<Link>();
        foreach (var edge in edges)
        {
            if (!vertices.TryGetValue(edge.SourceKey, out var source) ||
                !vertices.TryGetValue(edge.TargetKey, out var target))
                continue;
            var link = new Link(edge, source, target);
            links.Add(link);
            source.Outgoing.Add(link);
            target.Incoming.Add(link);
        }

        AssignColumns(vertices.Values);
        var columns = vertices.Values.GroupBy(vertex => vertex.Column).OrderBy(group => group.Key)
            .Select(group => group.ToArray()).ToArray();
        int rowCount = columns.Max(column => column.Length);
        for (int column = 0; column < columns.Length; column++)
        {
            // Align targets with their inbound neighbors while keeping ties in package order.
            var level = columns[column].OrderBy(vertex => vertex.Incoming
                .Where(link => link.Source.Column < vertex.Column)
                .Select(link => link.Source.Bounds.Center.Y).DefaultIfEmpty(double.MaxValue).Average()).ToArray();
            double top = Margin + (rowCount - level.Length) * (NodeHeight + RowGap) / 2;
            for (int row = 0; row < level.Length; row++)
                level[row].Bounds = new Rect(Margin + column * (NodeWidth + ColumnGap),
                    top + row * (NodeHeight + RowGap), NodeWidth, NodeHeight);
        }

        double normalWidth = Margin * 2 + columns.Length * NodeWidth + (columns.Length - 1) * ColumnGap;
        double width = normalWidth;
        double normalHeight = Margin * 2 + rowCount * NodeHeight + (rowCount - 1) * RowGap;
        double height = normalHeight;
        int overflow = 0;
        var nodePlacements = vertices.Values.Select(vertex => new DependencyNodePlacement(vertex.Node, vertex.Bounds)).ToArray();
        var occupied = nodePlacements.Select(node => node.Bounds).ToList();
        var linkPlacements = new List<DependencyEdgePlacement>();
        foreach (var link in links)
        {
            var route = Route(link, linkPlacements.Count);
            var button = PlaceEdgeButton(route, occupied, normalWidth, normalHeight, ref overflow);
            occupied.Add(button);
            linkPlacements.Add(new DependencyEdgePlacement(link.Edge, route, button));
            width = Math.Max(width, Math.Max(button.Right, route.Max(point => point.X)) + Margin / 2);
            height = Math.Max(height, Math.Max(button.Bottom, route.Max(point => point.Y)) + Margin / 2);
        }
        return new(nodePlacements, linkPlacements, new Size(width, height));
    }

    private static void AssignColumns(IEnumerable<Vertex> vertices)
    {
        foreach (var vertex in vertices)
            vertex.RemainingParents = vertex.Incoming.Count(link => link.Source != link.Target);

        var parents = new Queue<Vertex>(vertices.Where(vertex => vertex.RemainingParents == 0));
        while (parents.TryDequeue(out var source))
        {
            foreach (var link in source.Outgoing)
            {
                if (link.Source == link.Target) continue;
                link.Target.Column = Math.Max(link.Target.Column, source.Column + 1);
                if (--link.Target.RemainingParents == 0) parents.Enqueue(link.Target);
            }
        }
    }

    private static Point[] Route(Link link, int index)
    {
        var source = link.Source;
        var target = link.Target;
        double startY = Port(source.Bounds, source.Outgoing.IndexOf(link), source.Outgoing.Count);
        double endY = Port(target.Bounds, target.Incoming.IndexOf(link), target.Incoming.Count);
        if (source.Bounds.Right < target.Bounds.Left)
        {
            var start = new Point(source.Bounds.Right, startY);
            var end = new Point(target.Bounds.Left, endY);
            double gap = end.X - start.X;
            return Curve(start, new Point(start.X + gap * 0.45, start.Y), new Point(end.X - gap * 0.45, end.Y), end);
        }

        // Invalid references may form loops. Keep them as visible links without changing the layered layout.
        var departure = new Point(source.Bounds.Right, startY);
        var arrival = new Point(target.Bounds.Right, endY);
        double lane = Math.Max(departure.X, arrival.X) + Margin + index % 7 * 6;
        if (source != target)
            return [departure, new Point(lane, startY), new Point(lane, endY), arrival];
        double upper = source.Bounds.Top - 9 - index % 4 * 4;
        return [departure, new Point(lane, startY), new Point(lane, upper),
            new Point(source.Bounds.Right + 10, upper), new Point(source.Bounds.Right + 10, endY), arrival];
    }

    private static double Port(Rect bounds, int index, int count) =>
        bounds.Top + 6 + (bounds.Height - 12) * (index + 1) / (count + 1);

    private static Point[] Curve(Point start, Point first, Point second, Point end)
    {
        var points = new Point[25];
        for (int index = 0; index < points.Length; index++)
        {
            double t = (double)index / (points.Length - 1);
            double u = 1 - t;
            points[index] = new Point(
                u * u * u * start.X + 3 * u * u * t * first.X + 3 * u * t * t * second.X + t * t * t * end.X,
                u * u * u * start.Y + 3 * u * u * t * first.Y + 3 * u * t * t * second.Y + t * t * t * end.Y);
        }
        return points;
    }

    private static Rect PlaceEdgeButton(IReadOnlyList<Point> route, List<Rect> occupied,
        double width, double normalHeight, ref int overflow)
    {
        var center = PointOnRoute(route, 0.5);
        // Look along the arrow first, so parallel links remain independently clickable.
        for (int step = 0; step <= 12; step++)
        {
            double offset = (step + 1) / 2 * 0.065 * (step % 2 == 0 ? -1 : 1);
            Rect button = Centered(PointOnRoute(route, 0.5 + offset));
            if (!occupied.Any(rect => rect.Intersects(button))) return button;
        }

        // Retain individual keyboard and pointer access even for many references around one junction.
        const int nearbyRows = 6;
        const double rowHeight = EdgeButtonHeight + 3;
        for (int row = 1; row <= nearbyRows; row++)
        {
            double x = Math.Clamp(center.X, Margin, width - Margin);
            Rect below = Centered(new Point(x, center.Y + row * rowHeight));
            if (!occupied.Any(rect => rect.Intersects(below))) return below;
        }

        const double cellWidth = EdgeButtonWidth + 3;
        int columns = (int)((width - Margin * 2) / cellWidth);
        int slot = overflow++;
        return Centered(new Point(Margin + slot % columns * cellWidth,
            normalHeight + (nearbyRows + 1 + slot / columns) * rowHeight));
    }

    private static Rect Centered(Point center) => new(center.X - EdgeButtonWidth / 2,
        center.Y - EdgeButtonHeight / 2, EdgeButtonWidth, EdgeButtonHeight);

    private static Point PointOnRoute(IReadOnlyList<Point> route, double fraction)
    {
        double position = (route.Count - 1) * fraction;
        int start = (int)position;
        return route[start] + (route[start + 1] - route[start]) * (position - start);
    }

    private sealed class Vertex(EditorDependencyNode node)
    {
        internal EditorDependencyNode Node { get; } = node;
        internal List<Link> Incoming { get; } = [];
        internal List<Link> Outgoing { get; } = [];
        internal int RemainingParents { get; set; }
        internal int Column { get; set; }
        internal Rect Bounds { get; set; }
    }

    private sealed record Link(EditorDependencyEdge Edge, Vertex Source, Vertex Target);
}

internal sealed record DependencyNodePlacement(EditorDependencyNode Node, Rect Bounds);
internal sealed record DependencyEdgePlacement(EditorDependencyEdge Edge, Point[] Route, Rect Button);
