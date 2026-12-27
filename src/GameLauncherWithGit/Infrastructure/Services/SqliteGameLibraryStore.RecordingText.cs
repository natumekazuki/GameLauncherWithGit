using GameLauncherWithGit.Application.Models;
using Microsoft.Data.Sqlite;

namespace GameLauncherWithGit.Infrastructure.Services;

public sealed partial class SqliteGameLibraryStore
{
    public async Task<CaptureTextItem?> GetLatestCaptureTextAsync(long recordId, long? sessionId)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var query = CaptureCommand(connection, null, CaptureItemQuery + """
             JOIN CaptureSessions s ON s.Id=i.SessionId WHERE s.CaptureGameId=$record
             AND ($session IS NULL OR s.Id=$session)
             ORDER BY i.SessionId DESC,i.ReceiveSequence DESC,i.StartUtf16 DESC LIMIT 1
            """, ("$record", recordId), ("$session", sessionId));
        await using var reader = await query.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadCaptureItem(reader) : null;
    }

    private static async Task<IReadOnlyList<CaptureTextItem>> ReadRecordItemsAsync(SqliteConnection connection,
        SqliteTransaction transaction, long recordId, CancellationToken cancellationToken)
    {
        await using var query = CaptureCommand(connection, transaction, CaptureItemQuery + """
             JOIN CaptureSessions s ON s.Id=i.SessionId WHERE s.CaptureGameId=$record
             ORDER BY i.SessionId,i.ReceiveSequence,i.StartUtf16
            """, ("$record", recordId));
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        var items = new List<CaptureTextItem>();
        while (await reader.ReadAsync(cancellationToken)) items.Add(ReadCaptureItem(reader));
        return items;
    }
}
