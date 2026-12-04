using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Application.Services;

namespace GameLauncherWithGit.Components.PlayRecording;

public partial class PlayRecordingPanel
{
    private const int TextBatchSize = 24;
    private bool _pickingRange => _first is not null && _rangeDraft is null;
    private bool _unregisteredOnly;
    private bool _textError, _rangesError, _galleryError, _pathsError, _scenesError;
    private bool _textLoading, _galleryLoading, _scenesLoading;
    private int _galleryIndex;
    private IReadOnlyList<PlayRecordingScreenshot>? _galleryImages;
    private CapturePosition? _nextBefore;
    private double? _readingPosition, _restoreReadingPosition;
    private CaptureReadingAnchor? _restoreRangeReadingAnchor;
    private string _textSearchInput = "", _speakerSearchInput = "";
    private string? _textSearch, _speakerSearch;
    private IReadOnlyList<CaptureTextItem>? _textItems;
    private IReadOnlyDictionary<CaptureEventKey, int>? _imageCounts;
    private bool _imageCountsFailed;
    private IReadOnlyList<CaptureRange>? _ranges;
    private IReadOnlyList<CaptureLabel> _labels = [];
    private IReadOnlyList<string> _rangeTags = [], _speakers = [];
    private CaptureTextItem? _editItem, _galleryItem, _first;
    private long _editLabel;
    private string _editSpeaker = "";
    private sealed class GalleryImage(string source) { public string Source { get; } = source; }
    private GalleryImage? _galleryImage;
    private string? _preferredGalleryImageId;
    private bool _detailCopySucceeded;
    private long? _selectedItemId;
    private ScenarioRangeFlowGraph? _graph;
    private Func<ScenarioRangeFlowNode, string[]?>? _readFlowText;
    private bool _matchingComplete;
    private ScenarioSceneFlowSnapshot? _sceneFlow;
    private bool _savedScenesOpen;
    private PlayRecordingScreenshotResult? _screenshotResult;

    private IEnumerable<CaptureLabel> LabelChoices => _labels
        .Where(x => x.Kind is CaptureKind.Dialogue or CaptureKind.Narration || x.Id == _editItem?.LabelId)
        .GroupBy(x => x.Kind).Select(g => g.FirstOrDefault(x => x.Id == _editItem?.LabelId) ?? g.First());
    private bool EditingNarration => _labels.Any(x => x.Id == _editLabel && x.Kind == CaptureKind.Narration);

    private bool ApplyTextPage(PlayRecordingPage page)
    {
        _nextBefore = page.NextBefore;
        var rows = page.Items;
        var changed = _textItems is null || !_textItems.SequenceEqual(rows);
        if (changed)
        {
            _textItems = rows;
            _imageCounts = null;
            _imageCountsFailed = false;
            var ids = rows.Select(row => row.Id).ToHashSet();
            foreach (var id in _rowButtons.Keys.Where(id => !ids.Contains(id)).ToArray()) _rowButtons.Remove(id);
            foreach (var id in ids) _rowButtons.TryAdd(id, new());
        }
        _textError = false;
        return changed;
    }

    private void ResetTextPages()
    {
        _restoreRangeReadingAnchor = null;
        _nextBefore = null;
    }

    /// <summary>選択した本文出現を変えず、明示操作で未絞り込みの最新ページへ移動する。</summary>
    private Task JumpToLatestAsync(DisplayTarget target) => ReadForDisplayedTargetAsync(target, async () =>
    {
        await CloseTextToolsAsync();
        ResetLiveTextQuery();
        _textItems = null;
        await LoadTextAsync();
        if (!IsWorkspaceCurrent(target)) return;
        _scrollToLatest = true;
        FocusAfterRender(FocusTarget.Text);
    });

    /// <summary>適用中の条件だけを変え、入力済みの検索語・選択した出現・編集中の項目は維持する。</summary>
    private void ResetLiveTextQuery()
    {
        _unregisteredOnly = false;
        _textSearch = _speakerSearch = null;
        _readingPosition = _restoreReadingPosition = null;
        _scrollToLatest = false;
        ResetTextPages();
    }

    /// <summary>Applies a new search without replacing the recording target or creating another view.</summary>
    private Task SearchTextsAsync(DisplayTarget target) => ReadForDisplayedTargetAsync(target, async () =>
    {
        await CloseTextToolsAsync();
        _textSearch = Optional(_textSearchInput);
        _speakerSearch = Optional(_speakerSearchInput);
        await OpenTextViewAsync(_unregisteredOnly);
        FocusAfterRender(FocusTarget.Text);
    });

    private Task ToggleUnregisteredAsync(DisplayTarget target) => ReadForDisplayedTargetAsync(target, async () =>
    {
        await CloseTextToolsAsync();
        await OpenTextViewAsync(!_unregisteredOnly);
        FocusAfterRender(FocusTarget.Text);
    });

    private async Task OpenTextViewAsync(bool unregisteredOnly)
    {
        _pendingTail = null;
        _pane = Pane.Text;
        _unregisteredOnly = unregisteredOnly;
        _readingPosition = null;
        _restoreReadingPosition = null;
        _selectedItemId = null;
        ResetTextPages();
        _textItems = null;
        CloseTextEditor();
        CloseGallery();
        ClearRangePick();
        await LoadTextAsync();
        _scrollToLatest = true;
    }

    private void ClearRangePick() => _first = null;

    private void BeginTextEdit(CaptureTextItem item, bool speaker)
    {
        _editItem = item;
        _editLabel = item.LabelId ?? 0;
        _editSpeaker = item.Speaker ?? "";
        FocusAfterRender(speaker ? FocusTarget.Speaker : FocusTarget.Classification, item.Id);
    }

    private void CloseTextEditor()
    {
        _editItem = null;
        _editLabel = 0;
        _editSpeaker = "";
    }

    private void CloseGallery()
    {
        _galleryItem = null;
        _galleryImage = null;
        _preferredGalleryImageId = null;
        _detailCopySucceeded = false;
        _galleryError = false;
        _galleryLoading = false;
        _galleryIndex = 0;
        _galleryImages = null;
    }

    /// <summary>Resolves the underlying item even if a range filter clipped its displayed slice.</summary>
    private Task OpenDetailAsync(DisplayTarget target, CaptureTextItem item) =>
        ReadForDisplayedTargetAsync(target, () => OpenResolvedTextAsync(target, item.StartPosition));

    private Task CloseGalleryAsync(DisplayTarget target)
    {
        if (ControlsDisabled || !IsWorkspaceCurrent(target)) return Task.CompletedTask;
        if (!_compactLayout && _galleryItem is { } item) FocusAfterRender(FocusTarget.GalleryButton, item.Id);
        CloseTextEditor();
        CloseGallery();
        return Task.CompletedTask;
    }

    private Task HandleGalleryKeyAsync(DisplayTarget target, Microsoft.AspNetCore.Components.Web.KeyboardEventArgs args)
    {
        if (args.Key != "Escape" || args.IsComposing) return Task.CompletedTask;
        if (_editItem is not null) HandleEscape(target, args, CloseTextEditor);
        else return CloseGalleryAsync(target);
        return Task.CompletedTask;
    }

    /// <summary>Opens the controlled detail for one occurrence; only this surface loads image bodies.</summary>
    private async Task ShowGalleryAsync(CaptureTextItem item, string? imageId)
    {
        CloseTextEditor();
        CloseGallery();
        _galleryItem = item;
        _selectedItemId = item.Id;
        _preferredGalleryImageId = imageId;
        FocusAfterRender(FocusTarget.Gallery, item.Id);
        await LoadGalleryImageAsync();
        if (_ranges is null) await LoadRangesAsync();
    }

    /// <summary>Checks a shared-detail event against the still-displayed root and raw occurrence.</summary>
    private bool IsDetailCurrent(DisplayTarget target, CaptureOccurrenceKey key) => IsWorkspaceCurrent(target)
        && _galleryItem is { } item && key == new CaptureOccurrenceKey(target.Recording.HistoryRoot, item.StartPosition);

    /// <summary>Displays actual counts only after the metadata query returns for this page.</summary>
    private int? ImageCount(CaptureTextItem item) =>
        _imageCounts?.TryGetValue(new(item.SessionId, item.Sequence), out var count) == true ? count : null;

    private bool CanPageGallery(int direction) =>
        _galleryImages is { } images && _galleryIndex + direction >= 0 && _galleryIndex + direction < images.Count;

    private Task PageGalleryAsync(DisplayTarget target, (CaptureOccurrenceKey Occurrence, int Direction) request) => ReadForDisplayedTargetAsync(target, async () =>
    {
        if (!IsDetailCurrent(target, request.Occurrence) || !CanPageGallery(request.Direction)) return;
        _preferredGalleryImageId = null;
        _galleryIndex += request.Direction;
        await LoadGalleryImageAsync(refreshList: false);
    });

    private void GalleryDecodeFailed(GalleryImage image)
    {
        if (!ReferenceEquals(_galleryImage, image)) return;
        _galleryImage = null;
        _galleryError = true;
    }

    private void ClearScreenshotResult() => _screenshotResult = null;

    private string RangeName(long id)
    {
        if (_ranges is null || _ranges.FirstOrDefault(r => r.Id == id) is not { } range) return "選んだ区間";
        var sameName = _ranges.Where(r => r.Name == range.Name).OrderBy(r => r.Id).ToList();
        if (sameName.Count == 1) return range.Name;
        var number = sameName.IndexOf(range) + 1;
        return _rangeStartLabels.TryGetValue(range.Id, out var label)
            ? $"{range.Name} ({label} · {number})"
            : $"{range.Name} ({number})";
    }

    /// <summary>Resolves saved range references without hiding their IDs when range names are unavailable.</summary>
    private string SavedSceneRangeName(long id) => _ranges?.Any(range => range.Id == id) == true
        ? RangeName(id)
        : $"区間 {id}";
}
