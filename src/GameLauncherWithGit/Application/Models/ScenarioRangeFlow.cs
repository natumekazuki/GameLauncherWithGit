using System.Text.Json.Serialization;

namespace GameLauncherWithGit.Application.Models;

public sealed record ScenarioRangeFlowGraph(IReadOnlyList<ScenarioRangeFlowChart> Charts,
    IReadOnlyList<ScenarioRangeFlowNode> Nodes, IReadOnlyList<ScenarioRangeFlowEdge> Edges)
{
    public ScenarioRangeFlowVersion? Version { get; init; }
    internal IReadOnlyCollection<string> ReplacedBoxIds { get; init; } = [];
    internal long LastRangeId { get; init; }
}

public sealed record ScenarioRangeFlowVersion(ScenarioMaterialVersion Observation, long Edit);

/// <summary>One observed chart, with the IDs of its range nodes in display order.</summary>
public sealed record ScenarioRangeFlowChart(string Id, IReadOnlyList<string> NodeIds);

/// <summary>A saved range or an unsaved observed interval. Start is inclusive and End is exclusive.</summary>
public sealed record ScenarioRangeFlowNode(string Id, string Name, long? SavedRangeId, CapturePosition Start, CapturePosition End)
{
    public IReadOnlyList<ScenarioRangeFlowSource> Sources { get; init; } = [];
    internal bool FixedSource { get; init; }
    internal bool ReferencesRange => SavedRangeId is not null && !FixedSource;
    [JsonIgnore] public IReadOnlyList<ScenarioRangeFlowSource> ReadSources => Sources.Count > 0 ? Sources : [new(Start, End)];
}

public sealed record ScenarioRangeFlowSource(CapturePosition Start, CapturePosition End);

public sealed record ScenarioRangeFlowEdge(string FromId, string ToId);

public sealed record ScenarioRangeFlowMergeSelection(IReadOnlyList<string> FromIds, IReadOnlyList<string> ToIds);
