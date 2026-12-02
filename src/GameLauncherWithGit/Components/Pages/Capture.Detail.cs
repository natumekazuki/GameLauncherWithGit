using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Application.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Microsoft.Maui.ApplicationModel.DataTransfer;

namespace GameLauncherWithGit.Components.Pages;

public partial class Capture
{
    [Inject] private IClipboard ScenarioClipboard { get; set; } = default!;

    private CaptureTextItem? _detailItem;
    private CaptureOccurrenceKey? _detailKey;
    private IReadOnlyList<ScenarioScreenshotReference>? _detailImages;
    private ScenarioScreenshotReference? DetailImage =>
        _detailImages is { } images && _detailImageIndex >= 0 && _detailImageIndex < images.Count ? images[_detailImageIndex] : null;
    private DetailImageDeletion? _detailImageDeletion;
    private int _detailImageIndex;
    private string? _detailImageSource, _detailImageError, _detailOpener;
    private bool _detailImagesLoading, _focusDetail, _restoreDetailFocus;
    private bool _detailCopySucceeded;
    private bool _correctionOpen;
    private bool? _focusCorrectionSpeaker;
    private ElementReference _detailHost, _correctionClassification;
    private CaptureSpeakerField? _correctionSpeaker;
    private DetailRangeEdit? _detailRangeEdit;
    private long? _restoreDetailRangeFocus;
    private bool _focusDetailRange;
    private ElementReference _detailRangeForm;
    private const string DetailRangeFailureLabel = "区間の名前・タグを保存できませんでした";
    private const string DetailLiveRangeFailureLabel = "本文からの区間開始失敗";

    /// <summary>確認操作のため、表示中だった添付・元の本文出現・作業対象を固定する。</summary>
    private sealed record DetailImageDeletion(DisplayedScope Scope, CaptureOccurrenceKey Occurrence,
        ScenarioScreenshotReference Attachment, string Preview);

    /// <summary>Holds name and tags for one saved range without changing the selected occurrence.</summary>
    private sealed class DetailRangeEdit(CaptureOccurrenceKey occurrence, CaptureRange range)
    {
        public CaptureOccurrenceKey Occurrence { get; } = occurrence;
        public long RangeId { get; } = range.Id;
        public string Name { get; set; } = range.Name;
        public string[] Tags { get; set; } = range.Tags.ToArray();
    }

    private ScreenshotSuccess? VisibleShot(ScreenshotStatus status) =>
        ViewingLiveRecord && status.LastSuccess is { } shot && shot.Target.CaptureGameId == _recordId &&
        shot.Target.Event.SessionId == _snapshot.SessionId ? shot : null;

    /// <summary>Opens the recorded event and exact saved image of a confirmed screenshot.</summary>
    private Task OpenScreenshotResultAsync(ScreenshotSuccess shot) => RunAsync(async () =>
    {
        if (VisibleShot(Screenshots.Snapshot) != shot) throw ScopeChanged();
        var source = shot.Target.Event;
        var rows = await Store.GetGameCaptureItemsAsync(_recordId, limit: 1, latest: true,
            before: new(source.SessionId, checked(source.Sequence + 1), 0));
        if (rows.SingleOrDefault() is not { } item || new CaptureEventKey(item.SessionId, item.Sequence) != source)
            throw new InvalidOperationException("撮影に対応する本文は見つかりません。");
        _flowOpen = false;
        await ShowDetailAsync(item, opener: "capture-last-shot", preferredImageId: shot.ImageId);
    }, failureLabel: "撮影結果の取得失敗");

    /// <summary>Uses the row position to resolve the full source item even when a range clips the row.</summary>
    private Task OpenRowDetailAsync(CaptureTextItem row) => RunAsync(async () =>
    {
        var item = await FindOccurrenceItemAsync(_recordId, row.StartPosition);
        await ShowDetailAsync(item, RowDetailId(row));
    }, failureLabel: "本文の取得失敗");

    private static string RowDetailId(CaptureTextItem row) => $"capture-item-{row.Id}";

    /// <summary>Replaces only the detail selection; the text query and position stay in the mounted feed.</summary>
    private async Task ShowDetailAsync(CaptureTextItem item, string? opener = null, string? preferredImageId = null)
    {
        var expected = _displayedScope;
        await RequireCurrentScopeAsync(expected);
        var key = new CaptureOccurrenceKey(expected!.RecordId, item.StartPosition);
        _detailItem = item;
        _detailKey = key;
        _detailOpener = opener;
        _detailCopySucceeded = false;
        _detailRangeEdit = null;
        _restoreDetailRangeFocus = null;
        _focusDetailRange = false;
        _detailImageIndex = 0;
        _correctionOpen = _edit?.StartPosition == item.StartPosition;
        _focusDetail = true;
        await LoadDetailImagesAsync(key, preferredImageId);
    }

    /// <summary>Validates the record and position for every action emitted by the shared detail.</summary>
    private bool IsDetailCurrent(CaptureOccurrenceKey key) => key == _detailKey && key.RecordId == _recordId &&
        _detailItem is { } item && item.StartPosition == key.Position &&
        new CaptureEventKey(item.SessionId, item.Sequence) == key.EventKey;

    /// <summary>Fetches metadata only for this event, then reads at most its selected image.</summary>
    private async Task LoadDetailImagesAsync(CaptureOccurrenceKey key, string? preferredImageId = null)
    {
        if (!IsDetailCurrent(key)) return;
        _detailImagesLoading = true;
        _detailImages = null;
        _detailImageSource = _detailImageError = null;
        var expected = _displayedScope;
        try
        {
            var images = await ReadOccurrenceImagesAsync(expected, key, () => IsDetailCurrent(key), _stop.Token);
            _detailImages = images;
            if (preferredImageId is not null)
            {
                // A missing saved image must not be replaced by another attachment.
                var index = Array.FindIndex(images.ToArray(), image => image.ImageId == preferredImageId);
                if (index < 0) throw new InvalidOperationException("保存した画像は見つかりません。");
                _detailImageIndex = index;
            }
            else _detailImageIndex = Math.Clamp(_detailImageIndex, 0, Math.Max(0, images.Count - 1));
            await ReadDetailImageAsync(key);
        }
        catch (Exception ex)
        {
            if (IsDisplayed(expected) && IsDetailCurrent(key)) _detailImageError = $"画像を読み込めませんでした：{ex.Message}";
        }
        finally
        {
            if (IsDetailCurrent(key)) _detailImagesLoading = false;
        }
    }

    /// <summary>Reads one image through the scoped store, with a second check before publishing the bytes.</summary>
    private async Task ReadDetailImageAsync(CaptureOccurrenceKey key)
    {
        _detailImageSource = _detailImageError = null;
        if (!IsDetailCurrent(key) || _detailImages is not { Count: > 0 } images) return;
        var expected = _displayedScope;
        _detailImagesLoading = true;
        try
        {
            var imageId = images[_detailImageIndex].ImageId;
            var bytes = await ReadOccurrenceImageBytesAsync(expected, key, imageId, () => IsDetailCurrent(key), _stop.Token);
            _detailImageSource = "data:image/png;base64," + Convert.ToBase64String(bytes);
        }
        catch (Exception ex)
        {
            if (IsDisplayed(expected) && IsDetailCurrent(key)) _detailImageError = $"画像を読み込めませんでした：{ex.Message}";
        }
        finally
        {
            if (IsDetailCurrent(key)) _detailImagesLoading = false;
        }
    }

    /// <summary>Reads metadata only for the selected text detail's event.</summary>
    private Task<IReadOnlyList<ScenarioScreenshotReference>> ReadOccurrenceImagesAsync(DisplayedScope? expected, CaptureOccurrenceKey key,
        Func<bool> isSelected, CancellationToken token) => ReadSelectedImageDataAsync<IReadOnlyList<ScenarioScreenshotReference>>(expected, key, isSelected, async () =>
    {
        var metadata = await ScreenshotStore.GetEventScreenshotMetadataAsync(key.RecordId, [key.EventKey], token);
        return metadata.Single().Images;
    }, token);

    /// <summary>Reads one PNG; the store verifies that the image belongs to the selected record and event.</summary>
    private Task<byte[]> ReadOccurrenceImageBytesAsync(DisplayedScope? expected, CaptureOccurrenceKey key, string imageId,
        Func<bool> isSelected, CancellationToken token) => ReadSelectedImageDataAsync(expected, key, isSelected,
        () => ScreenshotStore.ReadEventScreenshotPngAsync(key.RecordId, key.EventKey, imageId), token);

    /// <summary>Rejects stale selection and record authority on both sides of an image-store await.</summary>
    private async Task<T> ReadSelectedImageDataAsync<T>(DisplayedScope? expected, CaptureOccurrenceKey key,
        Func<bool> isSelected, Func<Task<T>> read, CancellationToken token)
    {
        await RequireImageSelectionAsync(expected, key, isSelected, token);
        try { return await read(); }
        finally
        {
            // Retired selections must not publish either a late image or a late read error.
            await RequireImageSelectionAsync(expected, key, isSelected, token);
        }
    }

    /// <summary>Uses the existing display boundary rather than trusting a record ID from a child.</summary>
    private async Task RequireImageSelectionAsync(DisplayedScope? expected, CaptureOccurrenceKey key,
        Func<bool> isSelected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (expected?.RecordId != key.RecordId || !isSelected()) throw ScopeChanged();
        await RequireCurrentScopeAsync(expected);
        token.ThrowIfCancellationRequested();
        if (!isSelected()) throw ScopeChanged();
    }

    private Task RetryDetailImagesAsync(CaptureOccurrenceKey key) => RunAsync(() => LoadDetailImagesAsync(key));

    /// <summary>Moves one slot within the current event, rejecting callbacks from a previous detail.</summary>
    private Task MoveDetailImageAsync((CaptureOccurrenceKey Occurrence, int Direction) request) => RunAsync(async () =>
    {
        if (!IsDetailCurrent(request.Occurrence) || request.Direction is not (-1 or 1) || _detailImages is not { } images) return;
        var index = _detailImageIndex + request.Direction;
        if (index < 0 || index >= images.Count) return;
        _detailImageIndex = index;
        await ReadDetailImageAsync(request.Occurrence);
    });

    /// <summary>Reports a decode error only if both the occurrence and rendered source still match.</summary>
    private void DetailDecodeFailed((CaptureOccurrenceKey Occurrence, string Source) request)
    {
        if (!IsDetailCurrent(request.Occurrence) || _detailImageSource != request.Source) return;
        _detailImageSource = null;
        _detailImageError = "画像を表示できませんでした。";
    }

    /// <summary>描画された操作に対応する添付だけを削除候補にする。</summary>
    private void OpenDetailImageDeletion(CaptureOccurrenceKey key, ScenarioScreenshotReference attachment)
    {
        if (_busy || EditorOpen || !IsDetailCurrent(key) || DetailImage != attachment ||
            _detailImageSource is not { } source || _displayedScope is not { } scope) return;

        _detailImageDeletion = new(scope, key, attachment, source);
        _error = _errorLabel = null;
        _historyDialog = HistoryDialog.DeleteImage;
        _focusEditor = true;
    }

    /// <summary>固定した確認対象を再照合してから、受信イベントと画像の関連付けを1件だけ外す。</summary>
    private Task ConfirmDetailImageDeletionAsync(DetailImageDeletion deletion, PlayRecordingTarget target) => RunAsync(async () =>
    {
        bool IsCurrent() => ReferenceEquals(deletion, _detailImageDeletion) &&
            _historyDialog == HistoryDialog.DeleteImage && IsDisplayed(deletion.Scope) &&
            IsDetailCurrent(deletion.Occurrence) && DetailImage == deletion.Attachment;
        if (!IsCurrent()) throw ScopeChanged();

        // 履歴操作のゲートで作業対象を守り、ストアでは添付の関連付けと元の時刻が一致するか照合する。
        await WithHistoryWriteAsync(deletion.Scope, target, async recordId =>
        {
            if (!IsCurrent()) throw ScopeChanged();
            var cleanup = await ScreenshotStore.DeleteEventScreenshotAsync(
                recordId, deletion.Occurrence.EventKey, deletion.Attachment);
            if (cleanup.RemainingImageCount > 0 || _screenshotCleanup is not { RemainingImageCount: > 0 })
                _screenshotCleanup = cleanup;
        });
        Screenshots.NotifyAttachmentDeleted(deletion.Occurrence.RecordId, deletion.Occurrence.EventKey, deletion.Attachment);
        if (!IsCurrent()) return;

        // 画像一覧と件数だけを再取得する。以前の表示位置に次の画像がなければ、残る最後の画像を表示する。
        CloseEditors();
        await LoadDetailImagesAsync(deletion.Occurrence);
        await LoadScreenshotCountsAsync();
        if (IsDetailCurrent(deletion.Occurrence) && _detailImages is { Count: 0 }) _focusDetail = true;
    }, failureLabel: "画像を削除できませんでした");

    /// <summary>履歴ダイアログが描画した確認対象を処理し、後から開いた別の確認にはすり替えない。</summary>
    private Task ConfirmDisplayedHistoryDeletionAsync(RowDeletion? row, DetailImageDeletion? image, PlayRecordingTarget target) =>
        image is not null ? ConfirmDetailImageDeletionAsync(image, target) :
        row is not null ? ConfirmRowDeletionAsync(row, target) : ConfirmHistoryDeletionAsync(target);

    /// <summary>Copies the selected source item, not a different item now at the same list index.</summary>
    private Task CopyDetailAsync(CaptureOccurrenceKey key) => RunAsync(async () =>
    {
        if (!IsDetailCurrent(key) || _detailItem is not { } item) return;
        _detailCopySucceeded = false;
        await ScenarioClipboard.SetTextAsync(item.Text);
        _detailCopySucceeded = IsDetailCurrent(key);
    }, failureLabel: "本文のコピー失敗");

    /// <summary>Closes presentation without discarding an unfinished correction or range draft.</summary>
    private void CloseDetail(CaptureOccurrenceKey key)
    {
        if (!IsDetailCurrent(key) || _busy) return;
        ClearDetail();
        _restoreDetailFocus = true;
    }

    /// <summary>Clears the detail pane when closed or retargeted, while leaving the feed mounted.</summary>
    private void ClearDetail()
    {
        if (_errorLabel == DetailLiveRangeFailureLabel) _error = _errorLabel = null;
        _detailItem = null;
        _detailKey = null;
        _detailImages = null;
        _detailRangeEdit = null;
        _restoreDetailRangeFocus = null;
        _focusDetailRange = false;
        _detailImageSource = _detailImageError = null;
        _detailImagesLoading = _focusDetail = _correctionOpen = false;
        _focusCorrectionSpeaker = null;
    }

    private void HandleDetailKey(KeyboardEventArgs args)
    {
        if (args.Key != "Escape" || args.IsComposing || _busy) return;
        // Close the innermost editor before dismissing the selected occurrence.
        if (_detailRangeEdit is { } editor) CloseDetailRangeEdit(editor);
        else if (_correctionOpen) DiscardCorrection();
        else if (_detailKey is { } key) CloseDetail(key);
    }

    /// <summary>Matches the displayed occurrence span against saved ranges, including clipped text.</summary>
    private IEnumerable<CaptureRange> DetailRanges(CaptureOccurrenceKey key, CaptureTextItem item) => _ranges.Where(range =>
        range.CaptureGameId == key.RecordId && range.Start.CompareTo(item.EndPosition) < 0 &&
        range.End.CompareTo(key.Position) > 0);

    private static string DetailRangeButtonId(long rangeId) => $"capture-detail-range-{rangeId}";

    /// <summary>Opens only the clicked range and keeps the preview and feed in place.</summary>
    private void EditDetailRange(CaptureOccurrenceKey key, long rangeId)
    {
        if (_busy || !IsDetailCurrent(key) || _detailItem is not { } item) return;
        if (_detailRangeEdit is { } open)
        {
            // Keep the expanded button as the toggle for that exact editor.
            if (open.RangeId == rangeId) CloseDetailRangeEdit(open);
            return;
        }
        if (DetailRanges(key, item).FirstOrDefault(range => range.Id == rangeId) is not { } range) return;
        _error = _errorLabel = null;
        _detailRangeEdit = new(key, range);
        _focusDetailRange = true;
    }

    /// <summary>Discards the local edit and restores its opener, leaving the preview mounted.</summary>
    private void CloseDetailRangeEdit(DetailRangeEdit edit)
    {
        if (!ReferenceEquals(edit, _detailRangeEdit)) return;
        _detailRangeEdit = null;
        _focusDetailRange = false;
        _error = _errorLabel = null;
        _restoreDetailRangeFocus = edit.RangeId;
    }

    /// <summary>Changes only the selected range's metadata through the existing record-scoped write.</summary>
    private Task SaveDetailRangeAsync(DetailRangeEdit edit, PlayRecordingTarget target) => RunAsync(async () =>
    {
        if (!ReferenceEquals(edit, _detailRangeEdit) || !IsDetailCurrent(edit.Occurrence) || _detailItem is not { } item ||
            !DetailRanges(edit.Occurrence, item).Any(range => range.Id == edit.RangeId))
            throw ScopeChanged();

        var expected = _displayedScope;
        await WriteHistoryAsync(target, recordId => Store.UpdateCaptureRangeAsync(recordId, edit.RangeId, edit.Name, edit.Tags),
            updatesRanges: true);
        // Refresh only range metadata so the filtered page and selected image do not move.
        var ranges = await Store.GetCaptureRangesAsync(edit.Occurrence.RecordId);
        if (!await CanPublishAsync(expected) || !ReferenceEquals(edit, _detailRangeEdit) || !IsDetailCurrent(edit.Occurrence)) return;
        _ranges = ranges;
        CloseDetailRangeEdit(edit);
    }, failureLabel: DetailRangeFailureLabel);

    /// <summary>Resumes the current item’s correction draft without replacing an unsaved draft for another line.</summary>
    private async Task EditDetail((CaptureOccurrenceKey Occurrence, bool Speaker) request)
    {
        var (key, speaker) = request;
        if (!IsDetailCurrent(key) || _detailItem is not { } item || _edit is { } edit && edit.StartPosition != key.Position) return;
        var scope = _displayedScope;
        if (_edit is null)
        {
            _edit = item;
            _editLabel = item.LabelId ?? 0;
            _editSpeaker = item.Speaker ?? "";
        }
        var editingItem = _edit;
        var alreadyOpen = _correctionOpen;
        _correctionOpen = true;
        _focusCorrectionSpeaker = speaker && !IsNarration(_editLabel);
        if (alreadyOpen || scope is null) return;
        var speakers = await ReadGameSpeakersAsync(scope.RecordId);
        bool IsCurrentEdit() => _correctionOpen && ReferenceEquals(editingItem, _edit) && IsDetailCurrent(key);
        if (IsCurrentEdit() && await CanPublishAsync(scope) && IsCurrentEdit())
            _gameSpeakers = speakers;
    }

    private void EditDetailSpeaker(CaptureOccurrenceKey key, CaptureTextItem item, string value)
    {
        if (!_busy && _correctionOpen && ReferenceEquals(item, _edit) && IsDetailCurrent(key) && !IsNarration(_editLabel))
            _editSpeaker = value;
    }

    private void DiscardCorrection()
    {
        _correctionOpen = false;
        _focusCorrectionSpeaker = null;
        _edit = null;
    }

    /// <summary>Returns focus to the selected detail or its originating row without scrolling it.</summary>
    private async Task UpdateDetailFocusAsync()
    {
        if (_module is null || _busy) return;
        if (_focusDetail && _detailKey is not null)
        {
            _focusDetail = false;
            await _module.InvokeVoidAsync("focusTextDetail", _detailHost);
        }
        if (_restoreDetailFocus)
        {
            _restoreDetailFocus = false;
            await _module.InvokeVoidAsync("focusTextDetailOpener", _detailOpener);
            _detailOpener = null;
        }
        if (_focusCorrectionSpeaker is { } speaker && _correctionOpen)
        {
            _focusCorrectionSpeaker = null;
            if (speaker && _correctionSpeaker is not null) await _correctionSpeaker.FocusInputAsync();
            else await _correctionClassification.FocusAsync();
        }
        if (_restoreDetailRangeFocus is { } rangeId && _detailKey is not null)
        {
            _restoreDetailRangeFocus = null;
            await _module.InvokeVoidAsync("focusTextDetailOpener", DetailRangeButtonId(rangeId));
        }
        if (_focusDetailRange && _detailRangeEdit is not null)
        {
            // Reveal the newly opened inputs inside the scrolling detail, not by moving the feed.
            _focusDetailRange = false;
            await _detailRangeForm.FocusAsync();
        }
    }
}
