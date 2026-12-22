namespace FluentUartAssist.Core;

// Reconstruct filled substrate contours for solder mask previews only. Board
// dimensions, hit testing, measurements and the actual profile plot stay exact.
internal static class GerberProfile
{
    private readonly record struct Node(long X, long Y)
    {
        internal static Node At(PcbPoint p) => new((long)Math.Round(p.X*1000), (long)Math.Round(p.Y*1000));
    }

    private sealed record Edge(PcbPoint[] Points, double Width)
    {
        public Node A { get; } = Node.At(Points[0]);
        public Node B { get; } = Node.At(Points[^1]);
        public Node Other(Node n) => n == A ? B : A;
        public PcbPoint End(Node n) => n == A ? Points[0] : Points[^1];
    }

    public static PcbPoint[][] Build(GerberLayer layer, CancellationToken token)
    {
        // Keep the source plot usable if a dense or mislabelled layer makes
        // reconstruction too expensive, including many coincident endpoints.
        PcbPoint[][] SkipPreview()
        {
            layer.Warnings.Add("板框过于复杂，已保留原始图形并跳过阻焊合成。");
            return [];
        }
        if (layer.Marks.Count > 100_000) return SkipPreview();
        int comparisons = 2_000_000;
        List<PcbPoint[]> loops = [];
        Dictionary<Node, HashSet<Edge>> graph = [];
        HashSet<(Node, Node)> segments = [];
        void Link(Edge edge)
        {
            if (!graph.TryGetValue(edge.A, out var a)) graph[edge.A] = a = [];
            if (!graph.TryGetValue(edge.B, out var b)) graph[edge.B] = b = [];
            a.Add(edge);
            b.Add(edge);
        }

        foreach (var mark in layer.Marks)
        {
            token.ThrowIfCancellationRequested();
            if (mark.Flash || mark.Clear || mark.Shapes.Length != 1) continue;
            var shape = mark.Shapes[0];
            var points = shape.Points.Select(p => p + mark.Origin).ToArray();
            if (points.Length < 2) continue;
            var edge = new Edge(points, shape.Width);
            if (points.Length == 2 && (segments.Contains((edge.B, edge.A)) || !segments.Add((edge.A, edge.B)))) continue;
            if (edge.A != edge.B && shape.Width > 0) Link(edge);
            else if (points.Length >= 3) loops.Add(points);
        }

        // Match only free ends whose physical strokes overlap. The spatial index
        // keeps this local on profiles with many isolated milling marks.
        const int tolerance = 60; // micrometres
        var tips = graph.Where(kv => kv.Value.Count == 1).Select(kv => kv.Key).ToArray();
        var cells = tips.ToLookup(p => (p.X / tolerance, p.Y / tolerance));
        foreach (var tip in tips)
        {
            token.ThrowIfCancellationRequested();
            if (graph[tip].Count != 1) continue;
            var edge = graph[tip].First();
            var a = edge.End(tip);
            PcbPoint? nearest = null;
            double best = Math.Min(tolerance / 1000d, edge.Width / 2);
            for (long x = tip.X/tolerance - 1; x <= tip.X/tolerance + 1; x++)
            for (long y = tip.Y/tolerance - 1; y <= tip.Y/tolerance + 1; y++)
            foreach (var candidate in cells[(x,y)])
            {
                if (--comparisons < 0) return SkipPreview();
                if (graph[candidate].Count != 1) continue;
                var other = graph[candidate].First();
                if (edge == other) continue;
                var b = other.End(candidate);
                double gap = (a-b).Length;
                if (gap <= best && gap <= other.Width/2) (nearest,best) = (b,gap);
            }
            if (nearest is { } end) Link(new([a,end],0));
        }

        // A rail can end on the middle of a longer straight edge. Split the
        // containing edge at that vertex before discarding open construction lines.
        var open = tips.Where(p => graph[p].Count == 1).ToArray();
        var vertical = open.ToLookup(p => p.X);
        var horizontal = open.ToLookup(p => p.Y);
        var straight = graph.SelectMany(kv => kv.Value.Where(e => e.A == kv.Key && e.Points.Length == 2)).ToArray();
        foreach (var edge in straight)
        {
            token.ThrowIfCancellationRequested();
            bool v = edge.A.X == edge.B.X;
            if (!v && edge.A.Y != edge.B.Y) continue;
            long Axis(Node p) => v ? p.Y : p.X;
            var candidates = v ? vertical[edge.A.X] : horizontal[edge.A.Y];
            if ((comparisons -= candidates.Count()) < 0) return SkipPreview();
            long min = Math.Min(Axis(edge.A),Axis(edge.B)), max = Math.Max(Axis(edge.A),Axis(edge.B));
            var cuts = candidates.Where(p => Axis(p) > min && Axis(p) < max && graph[p].Count == 1).OrderBy(Axis).ToArray();
            if (cuts.Length == 0) continue;
            graph[edge.A].Remove(edge);
            graph[edge.B].Remove(edge);
            var start = edge.End(Axis(edge.A) == min ? edge.A : edge.B);
            foreach (var cut in cuts)
            {
                var p = graph[cut].First().End(cut);
                Link(new([start,p],edge.Width));
                start = p;
            }
            Link(new([start,edge.End(Axis(edge.A) == max ? edge.A : edge.B)],edge.Width));
        }

        // Remove dangling construction lines before following reversed or
        // out-of-order edges. Otherwise a spur can consume part of a closed loop.
        var leaves = new Queue<Node>(graph.Keys.Where(p => graph[p].Count == 1));
        while (leaves.TryDequeue(out var node))
        {
            if (graph[node].Count != 1) continue;
            var edge = graph[node].First();
            graph[node].Clear();
            var other = edge.Other(node);
            graph[other].Remove(edge);
            if (graph[other].Count == 1) leaves.Enqueue(other);
        }
        // Trace bounded faces even at a T junction. Take the edge immediately
        // clockwise from the reverse direction to keep the face on our left.
        Dictionary<(Node At, Edge In), Edge> turns = [];
        foreach (var (node, edges) in graph)
        {
            token.ThrowIfCancellationRequested();
            if (edges.Count == 0) continue;
            double Direction(Edge e)
            {
                var delta = (node == e.A ? e.Points[1] : e.Points[^2]) - e.End(node);
                return Math.Atan2(delta.Y, delta.X);
            }
            var ordered = edges.OrderBy(Direction).ToArray();
            for (int i = 0; i < ordered.Length; i++)
                turns[(node, ordered[i])] = ordered[(i + ordered.Length - 1) % ordered.Length];
        }
        foreach (var start in turns.Keys.ToArray())
        {
            var current = start;
            List<PcbPoint> run = [];
            while (turns.Remove(current, out var edge))
            {
                if (current.At == edge.A) run.AddRange(edge.Points.SkipLast(1));
                else run.AddRange(edge.Points.Reverse().SkipLast(1));
                current = (edge.Other(current.At),edge);
            }
            if (current != start || run.Count < 3) continue;
            double area = 0;
            for (int i = 0; i < run.Count; i++)
            {
                var p = run[i]; var q = run[(i+1)%run.Count];
                area += p.X*q.Y - q.X*p.Y;
            }
            if (area > 0) loops.Add(run.ToArray());
        }
        return loops.ToArray();
    }
}
