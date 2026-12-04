using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Application.Services;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace GameLauncherWithGit.Infrastructure.Services;

public sealed partial class SqliteGameLibraryStore : IScenarioFlowDiagramStore
{
    private static async Task EnsureScenarioFlowSchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var transaction = connection.BeginTransaction();
        await using var command = CaptureCommand(connection, transaction, """
            CREATE TABLE IF NOT EXISTS ScenarioFlowCuts (
                SessionId INTEGER NOT NULL REFERENCES CaptureSessions(Id) ON DELETE CASCADE,
                ReceiveSequence INTEGER NOT NULL, OffsetUtf16 INTEGER NOT NULL CHECK(OffsetUtf16 >= 0),
                PRIMARY KEY(SessionId,ReceiveSequence,OffsetUtf16));
            CREATE TABLE IF NOT EXISTS ScenarioFlowRegions (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                CaptureGameId INTEGER NOT NULL REFERENCES CaptureGames(Id),
                StartSessionId INTEGER NOT NULL REFERENCES CaptureSessions(Id) ON DELETE CASCADE,
                StartSequence INTEGER NOT NULL, StartOffset INTEGER NOT NULL,
                EndSessionId INTEGER NOT NULL REFERENCES CaptureSessions(Id) ON DELETE CASCADE,
                EndSequence INTEGER NOT NULL, EndOffset INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_ScenarioFlowRegions_Game ON ScenarioFlowRegions(CaptureGameId);
            CREATE TABLE IF NOT EXISTS ScenarioFlowVersions (
                CaptureGameId INTEGER PRIMARY KEY REFERENCES CaptureGames(Id) ON DELETE CASCADE,
                Revision INTEGER NOT NULL, MatchingRevision INTEGER NOT NULL, Edit INTEGER NOT NULL, LastRangeId INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS ScenarioFlowBoxes (
                CaptureGameId INTEGER NOT NULL REFERENCES ScenarioFlowVersions ON DELETE CASCADE,
                Id TEXT NOT NULL, Ordinal INTEGER NOT NULL,
                ChartId TEXT NOT NULL, ChartOrdinal INTEGER NOT NULL, MemberOrdinal INTEGER NOT NULL,
                RangeId INTEGER REFERENCES CaptureRanges ON DELETE CASCADE,
                SourceRangeId INTEGER, Name TEXT, PrimaryOrdinal INTEGER NOT NULL,
                PRIMARY KEY(CaptureGameId,Id));
            CREATE TABLE IF NOT EXISTS ScenarioFlowSources (
                CaptureGameId INTEGER NOT NULL, BoxId TEXT NOT NULL, Ordinal INTEGER NOT NULL,
                StartSessionId INTEGER NOT NULL, StartSequence INTEGER NOT NULL, StartOffset INTEGER NOT NULL,
                EndSessionId INTEGER NOT NULL, EndSequence INTEGER NOT NULL, EndOffset INTEGER NOT NULL,
                PRIMARY KEY(CaptureGameId,BoxId,Ordinal),
                FOREIGN KEY(CaptureGameId,BoxId) REFERENCES ScenarioFlowBoxes ON DELETE CASCADE);
            CREATE TABLE IF NOT EXISTS ScenarioFlowConnections (
                CaptureGameId INTEGER NOT NULL, FromId TEXT NOT NULL, ToId TEXT NOT NULL, Ordinal INTEGER NOT NULL,
                PRIMARY KEY(CaptureGameId,FromId,ToId),
                FOREIGN KEY(CaptureGameId,FromId) REFERENCES ScenarioFlowBoxes ON DELETE CASCADE,
                FOREIGN KEY(CaptureGameId,ToId) REFERENCES ScenarioFlowBoxes ON DELETE CASCADE);
            CREATE TABLE IF NOT EXISTS ScenarioFlowReplacements (
                CaptureGameId INTEGER NOT NULL REFERENCES ScenarioFlowVersions ON DELETE CASCADE,
                BoxId TEXT NOT NULL, PRIMARY KEY(CaptureGameId,BoxId));
            """);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await using var names = CaptureCommand(connection, transaction,
            "SELECT 1 FROM pragma_table_info('CaptureRanges') WHERE name='Name'");
        if (await names.ExecuteScalarAsync(cancellationToken) is not null)
        {
            await using var move = CaptureCommand(connection, transaction, """
                INSERT INTO CaptureRangeNames(RangeId,Name) SELECT Id,Name FROM CaptureRanges;
                ALTER TABLE CaptureRanges DROP COLUMN Name;
                """);
            await move.ExecuteNonQueryAsync(cancellationToken);
        }
        await using var legacy = CaptureCommand(connection, transaction,
            "SELECT 1 FROM sqlite_schema WHERE type='table' AND name='ScenarioFlowDiagrams'");
        if (await legacy.ExecuteScalarAsync(cancellationToken) is not null)
        {
            await using (var rows = CaptureCommand(connection, transaction, "SELECT CaptureGameId,DiagramJson FROM ScenarioFlowDiagrams"))
            await using (var reader = await rows.ExecuteReaderAsync(cancellationToken))
                while (await reader.ReadAsync(cancellationToken))
                {
                    var graph = JsonSerializer.Deserialize<ScenarioRangeFlowGraph>(reader.GetString(1), JsonOptions)!;
                    var game = reader.GetInt64(0);
                    var savedRanges = await ReadCaptureRangesAsync(connection, transaction, game);
                    var ranges = savedRanges.ToDictionary(range => range.Id);
                    var projected = new Dictionary<string, ScenarioRangeFlowNode>();
                    if (graph.Nodes.Any(node => node.SavedRangeId is not null))
                    {
                        var observed = await ReadObservedFlowAsync(connection, transaction, game, savedRanges, cancellationToken);
                        projected = observed.Nodes.Where(node => node.ReferencesRange).ToDictionary(node => node.Id);
                    }
                    var nodes = graph.Nodes.Select(node =>
                    {
                        if (node.SavedRangeId is not { } id) return node;
                        var whole = ranges.TryGetValue(id, out var range) && node.Id == FormattableString.Invariant($"range:{id}") &&
                            node.Start == range.Start && node.End == range.End;
                        // A live range can start at the previous row's end, before its first projected character.
                        var sameProjection = projected.TryGetValue(node.Id, out var part) && part.SavedRangeId == id && part.Start == node.Start &&
                            part.End == node.End && part.Sources.SequenceEqual(node.Sources);
                        return node with { FixedSource = !whole && !sameProjection };
                    }).ToArray();
                    // No edit history exists in the old graph. Keep its membership and distinguish ranges created after migration.
                    await WriteFlowAsync(connection, transaction, game, graph with
                        { Nodes = nodes, LastRangeId = ranges.Keys.DefaultIfEmpty().Max() }, null, cancellationToken);
                }
            await using var drop = CaptureCommand(connection, transaction, "DROP TABLE ScenarioFlowDiagrams");
            await drop.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<ScenarioRangeFlowGraph> ReadObservedFlowAsync(SqliteConnection connection, SqliteTransaction tx,
        long game, IReadOnlyList<CaptureRange> ranges, CancellationToken token)
    {
        var items = await ReadCaptureExportItemsAsync(connection, tx, game, new(), ranges);
        var material = await ReadScenarioMaterialAsync(connection, tx, game, new(), ranges, items, token);
        return ScenarioRangeFlowProjector.Build(material) with { Version = new(material.Version, 0) };
    }

    public async Task<(ScenarioRangeFlowGraph Graph, bool MatchingComplete)> GetScenarioRangeFlowAsync(long captureGameId,
        CancellationToken cancellationToken = default)
    {
        var observation = await GetScenarioMaterialAsync(captureGameId, new(), cancellationToken);
        return (await ReadScenarioFlowDiagramAsync(observation), observation.MatchingComplete);
    }

    public async Task<ScenarioRangeFlowGraph> ReadScenarioFlowDiagramAsync(ScenarioMaterialSnapshot observation)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var saved = await ReadSavedDiagramAsync(connection, transaction, observation.Version.CaptureGameId);
        if (saved?.Version?.Observation == observation.Version) return saved;
        var observed = ScenarioRangeFlowProjector.Build(observation);
        var diagram = saved is null ? observed : ScenarioRangeFlowEdits.Refresh(saved, observed, observation.Version);
        return diagram with { Version = new(observation.Version, saved?.Version?.Edit ?? 0) };
    }

    public async Task<ScenarioRangeFlowGraph> SaveScenarioFlowDiagramAsync(long recordId, ScenarioRangeFlowGraph diagram)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var transaction = connection.BeginTransaction();
        var saved = await ReadSavedDiagramAsync(connection, transaction, recordId);
        if (diagram.Version is not { } expected || expected.Observation.CaptureGameId != recordId ||
            expected.Edit != (saved?.Version?.Edit ?? 0))
            throw new InvalidOperationException("フローが更新されました。読み込み直してから保存してください。");
        var next = diagram with { Version = expected with { Edit = expected.Edit + 1 } };
        await WriteFlowAsync(connection, transaction, recordId, next, saved, default);
        await transaction.CommitAsync();
        return next;
    }

    private static async Task InsertScenarioFlowCutAsync(SqliteConnection connection, SqliteTransaction transaction,
        long profileId, CapturePosition before)
    {
        if (await CaptureOwnerAsync(connection, transaction, before.SessionId) != profileId)
            throw new ArgumentException("このゲームの出現位置を指定してください。");
        await using var insert = CaptureCommand(connection, transaction, """
            INSERT INTO ScenarioFlowCuts(SessionId,ReceiveSequence,OffsetUtf16)
            VALUES($session,$sequence,$offset) ON CONFLICT DO NOTHING
            """, ("$session", before.SessionId), ("$sequence", before.Sequence), ("$offset", before.Offset));
        if (await insert.ExecuteNonQueryAsync() > 0)
            await BumpScenarioMaterialRevisionAsync(connection, transaction, profileId);
    }

    public async Task<ScenarioFlowOverrides> GetScenarioFlowOverridesAsync(long profileId)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var transaction = connection.BeginTransaction();
        var result = await ReadScenarioFlowOverridesAsync(connection, transaction, profileId);
        await transaction.CommitAsync();
        return result;
    }

    private static async Task<ScenarioFlowOverrides> ReadScenarioFlowOverridesAsync(SqliteConnection connection,
        SqliteTransaction transaction, long profileId, CancellationToken cancellationToken = default)
    {
        var cuts = new List<CapturePosition>();
        await using (var query = CaptureCommand(connection, transaction, """
            SELECT c.SessionId,c.ReceiveSequence,c.OffsetUtf16 FROM ScenarioFlowCuts c
            JOIN CaptureSessions s ON s.Id=c.SessionId WHERE s.CaptureGameId=$game
            ORDER BY c.SessionId,c.ReceiveSequence,c.OffsetUtf16
            """, ("$game", profileId)))
        await using (var reader = await query.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) cuts.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2)));
        var regions = new List<ScenarioFlowRegion>();
        await using (var query = CaptureCommand(connection, transaction, """
            SELECT Id,StartSessionId,StartSequence,StartOffset,EndSessionId,EndSequence,EndOffset
            FROM ScenarioFlowRegions WHERE CaptureGameId=$game ORDER BY Id
            """, ("$game", profileId)))
        await using (var reader = await query.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) regions.Add(new(reader.GetInt64(0),
                new(reader.GetInt64(1), reader.GetInt64(2), reader.GetInt32(3)),
                new(reader.GetInt64(4), reader.GetInt64(5), reader.GetInt32(6))));
        return new(cuts, regions);
    }

    public async Task SetScenarioFlowCutAsync(long profileId, CapturePosition before)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var transaction = connection.BeginTransaction();
        await ValidateScenarioFlowPositionAsync(connection, transaction, profileId, before, end: false);
        await InsertScenarioFlowCutAsync(connection, transaction, profileId, before);
        await transaction.CommitAsync();
    }

    public async Task<long> CreateIndependentScenarioFlowAsync(long profileId, CapturePosition start, CapturePosition end)
    {
        if (start.CompareTo(end) >= 0) throw new ArgumentException("開始より後の終了位置を指定してください。");
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var transaction = connection.BeginTransaction();
        await ValidateScenarioFlowPositionAsync(connection, transaction, profileId, start, end: false);
        await ValidateScenarioFlowPositionAsync(connection, transaction, profileId, end, end: true);
        await using (var query = CaptureCommand(connection, transaction, """
            SELECT StartSessionId,StartSequence,StartOffset,EndSessionId,EndSequence,EndOffset
            FROM ScenarioFlowRegions WHERE CaptureGameId=$game
            """, ("$game", profileId)))
        await using (var reader = await query.ExecuteReaderAsync())
            while (await reader.ReadAsync())
            {
                var existingStart = new CapturePosition(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2));
                var existingEnd = new CapturePosition(reader.GetInt64(3), reader.GetInt64(4), reader.GetInt32(5));
                if (start.CompareTo(existingEnd) < 0 && existingStart.CompareTo(end) < 0)
                    throw new InvalidOperationException("すでに独立したフローチャートと重なる範囲です。");
            }
        await using var insert = CaptureCommand(connection, transaction, """
            INSERT INTO ScenarioFlowRegions(CaptureGameId,StartSessionId,StartSequence,StartOffset,EndSessionId,EndSequence,EndOffset)
            VALUES($game,$ss,$sq,$so,$es,$eq,$eo); SELECT last_insert_rowid();
            """, ("$game", profileId), ("$ss", start.SessionId), ("$sq", start.Sequence), ("$so", start.Offset),
            ("$es", end.SessionId), ("$eq", end.Sequence), ("$eo", end.Offset));
        var id = (long)(await insert.ExecuteScalarAsync())!;
        await BumpScenarioMaterialRevisionAsync(connection, transaction, profileId);
        await transaction.CommitAsync();
        return id;
    }

    private static async Task ValidateScenarioFlowPositionAsync(SqliteConnection connection, SqliteTransaction transaction,
        long profileId, CapturePosition position, bool end)
    {
        if (await CaptureOwnerAsync(connection, transaction, position.SessionId) != profileId)
            throw new ArgumentException("このゲームの出現位置を指定してください。");
        await using var query = CaptureCommand(connection, transaction, """
            SELECT e.RawText FROM CaptureEvents e WHERE e.SessionId=$session AND e.ReceiveSequence=$sequence
            AND EXISTS(SELECT 1 FROM CaptureItems i WHERE i.SessionId=e.SessionId AND i.ReceiveSequence=e.ReceiveSequence)
            """, ("$session", position.SessionId), ("$sequence", position.Sequence));
        if (await query.ExecuteScalarAsync() is not string raw || position.Offset < 0
            || position.Offset > raw.Length || (!end && position.Offset == raw.Length))
            throw new ArgumentException("保存されている本文の位置を指定してください。");
        if (position.Offset > 0 && position.Offset < raw.Length)
            ScenarioTextProcessor.ValidateBoundaries(raw, [position.Offset]);
    }
}
