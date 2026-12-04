using GameLauncherWithGit.Application.Models;

namespace GameLauncherWithGit.Application.Services;

public static class ScenarioRangeFlowEdits
{
    public static ScenarioRangeFlowGraph Connect(ScenarioRangeFlowGraph diagram, string from, string to)
        => Connect(diagram, new(from, to));

    private static ScenarioRangeFlowGraph Connect(ScenarioRangeFlowGraph diagram, ScenarioRangeFlowEdge edge)
    {
        if (diagram.Edges.Any(x => x.FromId == edge.FromId && x.ToId == edge.ToId)) return diagram;
        var joined = diagram.Charts.Where(chart => chart.NodeIds.Contains(edge.FromId) || chart.NodeIds.Contains(edge.ToId)).ToArray();
        return diagram with
        {
            Edges = [.. diagram.Edges, edge],
            Charts = JoinCharts(diagram.Charts, joined, joined.SelectMany(chart => chart.NodeIds).ToArray())
        };
    }

    internal static ScenarioRangeFlowChart[] JoinCharts(IReadOnlyList<ScenarioRangeFlowChart> charts,
        IReadOnlyList<ScenarioRangeFlowChart> joined, IReadOnlyList<string> members) =>
        charts.Where(chart => !joined.Skip(1).Contains(chart))
            .Select(chart => chart == joined[0] ? chart with { NodeIds = members } : chart).ToArray();

    internal static ScenarioRangeFlowGraph MoveRangeParts(ScenarioRangeFlowGraph saved, ScenarioRangeFlowGraph observed, CaptureRange range)
    {
        var before = saved.Nodes.Where(node => node.ReferencesRange && node.SavedRangeId == range.Id).ToArray();
        var after = observed.Nodes.Where(node => node.SavedRangeId == range.Id).ToArray();
        var moved = new Dictionary<string, string?>();
        static bool Overlaps(ScenarioRangeFlowNode a, ScenarioRangeFlowNode b) =>
            a.Start.CompareTo(b.End) < 0 && b.Start.CompareTo(a.End) < 0;
        foreach (var old in before)
        {
            if (after.Any(part => part.Id == old.Id)) continue;
            if (old.End.CompareTo(range.Start) <= 0 || old.Start.CompareTo(range.End) >= 0)
                moved[old.Id] = null;
            else
            {
                // A partition ID includes its first raw position. Keep its arrows only on the same surviving part.
                var matches = after.Where(part => Overlaps(part, old)).ToArray();
                if (matches.Length == 1 && before.Count(part => Overlaps(part, matches[0])) == 1 &&
                    !saved.Nodes.Any(node => node.Id == matches[0].Id) && !saved.ReplacedBoxIds.Contains(matches[0].Id))
                    moved[old.Id] = matches[0].Id;
            }
        }
        return RemapBoxes(saved, moved);
    }

    private static ScenarioRangeFlowGraph RemapBoxes(ScenarioRangeFlowGraph saved, IReadOnlyDictionary<string, string?> moved)
    {
        if (moved.Count == 0) return saved;
        string? CurrentId(string id) => moved.GetValueOrDefault(id, id);
        return saved with
        {
            Nodes = saved.Nodes.Where(n => CurrentId(n.Id) is not null).Select(n => n with { Id = CurrentId(n.Id)! }).ToArray(),
            Charts = saved.Charts.Select(c => c with { NodeIds = c.NodeIds.Select(CurrentId).OfType<string>().ToArray() })
                .Where(c => c.NodeIds.Count > 0).ToArray(),
            Edges = saved.Edges.Where(e => CurrentId(e.FromId) is not null && CurrentId(e.ToId) is not null)
                .Select(e => new ScenarioRangeFlowEdge(CurrentId(e.FromId)!, CurrentId(e.ToId)!)).ToArray()
        };
    }

    internal static ScenarioRangeFlowGraph Refresh(ScenarioRangeFlowGraph saved, ScenarioRangeFlowGraph observed,
        ScenarioMaterialVersion version, CaptureRange? previousRange = null)
    {
        var newlyRegistered = observed.Nodes.Where(n => n.SavedRangeId > saved.LastRangeId).ToArray();
        if (newlyRegistered.Length > 0)
        {
            var observedUnset = observed.Nodes.Where(n => IsUnset(n)).ToLookup(n => n.Start.SessionId);
            var moved = new Dictionary<string, string?>();
            // Keep saved arrows on the remainder, or on the named box when the whole body was registered.
            foreach (var old in saved.Nodes.Where(n => IsUnset(n) && newlyRegistered.Any(range =>
                         range.Start.CompareTo(n.End) < 0 && n.Start.CompareTo(range.End) < 0)))
            {
                var replacement = observedUnset[old.Start.SessionId].FirstOrDefault(n =>
                    old.Start.CompareTo(n.Start) <= 0 && old.End.CompareTo(n.End) >= 0)
                    ?? newlyRegistered.FirstOrDefault(n => n.Start == old.Start && n.End == old.End);
                if (replacement is not null && replacement.Id != old.Id && !saved.Nodes.Any(n => n.Id == replacement.Id))
                    moved[old.Id] = replacement.Id;
            }
            saved = RemapBoxes(saved, moved);
        }

        var nodes = saved.Nodes.ToDictionary(node => node.Id);
        var charts = saved.Charts.ToList();
        var observationById = observed.Nodes.ToDictionary(node => node.Id);
        var bySession = saved.Nodes.Select(node => node.FixedSource ? node : observationById.GetValueOrDefault(node.Id, node))
            .SelectMany(node => node.ReadSources.Select(source => (node.Id, Source: source)))
            .ToLookup(entry => entry.Source.Start.SessionId);
        var endpoints = new Dictionary<string, (string From, string To)>();
        var addedIds = new HashSet<string>();
        var newNodes = new HashSet<string>();
        var continued = new List<ScenarioRangeFlowEdge>();
        foreach (var node in observed.Nodes)
        {
            if (nodes.TryGetValue(node.Id, out var existing))
            {
                var sourceChanged = existing.Start != node.Start || existing.End != node.End ||
                    !existing.Sources.SequenceEqual(node.Sources);
                if (existing.FixedSource && sourceChanged) continue;
                endpoints[node.Id] = (node.Id, node.Id);
                if (sourceChanged || existing.SavedRangeId != node.SavedRangeId) nodes[node.Id] = node;
                else if (!existing.FixedSource && existing.Name != node.Name)
                    nodes[node.Id] = existing with { Name = node.Name };
                if (sourceChanged) addedIds.Add(node.Id);
                continue;
            }
            var first = bySession[node.Start.SessionId].Where(x => x.Source.Start.CompareTo(node.Start) <= 0 &&
                x.Source.End.CompareTo(node.Start) > 0).Select(x => x.Id).Distinct().ToArray();
            var last = bySession[node.End.SessionId].Where(x => x.Source.Start.CompareTo(node.End) < 0 &&
                x.Source.End.CompareTo(node.End) >= 0).Select(x => x.Id).Distinct().ToArray();
            var newlyIncluded = previousRange is not null && node.SavedRangeId == previousRange.Id &&
                (node.Start.CompareTo(previousRange.End) >= 0 || node.End.CompareTo(previousRange.Start) <= 0);
            if (!newlyIncluded && (node.SavedRangeId is null || node.SavedRangeId <= saved.LastRangeId) && first.Length == 1 && last.Length == 1)
            {
                endpoints[node.Id] = (last[0], first[0]);
                continue;
            }
            if (saved.ReplacedBoxIds.Contains(node.Id))
            {
                // The old interval ID only identifies its start. Its new tail is not part of the saved merge.
                if (IsUnset(node) && first.Length == 1 && IsMerge(first[0]))
                {
                    var prefix = bySession[node.Start.SessionId]
                        .Where(x => IsMerge(x.Id) && x.Source.Start.CompareTo(node.End) < 0
                            && x.Source.End.CompareTo(node.Start) > 0 && x.Source.End.CompareTo(node.End) < 0)
                        .OrderByDescending(x => x.Source.End).FirstOrDefault();
                    if (prefix.Source is not null)
                    {
                        var tailId = ScenarioRangeFlowProjector.UnsetNodeId(prefix.Source.End);
                        var tail = node with { Id = tailId, Start = prefix.Source.End };
                        if (!nodes.TryGetValue(tailId, out var oldTail))
                        {
                            newNodes.Add(node.Id);
                            continued.Add(new(prefix.Id, tailId));
                        }
                        if (oldTail is null || oldTail.End != tail.End) addedIds.Add(node.Id);
                        nodes[tailId] = tail;
                        endpoints[node.Id] = (tailId, first[0]);
                    }
                }
                continue;
            }
            addedIds.Add(node.Id);
            newNodes.Add(node.Id);
            nodes.Add(node.Id, node);
            endpoints[node.Id] = (node.Id, node.Id);
        }

        foreach (var chart in observed.Charts)
        {
            var existing = charts.FindIndex(current => current.Id == chart.Id);
            var members = chart.NodeIds.Where(newNodes.Contains).Select(id => endpoints[id].From).ToArray();
            if (members.Length == 0) continue;
            if (existing < 0) charts.Add(chart with { NodeIds = members });
            else charts[existing] = charts[existing] with { NodeIds = [.. charts[existing].NodeIds, .. members] };
        }

        var refreshed = saved with { Nodes = nodes.Values.ToArray(), Charts = charts, LastRangeId = observed.LastRangeId };
        foreach (var edge in continued) refreshed = Connect(refreshed, edge);
        var rematched = saved.Version!.Observation.MatchingRevision != version.MatchingRevision;
        foreach (var edge in observed.Edges)
        {
            if (!rematched && !addedIds.Contains(edge.FromId) && !addedIds.Contains(edge.ToId)) continue;
            if (!endpoints.TryGetValue(edge.FromId, out var start) || !endpoints.TryGetValue(edge.ToId, out var end)) continue;
            var from = start.From;
            var to = end.To;
            if (from == to && edge.FromId != edge.ToId) continue;
            refreshed = Connect(refreshed, edge with { FromId = from, ToId = to });
        }
        return refreshed;
    }

    private static bool IsUnset(ScenarioRangeFlowNode node) => node.Id.StartsWith("interval:", StringComparison.Ordinal);
    private static bool IsMerge(string id) => id.StartsWith("merge:", StringComparison.Ordinal);
}
