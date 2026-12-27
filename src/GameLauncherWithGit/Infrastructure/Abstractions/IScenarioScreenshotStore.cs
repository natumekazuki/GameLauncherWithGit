using GameLauncherWithGit.Application.Models;

namespace GameLauncherWithGit.Infrastructure.Abstractions;

public interface IScenarioScreenshotStore
{
    Task SaveCaptureBookmarkAsync(ScreenshotTarget target, DateTimeOffset markedAt);
    Task<IReadOnlyList<CaptureBookmark>> GetCaptureBookmarksAsync(long recordId);
    Task<ScenarioWorkArchives> ExportWorkArchivesAsync(long profileId, string destination, ScenarioWorkArchiveFormat format,
        CancellationToken cancellationToken = default);
    Task<ScenarioScreenshot> SaveScreenshotAsync(ScreenshotTarget target, ScreenshotImageData image, DateTimeOffset capturedAt, CancellationToken cancellationToken = default);
    /// <summary>Lists attachments for an existing event in the given game. Missing events and wrong owners fail; a valid event may have no attachments.</summary>
    Task<IReadOnlyList<ScenarioScreenshot>> GetEventScreenshotsAsync(long captureGameId, CaptureEventKey key);
    Task<byte[]> ReadEventScreenshotPngAsync(long captureGameId, CaptureEventKey key, string imageId);
    /// <summary>Reads only event/image metadata. Valid events without attachments return an empty image list; invalid references fail.</summary>
    Task<IReadOnlyList<ScenarioScreenshotEventMetadata>> GetEventScreenshotMetadataAsync(long captureGameId,
        IReadOnlyCollection<CaptureEventKey> events, CancellationToken cancellationToken = default);
    /// <summary>Counts attachments of each requested event, including zero. A missing event or wrong owner fails the read.</summary>
    Task<IReadOnlyDictionary<CaptureEventKey, int>> GetScreenshotCountsAsync(long captureGameId, IReadOnlyCollection<CaptureEventKey> events);
    /// <summary>確認した受信イベントと画像の関連付けだけを外し、共有PNGは残す。</summary>
    Task<ScreenshotCleanupResult> DeleteEventScreenshotAsync(long captureGameId, CaptureEventKey key, ScenarioScreenshotReference attachment);
    Task<ScreenshotCleanupResult> CleanupUnreferencedScreenshotsAsync();
    Task ExportScenarioArchiveAsync(long captureGameId, ScenarioArchiveSelection selection, string outputPath,
        ScenarioMaterialAccessLevel accessLevel, CancellationToken cancellationToken = default);
}
