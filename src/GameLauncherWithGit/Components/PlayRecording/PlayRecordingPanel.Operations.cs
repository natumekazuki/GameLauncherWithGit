using System.Runtime.ExceptionServices;
using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Application.Services;
using GameLauncherWithGit.Components;
using GameLauncherWithGit.Infrastructure.PlayRecordingWeb;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;

namespace GameLauncherWithGit.Components.PlayRecording;

public partial class PlayRecordingPanel
{
    [Inject] private PlayRecordingWebSession WebSession { get; set; } = default!;
    [Inject] private PlayRecordingOperations Operations { get; set; } = default!;

    private PlayRecordingState? _state;
    private long _nextStatusRead, _appliedStatusRead;
    private readonly record struct StatusRead(long Order, PlayRecordingState? State);
    private RangeDraft? _rangeDraft;
    private FinishConfirmation? _finishConfirmation;
    private bool _focusNextSharedRange;
    private bool _finishAfterRangeSave;
    private bool _waitingAfterResume;
    private readonly Dictionary<long, string> _rangeStartLabels = [];
    private long? _rangeListAttemptedVersion;
    private ScenarioRecordingDisplay RecordingDisplay => _state switch
    {
        { Paused: true } => ScenarioRecordingDisplay.Paused,
        { Recording: true, CanTakeScreenshot: true } => ScenarioRecordingDisplay.Recording,
        { Recording: true } when _waitingAfterResume => ScenarioRecordingDisplay.WaitingAfterResume,
        { Recording: true } => ScenarioRecordingDisplay.WaitingForText,
        { CanStart: false, BlockedByOtherGame: false } => ScenarioRecordingDisplay.Unconfigured,
        _ => ScenarioRecordingDisplay.NotRecording
    };

    /// <summary>Owns one draft's values outside the shared form; closing the form leaves them intact.</summary>
    private sealed class RangeDraft(PlayRecordingRangeSelection selection, bool shared, bool open,
        CaptureTextItem? first = null, CaptureTextItem? last = null)
    {
        public PlayRecordingRangeSelection Selection { get; } = selection;
        public bool Shared { get; } = shared;
        public bool AutoFocus { get; } = open;
        public CaptureTextItem? First { get; } = first;
        public CaptureTextItem? Last { get; } = last;
        public bool Open { get; set; } = open;
        public string Name { get; set; } = "";
        public string[] Tags { get; set; } = [];
    }

    private sealed record FinishConfirmation(string Title, CapturePosition? RangeStart,
        PlayRecordingRangeSelection? PendingRange, RangeDraft? Draft)
    {
        public bool HasUnsavedRange => RangeStart is not null || PendingRange is not null || Draft is not null;

        // A new command version alone (for example, after a screenshot) does not change the impact.
        public bool Matches(PlayRecordingState state, RangeDraft? draft) =>
            state.CanFinish &&
            Title == state.Title && Equals(RangeStart, state.RangeStart) && ReferenceEquals(PendingRange, state.PendingRange)
            && ReferenceEquals(Draft, draft);
    }

    // A command version can change without replacing the workspace (pause, screenshot, etc.).
    private static bool SameWorkspace(PlayRecordingState? left, PlayRecordingState? right) =>
        left?.GameId == right?.GameId && left?.Target.ProfileId == right?.Target.ProfileId &&
        left?.Target.SessionId == right?.Target.SessionId && left?.Target.ScopeVersion == right?.Target.ScopeVersion;

    /// <summary>Reads the PC's current recording target only for a live browser connection.</summary>
    private async Task<StatusRead> GetVisibleStateAsync(long connectionVersion)
    {
        if (_disposed || !WebSession.IsConnectionCurrent(connectionVersion)) throw new DisplayChangedException();
        var order = ++_nextStatusRead;
        PlayRecordingState? state;
        // The initial query is distinct from a completed query with no current PC target.
        if (!_statusLoaded && !_statusError)
        {
            _statusLoading = true;
            StateHasChanged();
        }
        try { state = await Operations.GetCurrentStateAsync(); }
        catch (Exception ex)
        {
            // An old or disconnected read must not overwrite the new workspace.
            if (!_disposed && WebSession.IsConnectionCurrent(connectionVersion) && order > _appliedStatusRead)
            {
                _appliedStatusRead = order;
                if (!_statusError)
                {
                    Logger.LogWarning("Play recording Web status unavailable ({ExceptionType}).", ex.GetType().Name);
                    // An unavailable status is not a confirmed target change. Hide and disable the view,
                    // but preserve its position and inputs until a successful read resolves the scope.
                    // An unknown target cannot retain an observed-flow graph.
                    ClearObservedFlow();
                    _statusError = true;
                    StateHasChanged();
                }
            }
            throw new DisplayChangedException();
        }
        finally
        {
            if (!_disposed && WebSession.IsConnectionCurrent(connectionVersion) && order == _nextStatusRead)
                _statusLoading = false;
        }
        var visible = state is not null && !string.IsNullOrEmpty(state.GameId) ? state : null;
        return new(order, visible);
    }

    /// <summary>Applies a Web operation only to its displayed recording target and connection generation.</summary>
    private async Task<T> UseAsync<T>(DisplayTarget target, Func<string, Task<T>> operation)
    {
        if (!IsDisplayedTargetCurrent(target)) throw new DisplayChangedException();

        // Operations validate this exact token against the PC under the desktop operation gate.
        T? value = default;
        ExceptionDispatchInfo? failure = null;
        try { value = await operation(target.GameId); }
        catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        if (!IsWorkspaceCurrent(target)) throw new DisplayChangedException();
        var current = await GetVisibleStateAsync(target.ConnectionVersion);
        ApplyStatus(current, target.ConnectionVersion);
        if (!IsWorkspaceCurrent(target)) throw new DisplayChangedException();
        failure?.Throw();
        return value!;
    }

    private Task UseActionAsync(DisplayTarget target, Func<string, Task> operation) => UseAsync(target, async gameId =>
    {
        await operation(gameId);
        return true;
    });

    private async Task ReadAsync<T>(DisplayTarget target, string section, Func<string, Task<T>> read, Action<T> apply, Action failed,
        Action<bool>? setLoading = null)
    {
        if (!IsDisplayedTargetCurrent(target)) throw new DisplayChangedException();
        if (setLoading is not null)
        {
            setLoading(true);
            StateHasChanged();
        }
        try
        {
            var value = await UseAsync(target, read);
            if (IsWorkspaceCurrent(target)) apply(value);
        }
        catch (Exception ex) when (ex is not DisplayChangedException)
        {
            if (!IsWorkspaceCurrent(target)) throw new DisplayChangedException();
            Logger.LogWarning("Play recording Web read failed for {Section} ({ExceptionType}).", section, ex.GetType().Name);
            failed();
        }
        finally
        {
            if (setLoading is not null && IsWorkspaceCurrent(target))
            {
                setLoading(false);
                StateHasChanged();
            }
        }
    }

    private async Task RefreshStatusAsync(bool loadPane, bool refreshLatestText = true, bool statusOnly = false)
    {
        var connectionVersion = ObserveConnection();
        if (!WebSession.IsConnectionCurrent(connectionVersion)) return;
        var current = await GetVisibleStateAsync(connectionVersion);
        ApplyStatus(current, connectionVersion);
        if (_state is not { } state) return;
        if (statusOnly)
        {
            // 前面の操作で処理中でも、同じ権限で新着本文を読む。
            if (refreshLatestText) await RefreshLatestTextAsync();
            return;
        }

        if (state.PendingRange is { } pending)
        {
            if (_rangeDraft is null || _rangeDraft.Shared && !ReferenceEquals(_rangeDraft.Selection, pending))
            {
                _rangeDraft = new(pending, shared: true, open: _focusNextSharedRange);
                _finishAfterRangeSave = false;
                await LoadRangesAsync();
            }
        }
        else if (_rangeDraft?.Shared == true)
        {
            _rangeDraft = null;
            _finishAfterRangeSave = false;
        }

        if (_state is { } currentState && _rangeListAttemptedVersion != currentState.Target.Version)
            await LoadRangesAsync(ForDisplay(currentState), showLoading: _savedRangesOpen);

        if (loadPane || _paneNeedsLoad)
        {
            _paneNeedsLoad = true;
            await LoadPaneAsync();
            _paneNeedsLoad = false;
        }
        else if (refreshLatestText)
        {
            await RefreshLatestTextAsync();
            // PCの添付は新着本文なしでも変わり得るので、表示中の画像件数を別に再取得する。
            if (CanReadLiveText && _appliedScreenshotCount != Operations.ScreenshotAttachmentRevision)
                await LoadImageCountsAsync();
        }
    }

    private void ApplyStatus(StatusRead read, long connectionVersion)
    {
        if (_disposed || !WebSession.IsConnectionCurrent(connectionVersion)) throw new DisplayChangedException();
        // Status polling can finish while a foreground read is still in flight.
        if (read.Order <= _appliedStatusRead) return;
        _appliedStatusRead = read.Order;
        var state = read.State;
        var previous = _state;
        var changed = !SameWorkspace(previous, state);
        if (changed)
        {
            // A new capture session invalidates the workspace commands but not the same record's flow view.
            var keepFlow = previous is not null && state is not null && !_statusError
                && previous.GameId == state.GameId && previous.Target.HistoryRoot == state.Target.HistoryRoot
                && previous.Target.ScopeVersion == state.Target.ScopeVersion;
            ClearTargetData(keepFlow);
        }
        // A pause/resume can be observed from the PC, not only from a Web click.
        if (state is not { Recording: true, CanTakeScreenshot: false }) _waitingAfterResume = false;
        else if (!changed && previous is { Paused: true } or { Recording: true, CanTakeScreenshot: true })
            _waitingAfterResume = true;
        _state = state;
        _statusLoaded = true;
        _statusError = false;
        if (_finishConfirmation is { } confirmation && state is not null && !confirmation.Matches(state, _rangeDraft)) CloseFinishConfirmation();
        if (changed)
        {
            _paneNeedsLoad = state is not null;
            // Remove the previous subtree before waiting for any content for the new target.
            StateHasChanged();
        }
    }

    private void ClearTargetData(bool keepFlow = false)
    {
        _workspace = new();
        _state = null;
        if (!keepFlow)
        {
            _shellKey = new();
            _pane = Pane.Text;
            ClearObservedFlow();
        }
        else
        {
            // Cancel publication of a superseded read without unmounting the flow child.
            _flowReadOrder++;
            _pathsLoading = false;
            _pathsNeedReload = true;
            _pathsError = false;
        }
        _paneNeedsLoad = false;
        _focusNextSharedRange = false;
        _actionError = null;
        _actionSuccess = null;
        _rangeDraft = null;
        _finishConfirmation = null;
        _finishAfterRangeSave = false;
        _waitingAfterResume = false;
        _latest = true;
        _scrollToLatest = false;
        _livePageRevision++;
        _appliedFeedRevision = _appliedSpeakerRevision = _appliedScreenshotCount = 0;
        _pendingTail = null;
        ResetTextPages();
        _textRangeId = null;
        _unregisteredOnly = false;
        _openedFlowRange = null;
        _textSearchInput = _speakerSearchInput = "";
        _textSearch = _speakerSearch = null;
        _textItems = null;
        _imageCounts = null;
        _imageCountsFailed = false;
        _readingPosition = _restoreReadingPosition = null;
        _selectedItemId = null;
        _rowButtons.Clear();
        _nextFocus = null;
        _ranges = null;
        _rangeListAttemptedVersion = null;
        _rangeStartLabels.Clear();
        _labels = [];
        _rangeTags = _speakers = [];
        _textError = _rangesError = _scenesError = false;
        _textLoading = _rangesLoading = _scenesLoading = false;
        ClearRangePick();
        CloseTextEditor();
        CloseGallery();
        _sceneFlow = null;
        _savedScenesOpen = false;
        _savedRangesOpen = false;
        ClearScreenshotResult();
    }

    private Task LoadRangesAsync() => _state is { } state ? LoadRangesAsync(ForDisplay(state)) : Task.CompletedTask;

    /// <summary>区間メタデータを更新し、所属が変わったときだけ未登録の表示ページを読み直す。</summary>
    private async Task LoadRangesAsync(DisplayTarget target, bool showLoading = true, bool refreshFilteredPage = true)
    {
        var previous = _ranges;
        var recovering = _rangesError;
        await ReadAsync(target, "ranges", gameId => Operations.GetRangesAsync(gameId, target.Recording), ranges =>
            {
                _ranges = ranges;
                _rangeListAttemptedVersion = target.Recording.Version;
                _rangeTags = ranges.SelectMany(x => x.Tags).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                _rangesError = false;
            }, () =>
            {
                // 取得済みの名前は保持する。失敗した版を記録して、同じ版を定期処理で再試行し続けない。
                _rangesError = true;
                _rangeListAttemptedVersion = target.Recording.Version;
            },
            showLoading ? loading => _rangesLoading = loading : null);
        if (_rangeDraft is not null && _state is { } displayed && IsWorkspaceCurrent(target))
            await LoadSpeakersAsync(ForDisplay(displayed));
        if (!IsWorkspaceCurrent(target) || _rangesError || _ranges is not { } saved) return;

        var oldBounds = previous?.Where(range => _unregisteredOnly || range.Id == _textRangeId)
            .Select(range => (range.Id, range.Start, range.End));
        var newBounds = saved.Where(range => _unregisteredOnly || range.Id == _textRangeId)
            .Select(range => (range.Id, range.Start, range.End));
        if (previous is not null)
        {
            foreach (var range in previous)
                if (saved.FirstOrDefault(current => current.Id == range.Id)?.Start != range.Start)
                    _rangeStartLabels.Remove(range.Id);
        }
        if ((_unregisteredOnly || _textRangeId is not null) &&
            (recovering || oldBounds is null || !oldBounds.SequenceEqual(newBounds)))
        {
            // 最初のページだけ、以前は区間内だった末尾の本文を古い上限で除外しない。
            // 過去ページで使っているカーソルは保持し、最新への移動も要求しない。
            _pausedBefore = null;
            if (refreshFilteredPage && _pane == Pane.Text && _textItems is not null)
            {
                await LoadTextAsync(keepRangeReadingAnchor: true);
                if (IsWorkspaceCurrent(target) && _unregisteredOnly && _olderPages.Count == 0 && !_textError) FreezeTextPage();
            }
        }

        // 同名区間だけ、同じ記録先の開始時刻で区別する。
        foreach (var range in saved.GroupBy(x => x.Name, StringComparer.Ordinal).Where(g => g.Count() > 1).SelectMany(g => g))
        {
            if (_rangeStartLabels.ContainsKey(range.Id) || _state is not { } current || !IsWorkspaceCurrent(target)) continue;
            var recorded = ForDisplay(current);
            await ReadAsync(recorded, "range start", gameId => Operations.GetItemAtAsync(gameId, recorded.Recording, range.Start),
                item => _rangeStartLabels[range.Id] = item.ReceivedAt.ToLocalTime().ToString("M/d HH:mm:ss"), () => { });
        }
    }

    /// <summary>表示中の本文を更新する。区間を取得できていない場合は一緒に再試行する。</summary>
    private Task RefreshTextAsync(DisplayTarget target) => ReadForDisplayedTargetAsync(target, async () =>
    {
        if (_rangesError && _state is { } state)
            await LoadRangesAsync(ForDisplay(state), refreshFilteredPage: false);
        if (!IsWorkspaceCurrent(target)) return;
        await LoadTextAsync(keepRangeReadingAnchor: _unregisteredOnly);
        if (IsWorkspaceCurrent(target) && _unregisteredOnly && _olderPages.Count == 0 && !_textError) FreezeTextPage();
    });

    private Task LoadSpeakersAsync(DisplayTarget target) =>
        ReadAsync(target, "speakers", gameId => Operations.GetSpeakersAsync(gameId, target.Recording),
            speakers => _speakers = speakers, () => _speakers = []);

    private Task StartRangeAsync(DisplayTarget target) => RunMutationAsync(target, async () =>
    {
        await UseActionAsync(target, gameId => Operations.StartRangeAsync(gameId, target.Recording));
        await RefreshStatusAsync(loadPane: false);
        if (IsWorkspaceCurrent(target)) FocusAfterRender(FocusTarget.RangeStatus);
    }, "区間開始失敗");

    private Task StartRangeFromRowAsync(DisplayTarget target, CaptureTextItem item) =>
        RunMutationAsync(target, async () =>
        {
            if (_rangeDraft is not null)
                throw new CaptureRangeConflictException("区間草稿を保存または取り消してください。");
            await UseActionAsync(target, gameId => Operations.StartRangeAsync(gameId, target.Recording, item));
            await RefreshStatusAsync(loadPane: false);
            if (IsWorkspaceCurrent(target))
            {
                ClearRangePick();
                FocusAfterRender(FocusTarget.RangeStatus);
            }
        }, "区間開始失敗");

    private Task EndRangeAsync(DisplayTarget target) => RunMutationAsync(target, async () =>
    {
        await UseAsync(target, gameId => Operations.EndRangeAsync(gameId, target.Recording));
        _focusNextSharedRange = true;
        try { await RefreshStatusAsync(loadPane: false); }
        finally { _focusNextSharedRange = false; }
    }, "区間固定失敗");

    private Task CancelRangeAsync(DisplayTarget target) => RunMutationAsync(target, async () =>
    {
        await UseActionAsync(target, gameId => Operations.CancelRangeAsync(gameId, target.Recording));
        if (_rangeDraft?.Shared == true) _rangeDraft = null;
        _finishAfterRangeSave = false;
        await RefreshStatusAsync(loadPane: false);
        if (IsWorkspaceCurrent(target)) FocusAfterRender(FocusTarget.RangeStart);
    }, "区間取消失敗");

    /// <summary>Hides the shared editor without changing the range, name, tags, or unsubmitted input.</summary>
    private void CloseRangeEditor(DisplayTarget target, RangeDraft draft)
    {
        if (ControlsDisabled || !IsDisplayedTargetCurrent(target) || !ReferenceEquals(draft, _rangeDraft)) return;
        draft.Open = false;
        _finishAfterRangeSave = false;
        FocusAfterRender(FocusTarget.RangeDraft);
    }

    /// <summary>Reopens the existing draft, without resolving or reselecting its endpoints.</summary>
    private void OpenRangeEditor(DisplayTarget target, RangeDraft draft)
    {
        if (!IsDisplayedTargetCurrent(target) || !ReferenceEquals(draft, _rangeDraft)) return;
        draft.Open = true;
        FocusAfterRender(FocusTarget.RangeEditor);
    }

    /// <summary>Only an explicit discard cancels a live range or drops a retrospective draft.</summary>
    private Task DiscardRangeEditorAsync(DisplayTarget target, RangeDraft draft)
    {
        if (ControlsDisabled || !IsDisplayedTargetCurrent(target) || !ReferenceEquals(draft, _rangeDraft)) return Task.CompletedTask;
        if (draft.Shared) return CancelRangeAsync(target);
        _rangeDraft = null;
        _finishAfterRangeSave = false;
        FocusAfterRender(FocusTarget.RangePicker);
        return Task.CompletedTask;
    }

    private Task PrepareTextRangeAsync(DisplayTarget target) => RunMutationAsync(target, async () =>
    {
        if (!TextRangeValid || _first is not { } first || _last is not { } last) return;
        var selection = await UseAsync(target, gameId => Operations.SelectRangeAsync(gameId, target.Recording, first, last));
        if (_disposed) return;
        _rangeDraft = new(selection, shared: false, open: true, first, last);
        ClearRangePick();
        await LoadRangesAsync();
    }, "区間指定失敗");

    private Task SaveRangeAsync(DisplayTarget target, RangeDraft draft) => RunMutationAsync(target, async () =>
    {
        if (!ReferenceEquals(draft, _rangeDraft) || string.IsNullOrWhiteSpace(draft.Name)) return;
        var finishAfterSave = _finishAfterRangeSave;
        var selection = draft.Selection;
        // A new Save can revalidate the original displayed endpoints; an old command is still rejected above.
        if (!draft.Shared && selection.Target != target.Recording && draft.First is { } first && draft.Last is { } last)
            selection = await UseAsync(target, gameId => Operations.SelectRangeAsync(gameId, target.Recording, first, last));
        var currentTarget = ForDisplay(_state!);
        await UseAsync(currentTarget, gameId => Operations.SaveRangeAsync(gameId, currentTarget.Recording, selection, draft.Name.Trim(), draft.Tags));
        if (IsWorkspaceCurrent(currentTarget)) _pathsNeedReload = _graph is not null;

        _rangeDraft = null;
        _finishAfterRangeSave = false;
        _actionSuccess = "区間を保存しました";
        // Saving changes the command version. Finish only the same session and only if no other draft appeared.
        if (finishAfterSave && _state is { CanFinish: true, RangeStart: null, PendingRange: null } finishedRange && IsWorkspaceCurrent(target))
        {
            var finishTarget = ForDisplay(finishedRange);
            try { await UseActionAsync(finishTarget, gameId => Operations.FinishAsync(gameId, finishTarget.Recording)); }
            catch (InvalidOperationException)
            {
                // The range was already saved; do not turn a failed finish into a failed save.
                _actionError = new("記録終了失敗", "区間は保存しました。現在の記録を確認して、もう一度終了してください。");
            }
        }
        await RefreshStatusAsync(loadPane: false, refreshLatestText: false);
        if (IsWorkspaceCurrent(target))
            FocusAfterRender(FocusTarget.Ranges);
    }, "区間保存失敗");

    private Task StartRecordingAsync(DisplayTarget target) =>
        ChangeRecordingAsync(target, gameId => Operations.StartAsync(gameId, target.Recording),
            "記録開始失敗", "記録を開始できませんでした。PCで対象ゲームと取得設定を確認してください。");

    private Task PauseRecordingAsync(DisplayTarget target) =>
        ChangeRecordingAsync(target, gameId => Operations.PauseAsync(gameId, target.Recording), "一時停止失敗", focus: FocusTarget.Resume);

    private Task ResumeRecordingAsync(DisplayTarget target) =>
        ChangeRecordingAsync(target, gameId => Operations.ResumeAsync(gameId, target.Recording), "記録再開失敗", focus: FocusTarget.Pause);

    private Task FinishRecordingAsync(DisplayTarget target, FinishConfirmation confirmation)
    {
        if (!ReferenceEquals(_finishConfirmation, confirmation)) return Task.CompletedTask;
        return RunMutationAsync(target, async () =>
        {
            if (_state is not { } state || !confirmation.Matches(state, _rangeDraft))
            {
                CloseFinishConfirmation();
                return;
            }
            // The backend checks the rendered command version under the same gate as range changes.
            // Never substitute a newer version for this click.
            await UseActionAsync(target, gameId => Operations.FinishAsync(gameId, target.Recording));
            _finishConfirmation = null;
            await RefreshStatusAsync(loadPane: true);
        }, "記録終了失敗", isStillRelevant: () => ReferenceEquals(_finishConfirmation, confirmation));
    }

    /// <summary>Routes save-before-finish through the existing draft, or freezes a live range before naming it.</summary>
    private Task OpenFinishSaveAsync(DisplayTarget target, FinishConfirmation confirmation) => RunMutationAsync(target, async () =>
    {
        if (!ReferenceEquals(_finishConfirmation, confirmation) || _state is not { } state || !confirmation.Matches(state, _rangeDraft))
            return;
        if (_rangeDraft is null)
        {
            if (state.PendingRange is null && !state.CanEndRange) return;
            _focusNextSharedRange = true;
            try
            {
                if (state.PendingRange is null)
                    await UseAsync(target, gameId => Operations.EndRangeAsync(gameId, target.Recording));
                await RefreshStatusAsync(loadPane: false, refreshLatestText: false);
            }
            finally { _focusNextSharedRange = false; }
        }
        if (!IsWorkspaceCurrent(target) || _rangeDraft is not { } draft || _state is not { } current) return;
        _finishConfirmation = null;
        _nextFocus = null;
        _finishAfterRangeSave = true;
        OpenRangeEditor(ForDisplay(current), draft);
    }, "区間固定失敗");

    private Task ChangeRecordingAsync(DisplayTarget target, Func<string, Task> operation, string failureLabel, string? rejection = null, FocusTarget? focus = null) => RunMutationAsync(target, async () =>
    {
        await UseActionAsync(target, operation);
        await RefreshStatusAsync(loadPane: true);
        if (focus is { } next && IsWorkspaceCurrent(target)) FocusAfterRender(next);
    }, failureLabel, rejection);

    private Task BreakLivePathAsync(DisplayTarget target) => RunMutationAsync(target, async () =>
    {
        await UseActionAsync(target, gameId => Operations.BreakPathAsync(gameId, target.Recording));
        _actionSuccess = "次の本文から別経路";
        await RefreshStatusAsync(loadPane: _pane == Pane.Paths, refreshLatestText: false);
    }, "経路変更失敗");

    private async Task TakeScreenshotAsync(DisplayTarget target)
    {
        bool StillShowingRecording() => !_statusError && IsWorkspaceCurrent(target);

        await RunMutationAsync(target, async () =>
        {
            var shot = await UseAsync(target, gameId => Operations.TakeScreenshotAsync(gameId, target.Recording));
            await RefreshStatusAsync(loadPane: false, refreshLatestText: false);
            if (StillShowingRecording() && _state?.Target.SessionId == shot.Event.SessionId)
            {
                _screenshotResult = shot;
                await LoadImageCountsAsync();
            }
        }, "撮影失敗", "ゲーム画像を保存できませんでした。PCのゲーム画面を最前面にして、もう一度撮影してください。");

        if (StillShowingRecording()) FocusAfterRender(FocusTarget.Screenshot);
    }
}
