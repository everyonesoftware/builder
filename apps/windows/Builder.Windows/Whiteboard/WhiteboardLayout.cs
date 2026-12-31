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
        // Proximity in the project map is mutual; direction belongs to the arrows.
        var links = edges.GroupBy(e => string.CompareOrdinal(e.From, e.To) < 0 ? (e.From, e.To) : (e.To, e.From))
            .OrderBy(g => g.Key.Item1, StringComparer.Ordinal).ThenBy(g => g.Key.Item2, StringComparer.Ordinal)
            .Select(g => new MapEdge(g.Key.Item1, g.Key.Item2, "", (int)Math.Min(int.MaxValue, g.Sum(e => (long)e.Count)))).ToArray();
        var baseline = Place(cards, links, columns, size, gaps, flow: false);
        // Keep the candidate search off large maps and the resize hot path.
        if (viewport.IsEmpty || !CanOptimizeOverview(cards.Length, edges)) return baseline;
        var directed = edges.Select(e => (e.From, e.To)).ToHashSet();
        var connections = directed.Select(e => string.CompareOrdinal(e.From, e.To) > 0 && !directed.Contains((e.To, e.From))
            ? (From: e.To, To: e.From) : e).OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal).ToArray();
        var directions = connections.ToHashSet();
        var candidates = new List<Rect[]> { baseline };
        if (connections.Length == 0)
        {
            for (var width = 1; width <= cards.Length; width++)
                candidates.Add(Place(cards, edges, width, size, new(36, 36)));
        }
        else
        {
            foreach (var gap in new[] { new Vector(42, 40), new Vector(30, 54), new Vector(54, 30) })
            foreach (var width in Enumerable.Range(2, Math.Min(cards.Length, 5) - 1))
            {
                candidates.Add(Place(cards, links, width, size, gap, flow: false));
                candidates.Add(Place(cards, links, width, new(size.Height, size.Width), new(gap.Y, gap.X), flow: false)
                    .Select(box => new Rect(new Point(box.Y, box.X), size)).ToArray());
            }
            if (connections.Length <= 16)
            {
                // Different starting orders let the force solver escape a crowded local arrangement.
                for (var shift = 1; shift < cards.Length; shift++)
                foreach (var width in Enumerable.Range(2, Math.Min(cards.Length, 4) - 1))
                {
                    var order = cards.Skip(shift).Concat(cards.Take(shift)).ToArray();
                    var placed = Place(order, links, width, size, new(48, 50), flow: false);
                    candidates.Add(placed.Skip(cards.Length - shift).Concat(placed.Take(cards.Length - shift)).ToArray());
                }
            }
        }

        var minimumFit = candidates.Max(boxes => Fit(boxes.Aggregate(Rect.Union))) * .84;
        var indices = cards.Select((card, index) => (card.Id, index)).ToDictionary(item => item.Id, item => item.index, StringComparer.Ordinal);
        var neighbors = links.SelectMany(e => new[] { (Card: indices[e.From], Other: indices[e.To]), (Card: indices[e.To], Other: indices[e.From]) })
            .Where(e => e.Card != e.Other).ToLookup(e => e.Card, e => e.Other);
        var leaves = Enumerable.Range(0, cards.Length).Where(i => neighbors[i].Count() == 1)
            .Select(i => (Card: i, Neighbor: neighbors[i].Single())).ToArray();
        // Try swaps and short moves from several compact seeds without giving up card clearance or Fit.
        var ranked = candidates.Where(boxes => Fit(boxes.Aggregate(Rect.Union)) >= minimumFit).Select(Score).OrderBy(Quality).ToArray();
        var winner = ranked[0];
        foreach (var seed in ranked.Take(8))
        {
            var current = seed;
            for (var pass = 0; pass < 6; pass++)
            {
                var best = current;
                for (var i = 0; i < cards.Length; i++)
                for (var j = i + 1; j < cards.Length; j++)
                {
                    var swapped = (Rect[])current.Boxes.Clone();
                    (swapped[i], swapped[j]) = (swapped[j], swapped[i]);
                    Consider(swapped);
                }
                for (var i = 0; i < cards.Length; i++)
                foreach (var offset in new[] { -36, -18, 18, 36 })
                {
                    ConsiderOffset(i, new(offset, 0));
                    ConsiderOffset(i, new(0, offset));
                }
                foreach (var (card, neighbor) in leaves)
                foreach (var boxes in Attach(current.Boxes, card, neighbor, 20))
                    Consider(boxes);
                if (current.Boxes == best.Boxes) break;
                current = best;

                void ConsiderOffset(int card, Vector offset)
                {
                    var slot = current.Boxes[card];
                    slot.Offset(offset);
                    if (current.Boxes.Where((_, i) => i != card).Any(box => Collides(box, slot, 20))) return;
                    var moved = (Rect[])current.Boxes.Clone();
                    moved[card] = slot;
                    if (Fit(moved.Aggregate(Rect.Union)) >= minimumFit) Consider(moved);
                }

                void Consider(Rect[] boxes)
                {
                    var proposal = Score(boxes);
                    if (Quality(proposal).CompareTo(Quality(best)) < 0) best = proposal;
                }
            }
            if (Quality(current).CompareTo(Quality(winner)) < 0) winner = current;
        }
        return winner.Boxes;

        (int, int, int, int, double, double) Quality((Rect[] Boxes, double Fit, int Crossings, int Contacts, int Underpasses, double Length) candidate) =>
            (candidate.Crossings + candidate.Contacts + candidate.Underpasses, candidate.Contacts, DetachedLeaves(candidate.Boxes), candidate.Crossings, -candidate.Fit, candidate.Length);

        IEnumerable<Rect[]> Attach(Rect[] boxes, int card, int neighbor, double gap)
        {
            var anchor = boxes[neighbor];
            foreach (var (x, y) in new[] { (0, 1), (0, -1), (1, 0), (-1, 0), (1, 1), (-1, 1), (1, -1), (-1, -1) })
            {
                var slot = new Rect(anchor.TopLeft + new Vector(x * (size.Width + gap), y * (size.Height + gap)), size);
                if (boxes.Where((_, i) => i != card && i != neighbor).Any(box => Collides(box, slot, gap))) continue;
                var attached = (Rect[])boxes.Clone();
                attached[card] = slot;
                if (Fit(attached.Aggregate(Rect.Union)) >= minimumFit) yield return attached;
            }
        }

        int DetachedLeaves(Rect[] boxes) => leaves.Count(leaf => !IsAttached(boxes, leaf.Card, leaf.Neighbor));
        static bool IsAttached(Rect[] boxes, int card, int neighbor) => !Enumerable.Range(0, boxes.Length)
            .Any(i => i != card && i != neighbor && Gap(boxes[i], boxes[card]) <= Gap(boxes[neighbor], boxes[card]));

        static double Gap(Rect a, Rect b) => new Vector(Math.Max(0, Math.Max(a.Left - b.Right, b.Left - a.Right)),
            Math.Max(0, Math.Max(a.Top - b.Bottom, b.Top - a.Bottom))).LengthSquared;

        (Rect[] Boxes, double Fit, int Crossings, int Contacts, int Underpasses, double Length) Score(Rect[] boxes)
        {
            var routes = new List<(Point First, Point Second)>(connections.Length);
            int crossings = 0, contacts = 0, underpasses = 0;
            var length = 0d;
            foreach (var (from, to) in connections)
            {
                var a = indices[from];
                var b = indices[to];
                var points = WhiteboardEdgeRoute.Direct(boxes[a], boxes[b], directions.Contains((to, from)));
                var stroke = (First: points[0], Second: points[1]);
                foreach (var other in routes)
                {
                    if (Side(stroke, other.First) * Side(stroke, other.Second) < -1e-6 &&
                        Side(other, stroke.First) * Side(other, stroke.Second) < -1e-6) crossings++;
                    else if (Near(stroke, other.First) || Near(stroke, other.Second) ||
                        Near(other, stroke.First) || Near(other, stroke.Second)) contacts++;
                }
                for (var i = 0; i < boxes.Length; i++)
                    if (i != a && i != b && WhiteboardEdgeRoute.Intersects(boxes[i], stroke.First, stroke.Second)) underpasses++;
                length += (stroke.First - stroke.Second).Length;
                routes.Add(stroke);
            }
            return (boxes, Fit(boxes.Aggregate(Rect.Union)), crossings, contacts, underpasses, length);
        }

        double Fit(Rect bounds) => Math.Min(viewport.Width / (bounds.Width + padding * 2), viewport.Height / (bounds.Height + padding * 2));

        static double Side((Point First, Point Second) segment, Point point) =>
            Vector.CrossProduct(segment.Second - segment.First, point - segment.First);
        static bool Near((Point First, Point Second) segment, Point point)
        {
            var axis = segment.Second - segment.First;
            var offset = point - segment.First;
            var length = axis.LengthSquared;
            return (offset - axis * (length == 0 ? 0 : Math.Clamp(offset * axis / length, 0, 1))).LengthSquared < 16;
        }
    }

    internal static Rect[] Place(MapNode[] cards, MapEdge[] edges, int columns, Size size, Vector gaps, bool flow = true)
    {
        if (flow && edges.Length != 0 &&
            cards.Length is > 24 and <= WhiteboardStressLayout.MaxCards)
            return WhiteboardStressLayout.Place(cards, edges, size, gaps);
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
