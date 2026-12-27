using GameLauncherWithGit.Application.Models;
using Microsoft.Data.Sqlite;

namespace GameLauncherWithGit.Infrastructure.Services;

public sealed partial class SqliteGameLibraryStore
{
    private const string WorkRecords = """
        (s.CaptureGameId=$work OR EXISTS(SELECT 1 FROM ScenarioBranchHistory h
            WHERE h.ProfileId=$work AND h.RecordId=s.CaptureGameId))
        """;
    private const string WorkRowJoins = """
         JOIN CaptureSessions s ON s.Id=i.SessionId
         LEFT JOIN CaptureBookmarks b ON b.SessionId=i.SessionId AND b.ReceiveSequence=i.ReceiveSequence
        """;
    private const string WorkRowQuery = "SELECT " + CaptureItemColumns + """
        ,s.CaptureGameId,b.MarkedAt,(SELECT COUNT(*) FROM CaptureEventImages image
            WHERE image.SessionId=i.SessionId AND image.ReceiveSequence=i.ReceiveSequence)
        """ + CaptureItemSource + WorkRowJoins;

    public async Task<ScenarioWorkOverview> GetWorkOverviewAsync(long workId)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var transaction = connection.BeginTransaction(deferred: true);
        await using var totals = CaptureCommand(connection, transaction, $"""
            SELECT COUNT(DISTINCT s.Id),COUNT(i.Id),
                (SELECT COUNT(*) FROM CaptureBookmarks b JOIN CaptureSessions s ON s.Id=b.SessionId
                    WHERE {WorkRecords} AND EXISTS(SELECT 1 FROM CaptureItems v WHERE v.SessionId=b.SessionId AND v.ReceiveSequence=b.ReceiveSequence))
            FROM CaptureSessions s LEFT JOIN CaptureItems i ON i.SessionId=s.Id WHERE {WorkRecords}
            """, ("$work", workId));
        int runs, text, bookmarks;
        await using (var reader = await totals.ExecuteReaderAsync())
        {
            await reader.ReadAsync();
            (runs, text, bookmarks) = (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
        }
        var speakers = new List<ScenarioSpeakerCount>();
        await using (var people = CaptureCommand(connection, transaction, $"""
            SELECT Speaker,COUNT(*) FROM (
                {CaptureItemQuery} JOIN CaptureSessions s ON s.Id=i.SessionId
                WHERE {WorkRecords} AND {SpeakerRows}
            ) GROUP BY Speaker ORDER BY Speaker IS NULL,COUNT(*) DESC,Speaker
            """, ("$work", workId)))
        await using (var reader = await people.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                speakers.Add(new(reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetInt32(1)));
        return new(runs, text, bookmarks, speakers);
    }

    public async Task<ScenarioWorkPage> GetWorkPageAsync(long workId, ScenarioWorkRows mode, string? search = null,
        string? speaker = null, CapturePosition? before = null)
    {
        var pageSize = mode == ScenarioWorkRows.Bookmarks ? 12 : 40;
        search = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var query = CaptureCommand(connection, null, WorkRowQuery + $"""
             WHERE {WorkRecords}
                AND ($beforeSession IS NULL OR (i.SessionId,i.ReceiveSequence,i.StartUtf16)<($beforeSession,$beforeSequence,$beforeOffset))
                AND ($mode<>$bookmarks OR (b.MarkedAt IS NOT NULL AND NOT EXISTS(SELECT 1 FROM CaptureItems first
                    WHERE first.SessionId=i.SessionId AND first.ReceiveSequence=i.ReceiveSequence AND first.StartUtf16<i.StartUtf16)))
                AND ($mode<>$people OR ({SpeakerRows} AND
                    (CASE WHEN i.HasManualSpeaker=1 THEN i.ManualSpeakerText ELSE i.AutoSpeakerText END) IS $speaker))
             ORDER BY i.SessionId DESC,i.ReceiveSequence DESC,i.StartUtf16 DESC LIMIT $limit
            """, ("$work", workId), ("$beforeSession", before?.SessionId), ("$beforeSequence", before?.Sequence), ("$beforeOffset", before?.Offset),
            ("$mode", (int)mode), ("$bookmarks", (int)ScenarioWorkRows.Bookmarks), ("$people", (int)ScenarioWorkRows.Speaker),
            ("$speaker", speaker), ("$limit", search is null ? pageSize + 1 : -1));
        var result = new List<ScenarioWorkEntry>();
        await using var reader = await query.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var item = ReadWorkEntry(reader);
            if (search is not null && !item.Item.Text.Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(item);
            if (result.Count > pageSize) return new(result.Take(pageSize).ToArray(), result[pageSize - 1].Item.StartPosition);
        }
        return new(result, null);
    }

    public async Task<IReadOnlyList<ScenarioWorkEntry>> GetWorkContextAsync(long workId, ScenarioWorkEntry selected)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var target = selected.Item;
        const string cursor = "(i.ReceiveSequence,i.StartUtf16)";
        var result = new List<ScenarioWorkEntry>();
        foreach (var (comparison, order, limit) in new[] { ("<", "DESC", 3), (">=", "ASC", 4) })
        {
            await using var query = CaptureCommand(connection, transaction, WorkRowQuery + $"""
                 WHERE {WorkRecords} AND s.Id=$session AND s.CaptureGameId=$record
                    AND {cursor}{comparison}($sequence,$offset)
                 ORDER BY i.ReceiveSequence {order},i.StartUtf16 {order} LIMIT {limit}
                """, ("$work", workId), ("$record", selected.RecordId), ("$session", target.SessionId),
                ("$sequence", target.Sequence), ("$offset", target.Start));
            await using var reader = await query.ExecuteReaderAsync();
            while (await reader.ReadAsync()) result.Add(ReadWorkEntry(reader));
        }
        if (!result.Any(entry => entry.Item.Id == target.Id))
            throw new InvalidOperationException("指定の本文が見つかりません。");
        return result.OrderBy(entry => entry.Item.StartPosition).ToArray();
    }

    public async Task RemoveWorkBookmarkAsync(long workId, CaptureEventKey key)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var transaction = connection.BeginTransaction();
        await using var owner = CaptureCommand(connection, transaction,
            $"SELECT s.CaptureGameId FROM CaptureSessions s WHERE s.Id=$session AND {WorkRecords}",
            ("$session", key.SessionId), ("$work", workId));
        if (await owner.ExecuteScalarAsync() is not long recordId)
            throw new ArgumentException("この作品の注目を選んでください。", nameof(key));
        await using var remove = CaptureCommand(connection, transaction, """
            DELETE FROM CaptureBookmarks WHERE SessionId=$session AND ReceiveSequence=$sequence
            """, ("$session", key.SessionId), ("$sequence", key.Sequence));
        if (await remove.ExecuteNonQueryAsync() == 1)
            await BumpScenarioMaterialRevisionAsync(connection, transaction, recordId);
        await transaction.CommitAsync();
    }

    private static ScenarioWorkEntry ReadWorkEntry(SqliteDataReader reader) => new(reader.GetInt64(14), ReadCaptureItem(reader),
        reader.IsDBNull(15) ? null : DateTimeOffset.Parse(reader.GetString(15)), reader.GetInt32(16));

    private const string SpeakerRows = """
        (l.Kind=0 OR (l.Kind IS NOT 1 AND
            (CASE WHEN i.HasManualSpeaker=1 THEN i.ManualSpeakerText ELSE i.AutoSpeakerText END) IS NOT NULL))
        """;
}
