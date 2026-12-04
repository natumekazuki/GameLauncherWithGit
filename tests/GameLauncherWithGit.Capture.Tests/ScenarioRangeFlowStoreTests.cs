using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Application.Services;
using GameLauncherWithGit.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using Xunit;

namespace GameLauncherWithGit.Capture.Tests;

public sealed class ScenarioRangeFlowStoreTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Environment.GetEnvironmentVariable("SCENARIO_TEST_ROOT") ?? Path.GetTempPath(),
        "range-flow-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_directory, "synthetic.db");
    private SqliteGameLibraryStore _store = default!;
    private static readonly CaptureSource Source = new(1, 2, 3, 0, "synthetic", "body");
    private static readonly DateTimeOffset Time = new(2026, 11, 28, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Opens only this test's SQLite database.</summary>
    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _store = new(NullLogger<SqliteGameLibraryStore>.Instance, Database);
        return Task.CompletedTask;
    }

    /// <summary>Stops the matching worker before cleaning up the test database.</summary>
    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();
        using var pool = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Database, Mode = SqliteOpenMode.ReadWriteCreate, ForeignKeys = true }.ToString());
        SqliteConnection.ClearPool(pool);
        Directory.Delete(_directory, recursive: true);
    }

    /// <summary>An unsaved range has the same clipped search, filtering, and exclusive cursor semantics as existing history.</summary>
    [Fact]
    public async Task TemporaryRangeClipsUnicodeBeforeFilteringAndPaging()
    {
        var recordId = await CreateRecordAsync("synthetic");
        const string before = "外側🌱", after = "🌎外側";
        var session = await AppendTraceAsync(recordId, [before + "inside-first", "inside-middle", "inside-last" + after]);
        var originals = await _store.GetGameCaptureItemsAsync(recordId);
        var dialogue = Assert.Single(await _store.GetCaptureLabelsAsync(recordId), item => item.Kind == CaptureKind.Dialogue);
        await _store.SetCaptureLabelsAsync(session, originals.Select(x => x.Id).ToArray(), dialogue.Id);
        await _store.SetCaptureSpeakerAsync(session, originals[0].Id, "Alice");
        await _store.SetCaptureSpeakerAsync(session, originals[1].Id, "Bob");
        await _store.SetCaptureSpeakerAsync(session, originals[2].Id, "Alice");
        var interval = new CaptureRangeSelection(recordId, new(session, 1, before.Length), new(session, 3, "inside-last".Length));

        var last = Assert.Single(await _store.GetGameCaptureItemsAsync(recordId,
            latest: true, limit: 1, textSearch: " INSIDE ", speakerSearch: "alice", kind: CaptureKind.Dialogue, interval: interval));
        Assert.Equal("inside-last", last.Text);
        Assert.Equal(interval.End, last.EndPosition);
        var first = Assert.Single(await _store.GetGameCaptureItemsAsync(recordId,
            latest: true, before: last.StartPosition, limit: 1, labelId: dialogue.Id, textSearch: "inside", speakerSearch: "Alice", interval: interval));
        Assert.Equal("inside-first", first.Text);
        Assert.Equal(originals[0].Id, first.Id);
        Assert.Equal(interval.Start, first.StartPosition);
        Assert.Empty(await _store.GetGameCaptureItemsAsync(recordId, latest: true, before: first.StartPosition, interval: interval));
        Assert.Empty(await _store.GetGameCaptureItemsAsync(recordId, textSearch: "外側", interval: interval));
        Assert.Empty(await _store.GetGameCaptureItemsAsync(recordId, unclassifiedOnly: true, interval: interval));
        Assert.Equal(last.Id, Assert.Single(await _store.GetGameCaptureItemsAsync(recordId,
            limit: 1, offset: 1, speakerSearch: "Alice", interval: interval)).Id);
        Assert.Empty(await _store.GetCaptureRangesAsync(recordId));
    }

    /// <summary>A branch or syntactically invalid bounds cannot be used as a read token for this record.</summary>
    [Fact]
    public async Task TemporaryRangeRejectsForeignReversedAndInvalidPositions()
    {
        var profile = await CreateRecordAsync("synthetic");
        var record = await _store.GetOrCreateBranchRecordIdAsync(profile, "local/synthetic", "refs/heads/current");
        var other = await _store.GetOrCreateBranchRecordIdAsync(profile, "local/synthetic", "refs/heads/other");
        var session = await AppendTraceAsync(record, ["🌱あ"]);
        var otherSession = await AppendTraceAsync(other, ["🌱他"]);
        var start = new CapturePosition(session, 1, 0);
        var end = new CapturePosition(session, 1, 3);
        var legitimate = new CaptureRangeSelection(record, start, end);
        var saved = await _store.SaveCaptureRangeAsync(record, "保存済み", start, end);
        await Assert.ThrowsAsync<ArgumentException>(() => _store.GetGameCaptureItemsAsync(record, rangeId: saved, interval: legitimate));
        await Assert.ThrowsAsync<ArgumentException>(() => _store.GetGameCaptureItemsAsync(other, interval: legitimate));
        foreach (var bad in new[]
        {
            legitimate with { End = end with { SessionId = otherSession } },
            legitimate with { Start = end, End = start },
            legitimate with { End = start },
            legitimate with { Start = start with { Offset = 1 } },
            legitimate with { Start = start with { Offset = -1 } },
            legitimate with { End = end with { Offset = 4 } },
            legitimate with { End = end with { Sequence = 9 } }
        })
            await Assert.ThrowsAsync<ArgumentException>(() => _store.GetGameCaptureItemsAsync(record, interval: bad));
        Assert.Single(await _store.GetGameCaptureItemsAsync(record, interval: legitimate));
        Assert.Single(await _store.GetCaptureRangesAsync(record));
    }

    /// <summary>The real material snapshot exposes enough confirmed correspondence to derive branch and join range edges.</summary>
    [Fact]
    public async Task RealMatchingSnapshotProjectsSavedOpeningAndEndingAcrossTwoVisits()
    {
        var record = await CreateRecordAsync("synthetic");
        string[] opening = ["放課後の教室には夕焼けが差し込んでいた。", "窓辺に立つ彼女を見つめていた。", "言いかけた言葉を飲み込んだ。"];
        string[] ending = ["翌朝の登校。いつもの通学路を歩く。", "校門の前に友人の姿を見つけた。", "教室の扉を開けて挨拶を交わした。"];
        const string choiceA = "教室に残る", choiceB = "美咲を追う";
        var first = await AppendTraceAsync(record, [.. opening, choiceA, .. ending]);
        var second = await AppendTraceAsync(record, [.. opening, choiceB, .. ending]);
        var open = await _store.SaveCaptureRangeAsync(record, "序章", new(first, 1, 0), new(first, 3, opening[^1].Length));
        var left = await _store.SaveCaptureRangeAsync(record, "分岐", new(first, 4, 0), new(first, 4, choiceA.Length));
        var right = await _store.SaveCaptureRangeAsync(record, "分岐", new(second, 4, 0), new(second, 4, choiceB.Length));
        var close = await _store.SaveCaptureRangeAsync(record, "再会", new(first, 5, 0), new(first, 7, ending[^1].Length));
        var snapshot = await _store.GetScenarioMaterialAsync(record, new());
        var projected = ScenarioRangeFlowProjector.Build(snapshot);

        Assert.True(snapshot.MatchingComplete);
        Assert.Single(projected.Charts);
        Assert.Equal(4, projected.Nodes.Count);
        var byRange = projected.Nodes.ToDictionary(n => n.SavedRangeId!.Value, n => n.Id);
        Assert.Equal(new HashSet<ScenarioRangeFlowEdge>
        {
            new(byRange[open], byRange[left]), new(byRange[open], byRange[right]),
            new(byRange[left], byRange[close]), new(byRange[right], byRange[close])
        }, projected.Edges.ToHashSet());
        Assert.Equal(4, (await _store.GetCaptureRangesAsync(record)).Count);
    }

    /// <summary>Deleting all source events leaves a saved range selectable through its existing saved-range query.</summary>
    [Fact]
    public async Task RealSnapshotRetainsAnExplicitRangeAfterDeletingAllItsText()
    {
        var record = await CreateRecordAsync("synthetic");
        var session = await AppendTraceAsync(record, ["本文"]);
        var start = new CapturePosition(session, 1, 0);
        var end = new CapturePosition(session, 1, 2);
        var range = await _store.SaveCaptureRangeAsync(record, "保存した名前", start, end);
        var before = ScenarioRangeFlowProjector.Build(await _store.GetScenarioMaterialAsync(record, new()));
        await _store.DeleteCaptureEventsAsync(record, [new(session, 1)]);
        var snapshot = await _store.GetScenarioMaterialAsync(record, new());
        var after = ScenarioRangeFlowProjector.Build(snapshot);

        Assert.Empty(Assert.Single(snapshot.Ranges).Spans);
        Assert.Equal(Assert.Single(before.Nodes), Assert.Single(after.Nodes));
        Assert.Empty(after.Edges);
        Assert.Empty(await _store.GetGameCaptureItemsAsync(record, rangeId: range));
    }

    [Fact]
    public async Task ClearingHistoryRemovesOnlyThatRecordsSavedDiagram()
    {
        async Task<long> SaveDiagramAsync(string game)
        {
            var record = await CreateRecordAsync(game);
            var session = await AppendTraceAsync(record, ["前半の本文", "後半の本文"]);
            await _store.SaveCaptureRangeAsync(record, "前半", new(session, 1, 0), new(session, 1, 5));
            var material = await _store.GetScenarioMaterialAsync(record, new());
            var graph = await _store.ReadScenarioFlowDiagramAsync(material);
            Assert.Equal(2, graph.Nodes.Count);
            Assert.Single(graph.Edges);
            await _store.SaveScenarioFlowDiagramAsync(record, graph);
            return record;
        }

        var clearedRecord = await SaveDiagramAsync("cleared");
        var keptRecord = await SaveDiagramAsync("kept");
        await _store.ClearCaptureHistoryAsync(clearedRecord);

        await using var reopened = new SqliteGameLibraryStore(NullLogger<SqliteGameLibraryStore>.Instance, Database);
        var cleared = await reopened.ReadScenarioFlowDiagramAsync(await reopened.GetScenarioMaterialAsync(clearedRecord, new()));
        Assert.Empty(cleared.Charts);
        Assert.Empty(cleared.Nodes);
        Assert.Empty(cleared.Edges);
        var kept = await reopened.ReadScenarioFlowDiagramAsync(await reopened.GetScenarioMaterialAsync(keptRecord, new()));
        Assert.Equal(1, kept.Version!.Edit);
        Assert.Equal(2, kept.Nodes.Count);
        Assert.Single(kept.Edges);
    }

    [Fact]
    public async Task SavedDiagramDropsOnlySelectedEdgeAndNewObservationCanRestoreIt()
    {
        var record = await CreateRecordAsync("diagram");
        string[] left = ["合成された物語のはじまりを少しずつ読んだ。", "次の場面に進む前に古い地図を広げた。", "窓を開けると曇り空が見えた。"];
        string[] right = ["石造りの廊下の奥に誰かの足音が聞こえた。", "かばんから大切な鍵を取り出してみた。", "向こうの戸を開けると不思議な部屋だった。"];
        var session = await AppendTraceAsync(record, [.. left, .. right]);
        await _store.SaveCaptureRangeAsync(record, "前半", new(session, 1, 0), new(session, 3, left[^1].Length));
        await _store.SaveCaptureRangeAsync(record, "後半", new(session, 4, 0), new(session, 6, right[^1].Length));
        var material = await _store.GetScenarioMaterialAsync(record, new());
        var diagram = await _store.ReadScenarioFlowDiagramAsync(material);
        var originalEdge = Assert.Single(diagram.Edges);
        var reversed = ScenarioRangeFlowEdits.Connect(diagram with { Edges = [] }, originalEdge.ToId, originalEdge.FromId);
        await _store.SaveScenarioFlowDiagramAsync(record, reversed);

        await using var reopened = new SqliteGameLibraryStore(NullLogger<SqliteGameLibraryStore>.Instance, Database);
        var current = await reopened.ReadScenarioFlowDiagramAsync(await reopened.GetScenarioMaterialAsync(record, new()));
        var manual = Assert.Single(current.Edges);
        Assert.Equal(new ScenarioRangeFlowEdge(originalEdge.ToId, originalEdge.FromId), manual);
        Assert.Equal(diagram.Nodes.Select(node => node.Id), current.Nodes.Select(node => node.Id));
        Assert.Equal(2, (await reopened.GetCaptureRangesAsync(record)).Count);
        Assert.Equal(6, (await reopened.GetGameCaptureItemsAsync(record)).Count);
        Assert.Single(ScenarioRangeFlowProjector.Build(material).Edges);

        await AppendTraceAsync(record, [.. left, .. right]);
        var refreshed = await reopened.ReadScenarioFlowDiagramAsync(await reopened.GetScenarioMaterialAsync(record, new()));
        Assert.Contains(originalEdge, refreshed.Edges);
        Assert.Contains(manual, refreshed.Edges);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReopeningMergedFlowPreservesAllSourcesAndSavedConnections(bool fromPreview12)
    {
        var record = await CreateRecordAsync("merge");
        var label = "森へ向かう";
        string[] start = ["朝になって目印のある大きな道に向かった。", "かばんの荷物を確認してから歩き出した。", "通りの角に差し掛かると声が聞こえた。"];
        string[] end = ["丘の上で同じ友人と再会することになった。", "二人は休んでから景色を見に行くことにした。", "沈む夕日を見つめながら旅の話を続けた。"];
        var one = await AppendTraceAsync(record, [.. start, "赤い道", "赤い橋", .. end]);
        var two = await AppendTraceAsync(record, [.. start, label, "木の橋", .. end]);
        var three = await AppendTraceAsync(record, [.. start, label, "石の橋", .. end]);
        var four = await AppendTraceAsync(record, ["別の日", "終わり"]);
        var plain = await _store.SaveCaptureRangeAsync(record, "道", new(four, 1, 0), new(four, 2, 3), ["終章"]);
        var cut = await AppendTraceAsync(record, ["出発", "到着"]);
        var split = await _store.SaveCaptureRangeAsync(record, "道", new(cut, 1, 0), new(cut, 2, 2));
        await _store.SetScenarioFlowCutAsync(record, new(cut, 2, 0));
        foreach (var session in new[] { one, two, three })
            await _store.SaveCaptureRangeAsync(record, "道", new(session, 1, 0), new(session, 8, end[^1].Length), ["分岐"]);
        var spoken = Assert.Single(await _store.GetCaptureItemsAsync(one), item => item.Sequence == 4);
        var dialogue = Assert.Single(await _store.GetCaptureLabelsAsync(record), item => item.Kind == CaptureKind.Dialogue);
        await _store.SetCaptureLabelsAsync(one, [spoken.Id], dialogue.Id);
        await _store.SetCaptureSpeakerAsync(one, spoken.Id, "葵");
        var shot = await _store.SaveScreenshotAsync(new(record, new(two, 4)), new(1, 1, new string('c', 64), [1]), Time);
        var otherShot = await _store.SaveScreenshotAsync(new(record, new(three, 4)), new(1, 1, new string('d', 64), [2]), Time);
        var material = await _store.GetScenarioMaterialAsync(record, new());
        var diagram = await _store.ReadScenarioFlowDiagramAsync(material);
        var bySession = diagram.Nodes.Where(node => node.Start.SessionId != cut).ToDictionary(node => node.Start.SessionId);
        Assert.Equal(2, diagram.Nodes.Count(node => node.SavedRangeId == split));
        var preview = await ScenarioRangeFlowMerger.BuildAsync(_store, record, diagram,
            new([bySession[one].Id, bySession[two].Id], [bySession[three].Id]));
        var shared = Assert.Single(preview.Nodes, node => node.Start.Sequence == 4 && node.Sources.Count == 2);
        var page = await ScenarioFlowRangeReader.ReadAsync(_store, _store, record, shared, 0);
        Assert.Equal(new[] { label, label }, page.Items.Select(item => item.Text));
        Assert.Equal(new[] { two, three }, page.Items.Select(item => item.SessionId));
        var attachments = page.Attachments.ToDictionary(a => a.Event, a => Assert.Single(a.Images).ImageId);
        Assert.Equal(shot.ImageId, attachments[new(two, 4)]);
        Assert.Equal(otherShot.ImageId, attachments[new(three, 4)]);
        Assert.Equal(2, preview.Edges.Count(edge => edge.FromId == shared.Id));
        var reunion = Assert.Single(preview.Nodes, node => node.Start.Sequence == 6);
        Assert.Equal(3, preview.Edges.Count(edge => edge.ToId == reunion.Id));
        Assert.Equal(3, reunion.Sources.Count);

        var original = await _store.GetGameCaptureItemsAsync(record);
        var ranges = await _store.GetCaptureRangesAsync(record);
        var joined = ScenarioRangeFlowEdits.Connect(preview, reunion.Id, bySession[four].Id);
        var saved = joined with { Edges = joined.Edges.Skip(1).ToArray() };
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var oldStart = new CapturePosition(cut, 2, 1);
        var historical = new ScenarioRangeFlowNode($"range:{split}/{cut}:2:1", "以前の区切り", split, oldStart, new(cut, 2, 2))
            { Sources = [new(oldStart, new(cut, 2, 2))] };
        if (fromPreview12)
        {
            var last = saved.Charts[^1];
            saved = saved with { Version = saved.Version! with { Edit = 7 }, Nodes = [.. saved.Nodes, historical],
                Charts = [.. saved.Charts.SkipLast(1), last with { NodeIds = [.. last.NodeIds, historical.Id] }] };
            await WritePreview12DiagramAsync(record, saved);
        }
        else saved = await _store.SaveScenarioFlowDiagramAsync(record, saved);

        for (var open = 0; open < 2; open++)
        {
            await using var store = new SqliteGameLibraryStore(NullLogger<SqliteGameLibraryStore>.Instance, Database);
            var graph = await store.ReadScenarioFlowDiagramAsync(await store.GetScenarioMaterialAsync(record, new()));
            Assert.Equal(JsonSerializer.Serialize(saved, json), JsonSerializer.Serialize(graph, json));
            Assert.Equal(JsonSerializer.Serialize(ranges, json), JsonSerializer.Serialize(await store.GetCaptureRangesAsync(record), json));
            Assert.Equal(original, await store.GetGameCaptureItemsAsync(record));
            var body = await ScenarioFlowRangeReader.ReadAsync(store, store, record, graph.Nodes.Single(n => n.Id == shared.Id), 0);
            Assert.Equal(page.Items, body.Items);
            var part = graph.Nodes.Single(n => n.SavedRangeId == split && n.Start == new CapturePosition(cut, 2, 0));
            var arrival = await ScenarioFlowRangeReader.ReadAsync(store, store, record, part, 0);
            Assert.Equal("到着", Assert.Single(arrival.Items).Text);
            Assert.Equal(attachments, body.Attachments.ToDictionary(a => a.Event, a => Assert.Single(a.Images).ImageId));
            Assert.Equal(new byte[] { 1 }, await store.ReadEventScreenshotPngAsync(record, new(two, 4), shot.ImageId));
            Assert.Equal(new byte[] { 2 }, await store.ReadEventScreenshotPngAsync(record, new(three, 4), otherShot.ImageId));
            if (open == 0)
                saved = await store.SaveScenarioFlowDiagramAsync(record, ScenarioRangeFlowEdits.Connect(graph, bySession[four].Id, reunion.Id));
        }

        await using var edited = new SqliteGameLibraryStore(NullLogger<SqliteGameLibraryStore>.Instance, Database);
        await edited.UpdateCaptureRangeAsync(record, plain, "庭", ["終章"], new(record, new(four, 1, 1), new(four, 2, 2)));
        var updated = await edited.ReadScenarioFlowDiagramAsync(await edited.GetScenarioMaterialAsync(record, new()));
        var changed = Assert.Single(updated.Nodes, n => n.SavedRangeId == plain);
        Assert.Equal(("庭", new CapturePosition(four, 1, 1), new CapturePosition(four, 2, 2)), (changed.Name, changed.Start, changed.End));
        Assert.Contains(new ScenarioRangeFlowEdge(reunion.Id, changed.Id), updated.Edges);
        Assert.All((await edited.GetCaptureRangesAsync(record)).Where(r => r.Id != plain), r => Assert.Equal("道", r.Name));
        await edited.UpdateCaptureRangeAsync(record, split, "旅路", []);
        var renamed = await edited.ReadScenarioFlowDiagramAsync(await edited.GetScenarioMaterialAsync(record, new()));
        var parts = renamed.Nodes.Where(n => n.SavedRangeId == split && n.Id != historical.Id).OrderBy(n => n.Start).ToArray();
        Assert.Equal(new[] { "旅路", "旅路" }, parts.Select(n => n.Name));
        var linked = ScenarioRangeFlowEdits.Connect(renamed, reunion.Id, parts[0].Id);
        await edited.SaveScenarioFlowDiagramAsync(record, ScenarioRangeFlowEdits.Connect(linked, parts[1].Id, changed.Id));
        await edited.UpdateCaptureRangeAsync(record, split, "旅路", [], new(record, new(cut, 1, 1), new(cut, 2, 1)));
        var shortened = await edited.ReadScenarioFlowDiagramAsync(await edited.GetScenarioMaterialAsync(record, new()));
        parts = shortened.Nodes.Where(n => n.SavedRangeId == split && n.Id != historical.Id).OrderBy(n => n.Start).ToArray();
        Assert.Equal(2, parts.Length);
        Assert.Contains(new ScenarioRangeFlowEdge(reunion.Id, parts[0].Id), shortened.Edges);
        Assert.Contains(new ScenarioRangeFlowEdge(parts[1].Id, changed.Id), shortened.Edges);
        Assert.Equal("発", Assert.Single((await ScenarioFlowRangeReader.ReadAsync(edited, edited, record, parts[0], 0)).Items).Text);
        Assert.Equal("到", Assert.Single((await ScenarioFlowRangeReader.ReadAsync(edited, edited, record, parts[1], 0)).Items).Text);
        await edited.SaveScenarioFlowDiagramAsync(record, shortened);
        await edited.UpdateCaptureRangeAsync(record, split, "旅路", [], new(record, new(cut, 1, 1), new(cut, 1, 2)));
        var collapsed = await edited.ReadScenarioFlowDiagramAsync(await edited.GetScenarioMaterialAsync(record, new()));
        var lastPart = Assert.Single(collapsed.Nodes, n => n.SavedRangeId == split && n.Id != historical.Id);
        Assert.Contains(new ScenarioRangeFlowEdge(reunion.Id, lastPart.Id), collapsed.Edges);
        Assert.DoesNotContain(new ScenarioRangeFlowEdge(lastPart.Id, changed.Id), collapsed.Edges);
        await edited.UpdateCaptureRangeAsync(record, split, "旅路", [], new(record, new(cut, 1, 1), new(cut, 2, 1)));
        var expanded = await edited.ReadScenarioFlowDiagramAsync(await edited.GetScenarioMaterialAsync(record, new()));
        parts = expanded.Nodes.Where(n => n.SavedRangeId == split && n.Id != historical.Id).OrderBy(n => n.Start).ToArray();
        Assert.Equal(2, parts.Length);
        Assert.Contains(new ScenarioRangeFlowEdge(reunion.Id, parts[0].Id), expanded.Edges);
        Assert.DoesNotContain(new ScenarioRangeFlowEdge(parts[1].Id, changed.Id), expanded.Edges);
        await edited.DeleteCaptureRangeAsync(record, split);
        var removed = await edited.ReadScenarioFlowDiagramAsync(await edited.GetScenarioMaterialAsync(record, new()));
        Assert.DoesNotContain(removed.Nodes, n => n.SavedRangeId == split && n.Id != historical.Id);
        Assert.DoesNotContain(removed.Edges, e => parts.Any(p => e.FromId == p.Id || e.ToId == p.Id));
        if (fromPreview12)
        {
            var fixedPart = Assert.Single(removed.Nodes, n => n.Id == historical.Id);
            Assert.Equal(historical.Name, fixedPart.Name);
            Assert.Equal(historical.Sources, fixedPart.Sources);
            Assert.Equal("着", Assert.Single((await ScenarioFlowRangeReader.ReadAsync(edited, edited, record, fixedPart, 0)).Items).Text);
        }
        if (!fromPreview12)
        {
            await edited.UpdateCaptureRangeAsync(record, bySession[one].SavedRangeId!.Value, "元の道", ["分岐"],
                new(record, new(one, 0, 0), new(one, 8, end[^1].Length)));
            var moved = await edited.ReadScenarioFlowDiagramAsync(await edited.GetScenarioMaterialAsync(record, new()));
            Assert.DoesNotContain(moved.Nodes, node => node.Id == bySession[one].Id);
            Assert.Equal(reunion.Sources, moved.Nodes.Single(node => node.Id == reunion.Id).Sources);
        }
        await edited.DeleteCaptureRangeAsync(record, plain);
        await edited.DeleteCaptureRangeAsync(record, bySession[two].SavedRangeId!.Value);
        var added = await edited.SaveCaptureRangeAsync(record, "森の入口", new(two, 4, 0), new(two, 4, label.Length));
        await edited.DeleteCaptureEventsAsync(record, [new(two, 6)]);
        var remaining = await edited.ReadScenarioFlowDiagramAsync(await edited.GetScenarioMaterialAsync(record, new()));
        Assert.Contains(remaining.Nodes, n => n.SavedRangeId == added && n.Name == "森の入口");
        Assert.DoesNotContain(remaining.Nodes, n => n.Id == changed.Id);
        Assert.DoesNotContain(remaining.Edges, e => e.ToId == changed.Id || e.FromId == changed.Id);
        var common = Assert.Single(remaining.Nodes, node => node.Id == reunion.Id);
        Assert.Equal(reunion.Sources, common.Sources);
        var survivors = await ScenarioFlowRangeReader.ReadAsync(edited, edited, record, common, 0);
        Assert.Equal(8, survivors.Items.Count);
        Assert.DoesNotContain(survivors.Items, row => row.SessionId == two && row.Sequence == 6);
    }

    [Fact]
    public async Task TextComparisonUsesTheWholeClippedBodyOfEachRange()
    {
        var record = await CreateRecordAsync("numbering");
        var a = await AppendTraceAsync(record, ["左🌱駅へ", "橋を渡る右"]);
        var b = await AppendTraceAsync(record, ["先🌱駅へ", "橋を渡る先"]);
        var c = await AppendTraceAsync(record, ["先🌱駅へ", "丘を越える"]);
        foreach (var session in new[] { a, b, c })
            await _store.SaveCaptureRangeAsync(record, "駅前", new(session, 1, 1), new(session, 2, "橋を渡る".Length));

        var material = await _store.GetScenarioMaterialAsync(record, new());
        var graph = await _store.ReadScenarioFlowDiagramAsync(material);
        var nodes = graph.Nodes.Where(node => node.SavedRangeId is not null).ToDictionary(node => node.Start.SessionId);
        var read = ScenarioFlowRangeReader.CreateTextReader(material);
        Assert.Equal(new[] { "🌱駅へ", "橋を渡る" }, read(nodes[a]));
        Assert.Equal(read(nodes[a]), read(nodes[b]));
        Assert.Equal(new[] { "🌱駅へ", "丘を越え" }, read(nodes[c]));
        Assert.Null(read(nodes[a] with { SavedRangeId = null, End = new(a, 3, 0) }));
    }

    [Fact]
    public async Task MigratedLiveRangeFollowsRenameAndRemovalWhenItsStartPrecedesTheFirstIncludedRow()
    {
        var record = await CreateRecordAsync("live-boundary");
        var session = await AppendTraceAsync(record, ["本文Ａ", "本文Ｂ", "本文Ｃ"]);
        var range = await _store.SaveCaptureRangeAsync(record, "記録区間", new(session, 1, 3), new(session, 3, 3));
        var old = (await _store.GetScenarioRangeFlowAsync(record)).Graph;
        var rangeBox = Assert.Single(old.Nodes, n => n.SavedRangeId == range);
        Assert.Equal(new CapturePosition(session, 2, 0), rangeBox.Start);
        await WritePreview12DiagramAsync(record, old);

        await using (var migrated = new SqliteGameLibraryStore(NullLogger<SqliteGameLibraryStore>.Instance, Database))
            Assert.Contains((await migrated.GetScenarioRangeFlowAsync(record)).Graph.Nodes, n => n.Id == rangeBox.Id);
        await using var reopened = new SqliteGameLibraryStore(NullLogger<SqliteGameLibraryStore>.Instance, Database);
        await reopened.UpdateCaptureRangeAsync(record, range, "改名した区間", []);
        var renamed = Assert.Single((await reopened.GetScenarioRangeFlowAsync(record)).Graph.Nodes, n => n.Id == rangeBox.Id);
        Assert.Equal("改名した区間", renamed.Name);
        Assert.Equal(new[] { "本文Ｂ", "本文Ｃ" }, (await ScenarioFlowRangeReader.ReadAsync(reopened, reopened, record, renamed, 0)).Items.Select(i => i.Text));
        await reopened.DeleteCaptureRangeAsync(record, range);
        var deleted = (await reopened.GetScenarioRangeFlowAsync(record)).Graph;
        Assert.DoesNotContain(deleted.Nodes, n => n.Id == rangeBox.Id);
        Assert.DoesNotContain(deleted.Edges, e => e.FromId == rangeBox.Id || e.ToId == rangeBox.Id);
    }

    [Fact]
    public async Task MigratedFixedBoxKeepsItsSavedArrowButDoesNotBecomeAnEndpointForAnotherRun()
    {
        var record = await CreateRecordAsync("moved-before-upgrade");
        var one = await AppendTraceAsync(record, ["旧周回の本文Ａ"]);
        var two = await AppendTraceAsync(record, ["移動先の本文Ｃ", "続きの本文Ｄ"]);
        var range = await _store.SaveCaptureRangeAsync(record, "移動する区間", new(one, 1, 0), new(one, 1, 7));
        var next = await _store.SaveCaptureRangeAsync(record, "続き", new(two, 2, 0), new(two, 2, 6));
        var old = (await _store.GetScenarioRangeFlowAsync(record)).Graph;
        var a = Assert.Single(old.Nodes, n => n.SavedRangeId == range);
        var d = Assert.Single(old.Nodes, n => n.SavedRangeId == next);
        var manual = new ScenarioRangeFlowEdge(d.Id, a.Id);
        old = ScenarioRangeFlowEdits.Connect(old with { Edges = [] }, manual.FromId, manual.ToId);
        await _store.UpdateCaptureRangeAsync(record, range, "移動した区間", [],
            new(record, new(two, 1, 0), new(two, 1, 7)));
        await WritePreview12DiagramAsync(record, old);

        await using (var migrated = new SqliteGameLibraryStore(NullLogger<SqliteGameLibraryStore>.Instance, Database))
            Assert.Contains(manual, (await migrated.GetScenarioRangeFlowAsync(record)).Graph.Edges);
        await using var reopened = new SqliteGameLibraryStore(NullLogger<SqliteGameLibraryStore>.Instance, Database);
        var material = await reopened.GetScenarioMaterialAsync(record, new());
        Assert.Contains(new ScenarioRangeFlowEdge(a.Id, d.Id), ScenarioRangeFlowProjector.Build(material).Edges);
        var actual = await reopened.ReadScenarioFlowDiagramAsync(material);
        var archived = Assert.Single(actual.Nodes, n => n.Id == a.Id);
        Assert.Equal(a.Start, archived.Start);
        Assert.Equal("旧周回の本文Ａ", Assert.Single((await ScenarioFlowRangeReader.ReadAsync(reopened, reopened, record, archived, 0)).Items).Text);
        Assert.Contains(manual, actual.Edges);
        Assert.DoesNotContain(actual.Edges, e => e.FromId == a.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedMergeKeepsItsSourcesAndShowsTheNewTailOfAReplacedUnsetBox(bool withDifference)
    {
        var record = await CreateRecordAsync("merge-live-tail");
        const string common = "両方の周回に現れる本文Ａ";
        const string appended = "二周目の新着Ｘ";
        var one = await AppendTraceAsync(record, withDifference ? [common, "一周目だけの文章"] : [common]);
        var two = await _store.BeginCaptureSessionAsync(record);
        await _store.AppendCaptureAsync(two, new(1, Time, Source, common, CaptureRole.Body), new() { OutsideIsNarration = true });
        if (withDifference)
            await _store.AppendCaptureAsync(two, new(2, Time.AddSeconds(1), Source, "二周目だけの文章", CaptureRole.Body),
                new() { OutsideIsNarration = true });
        var graph = (await _store.GetScenarioRangeFlowAsync(record)).Graph;
        var bySession = graph.Nodes.ToDictionary(x => x.Start.SessionId);
        var merged = await ScenarioRangeFlowMerger.BuildAsync(_store, record, graph, new([bySession[one].Id], [bySession[two].Id]));
        var finalSequence = withDifference ? 2 : 1;
        var lastMerged = Assert.Single(merged.Nodes, n => n.Sources.Any(s => s.End.SessionId == two && s.End.Sequence == finalSequence));
        await _store.SaveScenarioFlowDiagramAsync(record, merged);
        await _store.AppendCaptureAsync(two, new(finalSequence + 1, Time.AddSeconds(finalSequence), Source, appended, CaptureRole.Body),
            new() { OutsideIsNarration = true });
        await _store.EndCaptureSessionAsync(two);

        await using var reopened = new SqliteGameLibraryStore(NullLogger<SqliteGameLibraryStore>.Instance, Database);
        var actual = (await reopened.GetScenarioRangeFlowAsync(record)).Graph;
        foreach (var original in merged.Nodes)
            Assert.Equal(original.Sources, Assert.Single(actual.Nodes, n => n.Id == original.Id).Sources);
        var tail = Assert.Single(actual.Nodes, n => merged.Nodes.All(original => original.Id != n.Id));
        Assert.Equal(appended, Assert.Single((await ScenarioFlowRangeReader.ReadAsync(reopened, reopened, record, tail, 0)).Items).Text);
        Assert.Contains(new ScenarioRangeFlowEdge(lastMerged.Id, tail.Id), actual.Edges);
        await reopened.SaveScenarioFlowDiagramAsync(record, actual);
        await using var again = new SqliteGameLibraryStore(NullLogger<SqliteGameLibraryStore>.Instance, Database);
        Assert.Contains(new ScenarioRangeFlowEdge(lastMerged.Id, tail.Id), (await again.GetScenarioRangeFlowAsync(record)).Graph.Edges);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegisteringBodyFromASavedUnsetBoxDoesNotDuplicateItAndKeepsTheManualArrow(bool whole)
    {
        var record = await CreateRecordAsync("register-head");
        var session = await AppendTraceAsync(record, ["本文Ｚ", "本文Ａ", "本文Ｂ", "本文Ｃ"]);
        await _store.SaveCaptureRangeAsync(record, "手前", new(session, 1, 0), new(session, 1, 3));
        var before = (await _store.GetScenarioRangeFlowAsync(record)).Graph;
        var original = Assert.Single(before.Edges);
        await _store.SaveScenarioFlowDiagramAsync(record, ScenarioRangeFlowEdits.Connect(before with { Edges = [] }, original.ToId, original.FromId));
        var range = await _store.SaveCaptureRangeAsync(record, "登録した区間", new(session, 2, 0), new(session, whole ? 4 : 2, 3));

        await using var reopened = new SqliteGameLibraryStore(NullLogger<SqliteGameLibraryStore>.Instance, Database);
        var actual = (await reopened.GetScenarioRangeFlowAsync(record)).Graph;
        var a = Assert.Single(actual.Nodes, n => n.SavedRangeId == range);
        if (whole)
        {
            Assert.DoesNotContain(actual.Nodes, n => n.SavedRangeId is null);
            Assert.Contains(new ScenarioRangeFlowEdge(a.Id, original.FromId), actual.Edges);
            Assert.Equal(new[] { "本文Ａ", "本文Ｂ", "本文Ｃ" },
                (await ScenarioFlowRangeReader.ReadAsync(reopened, reopened, record, a, 0)).Items.Select(i => i.Text));
            await reopened.SaveScenarioFlowDiagramAsync(record, actual);
            await using var again = new SqliteGameLibraryStore(NullLogger<SqliteGameLibraryStore>.Instance, Database);
            var persisted = (await again.GetScenarioRangeFlowAsync(record)).Graph;
            Assert.DoesNotContain(persisted.Nodes, n => n.SavedRangeId is null);
            Assert.Contains(new ScenarioRangeFlowEdge(a.Id, original.FromId), persisted.Edges);
            return;
        }
        var rest = Assert.Single(actual.Nodes, n => n.SavedRangeId is null);
        Assert.Contains(new ScenarioRangeFlowEdge(a.Id, rest.Id), actual.Edges);
        Assert.Contains(new ScenarioRangeFlowEdge(rest.Id, original.FromId), actual.Edges);
        Assert.Equal(new[] { "本文Ｂ", "本文Ｃ" }, (await ScenarioFlowRangeReader.ReadAsync(reopened, reopened, record, rest, 0)).Items.Select(i => i.Text));
    }

    private async Task WritePreview12DiagramAsync(long record, ScenarioRangeFlowGraph saved)
    {
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        await db.OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            DROP TRIGGER ScenarioMaterial_CaptureRanges_UPDATE;
            ALTER TABLE CaptureRanges ADD COLUMN Name TEXT NOT NULL DEFAULT '';
            UPDATE CaptureRanges SET Name=(SELECT Name FROM CaptureRangeNames WHERE RangeId=Id);
            DROP TABLE CaptureRangeNames;
            DROP TABLE ScenarioFlowReplacements; DROP TABLE ScenarioFlowConnections; DROP TABLE ScenarioFlowSources;
            DROP TABLE ScenarioFlowBoxes; DROP TABLE ScenarioFlowVersions;
            CREATE TABLE ScenarioFlowDiagrams(CaptureGameId INTEGER PRIMARY KEY REFERENCES CaptureGames(Id) ON DELETE CASCADE, DiagramJson TEXT NOT NULL);
            INSERT INTO ScenarioFlowDiagrams VALUES($game,$json);
            """;
        cmd.Parameters.AddWithValue("$game", record);
        cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(saved, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Registers a synthetic record without launching an executable or opening a repository.</summary>
    private async Task<long> CreateRecordAsync(string gameId)
    {
        await _store.UpsertAsync(new(gameId, "合成作品", "synthetic.exe", null, null, null, GameCardStatus.Unknown));
        return (await _store.GetOrCreateCaptureProfileAsync(gameId)).Id;
    }

    /// <summary>Appends a complete, stopped run using the same successful body-persistence entry point as capture.</summary>
    private async Task<long> AppendTraceAsync(long record, IReadOnlyList<string> texts)
    {
        var session = await _store.BeginCaptureSessionAsync(record);
        for (var index = 0; index < texts.Count; index++)
            await _store.AppendCaptureAsync(session, new(index + 1, Time.AddSeconds(index), Source, texts[index], CaptureRole.Body),
                new() { OutsideIsNarration = true });
        await _store.EndCaptureSessionAsync(session);
        return session;
    }
}
