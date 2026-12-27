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
}
