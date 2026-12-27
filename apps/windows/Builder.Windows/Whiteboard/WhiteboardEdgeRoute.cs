using System.Windows;

namespace Builder.Windows;

internal static class WhiteboardEdgeRoute
{
    internal const double DiamondLength = 24, DiamondHalfWidth = 8;

    internal static Point[] Loop(IReadOnlyDictionary<string, Rect> boxes, string id, IReadOnlyList<Point> occupiedPorts)
    {
        var card = boxes[id];
        var center = Center(card);
        (Point Port, Vector Outward)[] sides =
        [
            (new(card.Right, center.Y), new(1, 0)), (new(center.X, card.Top), new(0, -1)),
            (new(card.Left, center.Y), new(-1, 0)), (new(center.X, card.Bottom), new(0, 1)),
        ];
        // Prefer a full-sized marker, but use a shallower loop when neighbors leave only a narrow gap.
        Point[] fallback = [];
        foreach (var depth in new[] { 36, 26, 12 })
            foreach (var (port, outward) in sides)
            {
                var tangent = new Vector(-outward.Y, outward.X);
                var along = tangent * 17;
                var start = port + outward * 2 - along;
                var end = port + outward * 3 + along;
                var outside = port + outward * depth;
                var length = Math.Min(depth - 2, DiamondLength);
                var centerOfDiamond = start + outward * (length / 2);
                var halfWidth = tangent * (DiamondHalfWidth * length / DiamondLength);
                var bounds = new Rect(start, outside + along);
                bounds.Union(new Rect(centerOfDiamond - halfWidth, centerOfDiamond + halfWidth));
                bounds = Expanded(bounds, 2);
                if (boxes.Any(entry => entry.Key != id && entry.Value.IntersectsWith(bounds))) continue;
                if (!occupiedPorts.Any(bounds.Contains)) return [start, outside - along, outside + along, end];
                if (fallback.Length == 0) fallback = [start, outside - along, outside + along, end];
            }
        return fallback;
    }

    internal static Point[] Route(IReadOnlyDictionary<string, Rect> boxes, string from, string to, bool reciprocal,
        double clearance = 5)
    {
        var source = boxes[from];
        var target = boxes[to];
        var (start, end) = Endpoints(source, target, reciprocal);
        var direction = end - start;
        direction.Normalize();
        var blockers = boxes.Select(pair => pair.Key == from || pair.Key == to ? pair.Value : Expanded(pair.Value, clearance)).ToArray();
        if (Clear(start, end)) return [start, end];

        // Find the shortest clear polyline in a visibility graph of expanded card corners.
        var vertices = new List<Point> { start, end };
        var corners = blockers.Length <= 24 ? blockers.AsEnumerable() : blockers.OrderBy(DistanceToSegment).Take(8);
        foreach (var rect in corners)
        {
            var outside = Expanded(rect, 2);
            vertices.AddRange([outside.TopLeft, outside.TopRight, outside.BottomLeft, outside.BottomRight]);
        }
        var distance = Enumerable.Repeat(double.PositiveInfinity, vertices.Count).ToArray();
        var previous = Enumerable.Repeat(-1, vertices.Count).ToArray();
        var visited = new bool[vertices.Count];
        distance[0] = 0;
        while (true)
        {
            var current = -1;
            for (var i = 0; i < vertices.Count; i++)
                if (!visited[i] && double.IsFinite(distance[i]) && (current < 0 || distance[i] < distance[current])) current = i;
            if (current < 0) return [];
            if (current == 1) break;
            visited[current] = true;
            for (var i = 1; i < vertices.Count; i++)
            {
                if (visited[i]) continue;
                var candidate = distance[current] + (vertices[i] - vertices[current]).Length + 4;
                if (candidate >= distance[i] || !Clear(vertices[current], vertices[i])) continue;
                distance[i] = candidate;
                previous[i] = current;
            }
        }
        var route = new List<Point>();
        for (var i = 1; i >= 0; i = previous[i]) route.Add(vertices[i]);
        route.Reverse();
        return route.ToArray();

        bool Clear(Point p, Point q) => !blockers.Any(rect => Intersects(rect, p, q));

        double DistanceToSegment(Rect rect)
        {
            var center = Center(rect);
            var offset = Math.Clamp(Vector.Multiply(center - start, direction), 0, (end - start).Length);
            return (center - (start + direction * offset)).LengthSquared;
        }
    }

    internal static Point[] Direct(Rect source, Rect target, bool reciprocal)
    {
        var (start, end) = Endpoints(source, target, reciprocal);
        return [start, end];
    }

    private static (Point Start, Point End) Endpoints(Rect source, Rect target, bool reciprocal)
    {
        var a = Center(source);
        var b = Center(target);
        var direction = b - a;
        direction.Normalize();
        var lane = new Vector(-direction.Y, direction.X) * (reciprocal ? 7 : 0);
        var start = Port(source, a + lane, direction);
        var end = Port(target, b + lane, -direction);
        // Leave at least half the available span for the stem and marker in tight gaps.
        var gap = Vector.Multiply(end - start, direction);
        var insetScale = Math.Clamp(gap / 10, 0, 1);
        return (start + direction * (2 * insetScale), end - direction * (3 * insetScale));
    }

    internal static bool Intersects(Rect rect, Point start, Point end)
    {
        double enter = 0, leave = 1;
        return Clip(start.X, end.X - start.X, rect.Left, rect.Right) && Clip(start.Y, end.Y - start.Y, rect.Top, rect.Bottom);

        bool Clip(double origin, double delta, double min, double max)
        {
            if (Math.Abs(delta) < 1e-8) return origin >= min && origin <= max;
            var a = (min - origin) / delta;
            var b = (max - origin) / delta;
            enter = Math.Max(enter, Math.Min(a, b));
            leave = Math.Min(leave, Math.Max(a, b));
            return enter <= leave;
        }
    }

    private static Rect Expanded(Rect rect, double amount) { rect.Inflate(amount, amount); return rect; }
    private static Point Center(Rect rect) => new(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
    private static Point Port(Rect rect, Point p, Vector d)
    {
        var x = d.X > 0 ? (rect.Right - p.X) / d.X : d.X < 0 ? (rect.Left - p.X) / d.X : double.PositiveInfinity;
        var y = d.Y > 0 ? (rect.Bottom - p.Y) / d.Y : d.Y < 0 ? (rect.Top - p.Y) / d.Y : double.PositiveInfinity;
        return p + d * Math.Min(x, y);
    }
}
