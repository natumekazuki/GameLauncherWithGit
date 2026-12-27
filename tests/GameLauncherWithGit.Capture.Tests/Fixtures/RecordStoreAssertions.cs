using GameLauncherWithGit.Application.Models;

namespace GameLauncherWithGit.Infrastructure.Services;

public sealed partial class SqliteGameLibraryStore
{
    internal async Task<IReadOnlyList<CaptureTextItem>> ReadRecordForTestAsync(long record)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var transaction = connection.BeginTransaction(deferred: true);
        return await ReadRecordItemsAsync(connection, transaction, record, default);
    }

    internal async Task<ScenarioMaterialSnapshot> ReadMaterialForTestAsync(long record)
    {
        await PrepareScenarioMaterialAsync(record);
        await using var connection = await OpenConnectionAsync(default);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var items = await ReadRecordItemsAsync(connection, transaction, record, default);
        return await ReadScenarioEvidenceAsync(connection, transaction, record, items, default);
    }

    internal async Task<ScenarioMaterialVersion> ReadVersionForTestAsync(long record)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var transaction = connection.BeginTransaction(deferred: true);
        return await ReadScenarioMaterialVersionAsync(connection, transaction, record);
    }

    internal async Task<bool> HasGapBetweenForTestAsync(CaptureEventKey before, CaptureEventKey after)
    {
        await using var connection = await OpenConnectionAsync(default);
        await using var query = CaptureCommand(connection, null, """
            SELECT 1 FROM CaptureDiscontinuities WHERE SessionId=$session AND ReceiveSequence>$before AND ReceiveSequence<=$after LIMIT 1
            """, ("$session", after.SessionId), ("$before", before.Sequence), ("$after", after.Sequence));
        return await query.ExecuteScalarAsync() is long;
    }

    internal async Task SeedLegacyExclusionForTestAsync(CaptureTextItem item)
    {
        await using var connection = await OpenConnectionAsync(default);
        await using var transaction = connection.BeginTransaction();
        await using var insert = CaptureCommand(connection, transaction, """
            INSERT INTO CaptureDeletedSpans(SessionId,ReceiveSequence,StartUtf16,EndUtf16) VALUES($session,$sequence,$start,$end);
            DELETE FROM CaptureItems WHERE Id=$item;
            """, ("$session", item.SessionId), ("$sequence", item.Sequence), ("$start", item.Start),
            ("$end", item.Start + item.Length), ("$item", item.Id));
        await insert.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    internal async Task RemoveEventForTestAsync(CaptureEventKey key)
    {
        await using var connection = await OpenConnectionAsync(default);
        await using var transaction = connection.BeginTransaction();
        await using var remove = CaptureCommand(connection, transaction, """
            DELETE FROM CaptureItems WHERE SessionId=$session AND ReceiveSequence=$sequence;
            DELETE FROM CaptureEvents WHERE SessionId=$session AND ReceiveSequence=$sequence;
            """, ("$session", key.SessionId), ("$sequence", key.Sequence));
        await remove.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    internal async Task SeedLegacyLabelsForTestAsync(long session, IReadOnlyCollection<long> items, long label)
    {
        await using var connection = await OpenConnectionAsync(default);
        await using var transaction = connection.BeginTransaction();
        foreach (var item in items)
        {
            await using var command = CaptureCommand(connection, transaction, """
                UPDATE CaptureItems SET HasManualLabel=1,ManualLabelId=$label WHERE SessionId=$session AND Id=$item
                """, ("$label", label), ("$session", session), ("$item", item));
            await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }

    internal async Task CorrectSpeakerForTestAsync(long session, long item, string speaker)
    {
        await using var connection = await OpenConnectionAsync(default);
        var record = await CaptureOwnerAsync(connection, null, session);
        var row = await FindCaptureItemAsync(connection, null, record, item);
        await CorrectCaptureSpeakerAsync(record, row!, speaker);
    }
}
