using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Application.Services;

namespace GameLauncherWithGit.Components.Pages;

public partial class Capture
{
    private Task<bool> SaveFrameRangeAsync(DisplayedScope? scope, PlayRecordingTarget target, CaptureRangeFeed.RangeEdit edit) =>
        WriteFrameRangeAsync(scope, target, edit.Range.Id, recordId =>
            Store.UpdateCaptureRangeAsync(recordId, edit.Range.Id, edit.Name, edit.Tags, edit.Interval),
            edit.Interval is not null, false, "区間の保存失敗");

    private Task<bool> DeleteFrameRangeAsync(DisplayedScope? scope, PlayRecordingTarget target, CaptureRange range) =>
        WriteFrameRangeAsync(scope, target, range.Id, recordId => Store.DeleteCaptureRangeAsync(recordId, range.Id),
            true, true, "区間の削除失敗");

    private async Task<bool> WriteFrameRangeAsync(DisplayedScope? scope, PlayRecordingTarget target, long rangeId,
        Func<long, Task> write, bool changesMembership, bool deleting, string failureLabel)
    {
        var saved = false;
        await AtScopeAsync(scope, () => RunAsync(async () =>
        {
            await WriteHistoryAsync(target, write, updatesRanges: true);
            saved = true;
            var ranges = await Store.GetCaptureRangesAsync(scope!.RecordId);
            if (!await CanPublishAsync(scope)) return;
            _ranges = ranges;
            if (changesMembership && (_rangeId == rangeId || _unregisteredOnly))
            {
                if (deleting && _rangeId == rangeId) _rangeId = 0;
                await LoadItemsAsync();
            }
        }, failureLabel: failureLabel));
        StateHasChanged();
        return saved;
    }
}
