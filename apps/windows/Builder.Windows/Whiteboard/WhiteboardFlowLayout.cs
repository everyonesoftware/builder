using System.Windows;

namespace Builder.Windows;

internal static class WhiteboardFlowLayout
{
    private const int MaxRows = 7;

    // Called only for bounded neighborhoods. Collapse cycles before ranking, then use
    // weighted barycenter sweeps to put adjacent branches in a similar vertical order.
    internal static Point[]? Anchors(int count, (int From, int To, double Weight)[] links, double stepX, double stepY)
    {
        var reach = new bool[count, count];
        foreach (var (from, to, _) in links) reach[from, to] = true;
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
            foreach (var (from, to, _) in directed)
            {
                var rank = ranks[group[from]] + 1;
                if (rank <= ranks[group[to]]) continue;
                ranks[group[to]] = rank;
                changed = true;
            }
            if (!changed) break;
        }
        var lanes = Enumerable.Range(0, count).GroupBy(i => ranks[group[i]]).OrderBy(g => g.Key)
            .Select(g => g.OrderBy(i => group[i]).ToArray()).ToArray();
        var y = new double[count];
        foreach (var lane in lanes) Center(lane);
        var weighted = directed.Select(e => (e.From, e.To, Weight: 1 + Math.Log2(e.Weight))).ToArray();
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
            var rows = lane.Length;
            var width = (rows + MaxRows - 1) / MaxRows;
            var height = (rows + width - 1) / width;
            var offset = 0;
            foreach (var stack in lane.Chunk(height))
            {
                for (var i = 0; i < stack.Length; i++)
                    anchors[stack[i]] = new(column * stepX, (i - (stack.Length - 1) / 2d + (offset % 2) * .18) * stepY);
                column++;
                offset++;
            }
        }
        return anchors;

        void Center(int[] lane)
        {
            for (var i = 0; i < lane.Length; i++) y[lane[i]] = i - (lane.Length - 1) / 2d;
        }
    }
}
