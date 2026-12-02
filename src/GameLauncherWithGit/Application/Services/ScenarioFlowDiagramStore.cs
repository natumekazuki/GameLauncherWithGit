using GameLauncherWithGit.Application.Models;

namespace GameLauncherWithGit.Application.Services;

internal interface IScenarioFlowDiagramStore
{
    Task<ScenarioRangeFlowGraph> ReadScenarioFlowDiagramAsync(ScenarioMaterialSnapshot observation);
    Task<ScenarioRangeFlowGraph> SaveScenarioFlowDiagramAsync(long recordId, ScenarioRangeFlowGraph diagram);
}
