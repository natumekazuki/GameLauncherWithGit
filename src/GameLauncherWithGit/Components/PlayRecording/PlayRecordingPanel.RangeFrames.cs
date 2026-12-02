namespace GameLauncherWithGit.Components.PlayRecording;

public partial class PlayRecordingPanel
{
    private async Task<bool> SaveFrameRangeAsync(DisplayTarget target, CaptureRangeFeed.RangeEdit edit)
    {
        var saved = false;
        await RunMutationAsync(target, async () =>
        {
            await UseActionAsync(target, gameId => Operations.UpdateDisplayedRangeAsync(
                gameId, target.Recording, edit.Range.Id, edit.Name, edit.Tags, edit.Interval));
            saved = true;
            if (IsWorkspaceCurrent(target)) _pathsNeedReload = _graph is not null;
            await LoadRangesAsync();
        }, "区間の保存失敗", isStillRelevant: () => _ranges?.Any(range => range.Id == edit.Range.Id) == true);
        return saved;
    }
}
