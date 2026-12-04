using GameLauncherWithGit.Application.Models;
using Microsoft.Data.Sqlite;

namespace GameLauncherWithGit.Infrastructure.Services;

public sealed partial class SqliteGameLibraryStore
{
    private static async Task WriteFlowAsync(SqliteConnection connection, SqliteTransaction tx, long game,
        ScenarioRangeFlowGraph graph, ScenarioRangeFlowGraph? previous, CancellationToken token)
    {
        var version = graph.Version!;
        var ranges = (await ReadCaptureRangesAsync(connection, tx, game)).ToDictionary(range => range.Id);
        var membership = graph.Charts.SelectMany((chart, order) => chart.NodeIds.Select((id, member) =>
            (Box: id, Chart: chart.Id, Order: order, Member: member))).ToDictionary(x => x.Box);
        await using var versionRow = CaptureCommand(connection, tx, """
            INSERT INTO ScenarioFlowVersions(CaptureGameId,Revision,MatchingRevision,Edit,LastRangeId) VALUES($game,$revision,$matching,$edit,$lastRange)
            ON CONFLICT(CaptureGameId) DO UPDATE SET Revision=excluded.Revision,MatchingRevision=excluded.MatchingRevision,
                Edit=excluded.Edit,LastRangeId=excluded.LastRangeId;
            """, ("$game", game), ("$revision", version.Observation.Revision), ("$matching", version.Observation.MatchingRevision),
            ("$edit", version.Edit), ("$lastRange", graph.LastRangeId));
        await versionRow.ExecuteNonQueryAsync(token);

        var existing = previous?.Nodes.ToDictionary(node => node.Id) ?? [];
        foreach (var removed in existing.Keys.Except(membership.Keys))
        {
            await using var delete = CaptureCommand(connection, tx,
                "DELETE FROM ScenarioFlowBoxes WHERE CaptureGameId=$game AND Id=$id", ("$game", game), ("$id", removed));
            await delete.ExecuteNonQueryAsync(token);
        }
        foreach (var (node, order) in graph.Nodes.Select((node, index) => (node, index)))
        {
            var span = new ScenarioRangeFlowSource(node.Start, node.End);
            var sources = node.Sources.ToList();
            var primary = sources.IndexOf(span);
            var range = node.SavedRangeId is { } id ? ranges.GetValueOrDefault(id) : null;
            // A merged box keeps each run's original spans so editing an input range cannot change the saved result.
            var reference = node.ReferencesRange;
            if (reference && range is null)
                throw new InvalidOperationException("フローが更新されました。読み込み直してから保存してください。");
            var chart = membership[node.Id];
            if (existing.TryGetValue(node.Id, out var old) &&
                old.ReferencesRange == reference && old.SavedRangeId == node.SavedRangeId && (reference || old.Name == node.Name) &&
                old.Start == span.Start && old.End == span.End && old.Sources.SequenceEqual(sources))
            {
                await using var orderBox = CaptureCommand(connection, tx, """
                    UPDATE ScenarioFlowBoxes SET Ordinal=$order,ChartId=$chart,ChartOrdinal=$chartOrder,MemberOrdinal=$member
                    WHERE CaptureGameId=$game AND Id=$id AND (Ordinal,ChartId,ChartOrdinal,MemberOrdinal)<>($order,$chart,$chartOrder,$member)
                    """, ("$game", game), ("$id", node.Id), ("$order", order), ("$chart", chart.Chart),
                    ("$chartOrder", chart.Order), ("$member", chart.Member));
                await orderBox.ExecuteNonQueryAsync(token);
                continue;
            }
            await using var box = CaptureCommand(connection, tx, """
                INSERT INTO ScenarioFlowBoxes(CaptureGameId,Id,Ordinal,ChartId,ChartOrdinal,MemberOrdinal,
                    RangeId,SourceRangeId,Name,PrimaryOrdinal)
                VALUES($game,$id,$order,$chart,$chartOrder,$member,$range,$origin,$name,$primary)
                ON CONFLICT(CaptureGameId,Id) DO UPDATE SET Ordinal=$order,ChartId=$chart,ChartOrdinal=$chartOrder,
                    MemberOrdinal=$member,RangeId=$range,SourceRangeId=$origin,Name=$name,PrimaryOrdinal=$primary;
                DELETE FROM ScenarioFlowSources WHERE CaptureGameId=$game AND BoxId=$id;
                """, ("$game", game), ("$id", node.Id), ("$order", order), ("$chart", chart.Chart),
                ("$chartOrder", chart.Order), ("$member", chart.Member), ("$range", reference ? range!.Id : (long?)null),
                ("$origin", reference ? null : node.SavedRangeId), ("$name", reference ? null : node.Name),
                ("$primary", primary));
            await box.ExecuteNonQueryAsync(token);

            // -1 is the representative interval when it isn't an explicit occurrence in Sources.
            for (var i = primary < 0 ? -1 : 0; i < sources.Count; i++)
            {
                if (reference && i == primary && range!.Start == span.Start && range.End == span.End) continue;
                var source = i < 0 ? span : sources[i];
                await using var add = CaptureCommand(connection, tx, """
                    INSERT INTO ScenarioFlowSources(CaptureGameId,BoxId,Ordinal,StartSessionId,StartSequence,StartOffset,
                        EndSessionId,EndSequence,EndOffset) VALUES($game,$id,$order,$ss,$sq,$so,$es,$eq,$eo)
                    """, ("$game", game), ("$id", node.Id), ("$order", i), ("$ss", source.Start.SessionId),
                    ("$sq", source.Start.Sequence), ("$so", source.Start.Offset), ("$es", source.End.SessionId),
                    ("$eq", source.End.Sequence), ("$eo", source.End.Offset));
                await add.ExecuteNonQueryAsync(token);
            }
        }
        foreach (var id in graph.ReplacedBoxIds.Except(previous?.ReplacedBoxIds ?? []))
        {
            await using var replaced = CaptureCommand(connection, tx,
                "INSERT INTO ScenarioFlowReplacements(CaptureGameId,BoxId) VALUES($game,$id)", ("$game", game), ("$id", id));
            await replaced.ExecuteNonQueryAsync(token);
        }
        foreach (var edge in (previous?.Edges ?? []).Except(graph.Edges))
        {
            await using var delete = CaptureCommand(connection, tx, """
                DELETE FROM ScenarioFlowConnections WHERE CaptureGameId=$game AND FromId=$from AND ToId=$to
                """, ("$game", game), ("$from", edge.FromId), ("$to", edge.ToId));
            await delete.ExecuteNonQueryAsync(token);
        }
        for (var i = 0; i < graph.Edges.Count; i++)
        {
            var edge = graph.Edges[i];
            await using var connect = CaptureCommand(connection, tx, """
                INSERT INTO ScenarioFlowConnections(CaptureGameId,FromId,ToId,Ordinal) VALUES($game,$from,$to,$order)
                ON CONFLICT(CaptureGameId,FromId,ToId) DO UPDATE SET Ordinal=$order WHERE Ordinal<>$order
                """, ("$game", game), ("$from", edge.FromId), ("$to", edge.ToId), ("$order", i));
            await connect.ExecuteNonQueryAsync(token);
        }
    }

    private static async Task<ScenarioRangeFlowGraph?> ReadSavedDiagramAsync(SqliteConnection connection, SqliteTransaction tx, long game)
    {
        ScenarioRangeFlowVersion version;
        long lastRange;
        await using (var state = CaptureCommand(connection, tx,
            "SELECT Revision,MatchingRevision,Edit,LastRangeId FROM ScenarioFlowVersions WHERE CaptureGameId=$game", ("$game", game)))
        await using (var row = await state.ExecuteReaderAsync())
        {
            if (!await row.ReadAsync()) return null;
            version = new(new(game, row.GetInt64(0), row.GetInt64(1)), row.GetInt64(2));
            lastRange = row.GetInt64(3);
        }

        var ranges = (await ReadCaptureRangesAsync(connection, tx, game)).ToDictionary(range => range.Id);
        var sources = new Dictionary<string, SortedDictionary<int, ScenarioRangeFlowSource>>();
        await using (var query = CaptureCommand(connection, tx, """
            SELECT BoxId,Ordinal,StartSessionId,StartSequence,StartOffset,EndSessionId,EndSequence,EndOffset
            FROM ScenarioFlowSources WHERE CaptureGameId=$game
            """, ("$game", game)))
        await using (var row = await query.ExecuteReaderAsync())
            while (await row.ReadAsync())
            {
                var box = row.GetString(0);
                if (!sources.TryGetValue(box, out var spans)) sources.Add(box, spans = []);
                spans.Add(row.GetInt32(1), new(new(row.GetInt64(2), row.GetInt64(3), row.GetInt32(4)),
                    new(row.GetInt64(5), row.GetInt64(6), row.GetInt32(7))));
            }

        var nodes = new List<ScenarioRangeFlowNode>();
        var membership = new List<(int Order, string Chart, int Member, string Id)>();
        await using (var query = CaptureCommand(connection, tx, """
            SELECT Id,RangeId,SourceRangeId,Name,PrimaryOrdinal,ChartOrdinal,ChartId,MemberOrdinal
            FROM ScenarioFlowBoxes WHERE CaptureGameId=$game ORDER BY Ordinal
            """, ("$game", game)))
        await using (var row = await query.ExecuteReaderAsync())
            while (await row.ReadAsync())
            {
                var id = row.GetString(0);
                var spans = sources.GetValueOrDefault(id) ?? [];
                var primary = row.GetInt32(4);
                var range = row.IsDBNull(1) ? null : ranges[row.GetInt64(1)];
                if (range is not null) spans.TryAdd(primary, new(range.Start, range.End));
                var source = spans[primary];
                spans.Remove(-1);
                nodes.Add(new(id, range?.Name ?? row.GetString(3),
                    range?.Id ?? (row.IsDBNull(2) ? null : row.GetInt64(2)), source.Start, source.End)
                {
                    Sources = spans.Values.ToArray(), FixedSource = !row.IsDBNull(2)
                });
                membership.Add((row.GetInt32(5), row.GetString(6), row.GetInt32(7), id));
            }
        var charts = membership.OrderBy(x => x.Order).GroupBy(x => x.Chart)
            .Select(chart => new ScenarioRangeFlowChart(chart.Key, chart.OrderBy(x => x.Member).Select(x => x.Id).ToArray())).ToArray();
        var replaced = new HashSet<string>();
        await using (var query = CaptureCommand(connection, tx,
            "SELECT BoxId FROM ScenarioFlowReplacements WHERE CaptureGameId=$game", ("$game", game)))
        await using (var row = await query.ExecuteReaderAsync())
            while (await row.ReadAsync()) replaced.Add(row.GetString(0));
        var edges = new List<ScenarioRangeFlowEdge>();
        await using (var query = CaptureCommand(connection, tx, """
            SELECT FromId,ToId FROM ScenarioFlowConnections WHERE CaptureGameId=$game ORDER BY Ordinal
            """, ("$game", game)))
        await using (var row = await query.ExecuteReaderAsync())
            while (await row.ReadAsync()) edges.Add(new(row.GetString(0), row.GetString(1)));
        return new(charts, nodes, edges) { Version = version, ReplacedBoxIds = replaced, LastRangeId = lastRange };
    }
}
