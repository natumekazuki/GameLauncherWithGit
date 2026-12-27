namespace GameLauncherWithGit.Application.Models;

public sealed record ScreenshotTarget(long CaptureGameId, CaptureEventKey Event);
public sealed record ScreenshotImageData(int Width, int Height, string PixelHash, byte[] Png);
public sealed record ScenarioScreenshot(string ImageId, int Width, int Height, string PixelHash,
    string FilePath, DateTimeOffset CapturedAt);
public sealed record ScenarioScreenshotEventMetadata(CaptureEventKey Event,
    IReadOnlyList<ScenarioScreenshotReference> Images);
public sealed record ScenarioScreenshotReference(string ImageId, DateTimeOffset CapturedAt);
