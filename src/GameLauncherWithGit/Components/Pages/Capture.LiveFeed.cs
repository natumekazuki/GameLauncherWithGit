using GameLauncherWithGit.Application.Services;
using Microsoft.JSInterop;

namespace GameLauncherWithGit.Components.Pages;

public partial class Capture
{
    private const int TextBatchSize = 200;
    private IJSObjectReference? _liveFeedModule;
    private CaptureReadingAnchor? _restoreReadingAnchor;
    private bool _readingLiveFeed;
    private long _renderedBodyRevision, _renderedSpeakerRevision, _livePageRevision;
    private PendingLiveRender? _liveFeedRender;

    /// <summary>本文更新とその対象を、対応する DOM が描画されるまで識別する。</summary>
    private sealed record PendingLiveRender(DisplayedScope Scope, ScenarioLiveFeedVersion Version, long PageRevision);

    private bool CanReadLiveFeed => !_loading && !_stop.IsCancellationRequested && RequestedGameId == _loadedGameId;
    private bool UnfilteredText => !HasHistorySearch && _filter == "all" && _rangeId == 0 && !_unregisteredOnly;

    [JSInvokable]
    public async Task ReadOlderTextAsync()
    {
        if (!_hasMore || _itemsError is not null || _flowOpen || _busy || _displayedScope is not { } scope
            || _items.FirstOrDefault() is not { } first || _liveFeedModule is not { } module) return;
        var current = _items;
        try
        {
            var older = await QueryItemsAsync(TextBatchSize + 1, before: first.StartPosition);
            if (!await CanPublishAsync(scope) || !ReferenceEquals(current, _items) || _flowOpen) return;
            var anchor = await module.InvokeAsync<CaptureReadingAnchor?>("rangeReadingAnchor", _feed);
            if (!IsDisplayed(scope) || !ReferenceEquals(current, _items) || _flowOpen) return;
            _hasMore = older.Count > TextBatchSize;
            _restoreReadingAnchor = anchor;
            _items = [.. older.TakeLast(TextBatchSize), .. current];
            StateHasChanged();
            await LoadScreenshotCountsAsync();
        }
        catch (Exception ex) when (!_stop.IsCancellationRequested)
        {
            if (IsDisplayed(scope) && ReferenceEquals(current, _items)) _itemsError = ex.Message;
        }
        finally { if (IsDisplayed(scope) && !_stop.IsCancellationRequested) StateHasChanged(); }
    }

    /// <summary>Schedules a reader turn without waiting for the UI on the capture writer thread.</summary>
    private void OnLiveFeedCommitted(ScenarioLiveFeedVersion version) => _ = DispatchLiveFeedReadAsync();

    private async Task DispatchLiveFeedReadAsync()
    {
        if (_stop.IsCancellationRequested) return;
        try { await InvokeAsync(TryReadLiveFeedAsync); }
        catch (ObjectDisposedException) { /* A queued event can outlive the component. */ }
        catch (InvalidOperationException) when (_stop.IsCancellationRequested) { }
    }

    /// <summary>すでに切り替わった表示・記録・枝・取得回への遅れた更新を破棄する。</summary>
    private bool CurrentLiveVersion(DisplayedScope scope, ScenarioLiveFeedVersion version)
    {
        var current = CaptureService.Snapshot;
        return IsDisplayed(scope) && version.RecordId == scope.RecordId &&
            scope.Boundary.Play is { } play && version.Matches(scope.RecordId, play.SessionId, play.Version) &&
            version.Matches(current.RecordId, current.SessionId, current.PlayScopeVersion);
    }

    /// <summary>現在の対象に合う本文の保存を未絞り込みの最新ページとして表示し、操作対象は変えない。</summary>
    private async Task TryReadLiveFeedAsync()
    {
        if (_readingLiveFeed || !CanReadLiveFeed || _displayedScope is not { } scope) return;
        var body = CaptureService.LiveFeedVersion;
        var speakers = CaptureService.LiveFeedSpeakerVersion;
        if (body is not null && (body.Revision <= _renderedBodyRevision || !CurrentLiveVersion(scope, body))) body = null;
        if (speakers is not null && (speakers.Revision <= _renderedSpeakerRevision || !CurrentLiveVersion(scope, speakers))) speakers = null;
        if ((body ?? speakers) is not { } version) return;

        bool CanPublish() => CanReadLiveFeed && CurrentLiveVersion(scope, version);
        _readingLiveFeed = true;
        try
        {
            var previous = _items;
            var from = body is not null && UnfilteredText ? previous.TakeLast(TextBatchSize).FirstOrDefault()?.StartPosition : null;
            var page = await Task.Run(() => Store.GetGameCaptureItemsAsync(scope.RecordId,
                limit: from is null ? TextBatchSize + 1 : 0, latest: true, from: from));
            if (!CanPublish() || (TracksCurrentScope && !await IsCurrentScopeAsync(scope)) || !CanPublish()) return;

            if (body is not null)
            {
                // ページと適用中の絞り込みは一緒に切り替えるが、入力欄・選択・下書きは維持する。
                var visible = from is null ? page.TakeLast(TextBatchSize).ToArray()
                    : [.. (UnfilteredText ? _items : previous).TakeWhile(row => row.StartPosition.CompareTo(from) < 0), .. page];
                var counts = await ReadScreenshotCountsAsync(scope.RecordId, visible);
                if (!CanPublish()) return;
                ResetLiveTextQuery();
                _textTopBeforeFlow = _restoreFlowTextTop = null;
                _scrollToEnd = null;
                _restoreReadingAnchor = null;
                if (from is null) _hasMore = page.Count > TextBatchSize;
                _itemsError = null;
                _items = visible;
                ApplyScreenshotCounts(counts);
                _renderedBodyRevision = body.Revision;
                _liveFeedRender = new(scope, body, ++_livePageRevision);
            }
            else
            {
                // 話者だけの保存では表示中の情報を更新しても、一覧の移動やスクロールは行わない。
                var resolved = page.ToDictionary(item => item.Id, item => item.Speaker);
                _items = _items.Select(item => resolved.TryGetValue(item.Id, out var speaker) && item.Speaker != speaker
                    ? item with { Speaker = speaker } : item).ToArray();
            }
            if (speakers is not null) _renderedSpeakerRevision = speakers.Revision;
            StateHasChanged();
        }
        catch (Exception) when (_stop.IsCancellationRequested) { /* キャンセル後の表示はこのコンポーネントの管理対象外。 */ }
        catch (Exception ex)
        {
            if (CanPublish()) { _itemsError = ex.Message; StateHasChanged(); }
        }
        finally { _readingLiveFeed = false; }

        // 読込中に届いた保存通知は、処理中として見送られた読込をすでに予約していることがある。
        if (body is not null && _renderedBodyRevision == body.Revision &&
            CaptureService.LiveFeedVersion?.Revision > body.Revision)
            _ = DispatchLiveFeedReadAsync();
    }

    /// <summary>対応する描画済みの本文一覧にだけ、保存による表示更新を適用する。</summary>
    private async Task ApplyLiveFeedRenderAsync(PendingLiveRender? render)
    {
        if (render is null || !ReferenceEquals(render, _liveFeedRender) || _liveFeedModule is not { } module) return;
        if (!CurrentLiveVersion(render.Scope, render.Version))
        {
            // 切り替え前の表示から、新しい表示に対してスクロールを要求しない。
            _liveFeedRender = null;
            return;
        }
        if (!_flowOpen && await module.InvokeAsync<bool>("scrollLatest", _feed, $"{render.Scope.ViewKey}:{render.PageRevision}") &&
            ReferenceEquals(render, _liveFeedRender))
            _liveFeedRender = null;
    }
}
