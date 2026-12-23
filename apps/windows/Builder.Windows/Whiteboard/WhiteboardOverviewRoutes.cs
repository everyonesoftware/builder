using System.Windows;

namespace Builder.Windows;

internal static class WhiteboardOverviewRoutes
{
    private const double Clearance = 6, Separation = 8, BendCost = 9;

    internal static (string From, string To) Pair(string from, string to) =>
        StringComparer.Ordinal.Compare(from, to) <= 0 ? (from, to) : (to, from);

    internal static (string From, string To)[] Canonical((string From, string To)[] edges) => edges
        .GroupBy(e => Pair(e.From, e.To)).SelectMany(group => group.Count() == 1 ? Enumerable.Repeat(group.Key, 1) : group.AsEnumerable())
        .OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal).ToArray();

    // Leave large and dense boards on the existing bounded router. For a compact overview,
    // plan the whole set independently of draw order and selection.
    internal static Dictionary<(string From, string To), Point[]>? Plan(
        IReadOnlyDictionary<string, Rect> boxes, (string From, string To)[] edges)
    {
        if (boxes.Count > 12 || edges.Length > 14 || edges.Length == 0 || edges.Any(e => e.From == e.To)) return null;
        var requested = edges;
        edges = Canonical(edges);
        var directions = edges.ToHashSet();
        var routes = edges.Select(e => WhiteboardEdgeRoute.Route(boxes, e.From, e.To, directions.Contains((e.To, e.From)), Clearance)).ToArray();
        var segments = routes.Select((route, i) => Segments(route.Length >= 2 ? route :
            WhiteboardEdgeRoute.Direct(boxes[edges[i].From], boxes[edges[i].To], directions.Contains((edges[i].To, edges[i].From))))).ToArray();
        var bounds = boxes.Values.Aggregate(Rect.Union);
        // More room for a long bypass, without moving cards or wildly changing Fit.
        bounds.Inflate(20, 20);
        var baseline = (Point[][])routes.Clone();
        var baselineSegments = (Segment[][])segments.Clone();
        var best = (Fallbacks: int.MaxValue, Crowding: int.MaxValue);
        Point[][]? bestRoutes = null;
        for (var pass = 0; pass < 5; pass++)
        {
            var order = Enumerable.Range(0, edges.Length);
            double Span(int i) => (boxes[edges[i].From].TopLeft - boxes[edges[i].To].TopLeft).LengthSquared;
            order = pass switch { 1 => order.Reverse(), 2 or 4 => order.OrderByDescending(Span), 3 => order.OrderBy(Span), _ => order };
            if (pass >= 3) Array.Fill(segments, []);
            foreach (var i in order)
            {
                var others = segments.Where((_, j) => j != i).SelectMany(route => route).ToArray();
                if (routes[i].Length < 2 || baselineSegments[i].Any(s => others.Any(o => TooClose(s, o))))
                {
                    var (from, to) = edges[i];
                    var improved = Bypass(boxes, from, to, bounds, others);
                    if (improved.Length != 0) routes[i] = improved;
                }
                segments[i] = routes[i].Length >= 2 ? Segments(routes[i]) : baselineSegments[i];
            }
            var quality = (Fallbacks: routes.Count(route => route.Length < 2), Crowding: Crowding(segments));
            if (quality.CompareTo(best) < 0)
            {
                best = quality;
                bestRoutes = (Point[][])routes.Clone();
            }
            if (best == (0, 0)) break;
            baseline.CopyTo(routes, 0);
            baselineSegments.CopyTo(segments, 0);
        }
        var paths = edges.Select((edge, index) => (edge, index)).ToDictionary(item => item.edge, item => bestRoutes![item.index]);
        // Keep the same corridor regardless of arrow direction. A reciprocal pair
        // already has a separate route per direction.
        return requested.ToDictionary(edge => edge, edge => paths.TryGetValue(edge, out var path) ? path : paths[Pair(edge.From, edge.To)].Reverse().ToArray());
    }

    private static Point[] Bypass(IReadOnlyDictionary<string, Rect> boxes, string from, string to, Rect bounds, Segment[] occupied)
    {
        var byId = boxes.ToDictionary(pair => pair.Key, pair => Expanded(pair.Value, Clearance), StringComparer.Ordinal);
        var blockers = byId.Values.ToArray();
        var sourcePorts = Ports(boxes[from], 2).Where(port => ClearPort(from, port)).ToArray();
        var targetPorts = Ports(boxes[to], 3).Where(port => ClearPort(to, port)).ToArray();
        if (sourcePorts.Length == 0 || targetPorts.Length == 0) return [];

        // Each port has a perpendicular lead, so arrowheads and adjacent wires stay distinct.
        // The visibility graph can go through a gap or around the entire group of cards.
        var vertices = sourcePorts.Select(p => p.Exit).Concat(targetPorts.Select(p => p.Exit))
            .Concat(blockers.SelectMany(rect => Corners(Expanded(rect, 4))))
            .Concat(occupied.SelectMany(s => new[] { s.Start, s.End }).Distinct().SelectMany(p =>
                Corners(new Rect(p - new Vector(10, 10), new Size(20, 20))))
                .Where(p => bounds.Contains(p) && !blockers.Any(b => b.Contains(p)) && !occupied.Any(s => TooClose(new(p, p), s))))
            .Concat(Corners(bounds)).ToArray();
        var distance = Enumerable.Repeat(double.PositiveInfinity, vertices.Length).ToArray();
        var previous = Enumerable.Repeat(-1, vertices.Length).ToArray();
        var visited = new bool[vertices.Length];
        for (var i = 0; i < sourcePorts.Length; i++) distance[i] = 12;
        var targetEnd = sourcePorts.Length + targetPorts.Length;
        while (true)
        {
            var current = -1;
            for (var i = 0; i < vertices.Length; i++)
                if (!visited[i] && double.IsFinite(distance[i]) && (current < 0 || distance[i] < distance[current])) current = i;
            if (current < 0) return [];
            if (current >= sourcePorts.Length && current < targetEnd)
            {
                var path = new List<Point> { targetPorts[current - sourcePorts.Length].Tip };
                for (; previous[current] >= 0; current = previous[current]) path.Add(vertices[current]);
                path.Add(vertices[current]);
                path.Add(sourcePorts[current].Tip);
                path.Reverse();
                return path.ToArray();
            }
            visited[current] = true;
            for (var i = sourcePorts.Length; i < vertices.Length; i++)
            {
                if (visited[i]) continue;
                var leg = new Segment(vertices[current], vertices[i]);
                var length = (leg.End - leg.Start).Length;
                var candidate = distance[current] + length + BendCost;
                if (length < .01 || candidate >= distance[i] || blockers.Any(rect => WhiteboardEdgeRoute.Intersects(rect, leg.Start, leg.End)) ||
                    occupied.Any(other => TooClose(leg, other))) continue;
                distance[i] = candidate;
                previous[i] = current;
            }
        }

        bool ClearPort(string owner, (Point Tip, Point Exit) port) => bounds.Contains(port.Exit) &&
            !byId.Any(pair => pair.Key != owner && WhiteboardEdgeRoute.Intersects(pair.Value, port.Tip, port.Exit)) &&
            !occupied.Any(segment => TooClose(new(port.Tip, port.Exit), segment));
    }

    private static IEnumerable<(Point Tip, Point Exit)> Ports(Rect box, double gap)
    {
        foreach (var fraction in new[] { .5, .25, .75, .125, .875 })
        {
            var x = box.Left + box.Width * fraction;
            var y = box.Top + box.Height * fraction;
            yield return (new(x, box.Top - gap), new(x, box.Top - gap - 12));
            yield return (new(x, box.Bottom + gap), new(x, box.Bottom + gap + 12));
            yield return (new(box.Left - gap, y), new(box.Left - gap - 12, y));
            yield return (new(box.Right + gap, y), new(box.Right + gap + 12, y));
        }
    }

    private static Point[] Corners(Rect box) => [box.TopLeft, box.TopRight, box.BottomLeft, box.BottomRight];
    private static Rect Expanded(Rect box, double by) { box.Inflate(by, by); return box; }
    private readonly record struct Segment(Point Start, Point End);
    private static Segment[] Segments(Point[] points) => points.Zip(points.Skip(1), (a, b) => new Segment(a, b)).ToArray();

    internal static int Crowding(IReadOnlyList<Point[]> routes) => Crowding(routes.Select(Segments).ToArray());

    private static int Crowding(Segment[][] segments)
    {
        var count = 0;
        for (var i = 0; i < segments.Length; i++)
        for (var j = 0; j < i; j++)
            if (segments[i].Any(a => segments[j].Any(b => TooClose(a, b)))) count++;
        return count;
    }

    private static bool TooClose(Segment a, Segment b)
    {
        if (!Expanded(new(a.Start, a.End), Separation).IntersectsWith(new Rect(b.Start, b.End))) return false;
        var u = a.End - a.Start;
        var v = b.End - b.Start;
        var delta = b.Start - a.Start;
        var cross = Vector.CrossProduct(u, v);
        if (Math.Abs(cross) > 1e-8 && InSegment(Vector.CrossProduct(delta, v) / cross) && InSegment(Vector.CrossProduct(delta, u) / cross))
            return true;
        const double limit = Separation * Separation;
        return DistanceSquared(a.Start, b, v) < limit || DistanceSquared(a.End, b, v) < limit ||
            DistanceSquared(b.Start, a, u) < limit || DistanceSquared(b.End, a, u) < limit;

        static bool InSegment(double t) => t >= 0 && t <= 1;
        static double DistanceSquared(Point p, Segment segment, Vector direction)
        {
            var offset = p - segment.Start;
            var scale = direction.LengthSquared;
            return (offset - direction * (scale == 0 ? 0 : Math.Clamp(Vector.Multiply(offset, direction) / scale, 0, 1))).LengthSquared;
        }
    }
}
