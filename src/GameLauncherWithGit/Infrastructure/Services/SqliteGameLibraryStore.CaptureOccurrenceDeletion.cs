using GameLauncherWithGit.Application.Models;
using Microsoft.Data.Sqlite;

namespace GameLauncherWithGit.Infrastructure.Services;

public sealed partial class SqliteGameLibraryStore
{
    /// <summary>Accepts a clipped span only when both endpoints belong to the identified saved body item.</summary>
    private readonly record struct DeletedCaptureSpan(int Start, int End);

    /// <summary>Reads the persistent exclusions for an event whose materialized items are about to be rebuilt.</summary>
    private static async Task<IReadOnlyList<DeletedCaptureSpan>> ReadDeletedCaptureSpansAsync(SqliteConnection connection,
        SqliteTransaction transaction, long sessionId, long sequence)
    {
        await using var query = CaptureCommand(connection, transaction, """
            SELECT StartUtf16,EndUtf16 FROM CaptureDeletedSpans
            WHERE SessionId=$session AND ReceiveSequence=$sequence ORDER BY StartUtf16
            """, ("$session", sessionId), ("$sequence", sequence));
        var result = new List<DeletedCaptureSpan>();
        await using var reader = await query.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result.Add(new(reader.GetInt32(0), reader.GetInt32(1)));
        return result;
    }

    /// <summary>Retains the automatic metadata for each surviving slice of a rebuilt segment.</summary>
    private static IEnumerable<CaptureSegment> ExcludeDeletedCaptureSegments(IEnumerable<CaptureSegment> segments,
        IReadOnlyList<DeletedCaptureSpan> deleted)
    {
        foreach (var segment in segments)
            foreach (var (start, length) in RetainedCaptureSlices(segment.Start, segment.Start + segment.Length, deleted))
                yield return segment with { Start = start, Length = length };
    }

    /// <summary>Subtracts deleted half-open intervals without shifting the original UTF-16 coordinate system.</summary>
    private static IEnumerable<(int Start, int Length)> RetainedCaptureSlices(int start, int end, IReadOnlyList<DeletedCaptureSpan> deleted)
    {
        foreach (var span in deleted)
        {
            if (span.End <= start) continue;
            if (span.Start >= end) break;
            if (span.Start > start) yield return (start, span.Start - start);
            start = span.End;
        }
        if (start < end) yield return (start, end - start);
    }
}
