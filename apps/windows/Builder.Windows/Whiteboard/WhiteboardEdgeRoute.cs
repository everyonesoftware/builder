using System.Windows;

namespace Builder.Windows;

internal static class WhiteboardEdgeRoute
{
    internal static Point[] Route(IReadOnlyDictionary<string, Rect> boxes, string from, string to, bool reciprocal,
        double laneOffset = 0, double clearance = 5)
    {
        var source = boxes[from];
        var target = boxes[to];
        var (start, end) = Endpoints(source, target, reciprocal, laneOffset);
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

    internal static Point[] Direct(Rect source, Rect target, bool reciprocal, double laneOffset = 0)
    {
        var (start, end) = Endpoints(source, target, reciprocal, laneOffset);
        return [start, end];
    }

    private static (Point Start, Point End) Endpoints(Rect source, Rect target, bool reciprocal, double laneOffset)
    {
        var a = Center(source);
        var b = Center(target);
        var direction = b - a;
        direction.Normalize();
        var lane = new Vector(-direction.Y, direction.X) * ((reciprocal ? 7 : 0) + laneOffset);
        return (Port(source, a + lane, direction) + direction * 2, Port(target, b + lane, -direction) - direction * 3);
    }

    private static bool Intersects(Rect rect, Point start, Point end)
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
