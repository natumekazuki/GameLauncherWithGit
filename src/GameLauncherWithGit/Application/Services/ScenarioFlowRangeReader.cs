using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Infrastructure.Abstractions;

namespace GameLauncherWithGit.Application.Services;

public sealed record ScenarioFlowRangePage(
    IReadOnlyList<CaptureTextItem> Items,
    IReadOnlyList<ScenarioScreenshotEventMetadata> Attachments,
    bool HasMore);

public static class ScenarioFlowRangeReader
{
    private const int PageSize = 40;

    public static Task<ScenarioFlowRangePage> ReadAsync(IScenarioCaptureStore capture,
        IScenarioScreenshotStore screenshots, long recordId, ScenarioRangeFlowNode node, int offset) =>
        ReadAsync(capture, recordId, node, offset, events => screenshots.GetEventScreenshotMetadataAsync(recordId, events));

    internal static async Task<ScenarioFlowRangePage> ReadAsync(IScenarioCaptureStore capture,
        long recordId, ScenarioRangeFlowNode node, int offset,
        Func<IReadOnlyCollection<CaptureEventKey>, Task<IReadOnlyList<ScenarioScreenshotEventMetadata>>> readAttachments)
    {
        IReadOnlyList<CaptureTextItem> page;
        if (node.Sources.Count <= 1)
        {
            var interval = node.SavedRangeId is null || node.Sources.Count == 1
                ? new CaptureRangeSelection(recordId, node.Start, node.End) : null;
            page = await capture.GetGameCaptureItemsAsync(recordId, limit: PageSize + 1, offset: offset,
                rangeId: interval is null ? node.SavedRangeId : null, interval: interval);
        }
        else
        {
            var rows = new List<CaptureTextItem>();
            foreach (var source in node.Sources)
            {
                var read = await capture.GetGameCaptureItemsAsync(recordId, limit: offset + PageSize + 1 - rows.Count,
                    interval: new(recordId, source.Start, source.End));
                rows.AddRange(read.Skip(offset));
                offset = Math.Max(0, offset - read.Count);
                if (rows.Count > PageSize) break;
            }
            page = rows;
        }
        var items = page.Take(PageSize).ToArray();
        var events = items.Select(item => new CaptureEventKey(item.SessionId, item.Sequence)).Distinct().ToArray();
        var attachments = events.Length == 0 ? [] : await readAttachments(events);
        return new(items, attachments, page.Count > PageSize);
    }
}
