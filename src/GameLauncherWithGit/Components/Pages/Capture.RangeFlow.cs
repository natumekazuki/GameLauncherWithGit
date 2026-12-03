using System.Globalization;
using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Application.Services;
using Microsoft.JSInterop;

namespace GameLauncherWithGit.Components.Pages;

public partial class Capture
{
    private const string UnregisteredTextChoice = "unregistered";
    private ScenarioRangeFlowGraph? _flowGraph;
    private Func<ScenarioRangeFlowNode, string[]?>? _readFlowText;
    private bool _flowOpen, _flowMatchingComplete, _flowLoading, _flowNeedsReload;
    private string? _flowReadError;
    private double? _textTopBeforeFlow, _restoreFlowTextTop;
    private string TextRangeChoice => _unregisteredOnly ? UnregisteredTextChoice : _rangeId.ToString(CultureInfo.InvariantCulture);

    /// <summary>Switches mounted surfaces without discarding the text query or the chart state.</summary>
    private Task ShowViewAsync(bool flow) => RunAsync(async () =>
    {
        if (flow == _flowOpen) return;
        if (flow && _liveFeedModule is { } module && _feed.Id is not null)
            _textTopBeforeFlow = await module.InvokeAsync<double>("position", _feed);
        _flowOpen = flow;
        if (flow)
        {
            if (_flowNeedsReload || _flowGraph is null && _flowReadError is null) await LoadFlowAsync();
        }
        else _restoreFlowTextTop = _textTopBeforeFlow;
    });

    /// <summary>Reads the ranges and observed traversals from one material snapshot without remounting the chart.</summary>
    private async Task LoadFlowAsync()
    {
        if (_displayedScope is not { } expected) return;
        _flowLoading = true;
        _flowReadError = null;
        StateHasChanged();
        try
        {
            var material = await Task.Run(() => MaterialReader.GetScenarioMaterialAsync(expected.RecordId, new()));
            var flow = await RecordingOperations.ReadDesktopFlowDiagramAsync(material);
            if (!await CanPublishAsync(expected)) return;
            _flowGraph = flow.Graph;
            _flowMatchingComplete = flow.MatchingComplete;
            _readFlowText = flow.ReadText;
            _flowNeedsReload = false;
        }
        catch (Exception ex) when (!_stop.IsCancellationRequested)
        {
            if (IsDisplayed(expected)) _flowReadError = ex.Message;
        }
        finally
        {
            if (IsDisplayed(expected)) _flowLoading = false;
        }
    }

    private async Task<T> InFlowScopeAsync<T>(DisplayedScope? expected, Func<long, Task<T>> operation)
    {
        await RequireCurrentScopeAsync(expected);
        var result = await operation(expected!.RecordId);
        await RequireCurrentScopeAsync(expected);
        return result;
    }

    private async Task<ScenarioRangeFlowGraph> SaveFlowAsync(DisplayedScope? expected, PlayRecordingTarget target,
        ScenarioRangeFlowGraph draft)
    {
        if (!IsDisplayed(expected) || target.HistoryRoot != expected!.RecordId) throw ScopeChanged();
        var saved = await RecordingOperations.RunDesktopHistoryAsync(target, record =>
        {
            if (!IsDisplayed(expected)) throw ScopeChanged();
            return RecordingOperations.SaveDesktopFlowDiagramAsync(record, draft);
        });
        await RequireCurrentScopeAsync(expected);
        return _flowGraph = saved;
    }
}
