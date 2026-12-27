using GameLauncherWithGit.Application.Models;

namespace GameLauncherWithGit.Application.Services;

public sealed partial class PlayRecordingOperations
{
    public Task<CaptureTextItem?> GetLatestTextAsync(string gameId, PlayRecordingTarget expected) =>
        ForGameAsync(gameId, expected, () => Store.GetLatestCaptureTextAsync(expected.HistoryRoot, expected.SessionId));

    internal async Task<PlayRecordingScreenshotResult> MarkAsync(string gameId, PlayRecordingTarget expected, Func<bool>? isAllowed = null)
    {
        var frozen = Screenshots.FreezeBookmark(expected.HistoryRoot, expected.SessionId);
        return await ForGameAsync(gameId, expected, () => MarkCoreAsync(expected, frozen, isAllowed));
    }

    internal async Task<PlayRecordingScreenshotResult> MarkDesktopAsync(PlayRecordingTarget expected)
    {
        var frozen = Screenshots.FreezeBookmark(expected.HistoryRoot, expected.SessionId);
        return await ForDesktopAsync(expected, () => MarkCoreAsync(expected, frozen));
    }

    private async Task<PlayRecordingScreenshotResult> MarkCoreAsync(PlayRecordingTarget expected, FrozenBookmark frozen, Func<bool>? isAllowed = null)
    {
        RequireFormal(expected);
        RequireRemoteConnection(isAllowed);
        var result = await Screenshots.MarkAsync(frozen);
        Capture.ChangeOperationVersion();
        return result;
    }
}
