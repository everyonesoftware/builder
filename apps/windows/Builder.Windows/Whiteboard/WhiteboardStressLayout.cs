using System.Windows;

namespace Builder.Windows;

// For large boards: cards end up about as far apart as they are steps apart in the graph.
internal static class WhiteboardStressLayout
{
    // Distances are all pairs, so very large boards are left to the grouped layout.
    internal const int MaxCards = 500;
    // A board is shaped to suit a window.
    private const double Aspect = 1.7;

    internal static Rect[] Place(MapNode[] cards, MapEdge[] edges, Size size, Vector gaps)
    {
        var index = cards.Select((card, i) => (card.Id, i))
            .ToDictionary(p => p.Id, p => p.i, StringComparer.Ordinal);
        var neighbors = cards.Select(_ => new SortedSet<int>()).ToArray();
        foreach (var edge in edges)
        {
            var (a, b) = (index[edge.From], index[edge.To]);
            if (a == b) continue;
            neighbors[a].Add(b);
            neighbors[b].Add(a);
        }

        var result = new Rect[cards.Length];
        var blocks = new List<(int[] Members, Point[] Corners, Size Bounds)>();
        var seen = new bool[cards.Length];
        for (var start = 0; start < cards.Length; start++)
        {
            if (seen[start]) continue;
            var members = new List<int> { start };
            seen[start] = true;
            for (var next = 0; next < members.Count; next++)
                foreach (var other in neighbors[members[next]])
                    if (!seen[other])
                    {
                        seen[other] = true;
                        members.Add(other);
                    }
            var corners = Arrange([.. members], neighbors, size, gaps);
            blocks.Add(([.. members], corners, new(
                corners.Max(p => p.X) + size.Width, corners.Max(p => p.Y) + size.Height)));
        }

        // Pack the separate parts in rows, largest first.
        var area = blocks.Sum(b => (b.Bounds.Width + gaps.X) * (b.Bounds.Height + gaps.Y));
        var width = Math.Max(Math.Sqrt(area * Aspect), blocks.Max(b => b.Bounds.Width));
        double x = 0, y = 0, rowHeight = 0;
        foreach (var block in blocks.OrderByDescending(b => b.Bounds.Height)
            .ThenByDescending(b => b.Bounds.Width))
        {
            if (x > 0 && x + block.Bounds.Width > width)
            {
                x = 0;
                y += rowHeight + gaps.Y;
                rowHeight = 0;
            }
            for (var i = 0; i < block.Members.Length; i++)
                result[block.Members[i]] =
                    new(new Point(x, y) + (Vector)block.Corners[i], size);
            x += block.Bounds.Width + gaps.X;
            rowHeight = Math.Max(rowHeight, block.Bounds.Height);
        }
        return result;
    }

    // Top-left corners of one connected part, starting at the origin.
    private static Point[] Arrange(int[] members, SortedSet<int>[] neighbors, Size size, Vector gaps)
    {
        var count = members.Length;
        if (count == 1) return [new()];
        var local = members.Select((id, i) => (id, i)).ToDictionary(p => p.id, p => p.i);
        var distance = new double[count, count];
        for (var from = 0; from < count; from++)
        {
            var queue = new Queue<int>([from]);
            var reached = new bool[count];
            reached[from] = true;
            while (queue.TryDequeue(out var at))
                foreach (var other in neighbors[members[at]].Select(id => local[id]))
                {
                    if (reached[other]) continue;
                    reached[other] = true;
                    // Cards around a busy one need more room than a chain does.
                    var crowd = Math.Min(neighbors[members[at]].Count,
                        neighbors[members[other]].Count);
                    distance[from, other] = distance[from, at] + 1 + .15 * Math.Log2(crowd);
                    queue.Enqueue(other);
                }
        }

        // Stress majorization from a circle in breadth-first order, so results are repeatable.
        var points = Enumerable.Range(0, count).Select(i =>
        {
            var (sin, cos) = Math.SinCos(2 * Math.PI * i / count);
            return new Point(cos * count / 6, sin * count / 6);
        }).ToArray();
        for (var pass = 0; pass < 200; pass++)
        for (var i = 0; i < count; i++)
        {
            double sumX = 0, sumY = 0, total = 0;
            for (var j = 0; j < count; j++)
            {
                if (i == j) continue;
                var apart = points[i] - points[j];
                var length = Math.Max(apart.Length, 1e-6);
                var weight = 1 / (distance[i, j] * distance[i, j]);
                var target = points[j] + apart * (distance[i, j] / length);
                sumX += weight * target.X;
                sumY += weight * target.Y;
                total += weight;
            }
            points[i] = new(sumX / total, sumY / total);
        }

        // Turn the longest direction sideways, then stretch to the shape of the cards.
        var center = new Point(points.Average(p => p.X), points.Average(p => p.Y));
        double xx = 0, yy = 0, xy = 0;
        foreach (var offset in points.Select(p => p - center))
        {
            xx += offset.X * offset.X;
            yy += offset.Y * offset.Y;
            xy += offset.X * offset.Y;
        }
        var (s, c) = Math.SinCos(-.5 * Math.Atan2(2 * xy, xx - yy));
        var unit = new Vector(size.Width + gaps.X * .5,
            (size.Width + gaps.X * .5) / Aspect * 1.1);
        var turned = points.Select(p => p - center).Select(o => new Vector(
            (o.X * c - o.Y * s) * unit.X, (o.X * s + o.Y * c) * unit.Y)).ToArray();

        // Tighter spacing isn't always smaller once overlaps are undone, so try a few.
        return new[] { 1, .8, .65, .5 }.Select(spread =>
        {
            var corners = turned.Select(o => new Point(o.X * spread, o.Y * spread)).ToArray();
            Separate(corners,
                size.Width + Math.Min(gaps.X, 48), size.Height + Math.Min(gaps.Y, 40));
            var origin = new Vector(corners.Min(p => p.X), corners.Min(p => p.Y));
            return corners.Select(p => p - origin).ToArray();
        }).MinBy(corners => Math.Max((corners.Max(p => p.X) + size.Width) / Aspect,
            corners.Max(p => p.Y) + size.Height))!;
    }

    // Moves overlapping cards apart along whichever direction needs the smaller step.
    private static void Separate(Point[] corners, double width, double height)
    {
        var moved = true;
        for (var pass = 0; moved && pass < 300; pass++)
        {
            moved = false;
            for (var i = 0; i < corners.Length; i++)
            for (var j = i + 1; j < corners.Length; j++)
            {
                var apart = corners[j] - corners[i];
                var x = width - Math.Abs(apart.X);
                var y = height - Math.Abs(apart.Y);
                if (x <= .01 || y <= .01) continue;
                var push = x / width < y / height
                    ? new Vector((apart.X < 0 ? -x : x) / 2, 0)
                    : new Vector(0, (apart.Y < 0 ? -y : y) / 2);
                corners[i] -= push;
                corners[j] += push;
                moved = true;
            }
        }
        if (!moved) return;
        // Still crowded after many passes: move cards down until each one is clear.
        var order = Enumerable.Range(0, corners.Length).OrderBy(i => corners[i].Y).ToArray();
        for (var n = 1; n < order.Length; n++)
        {
            var i = order[n];
            for (var again = true; again;)
            {
                again = false;
                foreach (var j in order.Take(n))
                    if (Math.Abs(corners[i].X - corners[j].X) < width &&
                        Math.Abs(corners[i].Y - corners[j].Y) < height - .01)
                    {
                        corners[i] = new(corners[i].X, corners[j].Y + height);
                        again = true;
                    }
            }
        }
    }
}
