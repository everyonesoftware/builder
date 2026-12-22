using System.Windows;

namespace Builder.Windows;

internal static class WhiteboardFlowLayout
{
    private const int MaxRows = 7;

    // Called only for bounded neighborhoods. Collapse cycles before ranking, then use
    // weighted barycenter sweeps to put adjacent branches in a similar vertical order.
    internal static Point[]? Anchors(int count, (int From, int To, double Weight, bool Contains)[] links, double stepX, double stepY)
    {
        var reach = new bool[count, count];
        foreach (var (from, to, _, _) in links) reach[from, to] = true;
        for (var k = 0; k < count; k++)
        for (var i = 0; i < count; i++)
        for (var j = 0; j < count; j++)
            reach[i, j] |= reach[i, k] && reach[k, j];
        var group = Enumerable.Range(0, count).Select(i => Enumerable.Range(0, i + 1)
            .First(j => i == j || (reach[i, j] && reach[j, i]))).ToArray();
        var directed = links.Where(e => group[e.From] != group[e.To]).ToArray();
        if (directed.Length == 0) return null;
        var ranks = new int[count];
        for (var pass = 0; pass < count; pass++)
        {
            var changed = false;
            foreach (var (from, to, _, _) in directed)
            {
                var rank = ranks[group[from]] + 1;
                if (rank <= ranks[group[to]]) continue;
                ranks[group[to]] = rank;
                changed = true;
            }
            if (!changed) break;
        }
        // A nested helper used only by its owner belongs beside that owner, not in a distant dependency rank.
        var neighborsByNode = links.SelectMany(e => new[] { (Node: e.From, Other: e.To), (Node: e.To, Other: e.From) })
            .ToLookup(e => e.Node, e => e.Other);
        var attached = links.Where(e => e.Contains && neighborsByNode[e.To].All(other => other == e.From))
            .GroupBy(e => e.From).SelectMany(g => g.Take(MaxRows - 1))
            .ToDictionary(e => e.To, e => e.From);
        var children = attached.ToLookup(e => e.Value, e => e.Key);
        var lanes = Enumerable.Range(0, count).Where(i => !attached.ContainsKey(i)).GroupBy(i => ranks[group[i]]).OrderBy(g => g.Key)
            .Select(g => g.OrderBy(i => group[i]).ToArray()).ToArray();
        var y = new double[count];
        foreach (var lane in lanes) Center(lane);
        var weighted = directed.Where(e => !attached.ContainsKey(e.From) && !attached.ContainsKey(e.To))
            .Select(e => (e.From, e.To, Weight: 1 + Math.Log2(e.Weight))).ToArray();
        var incoming = weighted.ToLookup(e => e.To, e => (Index: e.From, e.Weight));
        var outgoing = weighted.ToLookup(e => e.From, e => (Index: e.To, e.Weight));
        for (var pass = 0; pass < 6; pass++)
        {
            var forward = pass % 2 == 0;
            foreach (var lane in forward ? lanes : lanes.Reverse())
            {
                var ordered = lane.GroupBy(i => group[i]).OrderBy(cluster =>
                {
                    var neighbors = cluster.SelectMany(i => (forward ? incoming : outgoing)[i]).ToArray();
                    return neighbors.Length == 0 ? cluster.Average(i => y[i]) :
                        neighbors.Sum(n => y[n.Index] * n.Weight) / neighbors.Sum(n => n.Weight);
                }).SelectMany(cluster => cluster).ToArray();
                ordered.CopyTo(lane, 0);
                Center(lane);
            }
        }
        // Spend some width on broad ranks instead of shrinking the whole map to fit a tall fan.
        var anchors = new Point[count];
        var column = 0;
        foreach (var lane in lanes)
        {
            var rows = lane.Sum(i => 1 + children[i].Count());
            var width = (rows + MaxRows - 1) / MaxRows;
            var height = (rows + width - 1) / width;
            var stack = new List<int>();
            var offset = 0;
            foreach (var owner in lane)
            {
                var nested = children[owner].ToArray();
                if (stack.Count != 0 && stack.Count + 1 + nested.Length > height) Pack();
                stack.AddRange(nested.Take(nested.Length / 2));
                stack.Add(owner);
                stack.AddRange(nested.Skip(nested.Length / 2));
            }
            if (stack.Count != 0) Pack();

            void Pack()
            {
                for (var i = 0; i < stack.Count; i++)
                    anchors[stack[i]] = new(column * stepX, (i - (stack.Count - 1) / 2d + (offset % 2) * .18) * stepY);
                column++;
                offset++;
                stack.Clear();
            }
        }
        return anchors;

        void Center(int[] lane)
        {
            for (var i = 0; i < lane.Length; i++) y[lane[i]] = i - (lane.Length - 1) / 2d;
        }
    }
}
