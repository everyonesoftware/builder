namespace Builder.Windows;

internal static class WhiteboardLayout
{
    // Discrete stress minimization: swap grid slots to bring each pair toward its preferred distance.
    // Using existing slots guarantees card clearance and preserves the canvas and edge-routing bounds.
    internal static int[] Place(MapNode[] cards, MapEdge[] edges, int columns, double stepX, double stepY)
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
