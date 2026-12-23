using System.Windows;

namespace Builder.Windows;

internal static class WhiteboardLayout
{
    internal static Dictionary<string, Rect> MakeRoom(IReadOnlyDictionary<string, Rect> boxes, string droppedId, Rect drop, double gap)
    {
        var blockers = boxes.Where(pair => pair.Key != droppedId && Collides(pair.Value, drop, gap)).ToArray();
        var blocked = blockers.Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        var occupied = boxes.Where(pair => pair.Key != droppedId && !blocked.Contains(pair.Key)).Select(pair => pair.Value).ToList();
        occupied.Add(drop);
        var moved = new Dictionary<string, Rect>(StringComparer.Ordinal);
        foreach (var (id, box) in blockers)
        {
            // Find the first free slot on each axis. Skip occupied intervals in one sweep;
            // dense clusters cannot trap the drop in an unbounded retry loop.
            var target = new[] { Escape(box, true, 1), Escape(box, true, -1), Escape(box, false, 1), Escape(box, false, -1) }
                .MinBy(rect => (rect.TopLeft - box.TopLeft).LengthSquared);
            moved.Add(id, target);
            occupied.Add(target);
        }
        return moved;

        Rect Escape(Rect box, bool horizontal, int sign)
        {
            var position = horizontal ? box.X : box.Y;
            var length = horizontal ? box.Width : box.Height;
            var direction = position * sign;
            var intervals = occupied.Where(other => horizontal
                ? box.Top < other.Bottom + gap && box.Bottom > other.Top - gap
                : box.Left < other.Right + gap && box.Right > other.Left - gap)
                .Select(other =>
                {
                    var start = (horizontal ? other.Left : other.Top) - gap - length;
                    var end = (horizontal ? other.Right : other.Bottom) + gap;
                    return sign > 0 ? (Start: start, End: end) : (Start: -end, End: -start);
                }).OrderBy(interval => interval.Start);
            foreach (var (start, end) in intervals)
            {
                if (direction <= start) break;
                if (direction < end) direction = end;
            }
            if (horizontal) box.X = direction * sign; else box.Y = direction * sign;
            return box;
        }
    }

    private static bool Collides(Rect a, Rect b, double gap) => a.Left < b.Right + gap && a.Right > b.Left - gap &&
        a.Top < b.Bottom + gap && a.Bottom > b.Top - gap;

    internal static bool CanOptimizeOverview(int count, MapEdge[] edges) => count is >= 2 and <= 12 &&
        edges.Select(e => (e.From, e.To)).Distinct().Take(21).Count() <= 20;

    internal static Rect[] PlaceOverview(MapNode[] cards, MapEdge[] edges, int columns, Size size, Vector gaps, Size viewport, double padding)
    {
        var baseline = Place(cards, edges, columns, size, gaps);
        // Keep the expensive routing comparison off large maps and the resize hot path.
        if (viewport.IsEmpty || !CanOptimizeOverview(cards.Length, edges)) return baseline;
        var connections = edges.Select(e => (e.From, e.To)).Distinct().ToArray();
        var directions = connections.ToHashSet();
        var candidates = new List<Rect[]> { baseline };
        if (connections.Length == 0)
        {
            for (var width = 1; width <= cards.Length; width++)
                candidates.Add(Place(cards, edges, width, size, new(36, 36)));
        }
        else
        {
            var reversed = edges.Select(e => new MapEdge(e.To, e.From, e.Verb, e.Count)).ToArray();
            foreach (var gap in new[] { new Vector(42, 40), new Vector(30, 54), new Vector(54, 30) })
            foreach (var down in new[] { false, true })
            foreach (var fromSinks in new[] { false, true })
            {
                var boxes = Place(cards, fromSinks ? reversed : edges, columns,
                    down ? new(size.Height, size.Width) : size, down ? new(gap.Y, gap.X) : gap);
                var right = boxes.Max(b => b.Right);
                for (var i = 0; i < boxes.Length; i++)
                {
                    var box = boxes[i];
                    var x = fromSinks ? right - box.Right : box.X;
                    boxes[i] = new(down ? new(box.Y, x) : new(x, box.Y), size);
                }
                candidates.Add(boxes);
            }
        }

        // Card bounds are an upper bound on fit: routing can only expand the footprint.
        var bestCardFit = candidates.Max(boxes => Fit(boxes.Aggregate(Rect.Union)));
        var promising = candidates.Skip(1).Select(boxes => (Boxes: boxes, Fit: Fit(boxes.Aggregate(Rect.Union))))
            .Where(candidate => candidate.Fit >= bestCardFit * .95).OrderByDescending(candidate => candidate.Fit);
        var ranked = promising.Take(connections.Length <= 14 ? 8 : 3).Select(candidate => Score(candidate.Boxes)).ToList();
        var original = Score(baseline);
        ranked.Add(original);
        // Barycenter ordering can miss crossings on edges that skip a rank. Try swapping
        // adjacent cards in the same band of the strongest seeds and rescore the routed lines.
        if (connections.Length is > 0 and <= 14)
        {
            var swapsLeft = 18;
            foreach (var seed in ranked.OrderByDescending(candidate => candidate.Fit).Take(3).ToArray())
            for (var i = 0; i < cards.Length && swapsLeft > 0; i++)
            for (var j = i + 1; j < cards.Length && swapsLeft > 0; j++)
            {
                var a = seed.Boxes[i];
                var b = seed.Boxes[j];
                var dx = Math.Abs(a.X - b.X);
                var dy = Math.Abs(a.Y - b.Y);
                if (!(dx < size.Width * .35 && dy < size.Height * 2 || dy < size.Height * .5 && dx < size.Width * 1.6)) continue;
                if (directions.Contains((cards[i].Id, cards[j].Id)) || directions.Contains((cards[j].Id, cards[i].Id))) continue;
                var swapped = (Rect[])seed.Boxes.Clone();
                (swapped[i], swapped[j]) = (b, a);
                ranked.Add(Score(swapped));
                swapsLeft--;
            }
        }
        // Prefer cleaner wiring among layouts with nearly the same fit, never trading away
        // the zoom the original layout already offered.
        var minimumFit = Math.Max(original.Fit, ranked.Max(candidate => candidate.Fit) * .95);
        return ranked.Where(candidate => candidate.Fit >= minimumFit).OrderBy(candidate => candidate.Fallbacks)
            .ThenBy(candidate => candidate.Crossings).ThenByDescending(candidate => candidate.Fit)
            .ThenBy(candidate => candidate.Length).First().Boxes;

        (Rect[] Boxes, double Fit, int Fallbacks, int Crossings, double Length) Score(Rect[] boxes)
        {
            var indexed = cards.Select((card, i) => (card.Id, Box: boxes[i])).ToDictionary(pair => pair.Id, pair => pair.Box, StringComparer.Ordinal);
            var bounds = boxes.Aggregate(Rect.Union);
            var routes = new List<(Point First, Point Second)[]>();
            var fallbacks = 0;
            var crossings = 0;
            var length = 0d;
            foreach (var (from, to) in connections)
            {
                var reciprocal = directions.Contains((to, from));
                var points = WhiteboardEdgeRoute.Route(indexed, from, to, reciprocal, clearance: 6);
                if (points.Length < 2)
                {
                    fallbacks++;
                    points = WhiteboardEdgeRoute.Direct(indexed[from], indexed[to], reciprocal);
                }
                foreach (var point in points) bounds.Union(point);
                var segments = points.Zip(points.Skip(1)).ToArray();
                crossings += routes.Count(other => other.Any(a => segments.Any(b =>
                    Side(a, b.First) * Side(a, b.Second) < -1e-6 && Side(b, a.First) * Side(b, a.Second) < -1e-6)));
                length += segments.Sum(segment => (segment.First - segment.Second).Length);
                routes.Add(segments);
            }
            return (boxes, Fit(bounds), fallbacks, crossings, length);
        }

        double Fit(Rect bounds) => Math.Min(viewport.Width / (bounds.Width + padding * 2), viewport.Height / (bounds.Height + padding * 2));

        static double Side((Point First, Point Second) segment, Point point) =>
            Vector.CrossProduct(segment.Second - segment.First, point - segment.First);
    }

    internal static Rect[] Place(MapNode[] cards, MapEdge[] edges, int columns, Size size, Vector gaps, bool flow = true)
    {
        if (cards.Length > 24 && edges.Length != 0) return PlaceGroups(cards, edges, size, gaps, flow);
        var stepX = size.Width + gaps.X;
        var stepY = size.Height + gaps.Y;
        if (edges.Length == 0) return Enumerable.Range(0, cards.Length)
            .Select(slot => new Rect(new Point(slot % columns * stepX, slot / columns * stepY), size)).ToArray();

        var clearance = Math.Min(24, Math.Min(gaps.X, gaps.Y));
        var index = cards.Select((card, i) => (card.Id, i)).ToDictionary(p => p.Id, p => p.i, StringComparer.Ordinal);
        var links = edges.Select(e => (From: index[e.From], To: index[e.To], Weight: (double)e.Count)).ToArray();
        var layered = flow ? WhiteboardFlowLayout.Anchors(cards.Length, links, stepX, stepY) : null;
        var slots = layered is null ? SeedSlots(cards, edges, columns, stepX, stepY) : Enumerable.Range(0, cards.Length).ToArray();
        var anchors = layered ?? slots.Select(slot => new Point(slot % columns * stepX, slot / columns * stepY)).ToArray();
        var springs = links
            .GroupBy(e => (Math.Min(e.From, e.To), Math.Max(e.From, e.To)))
            .Select(g => (A: g.Key.Item1, B: g.Key.Item2, Weight: Math.Log2(g.Sum(e => e.Weight))))
            .Select(e => (e.A, e.B, RestLength: Math.Min(stepX, stepY) + stepX * .74 / (1 + e.Weight), Strength: .65 + Math.Min(e.Weight, 5) * .2))
            .ToArray();
        // Stagger the seed deterministically to break axis symmetry. The anchors limit drift, not positions.
        var staggerX = Math.Min(13, (gaps.X - clearance) / 2);
        var staggerY = Math.Min(15, (gaps.Y - clearance) / 2);
        var points = anchors.Select((p, i) => p + new Vector((slots[i] % 2 == 0 ? -1 : 1) * staggerX,
            (slots[i] % 3 - 1) * staggerY)).ToArray();
        var forces = new Vector[points.Length];
        for (var pass = 0; pass < 105; pass++)
        {
            for (var i = 0; i < points.Length; i++)
            {
                var offset = anchors[i] - points[i];
                forces[i] = new(offset.X * (layered is null ? .13 : .85), offset.Y * .13);
            }
            foreach (var spring in springs)
            {
                var delta = points[spring.B] - points[spring.A];
                var distance = delta.Length;
                var force = delta * ((distance - spring.RestLength) / distance * spring.Strength);
                forces[spring.A] += force;
                forces[spring.B] -= force;
            }
            for (var i = 0; i < points.Length; i++)
            for (var j = i + 1; j < points.Length; j++)
            {
                var delta = points[j] - points[i];
                var distance = delta.Length;
                var force = delta * (2200 / (distance * distance * distance));
                forces[i] -= force;
                forces[j] += force;
            }

            var step = .21 - pass * .0015;
            for (var i = 0; i < points.Length; i++)
            {
                var move = forces[i] * step;
                if (move.Length > 16) move *= 16 / move.Length;
                // Reject a blocked move; try sliding along the separating axis instead.
                if (!TryMove(i, move) && !TryMove(i, new(move.X, 0))) TryMove(i, new(0, move.Y));
            }
        }

        var origin = new Vector(points.Min(p => p.X), points.Min(p => p.Y));
        return points.Select(p => new Rect(p - origin, size)).ToArray();

        bool TryMove(int index, Vector move)
        {
            var next = points[index] + move;
            // A high fan-out hub must not be pulled into the column it points at.
            if (layered is not null && Math.Abs(next.X - anchors[index].X) > stepX * .32) return false;
            for (var other = 0; other < points.Length; other++)
                if (index != other && Math.Abs(next.X - points[other].X) < size.Width + clearance &&
                    Math.Abs(next.Y - points[other].Y) < size.Height + clearance) return false;
            points[index] = next;
            return true;
        }
    }

    // Solve small connected neighborhoods locally, then pack their bounds on one canvas.
    private static Rect[] PlaceGroups(MapNode[] cards, MapEdge[] edges, Size size, Vector gaps, bool flow)
    {
        const int groupSize = 16;
        var index = cards.Select((card, i) => (card.Id, i)).ToDictionary(p => p.Id, p => p.i, StringComparer.Ordinal);
        var neighbors = edges.SelectMany(e => new[] { e, new MapEdge(e.To, e.From, e.Verb, e.Count) })
            .GroupBy(e => index[e.From]).ToDictionary(g => g.Key, g => g.GroupBy(e => index[e.To])
                .OrderBy(group => group.Sum(e => (long)e.Count)).ThenByDescending(group => group.Key).Select(group => group.Key).ToArray());
        var placed = new bool[cards.Length];
        var order = new List<int>(cards.Length);
        var pending = new Stack<int>();
        for (var start = 0; start < cards.Length; start++)
        {
            pending.Push(start);
            while (pending.TryPop(out var id))
            {
                if (placed[id]) continue;
                placed[id] = true;
                order.Add(id);
                if (neighbors.TryGetValue(id, out var adjacent))
                    foreach (var other in adjacent)
                        if (!placed[other]) pending.Push(other);
            }
        }
        var outgoing = edges.ToLookup(e => e.From, StringComparer.Ordinal);
        var groupColumns = (int)Math.Ceiling(Math.Sqrt(Math.Ceiling((double)cards.Length / groupSize) * .7));
        var result = new Rect[cards.Length];
        int column = 0;
        double x = 0, y = 0, rowHeight = 0;
        foreach (var group in order.Chunk(groupSize))
        {
            var local = group.Select(i => cards[i]).ToArray();
            var members = local.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
            var positions = Place(local, local.SelectMany(n => outgoing[n.Id]).Where(e => members.Contains(e.To)).ToArray(), Math.Min(local.Length, 4), size, gaps, flow);
            for (var i = 0; i < group.Length; i++)
            {
                var rect = positions[i];
                rect.Offset(x, y);
                result[group[i]] = rect;
            }
            x += positions.Max(p => p.Right) + gaps.X;
            rowHeight = Math.Max(rowHeight, positions.Max(p => p.Bottom));
            if (++column != groupColumns) continue;
            column = 0;
            x = 0;
            y += rowHeight + gaps.Y;
            rowHeight = 0;
        }
        return result;
    }

    // Start from the reproducible weighted grid before relaxing into continuous positions.
    private static int[] SeedSlots(MapNode[] cards, MapEdge[] edges, int columns, double stepX, double stepY)
    {
        var n = cards.Length;
        var slots = Enumerable.Range(0, n).ToArray();
        if (n < 3 || edges.Length == 0) return slots;
        var index = cards.Select((card, i) => (card.Id, i)).ToDictionary(p => p.Id, p => p.i, StringComparer.Ordinal);
        var counts = new double[n, n];
        foreach (var edge in edges)
        {
            var a = index[edge.From];
            var b = index[edge.To];
            counts[a, b] += edge.Count;
            counts[b, a] += edge.Count;
        }

        var distances = new double[n, n];
        var targets = new double[n, n];
        var stiffness = new double[n, n];
        var shortest = double.PositiveInfinity;
        var longest = 0d;
        for (var i = 0; i < n; i++)
            for (var j = i + 1; j < n; j++)
            {
                var dx = (i % columns - j % columns) * stepX;
                var dy = (i / columns - j / columns) * stepY;
                var distance = distances[i, j] = distances[j, i] = Math.Sqrt(dx * dx + dy * dy);
                shortest = Math.Min(shortest, distance);
                longest = Math.Max(longest, distance);
            }

        var loose = Math.Min(longest, Math.Max(shortest, stepX * 1.45));
        for (var i = 0; i < n; i++)
            for (var j = i + 1; j < n; j++)
            {
                var count = counts[i, j];
                if (count == 0) continue;
                // Diminishing returns stop a single highly repetitive pair from overwhelming the rest of the map.
                var strength = Math.Log2(count);
                targets[i, j] = targets[j, i] = shortest + (loose - shortest) / (1 + strength);
                stiffness[i, j] = stiffness[j, i] = 1 + Math.Min(strength, 5) * .3;
            }

        // Search the best swap at each step within this bounded neighborhood, with stable ties.
        for (var pass = 0; pass < n * 2; pass++)
        {
            var best = -.001;
            var left = -1;
            var right = -1;
            for (var i = 0; i < n; i++)
                for (var j = i + 1; j < n; j++)
                {
                    var delta = 0d;
                    for (var k = 0; k < n; k++)
                    {
                        if (k == i || k == j) continue;
                        delta += Cost(i, k, slots[j], slots[k]) - Cost(i, k, slots[i], slots[k]);
                        delta += Cost(j, k, slots[i], slots[k]) - Cost(j, k, slots[j], slots[k]);
                    }
                    if (delta < best) (best, left, right) = (delta, i, j);
                }
            if (left < 0) break;
            (slots[left], slots[right]) = (slots[right], slots[left]);
        }
        return slots;

        double Cost(int a, int b, int x, int y)
        {
            var difference = distances[x, y] - targets[a, b];
            return stiffness[a, b] * difference * difference;
        }
    }
}
