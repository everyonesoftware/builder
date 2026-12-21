using System.Windows;

namespace Builder.Windows;

internal static class WhiteboardLayout
{
    internal static Rect[] Place(MapNode[] cards, MapEdge[] edges, int columns, Size size, Vector gaps)
    {
        var stepX = size.Width + gaps.X;
        var stepY = size.Height + gaps.Y;
        var slots = SeedSlots(cards, edges, columns, stepX, stepY);
        var anchors = slots.Select(slot => new Point(slot % columns * stepX, slot / columns * stepY)).ToArray();
        if (edges.Length == 0) return anchors.Select(p => new Rect(p, size)).ToArray();

        var clearance = Math.Min(24, Math.Min(gaps.X, gaps.Y));
        var index = cards.Select((card, i) => (card.Id, i)).ToDictionary(p => p.Id, p => p.i, StringComparer.Ordinal);
        var springs = edges.Select(edge => (From: index[edge.From], To: index[edge.To], edge.Count))
            .GroupBy(e => (Math.Min(e.From, e.To), Math.Max(e.From, e.To)))
            .Select(g => (A: g.Key.Item1, B: g.Key.Item2, Weight: Math.Log2(g.Sum(e => (double)e.Count))))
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
            for (var i = 0; i < points.Length; i++) forces[i] = (anchors[i] - points[i]) * .13;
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
            for (var other = 0; other < points.Length; other++)
                if (index != other && Math.Abs(next.X - points[other].X) < size.Width + clearance &&
                    Math.Abs(next.Y - points[other].Y) < size.Height + clearance) return false;
            points[index] = next;
            return true;
        }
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

        // The board paginates before layout. Search the best swap at each step, with a bounded budget and stable ties.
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
