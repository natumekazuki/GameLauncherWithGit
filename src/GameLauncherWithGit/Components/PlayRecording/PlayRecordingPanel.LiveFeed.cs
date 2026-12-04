using GameLauncherWithGit.Application.Services;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace GameLauncherWithGit.Components.PlayRecording;

public partial class PlayRecordingPanel
{
    private IJSObjectReference? _liveFeed;
    private long _livePageRevision, _appliedFeedRevision, _appliedSpeakerRevision, _appliedScreenshotCount;
    private long? _pendingTail;
    private bool _readingLiveText;
    private int _wakeQueued;

    private bool CanReadLiveText => !_disposed && !_statusError;
    private bool UnfilteredText => !_unregisteredOnly && _textSearch is null && _speakerSearch is null;

    [JSInvokable]
    public async Task ReadOlderTextAsync()
    {
        if (_pane != Pane.Text || _busy || _textError || _nextBefore is not { } before || _textItems is not { } current
            || _state is not { } state || _liveFeed is not { } module) return;
        var target = ForDisplay(state);
        PlayRecordingPage? older = null;
        await ReadAsync(target, "older text", gameId => Operations.GetItemsAsync(gameId, target.Recording, TextBatchSize,
            before: before, textSearch: _textSearch, speakerSearch: _speakerSearch, unregisteredOnly: _unregisteredOnly),
            value => older = value, () => { if (ReferenceEquals(current, _textItems)) _textError = true; });
        if (older is null || !IsWorkspaceCurrent(target) || !ReferenceEquals(current, _textItems) || _pane != Pane.Text) return;
        var anchor = await module.InvokeAsync<CaptureReadingAnchor?>("rangeReadingAnchor", _textScroller);
        if (!IsWorkspaceCurrent(target) || !ReferenceEquals(current, _textItems) || _pane != Pane.Text) return;
        _restoreRangeReadingAnchor = anchor;
        ApplyTextPage(new([.. older.Items, .. current], older.HasMore));
        StateHasChanged();
        await LoadImageCountsAsync();
    }

    /// <summary>Coalesces wakeups without doing browser or history I/O on the capture writer.</summary>
    private void OnLiveFeedCommitted(ScenarioLiveFeedVersion _) => QueueFeedWake();

    private void QueueFeedWake()
    {
        if (_disposed || Interlocked.Exchange(ref _wakeQueued, 1) != 0) return;
        _ = WakeFeedAsync();
    }

    private async Task WakeFeedAsync()
    {
        try
        {
            await InvokeAsync(async () =>
            {
                // 直前の読込が描画コンテキストにこの処理を予約した場合でも、いったん実行を譲る。
                await Task.Yield();
                if (_pollRead is { } read) await read;
                Interlocked.Exchange(ref _wakeQueued, 0);
                await RefreshInBackgroundAsync(checkStatus: false);
            });
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _wakeQueued, 0);
            if (!_disposed) Logger.LogWarning("Play recording feed wakeup failed ({ExceptionType}).", ex.GetType().Name);
        }
    }

    /// <summary>新しく描画された更新の位置へスクロールするか、明示操作で指定された位置を復元する。</summary>
    private async Task RenderFeedAsync(long? publication)
    {
        if (_liveFeed is not { } module || _textScroller.Id is null || !CanReadLiveText || _pane != Pane.Text) return;
        var element = _textScroller;
        if (publication is { } revision && _pendingTail == revision)
        {
            if (await module.InvokeAsync<bool>("scrollLatest", element, revision) && _pendingTail == revision)
                _pendingTail = null;
        }
        else if (_restoreReadingPosition is { } top)
        {
            _restoreReadingPosition = null;
            await module.InvokeVoidAsync("restore", element, top);
        }
        else if (_restoreRangeReadingAnchor is { } anchor)
        {
            _restoreRangeReadingAnchor = null;
            await module.InvokeVoidAsync("restoreRangeReadingAnchor", element, anchor);
        }
        else if (_scrollToLatest)
        {
            _scrollToLatest = false;
            await module.InvokeVoidAsync("scroll", element, true);
        }
    }

    /// <summary>前面の操作状況によらず、対象が一致する保存通知から未絞り込みの最新ページを読む。</summary>
    private async Task RefreshLatestTextAsync()
    {
        if (_readingLiveText || !CanReadLiveText || _state is not { } state) return;
        var body = PendingFeed(Operations.LiveFeedVersion, _appliedFeedRevision, state.Target);
        var speakers = PendingFeed(Operations.LiveFeedSpeakerVersion, _appliedSpeakerRevision, state.Target);
        if ((body ?? speakers) is not { } version) return;

        var target = ForDisplay(state);
        bool CanPublish() => CanReadLiveText && IsDisplayedTargetCurrent(target);
        _readingLiveText = true;
        try
        {
            PlayRecordingPage? page = null;
            var previous = _textItems ?? [];
            var from = body is not null && UnfilteredText ? previous.TakeLast(TextBatchSize).FirstOrDefault()?.StartPosition : null;
            await ReadAsync(target, "live text", gameId => Operations.GetLiveItemsAsync(gameId, target.Recording, version, TextBatchSize, from),
                value => page = value, () => { if (CanPublish()) _textError = true; });
            if (page is null || !CanPublish()) return;
            if (body is null)
            {
                // 話者だけの変更では、選んだページ・絞り込み・閲覧位置を維持する。
                var resolved = page.Items.ToDictionary(row => row.Id, row => row.Speaker);
                if (_textItems is { } current)
                    _textItems = current.Select(row => resolved.TryGetValue(row.Id, out var speaker) && row.Speaker != speaker
                        ? row with { Speaker = speaker } : row).ToArray();
            }
            else
            {
                // 変えるのは一覧の条件だけ。詳細・画像・訂正・確認はそれぞれの対象に結び付いたままにする。
                if (from is not null)
                    page = new([.. (UnfilteredText ? _textItems ?? [] : previous).TakeWhile(row => row.StartPosition.CompareTo(from) < 0), .. page.Items],
                        _nextBefore is not null);
                ResetLiveTextQuery();
                ApplyTextPage(page);
                _appliedFeedRevision = body.Revision;
                _pendingTail = ++_livePageRevision;
            }
            if (speakers is not null) _appliedSpeakerRevision = speakers.Revision;
            StateHasChanged();
            if (body is not null) await LoadImageCountsAsync();
        }
        finally
        {
            _readingLiveText = false;
            // 入出力中の保存通知は、処理中として見送られた読込をすでに予約していることがある。
            if (body is not null && _appliedFeedRevision == body.Revision &&
                Operations.LiveFeedVersion?.Revision > body.Revision) QueueFeedWake();
        }
    }

    private static ScenarioLiveFeedVersion? PendingFeed(ScenarioLiveFeedVersion? version, long applied, PlayRecordingTarget target) =>
        version is not null && version.Revision > applied && version.Matches(target.HistoryRoot, target.SessionId, target.ScopeVersion)
            ? version : null;
}
