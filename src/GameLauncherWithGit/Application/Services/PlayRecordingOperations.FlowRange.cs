using GameLauncherWithGit.Application.Models;

namespace GameLauncherWithGit.Application.Services;

public sealed partial class PlayRecordingOperations
{
    private IScenarioFlowDiagramStore FlowDiagrams => (IScenarioFlowDiagramStore)Scenes;

    internal Task<(ScenarioRangeFlowGraph Graph, bool MatchingComplete, Func<ScenarioRangeFlowNode, string[]?> ReadText)> GetRangeFlowAsync(
        string gameId, PlayRecordingTarget expected) => ForGameAsync(gameId, expected, async () =>
    {
        var reader = Material ?? throw new InvalidOperationException("記録経路を読み込めません。");
        var snapshot = await reader.GetScenarioMaterialAsync(expected.HistoryRoot, new());
        return await ReadDesktopFlowDiagramAsync(snapshot);
    });

    internal Task<(ScenarioRangeFlowGraph Graph, bool MatchingComplete, Func<ScenarioRangeFlowNode, string[]?> ReadText)> ReadDesktopFlowDiagramAsync(ScenarioMaterialSnapshot material) =>
        Task.Run(async () => (await FlowDiagrams.ReadScenarioFlowDiagramAsync(material), material.MatchingComplete,
            ScenarioFlowRangeReader.CreateTextReader(material)));

    internal Task<ScenarioRangeFlowGraph> SaveDesktopFlowDiagramAsync(long recordId, ScenarioRangeFlowGraph graph) =>
        FlowDiagrams.SaveScenarioFlowDiagramAsync(recordId, graph);

    internal Task<ScenarioRangeFlowGraph> PreviewDesktopFlowMergeAsync(long recordId, ScenarioRangeFlowGraph graph,
        ScenarioRangeFlowMergeSelection selection) => ScenarioRangeFlowMerger.BuildAsync(Store, recordId, graph, selection);

    internal Task<ScenarioRangeFlowGraph> SaveFlowDiagramAsync(string gameId, PlayRecordingTarget expected, ScenarioRangeFlowGraph graph) =>
        ForGameAsync(gameId, expected, () => SaveDesktopFlowDiagramAsync(expected.HistoryRoot, graph));

    internal Task<ScenarioRangeFlowGraph> PreviewFlowMergeAsync(string gameId, PlayRecordingTarget expected, ScenarioRangeFlowGraph graph,
        ScenarioRangeFlowMergeSelection selection) =>
        ForGameAsync(gameId, expected, () => PreviewDesktopFlowMergeAsync(expected.HistoryRoot, graph, selection));

    internal Task<ScenarioFlowRangePage> GetFlowRangePageAsync(string gameId, PlayRecordingTarget expected,
        ScenarioRangeFlowNode node, int offset) =>
        ForGameAsync(gameId, expected, () =>
            ScenarioFlowRangeReader.ReadAsync(Store, expected.ProfileId, node, offset,
                events => Screenshots.GetFlowRangeAttachmentsAsync(expected.ProfileId, events)));
}
