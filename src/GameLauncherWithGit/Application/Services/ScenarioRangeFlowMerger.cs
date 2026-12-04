using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Infrastructure.Abstractions;

namespace GameLauncherWithGit.Application.Services;

internal static class ScenarioRangeFlowMerger
{
    private sealed record Line(string Text, long? Label, CaptureKind? Kind, string? Speaker);
    private sealed record Row(ScenarioRangeFlowNode Node, ScenarioRangeFlowSource Source, CaptureTextItem Item, int InSource)
    {
        public Line Content { get; } = new(Item.Text, Item.LabelId, Item.Kind, Item.Speaker);
    }
    private sealed record Route(Row[] Rows, bool From, int Offset);

    internal static async Task<ScenarioRangeFlowGraph> BuildAsync(IScenarioCaptureStore store, long recordId,
        ScenarioRangeFlowGraph graph, ScenarioRangeFlowMergeSelection selection)
    {
        var fromIds = selection.FromIds.ToHashSet();
        var toIds = selection.ToIds.ToHashSet();
        if (fromIds.Count == 0 || toIds.Count == 0 || fromIds.Overlaps(toIds))
            throw new InvalidOperationException("マージ元と先の区間を選び直してください。");
        var ids = fromIds.Concat(toIds).ToHashSet();
        var nodes = graph.Nodes.Where(node => ids.Contains(node.Id)).ToDictionary(node => node.Id);
        if (nodes.Count != ids.Count) throw new InvalidOperationException("区間を選び直してください。");

        var cache = new Dictionary<(string, ScenarioRangeFlowSource), Row[]>();
        var routes = new List<Route>();
        var next = 0;
        foreach (var (group, isFrom) in new[] { (fromIds, true), (toIds, false) })
        foreach (var path in ReadPaths(graph, group))
        {
            var choices = path.Select(id => nodes[id].ReadSources).ToArray();
            var sessions = choices.Select(spans => spans.Select(span => span.Start.SessionId)).Aggregate((a, b) => a.Intersect(b)).ToArray();
            var alternatives = new List<ScenarioRangeFlowSource[]>();
            if (path.Length == 1)
                alternatives.AddRange(choices[0].Select(span => new[] { span }));
            else if (choices.All(spans => spans.Count == 1))
                alternatives.Add(choices.Select(spans => spans[0]).ToArray());
            else
            {
                foreach (var session in sessions)
                {
                    var spans = choices.Select(parts => parts.Where(part => part.Start.SessionId == session).ToArray()).ToArray();
                    if (spans.Any(parts => parts.Length != 1))
                        throw new InvalidOperationException("対応する本文が複数あります。区間を選び直してください。");
                    alternatives.Add(spans.Select(parts => parts[0]).ToArray());
                }
                if (alternatives.Count == 0)
                    throw new InvalidOperationException("対応する本文を選び直してください。");
            }

            foreach (var spans in alternatives)
            {
                var rows = new List<Row>();
                for (var i = 0; i < path.Length; i++)
                {
                    var node = nodes[path[i]];
                    var span = spans[i];
                    if (!cache.TryGetValue((node.Id, span), out var body))
                    {
                        var items = await store.GetGameCaptureItemsAsync(recordId, limit: 0,
                            interval: new(recordId, span.Start, span.End) { FromFlowSource = true });
                        body = items.Select((item, index) => new Row(node, span, item, index)).ToArray();
                        if (body.Length == 0) throw new InvalidOperationException("本文のある区間を選び直してください。");
                        cache.Add((node.Id, span), body);
                    }
                    rows.AddRange(body);
                }
                routes.Add(new(rows.ToArray(), isFrom, next));
                next += rows.Count;
            }
        }
        if (nodes.Values.Any(node => node.ReadSources.Any(span => !cache.ContainsKey((node.Id, span)))))
            throw new InvalidOperationException("対応する本文を選び直してください。");

        var parents = Enumerable.Range(0, next).ToArray();
        int Root(int position)
        {
            while (parents[position] != position)
            {
                parents[position] = parents[parents[position]];
                position = parents[position];
            }
            return position;
        }
        void Share(int l, int r) => parents[Root(r)] = Root(l);

        var shared = false;
        for (var left = 0; left < routes.Count; left++)
        for (var right = left + 1; right < routes.Count; right++)
        {
            var a = routes[left];
            var b = routes[right];
            foreach (var (i, j) in CorrespondingRows(a.Rows, b.Rows))
            {
                Share(a.Offset + i, b.Offset + j);
                shared |= a.From != b.From;
            }
        }
        if (!shared) throw new InvalidOperationException("共通する本文がありません。");

        var origins = new Dictionary<int, List<Row>>();
        var edges = new HashSet<(int From, int To)>();
        var originalEntries = new Dictionary<string, HashSet<int>>();
        var originalExits = new Dictionary<string, HashSet<int>>();
        foreach (var route in routes)
        {
            var positions = route.Rows.Select((_, i) => Root(route.Offset + i)).ToArray();
            if (positions.Distinct().Count() != positions.Length)
                throw new InvalidOperationException("対応する本文が一意ではありません。区間を選び直してください。");
            for (var i = 0; i < positions.Length; i++)
            {
                var row = route.Rows[i];
                var key = positions[i];
                if (!origins.TryGetValue(key, out var list)) origins[key] = list = [];
                if (!list.Contains(row)) list.Add(row);
                if (i > 0) edges.Add((positions[i - 1], key));
                if (i == 0 || route.Rows[i - 1].Node.Id != row.Node.Id)
                {
                    if (!originalEntries.TryGetValue(row.Node.Id, out var entry)) originalEntries[row.Node.Id] = entry = [];
                    entry.Add(key);
                }
                if (i == positions.Length - 1 || route.Rows[i + 1].Node.Id != row.Node.Id)
                {
                    if (!originalExits.TryGetValue(row.Node.Id, out var exit)) originalExits[row.Node.Id] = exit = [];
                    exit.Add(key);
                }
            }
        }

        var outgoing = edges.ToLookup(edge => edge.From, edge => edge.To);
        var incoming = edges.ToLookup(edge => edge.To, edge => edge.From);
        var external = graph.Edges.Where(edge => ids.Contains(edge.FromId) != ids.Contains(edge.ToId)).ToArray();
        var blockedEntries = external.Where(edge => ids.Contains(edge.ToId)).SelectMany(edge => originalEntries[edge.ToId]).ToHashSet();
        var blockedExits = external.Where(edge => ids.Contains(edge.FromId)).SelectMany(edge => originalExits[edge.FromId]).ToHashSet();
        bool Continue(int key) => outgoing[key].Count() == 1 && !blockedExits.Contains(key) &&
            incoming[outgoing[key].First()].Count() == 1 && !blockedEntries.Contains(outgoing[key].First());
        var degrees = origins.Keys.ToDictionary(key => key, key => incoming[key].Count());
        var queue = new Queue<int>(degrees.Where(item => item.Value == 0).Select(item => item.Key));
        var order = new List<int>();
        while (queue.TryDequeue(out var key))
        {
            order.Add(key);
            foreach (var to in outgoing[key])
                if (--degrees[to] == 0) queue.Enqueue(to);
        }
        if (order.Count != origins.Count)
            throw new InvalidOperationException("本文の対応順が一致しません。区間を選び直してください。");

        var boxes = new List<ScenarioRangeFlowNode>();
        var boxByRow = new Dictionary<int, string>();
        foreach (var first in order)
        {
            if (boxByRow.ContainsKey(first)) continue;
            var boxId = $"merge:{Guid.NewGuid():N}";
            var rows = new List<Row>();
            var cursor = first;
            for (;;)
            {
                boxByRow.Add(cursor, boxId);
                rows.AddRange(origins[cursor]);
                if (!Continue(cursor)) break;
                cursor = outgoing[cursor].First();
            }
            var spans = new List<ScenarioRangeFlowSource>();
            foreach (var source in rows.GroupBy(row => row.Source))
            {
                Row? start = null, last = null;
                foreach (var row in source.DistinctBy(row => row.Item.StartPosition).OrderBy(row => row.InSource))
                {
                    if (last is not null && row.InSource != last.InSource + 1)
                    {
                        spans.Add(new(start!.Item.StartPosition, last.Item.EndPosition));
                        start = null;
                    }
                    start ??= row;
                    last = row;
                }
                if (last is not null) spans.Add(new(start!.Item.StartPosition, last.Item.EndPosition));
            }
            var sources = spans.Distinct().OrderBy(span => span.Start).ToArray();
            var earliest = origins[first].MinBy(row => row.Item.StartPosition)!;
            boxes.Add(new(boxId, earliest.Node.Name, null, sources[0].Start, sources[0].End) { Sources = sources });
        }

        var newEdges = graph.Edges.Where(edge => !ids.Contains(edge.FromId) && !ids.Contains(edge.ToId)).ToList();
        foreach (var edge in external)
        {
            if (ids.Contains(edge.FromId))
                newEdges.AddRange(originalExits[edge.FromId].Select(key => edge with { FromId = boxByRow[key] }));
            else
                newEdges.AddRange(originalEntries[edge.ToId].Select(key => edge with { ToId = boxByRow[key] }));
        }
        foreach (var edge in edges.OrderBy(edge => origins[edge.To].Min(row => row.Item.StartPosition)))
        {
            var start = boxByRow[edge.From];
            var through = boxByRow[edge.To];
            if (start != through) newEdges.Add(new(start, through));
        }
        var charts = graph.Charts.Where(chart => chart.NodeIds.Any(ids.Contains)).ToArray();
        var members = charts.SelectMany(chart => chart.NodeIds).Where(id => !ids.Contains(id)).Concat(boxes.Select(box => box.Id)).ToArray();
        return graph with
        {
            ReplacedBoxIds = graph.ReplacedBoxIds.Concat(ids.Where(id => !id.StartsWith("merge:", StringComparison.Ordinal))).Distinct().ToArray(),
            Nodes = graph.Nodes.Where(node => !ids.Contains(node.Id)).Concat(boxes).ToArray(),
            Charts = ScenarioRangeFlowEdits.JoinCharts(graph.Charts, charts, members),
            Edges = newEdges.DistinctBy(edge => (edge.FromId, edge.ToId)).ToArray()
        };
    }

    private static IEnumerable<string[]> ReadPaths(ScenarioRangeFlowGraph graph, HashSet<string> group)
    {
        var edges = graph.Edges.Where(edge => group.Contains(edge.FromId) && group.Contains(edge.ToId)).ToArray();
        var outgoing = edges.ToLookup(edge => edge.FromId, edge => edge.ToId);
        var incoming = edges.Select(edge => edge.ToId).ToHashSet();
        var covered = new HashSet<string>();
        IEnumerable<string[]> Walk(string node, string[] prefix)
        {
            if (prefix.Contains(node)) throw new InvalidOperationException("循環を含まない区間を選び直してください。");
            covered.Add(node);
            var path = prefix.Append(node).ToArray();
            if (!outgoing.Contains(node)) yield return path;
            foreach (var to in outgoing[node])
                foreach (var route in Walk(to, path)) yield return route;
        }
        foreach (var root in group.Where(node => !incoming.Contains(node)))
            foreach (var route in Walk(root, [])) yield return route;
        if (covered.Count != group.Count) throw new InvalidOperationException("循環を含まない区間を選び直してください。");
    }

    private static IEnumerable<(int Left, int Right)> CorrespondingRows(Row[] left, Row[] right)
    {
        var start = 0;
        var l = left.Length;
        var r = right.Length;
        while (start < l && start < r && left[start].Content == right[start].Content)
        {
            yield return (start, start);
            start++;
        }
        while (l > start && r > start && left[l - 1].Content == right[r - 1].Content)
            yield return (--l, --r);

        var rightUnique = Enumerable.Range(start, r - start).GroupBy(i => right[i].Content).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.First());
        var pairs = Enumerable.Range(start, l - start).GroupBy(i => left[i].Content).Where(group => group.Count() == 1)
            .Where(group => rightUnique.ContainsKey(group.Key)).Select(group => (Left: group.First(), Right: rightUnique[group.Key])).ToArray();
        var lowestAfter = new int[pairs.Length];
        var lowest = r;
        for (var i = pairs.Length - 1; i >= 0; i--)
        {
            lowestAfter[i] = lowest;
            lowest = Math.Min(lowest, pairs[i].Right);
        }
        var highest = start - 1;
        for (var i = 0; i < pairs.Length; i++)
        {
            var pair = pairs[i];
            if (highest < pair.Right && pair.Right < lowestAfter[i]) yield return pair;
            highest = Math.Max(highest, pair.Right);
        }
    }
}
