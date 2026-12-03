using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Application.Services;
using GameLauncherWithGit.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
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

    [Fact]
    public async Task MergeKeepsBothOriginalBranchesAndSharesLaterRouteUntilItsFirstDifference()
    {
        var record = await CreateRecordAsync("merge");
        var label = "森へ向かう";
        string[] start = ["朝になって目印のある大きな道に向かった。", "かばんの荷物を確認してから歩き出した。", "通りの角に差し掛かると声が聞こえた。"];
        string[] end = ["丘の上で同じ友人と再会することになった。", "二人は休んでから景色を見に行くことにした。", "沈む夕日を見つめながら旅の話を続けた。"];
        var one = await AppendTraceAsync(record, [.. start, "赤い道", "赤い橋", .. end]);
        var two = await AppendTraceAsync(record, [.. start, label, "木の橋", .. end]);
        var three = await AppendTraceAsync(record, [.. start, label, "石の橋", .. end]);
        foreach (var session in new[] { one, two, three })
            await _store.SaveCaptureRangeAsync(record, "道", new(session, 1, 0), new(session, 8, end[^1].Length));
        var shot = await _store.SaveScreenshotAsync(new(record, new(two, 4)), new(1, 1, new string('c', 64), [1]), Time);
        var material = await _store.GetScenarioMaterialAsync(record, new());
        var diagram = await _store.ReadScenarioFlowDiagramAsync(material);
        var bySession = diagram.Nodes.ToDictionary(node => node.Start.SessionId);
        var preview = await ScenarioRangeFlowMerger.BuildAsync(_store, record, diagram,
            new([bySession[one].Id, bySession[two].Id], [bySession[three].Id]));
        var shared = Assert.Single(preview.Nodes, node => node.Start.Sequence == 4 && node.Sources.Count == 2);
        var page = await ScenarioFlowRangeReader.ReadAsync(_store, _store, record, shared, 0);
        Assert.Equal(new[] { label, label }, page.Items.Select(item => item.Text));
        Assert.Equal(new[] { two, three }, page.Items.Select(item => item.SessionId));
        var attachment = Assert.Single(page.Attachments, metadata => metadata.Images.Count > 0);
        Assert.Equal(new CaptureEventKey(two, 4), attachment.Event);
        Assert.Equal(shot.ImageId, Assert.Single(attachment.Images).ImageId);
        Assert.Equal(2, preview.Edges.Count(edge => edge.FromId == shared.Id));
        var reunion = Assert.Single(preview.Nodes, node => node.Start.Sequence == 6);
        Assert.Equal(3, preview.Edges.Count(edge => edge.ToId == reunion.Id));
        Assert.Equal(3, reunion.Sources.Count);

        await _store.SaveScenarioFlowDiagramAsync(record, preview);
        var reopened = await _store.ReadScenarioFlowDiagramAsync(await _store.GetScenarioMaterialAsync(record, new()));
        Assert.Equal(preview.Edges, reopened.Edges);
        Assert.Equal(shared.Sources.ToArray(), reopened.Nodes.Single(node => node.Id == shared.Id).Sources.ToArray());
        Assert.Equal(3, (await _store.GetCaptureRangesAsync(record)).Count);
        Assert.Equal(24, (await _store.GetGameCaptureItemsAsync(record)).Count);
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
