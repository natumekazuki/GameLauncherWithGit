using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Application.Services;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace GameLauncherWithGit.Infrastructure.Services;

public sealed partial class SqliteGameLibraryStore
{
    private const string ImageHashAlgorithm = "sha256-dimensions-rgba8-v1";
    // A fully deleted display event remains for raw positions and replay protection, not as a valid image target.
    private const string ScreenshotEventVisible = """
        (NOT EXISTS(SELECT 1 FROM CaptureDeletedSpans d WHERE d.SessionId=e.SessionId AND d.ReceiveSequence=e.ReceiveSequence)
            OR EXISTS(SELECT 1 FROM CaptureItems i WHERE i.SessionId=e.SessionId AND i.ReceiveSequence=e.ReceiveSequence))
        """;
    private const string RequestedScreenshotJoins = $"""
        FROM requested r
        LEFT JOIN CaptureSessions s ON s.Id=r.SessionId
        LEFT JOIN CaptureEvents e ON e.SessionId=r.SessionId AND e.ReceiveSequence=r.ReceiveSequence AND {ScreenshotEventVisible}
        LEFT JOIN CaptureEventImages l ON l.SessionId=r.SessionId AND l.ReceiveSequence=r.ReceiveSequence
        """;
    private sealed record ScenarioScreenshotAsset(string ImageId, int Width, int Height, string PixelHash, string FilePath);
    private readonly SemaphoreSlim _screenshotFilesLock = new(1, 1);
    private static string FormatScenarioId(long id) => id.ToString(CultureInfo.InvariantCulture);
    private string ScreenshotPath(string id) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_databasePath))!, "scenario-images", id + ".png");

    public async Task SaveCaptureBookmarkAsync(ScreenshotTarget target, DateTimeOffset markedAt)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var transaction = connection.BeginTransaction();
        await using var save = CaptureCommand(connection, transaction, $"""
            INSERT INTO CaptureBookmarks(SessionId,ReceiveSequence,MarkedAt)
            SELECT e.SessionId,e.ReceiveSequence,$time FROM CaptureEvents e
            JOIN CaptureSessions s ON s.Id=e.SessionId
            WHERE s.CaptureGameId=$game AND e.SessionId=$session AND e.ReceiveSequence=$sequence
                AND e.InputRole=1 AND {ScreenshotEventVisible}
            ON CONFLICT(SessionId,ReceiveSequence) DO NOTHING
            """, ("$game", target.CaptureGameId), ("$session", target.Event.SessionId),
            ("$sequence", target.Event.Sequence), ("$time", markedAt.ToString("O")));
        if (await save.ExecuteNonQueryAsync() == 1)
            await BumpScenarioMaterialRevisionAsync(connection, transaction, target.CaptureGameId);
        else
        {
            await using var check = CaptureCommand(connection, transaction, """
                SELECT 1 FROM CaptureBookmarks b JOIN CaptureSessions s ON s.Id=b.SessionId
                WHERE s.CaptureGameId=$game AND b.SessionId=$session AND b.ReceiveSequence=$sequence
                """, ("$game", target.CaptureGameId), ("$session", target.Event.SessionId), ("$sequence", target.Event.Sequence));
            if (await check.ExecuteScalarAsync() is null)
                throw new InvalidOperationException("注目を残す本文が保存されていません。");
        }
        await transaction.CommitAsync();
    }

    public async Task<IReadOnlyList<CaptureBookmark>> GetCaptureBookmarksAsync(long recordId)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var query = CaptureCommand(connection, null, $"""
            SELECT b.SessionId,b.ReceiveSequence,b.MarkedAt FROM CaptureBookmarks b
            JOIN CaptureSessions s ON s.Id=b.SessionId
            JOIN CaptureEvents e ON e.SessionId=b.SessionId AND e.ReceiveSequence=b.ReceiveSequence
            WHERE s.CaptureGameId=$game AND {ScreenshotEventVisible}
            ORDER BY b.MarkedAt DESC,b.SessionId DESC,b.ReceiveSequence DESC
            """, ("$game", recordId));
        await using var reader = await query.ExecuteReaderAsync();
        var result = new List<CaptureBookmark>();
        while (await reader.ReadAsync())
            result.Add(new(new(reader.GetInt64(0), reader.GetInt64(1)), DateTimeOffset.Parse(reader.GetString(2))));
        return result;
    }

    public async Task<ScenarioScreenshot> SaveScreenshotAsync(ScreenshotTarget target, ScreenshotImageData image, DateTimeOffset capturedAt, CancellationToken cancellationToken = default)
    {
        await _screenshotFilesLock.WaitAsync(cancellationToken);
        try { return await SaveScreenshotCoreAsync(target, image, capturedAt, cancellationToken); }
        finally { _screenshotFilesLock.Release(); }
    }

    private async Task<ScenarioScreenshot> SaveScreenshotCoreAsync(ScreenshotTarget target, ScreenshotImageData image, DateTimeOffset capturedAt, CancellationToken cancellationToken)
    {
        if (image.Width <= 0 || image.Height <= 0 || image.Png.Length == 0
            || image.PixelHash.Length != 64 || !image.PixelHash.All(Uri.IsHexDigit))
            throw new ArgumentException("画像データが不正です。");
        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var proposedId = Guid.NewGuid().ToString("N");
        var proposedPath = ScreenshotPath(proposedId);
        Directory.CreateDirectory(Path.GetDirectoryName(proposedPath)!);
        var temporary = proposedPath + ".tmp";
        var temporaryCreated = false;
        string? createdPath = null;
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporaryCreated = true;
                await output.WriteAsync(image.Png, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            await using var transaction = connection.BeginTransaction();
            await using (var owner = CaptureCommand(connection, transaction, $"""
            SELECT e.RawText FROM CaptureEvents e JOIN CaptureSessions s ON s.Id=e.SessionId
            WHERE s.CaptureGameId=$game AND e.SessionId=$session AND e.ReceiveSequence=$sequence AND e.InputRole=1
            AND {ScreenshotEventVisible}
            """, ("$game", target.CaptureGameId), ("$session", target.Event.SessionId), ("$sequence", target.Event.Sequence)))
            {
                if (await owner.ExecuteScalarAsync() is not string text || string.IsNullOrWhiteSpace(text))
                    throw new ArgumentException("撮影対象の本文が保存されていません。");
            }
            var hash = image.PixelHash.ToLowerInvariant();
            string? id;
            await using (var find = CaptureCommand(connection, transaction, "SELECT Id FROM CaptureImages WHERE PixelHash=$hash", ("$hash", hash)))
                id = await find.ExecuteScalarAsync() as string;
            if (id is null)
            {
                id = proposedId;
                var path = ScreenshotPath(id);
                File.Move(temporary, path);
                createdPath = path;
                await using var insert = CaptureCommand(connection, transaction,
                    "INSERT INTO CaptureImages(Id,PixelHash,Width,Height) VALUES($id,$hash,$width,$height)",
                    ("$id", id), ("$hash", hash), ("$width", image.Width), ("$height", image.Height));
                await insert.ExecuteNonQueryAsync();
            }
            else if (!File.Exists(ScreenshotPath(id)))
                throw new FileNotFoundException("保存済みの画像ファイルが見つかりません。", ScreenshotPath(id));
            cancellationToken.ThrowIfCancellationRequested();
            await using var link = CaptureCommand(connection, transaction, """
                INSERT INTO CaptureEventImages(SessionId,ReceiveSequence,ImageId,CapturedAt) VALUES($session,$sequence,$image,$time)
                ON CONFLICT(SessionId,ReceiveSequence,ImageId) DO NOTHING
                """, ("$session", target.Event.SessionId), ("$sequence", target.Event.Sequence), ("$image", id), ("$time", capturedAt.ToString("O")));
            await link.ExecuteNonQueryAsync();
            var result = (await ReadEventScreenshotsAsync(connection, transaction, target.Event)).Single(x => x.ImageId == id);
            cancellationToken.ThrowIfCancellationRequested();
            await transaction.CommitAsync();
            createdPath = null;
            return result;
        }
        finally
        {
            if (temporaryCreated) File.Delete(temporary);
            if (createdPath is not null) File.Delete(createdPath);
        }
    }

    public async Task<IReadOnlyList<ScenarioScreenshot>> GetEventScreenshotsAsync(long captureGameId, CaptureEventKey key)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var transaction = connection.BeginTransaction(deferred: true);
        await using var owner = CaptureCommand(connection, transaction, $"""
            SELECT s.CaptureGameId FROM CaptureEvents e JOIN CaptureSessions s ON s.Id=e.SessionId
            WHERE e.SessionId=$session AND e.ReceiveSequence=$sequence AND {ScreenshotEventVisible}
            """, ("$session", key.SessionId), ("$sequence", key.Sequence));
        if (await owner.ExecuteScalarAsync() is not long gameId || gameId != captureGameId)
            throw new ArgumentException("このゲームの本文を選んでください。");
        return await ReadEventScreenshotsAsync(connection, transaction, key);
    }

    public async Task<byte[]> ReadEventScreenshotPngAsync(long captureGameId, CaptureEventKey key, string imageId)
    {
        await _screenshotFilesLock.WaitAsync();
        try
        {
            var image = (await GetEventScreenshotsAsync(captureGameId, key))
                .SingleOrDefault(x => string.Equals(x.ImageId, imageId, StringComparison.Ordinal))
                ?? throw new InvalidOperationException("選択した本文の画像が見つかりません。");
            return await File.ReadAllBytesAsync(image.FilePath);
        }
        finally { _screenshotFilesLock.Release(); }
    }

    private async Task<List<ScenarioScreenshot>> ReadEventScreenshotsAsync(SqliteConnection connection, SqliteTransaction transaction, CaptureEventKey key)
    {
        await using var command = CaptureCommand(connection, transaction, """
            SELECT i.Id,i.Width,i.Height,i.PixelHash,l.CapturedAt FROM CaptureEventImages l
            JOIN CaptureImages i ON i.Id=l.ImageId WHERE l.SessionId=$session AND l.ReceiveSequence=$sequence
            ORDER BY l.CapturedAt,i.Id
            """, ("$session", key.SessionId), ("$sequence", key.Sequence));
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<ScenarioScreenshot>();
        while (await reader.ReadAsync()) result.Add(new(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2),
            reader.GetString(3), ScreenshotPath(reader.GetString(0)), DateTimeOffset.Parse(reader.GetString(4))));
        return result;
    }

    public async Task<IReadOnlyList<ScenarioScreenshotEventMetadata>> GetEventScreenshotMetadataAsync(long captureGameId,
        IReadOnlyCollection<CaptureEventKey> events, CancellationToken cancellationToken = default)
    {
        var keys = events.Distinct().ToArray();
        if (keys.Length == 0) return [];

        await EnsureInitializedAsync(cancellationToken);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var result = await ReadEventScreenshotMetadataAsync(connection, transaction, captureGameId, keys, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private static async Task<IReadOnlyList<ScenarioScreenshotEventMetadata>> ReadEventScreenshotMetadataAsync(
        SqliteConnection connection, SqliteTransaction transaction, long captureGameId,
        IReadOnlyList<CaptureEventKey> events, CancellationToken cancellationToken)
    {
        const int batchSize = 400;
        var images = events.Select(_ => new List<ScenarioScreenshotReference>()).ToArray();
        for (var offset = 0; offset < events.Count; offset += batchSize)
        {
            var batchCount = Math.Min(batchSize, events.Count - offset);
            var values = new List<string>(batchCount);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            for (var index = 0; index < batchCount; index++)
            {
                var ordinal = offset + index;
                var key = events[ordinal];
                values.Add($"({ordinal},$session{index},$sequence{index})");
                command.Parameters.AddWithValue($"$session{index}", key.SessionId);
                command.Parameters.AddWithValue($"$sequence{index}", key.Sequence);
            }
            command.CommandText = $"""
                WITH requested(Ordinal,SessionId,ReceiveSequence) AS (VALUES {string.Join(",", values)})
                SELECT r.Ordinal,s.CaptureGameId,e.ReceiveSequence,l.ImageId,l.CapturedAt
                {RequestedScreenshotJoins}
                WHERE s.CaptureGameId=$game
                ORDER BY r.Ordinal,l.CapturedAt,l.ImageId
                """;
            command.Parameters.AddWithValue("$game", captureGameId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var found = new HashSet<int>();
            while (await reader.ReadAsync(cancellationToken))
            {
                var ordinal = reader.GetInt32(0);
                if (reader.IsDBNull(1) || reader.GetInt64(1) != captureGameId || reader.IsDBNull(2))
                    throw new ArgumentException("このゲームの本文を選んでください。");
                found.Add(ordinal);
                if (!reader.IsDBNull(3))
                    images[ordinal].Add(new(reader.GetString(3), DateTimeOffset.Parse(reader.GetString(4))));
            }
            if (found.Count != batchCount)
                throw new ArgumentException("このゲームの本文を選んでください。");
        }

        return events.Select((key, index) => new ScenarioScreenshotEventMetadata(key, images[index])).ToArray();
    }

    private async Task<Dictionary<string, ScenarioScreenshotAsset>> ReadScreenshotAssetsAsync(SqliteConnection connection,
        SqliteTransaction transaction, IReadOnlyCollection<ScenarioOccurrenceImage> imageReferences, CancellationToken cancellationToken = default)
    {
        var imageIds = imageReferences.Select(x => x.ImageId).Distinct().ToArray();
        var result = new Dictionary<string, ScenarioScreenshotAsset>(StringComparer.Ordinal);
        const int batchSize = 400;
        for (var offset = 0; offset < imageIds.Length; offset += batchSize)
        {
            var batchCount = Math.Min(batchSize, imageIds.Length - offset);
            var values = new List<string>(batchCount);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            for (var index = 0; index < batchCount; index++)
            {
                var ordinal = offset + index;
                values.Add($"({ordinal},$image{index})");
                command.Parameters.AddWithValue($"$image{index}", imageIds[ordinal]);
            }
            command.CommandText = $"""
                WITH requested(Ordinal,ImageId) AS (VALUES {string.Join(",", values)})
                SELECT i.Id,i.Width,i.Height,i.PixelHash FROM requested r
                LEFT JOIN CaptureImages i ON i.Id=r.ImageId
                ORDER BY r.Ordinal
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var found = new HashSet<string>(StringComparer.Ordinal);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (reader.IsDBNull(0))
                    throw new InvalidOperationException("ZIPの添付metadataが参照する画像が見つかりません。");
                var id = reader.GetString(0);
                found.Add(id);
                result.Add(id, new(id, reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3), ScreenshotPath(id)));
            }
            if (found.Count != batchCount)
                throw new InvalidOperationException("ZIPの添付metadataが参照する画像が見つかりません。");
        }
        return result;
    }
}
