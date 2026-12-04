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

    internal static ScenarioRangeFlowGraph Refresh(ScenarioRangeFlowGraph saved, ScenarioRangeFlowGraph observed,
        ScenarioMaterialVersion version)
    {
        var nodes = saved.Nodes.ToDictionary(node => node.Id);
        var charts = saved.Charts.ToList();
        var observationById = observed.Nodes.ToDictionary(node => node.Id);
        var bySession = saved.Nodes.Select(node => node.FixedSource ? node : observationById.GetValueOrDefault(node.Id, node))
            .SelectMany(node => node.ReadSources.Select(source => (node.Id, Source: source)))
            .ToLookup(entry => entry.Source.Start.SessionId);
        var endpoints = new Dictionary<string, (string From, string To)>();
        var addedIds = new HashSet<string>();
        var newNodes = new HashSet<string>();
        foreach (var node in observed.Nodes)
        {
            if (nodes.TryGetValue(node.Id, out var existing))
            {
                endpoints[node.Id] = (node.Id, node.Id);
                if (existing.Start != node.Start || existing.End != node.End || !existing.Sources.SequenceEqual(node.Sources))
                {
                    if (!existing.FixedSource) nodes[node.Id] = node;
                    addedIds.Add(node.Id);
                }
                else if (!existing.FixedSource && existing.Name != node.Name)
                    nodes[node.Id] = existing with { Name = node.Name };
                continue;
            }
            var first = bySession[node.Start.SessionId].Where(x => x.Source.Start.CompareTo(node.Start) <= 0 &&
                x.Source.End.CompareTo(node.Start) > 0).Select(x => x.Id).Distinct().ToArray();
            var last = bySession[node.End.SessionId].Where(x => x.Source.Start.CompareTo(node.End) < 0 &&
                x.Source.End.CompareTo(node.End) >= 0).Select(x => x.Id).Distinct().ToArray();
            if ((node.SavedRangeId is null || node.SavedRangeId <= saved.LastRangeId) && first.Length == 1 && last.Length == 1)
            {
                endpoints[node.Id] = (last[0], first[0]);
                continue;
            }
            if (saved.ReplacedBoxIds.Contains(node.Id)) continue;
            addedIds.Add(node.Id);
            newNodes.Add(node.Id);
            nodes.Add(node.Id, node);
            endpoints[node.Id] = (node.Id, node.Id);
        }

        foreach (var chart in observed.Charts)
        {
            var existing = charts.FindIndex(current => current.Id == chart.Id);
            var members = chart.NodeIds.Where(newNodes.Contains).ToArray();
            if (members.Length == 0) continue;
            if (existing < 0) charts.Add(chart with { NodeIds = members });
            else charts[existing] = charts[existing] with { NodeIds = [.. charts[existing].NodeIds, .. members] };
        }

        var refreshed = saved with { Nodes = nodes.Values.ToArray(), Charts = charts, LastRangeId = observed.LastRangeId };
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
}
