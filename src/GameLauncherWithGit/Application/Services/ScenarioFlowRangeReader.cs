using System.Globalization;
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

    internal static Func<ScenarioRangeFlowNode, string[]?> CreateTextReader(ScenarioMaterialSnapshot snapshot)
    {
        var contents = snapshot.Contents.ToDictionary(content => content.Id, content => content.Text);
        var ranges = snapshot.Ranges.ToDictionary(range => range.Id, range => new ScenarioRangeFlowSource(range.Start, range.End));
        var rows = snapshot.Occurrences.Select(occurrence =>
        {
            var source = occurrence.Source;
            var start = new CapturePosition(source.SessionId, source.ReceiveSequence, source.StartUtf16);
            return (Start: start, End: start with { Offset = start.Offset + source.LengthUtf16 }, Text: contents[occurrence.ContentId]);
        }).OrderBy(row => row.Start).ToArray();
        var ends = rows.Select(row => row.End).ToArray();

        return node =>
        {
            var sources = node.ReadSources;
            if (node.SavedRangeId is { } id && !node.FixedSource && node.Sources.Count == 0)
            {
                if (!ranges.TryGetValue(id.ToString(CultureInfo.InvariantCulture), out var saved)) return null;
                sources = [saved];
            }
            string[]? text = null;
            foreach (var source in sources)
            {
                var index = Array.BinarySearch(ends, source.Start);
                index = index < 0 ? ~index : index + 1;
                if (index == rows.Length || rows[index].Start.CompareTo(source.Start) > 0) return null;
                var body = new List<string>();
                for (; index < rows.Length && rows[index].Start.CompareTo(source.End) < 0; index++)
                {
                    var (start, end, line) = rows[index];
                    var from = start.CompareTo(source.Start) < 0 ? source.Start.Offset : start.Offset;
                    var to = end.CompareTo(source.End) > 0 ? source.End.Offset : end.Offset;
                    body.Add(line[(from - start.Offset)..(to - start.Offset)]);
                }
                if (body.Count == 0 || ends[index - 1].CompareTo(source.End) < 0) return null;
                if (text is not null && !body.SequenceEqual(text, StringComparer.Ordinal)) return null;
                text ??= body.ToArray();
            }
            return text;
        };
    }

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
            var interval = !node.ReferencesRange || node.Sources.Count == 1
                ? new CaptureRangeSelection(recordId, node.Start, node.End) { FromFlowSource = true } : null;
            page = await capture.GetGameCaptureItemsAsync(recordId, limit: PageSize + 1, offset: offset,
                rangeId: interval is null ? node.SavedRangeId : null, interval: interval);
        }
        else
        {
            var rows = new List<CaptureTextItem>();
            foreach (var source in node.Sources)
            {
                var read = await capture.GetGameCaptureItemsAsync(recordId, limit: offset + PageSize + 1 - rows.Count,
                    interval: new(recordId, source.Start, source.End) { FromFlowSource = true });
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
