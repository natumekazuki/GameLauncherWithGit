using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Application.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;

namespace GameLauncherWithGit.Components.Pages;

public partial class Capture
{
    [Inject] private ScenarioRecordTargetResolver HistoryResolver { get; set; } = default!;
    [Inject] private ILogger<Capture> CaptureLogger { get; set; } = default!;

    // Identity of a particular display, not just its record ID: A → B → A must not revive A's old callbacks.
    private readonly record struct PlayBoundary(long Version, long? SessionId);
    private readonly record struct CurrentScope(long? RecordId, PlayBoundary? Play,
        ScenarioRecordTargetResolver.DesktopHistoryObservation? History);

    private sealed class DisplayedScope(long recordId, string viewKey, CurrentScope boundary)
    {
        public long RecordId { get; } = recordId;
        public string ViewKey { get; } = viewKey;
        public CurrentScope Boundary { get; } = boundary;
    }

    private DisplayedScope? _displayedScope;
    private ScenarioRecordTargetResolver.DesktopHistoryObservation? _historyObservation;
    private long _viewSequence;
    private long _recordId => _displayedScope?.RecordId ?? 0;
    private long _historyChoice;
    private long? _currentRecordId;
    private IReadOnlyList<ScenarioHistoryScope> _historyScopes = [];
    private string? _exportFileScopeLabel, _scopeError;
    private bool ShowHistoryScopes => _profile is not null &&
        (_historyScopes.Any(scope => scope.BranchRef is not null) || _profile.GameId is not null && _currentRecordId != _profileId);
    private string ViewedRecordLabel => ScenarioRecordLabels.ForRecord(_profileId, _displayedScope?.RecordId, _historyScopes);
    private string ScopeTitle => $"{_profile?.Title} · {ViewedRecordLabel}";
    private string CurrentScopeLabel => $"現在の記録範囲（{ScenarioRecordLabels.ForRecord(_profileId, _currentRecordId, _historyScopes)}）";

    /// <summary>Preserves existing export file naming independently of the shared display labels.</summary>
    private string ExportBranchFileLabel(ScenarioHistoryScope scope)
    {
        const string localRef = "refs/heads/";
        if (scope.BranchRef is not { } branch) return "従来の記録";
        var name = branch.StartsWith(localRef, StringComparison.Ordinal) ? branch[localRef.Length..] : branch;
        if (_historyScopes.Count(item => item.BranchRef == branch) == 1) return name;
        return $"{name} ({scope.RepositoryKey})";
    }

    private bool IsDisplayed(DisplayedScope? expected) => expected is not null && ReferenceEquals(expected, _displayedScope)
        && !_stop.IsCancellationRequested;

    private bool TracksCurrentScope => _historyChoice == 0;

    private PlayRecordingTarget HistoryTarget(CaptureSnapshot snapshot) => _profile?.GameId is { } gameId
        ? PlayRecordingOperations.DesktopHistoryTarget(snapshot, gameId, _recordId, fixedRecord: !TracksCurrentScope,
            observation: _displayedScope?.Boundary.History)
        : PlayRecordingOperations.DesktopHistoryTarget(snapshot, _profileId, _recordId);

    private Task AtScopeAsync(DisplayedScope? expected, Func<Task> action) => IsDisplayed(expected) ? action() : Task.CompletedTask;
    private void AtScope(DisplayedScope? expected, Action action) { if (IsDisplayed(expected)) action(); }

    private async Task RequireCurrentScopeAsync(DisplayedScope? expected)
    {
        if (!IsDisplayed(expected)) throw ScopeChanged();
        if (TracksCurrentScope && (!await IsCurrentScopeAsync(expected!) || !IsDisplayed(expected))) throw ScopeChanged();
    }

    private async Task<bool> CanPublishAsync(DisplayedScope? expected)
    {
        if (!IsDisplayed(expected)) return false;
        if (!TracksCurrentScope) return true;
        var current = await IsCurrentScopeAsync(expected!);
        if (!IsDisplayed(expected)) return false;
        if (current) return true;
        ResetScopeContent();
        _displayedScope = null;
        _exportFileScopeLabel = null;
        return false;
    }

    private static InvalidOperationException ScopeChanged() =>
        new("記録範囲が変わりました。表示を確認してから操作してください。");

    private CurrentScope FromPlayTarget(long? recordId, long scopeVersion)
    {
        var snapshot = CaptureService.Snapshot;
        return new(recordId, new(scopeVersion, snapshot.RecordId == recordId ? snapshot.SessionId : null), null);
    }

    private async Task<bool> IsCurrentScopeAsync(DisplayedScope expected)
    {
        var play = CaptureService.CurrentPlayTarget;
        if (_profile is not { } profile) return false;
        if (play.Profile?.Id == profile.Id) return FromPlayTarget(play.RecordId, play.ScopeVersion) == expected.Boundary;
        return profile.GameId is { } gameId && expected.Boundary.History is { } observation
            && ReferenceEquals(observation, _historyObservation)
            && await observation.IsCurrentAsync(gameId, expected.RecordId, _stop.Token)
            && CaptureService.CurrentPlayTarget.Profile?.Id != profile.Id;
    }

    private async Task<CurrentScope> ReadCurrentScopeAsync()
    {
        if (_stop.IsCancellationRequested || _profile is not { } profile) return default;
        var play = CaptureService.CurrentPlayTarget;
        if (play.Profile?.Id == profile.Id || profile.GameId is null)
        {
            ReleaseHistoryObservation();
            if (play.Profile?.Id == profile.Id)
                return FromPlayTarget(play.RecordId, play.ScopeVersion);
            return new(profile.Id, null, null);
        }

        var token = _stop.Token;
        var observed = _historyObservation;
        if (observed is { RecordId: { } recordId } && observed.ProfileId == profile.Id
            && await observed.IsCurrentAsync(profile.GameId, recordId, token)
            && ReferenceEquals(observed, _historyObservation))
            return new(recordId, null, observed);

        var next = await HistoryResolver.ObserveDesktopHistoryAsync(profile.GameId, profile.Id, token);
        // A nested editor may load while polling, or the page can close while Git is resolving HEAD.
        if (token.IsCancellationRequested || _profile?.Id != profile.Id
            || CaptureService.CurrentPlayTarget.Profile?.Id == profile.Id || !ReferenceEquals(observed, _historyObservation))
        {
            next.Dispose();
            return default;
        }
        _historyObservation = next;
        observed?.Dispose();
        return new(next.RecordId, null, next);
    }

    private void ReleaseHistoryObservation()
    {
        var previous = _historyObservation;
        _historyObservation = null;
        previous?.Dispose();
    }

    private async Task WithHistoryWriteAsync(DisplayedScope? expected, PlayRecordingTarget target, Func<long, Task> write,
        bool updatesRanges = false)
    {
        if (!IsDisplayed(expected) || target.HistoryRoot != expected!.RecordId) throw ScopeChanged();
        await RecordingOperations.RunDesktopHistoryAsync(target, recordId =>
        {
            if (!IsDisplayed(expected)) throw ScopeChanged();
            return write(recordId);
        }, updatesRanges);
        if (IsDisplayed(expected))
        {
            // 次に描画するPCの操作にも、保存後の版を渡す。
            if (updatesRanges) _snapshot = CaptureService.Snapshot;
            _flowNeedsReload = _flowGraph is not null;
        }
    }

    private Task WriteHistoryAsync(PlayRecordingTarget target, Func<long, Task> write, bool updatesRanges = false) =>
        WithHistoryWriteAsync(_displayedScope, target, write, updatesRanges);

    private Task ChangeHistoryScopeAsync(ChangeEventArgs e) => RunAsync(async () =>
    {
        if (!long.TryParse(e.Value?.ToString(), out var choice) ||
            (choice == 0 ? _profile?.GameId is null : !_historyScopes.Any(scope => scope.RecordId == choice))) return;
        _historyChoice = choice;
        await RefreshScopeAsync(reload: true);
    }, refreshScope: false);

    private Task RetryScopeAsync() => RunAsync(() => RefreshScopeAsync(reload: true), refreshScope: false);

    private async Task RefreshScopeAsync(bool reload = false)
    {
        CurrentScope currentScope = default;
        string? error = null;
        try { currentScope = await ReadCurrentScopeAsync(); }
        catch (Exception ex) when (!_stop.IsCancellationRequested) { error = ex.Message; }
        var current = currentScope.RecordId;

        if (reload || current != _currentRecordId || _historyScopes.Count == 0 && _profile is not null)
        {
            try { _historyScopes = _profile is null ? [] : await HistoryStore.GetScenarioHistoryScopesAsync(_profileId); }
            catch (Exception ex) when (!_stop.IsCancellationRequested)
            {
                // Never retain another profile's choices or guess a root when scope lookup fails.
                _historyScopes = [];
                error = ex.Message;
            }
        }
        _currentRecordId = current;
        var chosen = TracksCurrentScope ? current : _historyChoice;
        var scope = _historyScopes.FirstOrDefault(item => item.RecordId == chosen);
        _scopeError = _profile is null || scope is not null ? null
            : error ?? "現在のブランチを特定できません。ブランチを確認して再試行してください。";
        _exportFileScopeLabel = scope?.BranchRef is not null ? ExportBranchFileLabel(scope)
            : scope is not null && ShowHistoryScopes && _currentRecordId != _profileId ? "従来の記録" : null;
        var boundary = TracksCurrentScope || chosen == current ? currentScope : default;
        if (!reload && (scope?.RecordId ?? 0) == _recordId && (scope is null || _displayedScope?.Boundary == boundary)) return;

        if (scope is not null && _recordId == scope.RecordId)
        {
            // Retire callbacks for the old session without losing the reader's filters or scroll position.
            var previousPlay = _displayedScope?.Boundary.Play;
            var endedHere = previousPlay is { SessionId: not null } previous && boundary.Play is { SessionId: null } currentPlay
                && previous.Version == currentPlay.Version;
            if (previousPlay != boundary.Play && !endedHere)
            {
                CloseEditors();
                ClearRangeDraft();
                ClearTextRange();
                ClearDetail();
                DiscardCorrection();
                _selected.Clear();
            }
            if (_exportOpen) CloseEditors();
            _displayedScope = new(scope.RecordId, (++_viewSequence).ToString(System.Globalization.CultureInfo.InvariantCulture), boundary);
            // 取得停止で確定できるようになるのは、すでにプレビューした削除対象だけ。別の出現には切り替えない。
            if (endedHere && _rowDeletion is { } deletion) _rowDeletion = deletion with { Scope = _displayedScope };
            _rangeListsVersion = -1;
            return;
        }

        ResetScopeContent();
        _displayedScope = scope is null ? null : new(scope.RecordId,
            (++_viewSequence).ToString(System.Globalization.CultureInfo.InvariantCulture), boundary);
        if (_displayedScope is null) return;
        await LoadScopeListsAsync();
        await LoadItemsAsync(scrollToEnd: true, initial: true);
    }

    private void ResetScopeContent()
    {
        var hadView = _displayedScope is not null;
        var editorWasOpen = EditorOpen;
        CloseEditors();
        ClearRangeDraft();
        ClearDetail();
        DiscardCorrection();
        _restoreFocus |= editorWasOpen;
        _focusFeed |= hadView && !editorWasOpen;
        _focusEditor = _focusExportSave = _focusHistoryContent = false;
        _flowOpen = false;
        _flowGraph = null;
        _flowNeedsReload = false;
        _flowLoading = false;
        _flowReadError = null;
        _observedTextInterval = null;
        _textTopBeforeFlow = _restoreFlowTextTop = null;
        _pendingLiveRange = null;
        _rangeDraftTarget = _settingsTarget = null;
        _rangeListsVersion = -1;
        _gameTags = [];
        _gameSpeakers = [];
        _ranges = [];
        _items = [];
        _itemsError = _screenshotCountsError = null;
        _screenshotCounts = null;
        _hasMore = false;
        _rangeId = 0;
        _unregisteredOnly = false;
        ClearTextRange();
        _offset = 0;
        _selected.Clear();
        _filter = "all";
        _textSearchInput = _textSearch = _speakerSearchInput = _speakerSearch = "";
        _exportIncludeTags = _exportExcludeTags = [];
        _latestPage = true;
        _pageCeiling = null;
    }

    private async Task LoadScopeListsAsync()
    {
        var expected = _displayedScope;
        if (expected is null) return;
        var ranges = await Store.GetCaptureRangesAsync(expected.RecordId);
        var tags = (await SceneStore.GetScenarioSceneFlowAsync(expected.RecordId)).Tags;
        var speakers = await ReadGameSpeakersAsync(expected.RecordId);
        if (!await CanPublishAsync(expected)) return;
        if (_flowGraph is not null && !_ranges.Select(RangeFlowIdentity).SequenceEqual(ranges.Select(RangeFlowIdentity)))
            _flowNeedsReload = true;
        (_ranges, _gameTags, _gameSpeakers) = (ranges, tags, speakers);
    }

    private async Task<IReadOnlyList<string>> ReadGameSpeakersAsync(long recordId)
    {
        try { return await Store.GetGameCaptureSpeakersAsync(recordId); }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            CaptureLogger.LogWarning("Capture speaker suggestions read failed ({ExceptionType}).", ex.GetType().Name);
            return [];
        }
    }

    private static (long Id, string Name, CapturePosition Start, CapturePosition End) RangeFlowIdentity(CaptureRange range) =>
        (range.Id, range.Name, range.Start, range.End);
}
