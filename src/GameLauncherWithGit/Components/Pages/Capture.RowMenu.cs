using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Application.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace GameLauncherWithGit.Components.Pages;

public partial class Capture
{
    private ElementReference _rowMenu;
    private RowDeletion? _rowDeletion;

    /// <summary>Freezes the scope and rendered row for a single-row confirmation.</summary>
    private sealed record RowDeletion(DisplayedScope Scope, CaptureOccurrenceDeletionTarget Target);

    /// <summary>Revalidates the originating row before opening the existing history confirmation.</summary>
    [JSInvokable]
    public Task OpenRowDeletionFromMenuAsync(string viewKey, string rowId)
    {
        if (!TryGetRowMenuItem(viewKey, rowId, out var scope, out var item)) return Task.CompletedTask;

        return RunAsync(async () =>
        {
            await RequireCurrentScopeAsync(scope);
            var target = await Store.GetCaptureOccurrenceDeletionTargetAsync(scope.RecordId,
                new(item.Id, item.StartPosition, item.EndPosition));
            await RequireCurrentScopeAsync(scope);
            // 最新ページから行が外れても、特定済みの本文出現は引き続き確認対象になる。
            if (RequestedGameId != _loadedGameId) return;
            _rowDeletion = new(scope, target);
            _historyDialog = HistoryDialog.DeleteRow;
            _focusEditor = true;
        }, failureLabel: "本文行を確認できませんでした");
    }

    private bool TryGetRowMenuItem(string viewKey, string rowId, out DisplayedScope scope, out CaptureTextItem item)
    {
        scope = _displayedScope!;
        item = null!;
        if (scope is null || scope.ViewKey != viewKey || RequestedGameId != _loadedGameId ||
            _busy || _flowOpen || EditorOpen || _pickingRange || !long.TryParse(rowId, out var id) ||
            _items.FirstOrDefault(row => row.Id == id) is not { } found) return false;
        item = found;
        return true;
    }

    private string? RowRangeAction(CaptureTextItem row)
    {
        if (_rangeSelection is not null || _ranges.Any(range => range.End.CompareTo(row.StartPosition) > 0)) return null;
        if (!HistoryCaptureActive) return "assign";
        return ViewingLiveRecord && _snapshot.Recording && _snapshot.RangeCanStart && _pendingLiveRange is null ? "start" : null;
    }

    [JSInvokable]
    public Task UseRowRangeFromMenuAsync(string viewKey, string rowId, int offset, string action)
    {
        if (!TryGetRowMenuItem(viewKey, rowId, out var scope, out var item) ||
            offset < item.Start || offset >= item.EndPosition.Offset) return Task.CompletedTask;
        var row = item with { Start = offset, Length = item.EndPosition.Offset - offset };
        if (RowRangeAction(row) != action) return Task.CompletedTask;
        if (action == "start")
            return StartLiveRangeFromRowAsync(PlayRecordingOperations.DesktopTarget(_snapshot, _profileId), row);

        return RunAsync(async () =>
        {
            await RequireCurrentScopeAsync(scope);
            var ranges = await Store.GetCaptureRangesAsync(scope.RecordId);
            await RequireCurrentScopeAsync(scope);
            if (HistoryCaptureActive || ranges.Any(range => range.End.CompareTo(row.StartPosition) > 0)) return;
            _pickingRange = true;
            PickRangeStart(row);
        }, failureLabel: "本文からの区間指定失敗");
    }

    /// <summary>Deletes only the confirmed occurrence through the existing desktop history gate.</summary>
    private Task ConfirmRowDeletionAsync(RowDeletion row, PlayRecordingTarget target) => RunAsync(async () =>
    {
        if (_historyDialog != HistoryDialog.DeleteRow || !ReferenceEquals(row, _rowDeletion)) throw ScopeChanged();

        await WithHistoryWriteAsync(row.Scope, target, async recordId =>
        {
            if (row.Target.RecordId != recordId || RequestedGameId != _loadedGameId) throw ScopeChanged();
            // The store compares the full occurrence identity again before writing.
            _screenshotCleanup = (await Store.DeleteCaptureOccurrenceAsync(recordId, row.Target)).ScreenshotCleanup;
        });
        if (!await CanPublishAsync(row.Scope)) return;

        // Retire only the deleted row's state; retain the reader's query, page and viewport.
        var itemId = row.Target.Item.Id;
        _selected.Remove(itemId);
        if (_detailItem?.Id == itemId) ClearDetail();
        if (_edit?.Id == itemId) DiscardCorrection();
        CloseEditors();
        await LoadItemsAsync();
        _message = "本文行を削除しました。";
    }, failureLabel: "本文行を削除できませんでした");
}
