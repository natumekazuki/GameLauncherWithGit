using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Application.Services;
using GameLauncherWithGit.Capture.Tests.Fixtures;
using GameLauncherWithGit.Infrastructure.Services;
using GameLauncherWithGit.Infrastructure.Abstractions;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GameLauncherWithGit.Capture.Tests;

public sealed class ScenarioCaptureTests : IDisposable
{
    private readonly ScenarioTestDatabase _database = new("capture-");
    private readonly SqliteGameLibraryStore _store;
    private static readonly CaptureSource Source = new(10, 100, 200, 0, "HQ@game", "body");
    public ScenarioCaptureTests() => _store = _database.OpenStore();
    private async Task<(CaptureProfile Profile, long Session)> StartAsync()
    {
        await _store.UpsertAsync(new("game", "作品", "game.exe", null, null, null, GameCardStatus.Unknown));
        var profile = await _store.GetOrCreateCaptureProfileAsync("game");
        return (profile, await _store.BeginCaptureSessionAsync(profile.Id));
    }
    private static CaptureReceived Receive(long sequence, string text, CaptureRole role = CaptureRole.Body, DateTimeOffset? time = null) =>
        new(sequence, time ?? DateTimeOffset.UtcNow, Source, text, role);

    /// <summary>Readers can query the new body when notified; test reception and name-only input must not wake them.</summary>
    // @test-value v2
    // kind = "invariant"
    // claim = "正式本文の保存確定後だけ、対象付きの版が進む"
    // oracle = { type = "contract", ref = "ScenarioCaptureService.LiveFeedCommitted" }
    // fault = "テスト受信や名前入力で更新する、またはcommit前や別対象の版で通知する"
    // observable = "通知時点での別SQLite接続の本文、通知された版と対象"
    // observation_boundary = "public-boundary"
    // scope = "capture writer and live feed"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task LiveFeedPublishesCommittedBodyForTheExactSession()
    {
        var (profile, _) = await StartAsync();
        var host = new FakeHost();
        await using var manager = new ScenarioCaptureService(_store, host, NullLogger<ScenarioCaptureService>.Instance);
        var updates = new List<(ScenarioLiveFeedVersion Version, long VisibleRows)>();
        manager.LiveFeedCommitted += _ => throw new InvalidOperationException("Test listener");
        manager.LiveFeedCommitted += version =>
        {
            using var connection = new SqliteConnection($"Data Source={_database.DatabasePath}");
            connection.Open();
            using var count = connection.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM CaptureItems WHERE SessionId=$session";
            count.Parameters.AddWithValue("$session", version.SessionId);
            updates.Add((version, (long)count.ExecuteScalar()!));
        };
        Assert.True(await manager.BeginGameAsync("game"));
        await manager.SelectProcessAsync(Environment.ProcessId);
        var body = Source with { ProcessId = (uint)Environment.ProcessId };
        var name = body with { Context = body.Context + 1 };
        await manager.SaveRulesAsync(new()
        {
            Selections = [new(body.HookCode, body.HookName, body.Context, body.Context2, CaptureRole.Body),
                new(name.HookCode, name.HookName, name.Context, name.Context2, CaptureRole.Name)]
        });
        host.Emit(body, "「テスト本文」");
        await manager.ConfirmProcessAsync();
        host.Emit(name, "名前");
        await manager.FlushPendingAsync();
        Assert.Null(manager.LiveFeedVersion);
        host.Emit(body, "「一」");
        host.Emit(body, "「二」");
        await manager.FlushPendingAsync();
        await using (var connection = new SqliteConnection($"Data Source={_database.DatabasePath}"))
        {
            await connection.OpenAsync();
            await using var trigger = connection.CreateCommand();
            trigger.CommandText = "CREATE TRIGGER reject_capture_test BEFORE INSERT ON CaptureEvents WHEN NEW.RawText='保存失敗' BEGIN SELECT RAISE(ABORT, 'test failure'); END;";
            await trigger.ExecuteNonQueryAsync();
        }
        host.Emit(body, "保存失敗");
        await manager.FlushPendingAsync();

        var snapshot = manager.Snapshot;
        Assert.Equal(1, snapshot.Lost);
        Assert.Equal(new long[] { 1, 2 }, updates.Select(x => x.VisibleRows));
        Assert.Equal(new long[] { 1, 2 }, updates.Select(x => x.Version.Revision));
        Assert.All(updates, observation =>
            Assert.True(observation.Version.Matches(profile.Id, snapshot.SessionId, snapshot.PlayScopeVersion)));
        Assert.False(updates[0].Version.Matches(profile.Id, snapshot.SessionId, snapshot.PlayScopeVersion + 1));
        Assert.Equal(updates[^1].Version, manager.LiveFeedVersion);
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "混在本文は原文を欠かさないUTF-16範囲に分割される"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#原文と分類" }
    // fault = "括弧外の文字を落とす、またはサロゲート途中を分割位置として許す"
    // observable = "各範囲を結合した文字列、種別、境界検証の例外"
    // observation_boundary = "component-behavior"
    // scope = "scenario text processing"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public void SplitPreservesMixedTextAndUtf16Boundaries()
    {
        const string raw = "朝🌅「おはよう『友人』」「またね」余韻";
        var parts = ScenarioTextProcessor.Split(raw, new() { OutsideIsNarration = true });
        Assert.Equal(raw, string.Concat(parts.Select(x => raw.Substring(x.Start, x.Length))));
        Assert.Equal(new CaptureKind?[] { CaptureKind.Narration, CaptureKind.Dialogue, CaptureKind.Dialogue, CaptureKind.Narration }, parts.Select(x => x.Kind));
        Assert.Equal(parts.ToArray(), ScenarioTextProcessor.Split(raw, new() { OutsideIsNarration = true, SpeakerBeforeDialogue = true }).ToArray());
        Assert.Throws<ArgumentException>(() => ScenarioTextProcessor.ValidateBoundaries(raw, [2]));
        ScenarioTextProcessor.ValidateBoundaries(raw, [3]);
        Assert.Null(Assert.Single(ScenarioTextProcessor.Split("「未完", new() { OutsideIsNarration = true })).Kind);
    }

    [Fact]
    public async Task InlineSpeakerAppliesOnlyToNewTextAndSurvivesSeparateNameMatching()
    {
        var (profile, session) = await StartAsync();
        var host = new FakeHost();
        await using var manager = new ScenarioCaptureService(_store, host, NullLogger<ScenarioCaptureService>.Instance);
        Assert.True(await manager.BeginGameAsync("game"));
        await manager.SelectProcessAsync(Environment.ProcessId);
        var body = Source with { ProcessId = (uint)Environment.ProcessId };
        var rules = new CaptureRules
        {
            OutsideIsNarration = true,
            SpeakerBeforeDialogue = true,
            Selections = [new(body.HookCode, body.HookName, body.Context, body.Context2, CaptureRole.Body)]
        };
        const string raw = "美咲　 「おはよう『友人』」 ";
        var time = DateTimeOffset.UtcNow.AddMinutes(-1);
        await _store.AppendCaptureAsync(session, Receive(1, raw, time: time), profile.Rules);
        await manager.SaveRulesAsync(rules);
        host.Emit(body, raw);
        var preview = Assert.Single(manager.Snapshot.PreviewItems);
        Assert.Equal(("美咲", "「おはよう『友人』」", CaptureKind.Dialogue), (preview.Speaker, preview.Text, preview.Kind));
        await manager.ConfirmProcessAsync();
        var savedRules = (await _store.FindCaptureProfileAsync("game"))!.Rules;
        Assert.True(savedRules.SpeakerBeforeDialogue);

        await _store.AppendCaptureAsync(session, Receive(2, raw, time: time.AddSeconds(4)), savedRules);
        await _store.AppendCaptureAsync(session, Receive(3, "別の名前", CaptureRole.Name, time.AddSeconds(4)), savedRules);
        await _store.ResolveCaptureSpeakersAsync(session, time, time.AddSeconds(8));
        var rows = await _store.GetCaptureItemsAsync(session);
        var previous = rows.Where(x => x.Sequence == 1).ToArray();
        Assert.Equal(raw, string.Concat(previous.Select(x => x.Text)));
        Assert.All(previous, item => Assert.Null(item.Speaker));
        var saved = Assert.Single(rows, item => item.Sequence == 2);
        Assert.Equal((preview.Speaker, preview.Text, preview.Kind, raw), (saved.Speaker, saved.Text, saved.Kind, saved.RawText));
        await _store.SetCaptureSpeakerAsync(session, saved.Id, null);
        await _store.ResolveCaptureSpeakersAsync(session, time, time.AddSeconds(9));
        Assert.Null(Assert.Single(await _store.GetCaptureItemsAsync(session), item => item.Sequence == 2).Speaker);
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "同じ受信の再投入だけを抑え同文の別受信と元の順序を保存する"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#受信と寿命" }
    // fault = "本文一致で反復を消す、またはDB挿入順で本文を並べる"
    // observable = "保存結果の連番と本文、再投入時の追加結果"
    // observation_boundary = "public-boundary"
    // scope = "SQLite capture append/read"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task AppendKeepsRepeatedTextAndReceiveOrder()
    {
        var (_, session) = await StartAsync();
        Assert.True(await _store.AppendCaptureAsync(session, Receive(2, "「同文」"), new()));
        Assert.True(await _store.AppendCaptureAsync(session, Receive(1, "「同文」"), new()));
        Assert.False(await _store.AppendCaptureAsync(session, Receive(1, "「同文」"), new()));
        var items = await _store.GetCaptureItemsAsync(session);
        Assert.Equal(new long[] { 1, 2 }, items.Select(x => x.Sequence));
        Assert.All(items, x => Assert.Equal("「同文」", x.Text));
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "保存済みの分類名を保持し再適用は手動分類と話者と分割を維持する"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#修正と再適用" }
    // fault = "保存済みの独自分類名を固定名へ書き換える、または再適用で手動値や境界を置換する"
    // observable = "再読込したitemのラベル名・話者・ID・本文とTXT"
    // observation_boundary = "public-boundary"
    // scope = "SQLite reclassification and TXT"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task ExistingClassificationAndReapplyPreserveManualEdits()
    {
        var (profile, session) = await StartAsync();
        await _store.AppendCaptureAsync(session, Receive(1, "地の文「発言」"), new() { OutsideIsNarration = true });
        var items = await _store.GetCaptureItemsAsync(session);
        var dialogue = Assert.Single(items, x => x.Kind == CaptureKind.Dialogue);
        var label = Assert.Single(await _store.GetCaptureLabelsAsync(profile.Id), x => x.Kind == CaptureKind.Dialogue);
        await _store.SetCaptureLabelsAsync(session, [dialogue.Id], label.Id);
        await _store.SetCaptureSpeakerAsync(session, dialogue.Id, "美咲");
        await using (var connection = new SqliteConnection($"Data Source={_database.DatabasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE CaptureLabels SET Name='会話' WHERE Id=$id";
            command.Parameters.AddWithValue("$id", label.Id);
            await command.ExecuteNonQueryAsync();
        }
        await _store.ReapplyCaptureRulesAsync(session, items.Select(x => x.Id).ToArray(), new() { SplitDialogue = false });
        var updated = await _store.GetCaptureItemsAsync(session);
        var spoken = Assert.Single(updated, x => x.Id == dialogue.Id);
        Assert.Equal("会話", spoken.LabelName);
        Assert.Equal("美咲", spoken.Speaker);
        Assert.Equal(items.Select(x => (x.Start, x.Length)), updated.Select(x => (x.Start, x.Length)));
        Assert.Contains("[会話：美咲]", ScenarioTextProcessor.FormatTxt(updated));
        Assert.Equal("地の文「発言」", string.Concat(updated.Select(x => x.Text)));
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "登録削除後の履歴は残り同一ID再登録へ自動統合されない"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#保存と登録削除" }
    // fault = "Gamesの削除で履歴を消す、または同じslugへの再登録で旧所有者を再利用する"
    // observable = "削除後の原文・旧所有者GameId・新旧所有者ID"
    // observation_boundary = "public-boundary"
    // scope = "game deletion and capture ownership"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task DeleteAndRegisterAgainKeepIndependentHistory()
    {
        var (profile, session) = await StartAsync();
        await _store.AppendCaptureAsync(session, Receive(1, "保存済み"), new());
        await _store.DeleteAsync("game");
        var archived = Assert.Single(await _store.GetCaptureProfilesAsync());
        Assert.Null(archived.GameId);
        Assert.Equal("保存済み", Assert.Single(await _store.GetCaptureItemsAsync(session)).Text);
        var (newProfile, _) = await StartAsync();
        Assert.NotEqual(profile.Id, newProfile.Id);
        Assert.NotEqual(session, Assert.Single(await _store.GetCaptureSessionsAsync(newProfile.Id)).Id);
    }

    /// <summary>名前の後着を待ち、対応の曖昧な名前、不正な名前、名前用途以外の受信を採用しないことを確認する。</summary>
    // @test-value v2
    // kind = "invariant"
    // claim = "登録なしで名前取得元の単一行を使い、後着を待ち、空・複数行・曖昧な対応を確定しない"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#原文と分類" }
    // fault = "登録を要求する、名前以外の取得元を使う、空・複数行を採用する、または同じ名を複数発言に使う"
    // observable = "話者照合結果のID別名前値"
    // observation_boundary = "component-behavior"
    // scope = "speaker matching"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public void MatchWaitsForLateNameAndRejectsAmbiguity()
    {
        var time = DateTimeOffset.UtcNow;
        var item = new CaptureTextItem(1, 1, 1, time, "「発言」", 0, 4, 1, "セリフ", CaptureKind.Dialogue, null, false, false, false);
        CaptureReceived[] events = [Receive(1, item.Text, time: time), Receive(2, " 美咲 ", CaptureRole.Name, time.AddMilliseconds(400))];
        Assert.Empty(ScenarioTextProcessor.MatchSpeakers(events, [item], time.AddMilliseconds(500)));
        Assert.Equal("美咲", ScenarioTextProcessor.MatchSpeakers(events, [item], time.AddSeconds(3))[1]);
        var second = item with { Id = 2, Sequence = 3, ReceivedAt = time.AddMilliseconds(700) };
        var ambiguous = ScenarioTextProcessor.MatchSpeakers(
            [.. events, Receive(second.Sequence, second.Text, time: second.ReceivedAt)], [item, second], time.AddSeconds(3));
        Assert.Equal(new long[] { 1, 2 }, ambiguous.Keys.Order());
        Assert.All(ambiguous.Values, value => Assert.Null(value));
        foreach (var text in new[] { " ", "美咲\n寿季", "美咲\r寿季" })
            Assert.Null(ScenarioTextProcessor.MatchSpeakers([events[0], events[1] with { Text = text }], [item], time.AddSeconds(3))[1]);
        Assert.Null(ScenarioTextProcessor.MatchSpeakers([events[0], events[1] with { Role = CaptureRole.None }], [item], time.AddSeconds(3))[1]);
        Assert.Null(ScenarioTextProcessor.MatchSpeakers([.. events, events[1] with { Sequence = 3, Text = "寿季" }], [item], time.AddSeconds(3))[1]);
    }

    /// <summary>本文に対する名前の先着・後着や欠損を再現できる受信列を作る。</summary>
    private static CaptureReceived[] SpeakerRun(DateTimeOffset start, int interval, int nameOffset, string?[] names) =>
        names.SelectMany((name, index) => new[]
            {
                (Time: start.AddMilliseconds(index * interval), Text: "「発言」", Role: CaptureRole.Body),
                (Time: start.AddMilliseconds(index * interval + nameOffset), Text: name, Role: CaptureRole.Name)
            })
            .Where(x => x.Text is not null)
            .OrderBy(x => x.Time)
            .Select((x, index) => Receive(index + 1, x.Text!, x.Role, x.Time)).ToArray();

    /// <summary>本番と同じ分割処理で、合成した1取得回の話者照合用の本文項目を作る。</summary>
    private static CaptureTextItem[] SpeakerItems(CaptureReceived[] events) => events.Where(x => x.Role == CaptureRole.Body)
        .SelectMany(x => ScenarioTextProcessor.Split(x.Text, new()).Select(part => (Event: x, Part: part)))
        .Select((x, index) => new CaptureTextItem(index + 1, 1, x.Event.Sequence, x.Event.ReceivedAt, x.Event.Text,
            x.Part.Start, x.Part.Length, null, null, x.Part.Kind, null, false, false, false)).ToArray();

    /// <summary>照合窓が重なっても、異なる名前や別々に受信した同名を、それぞれの本文に割り当てることを確認する。</summary>
    [Theory]
    [InlineData(2000, -20, false)]
    [InlineData(2000, 20, false)]
    [InlineData(600, -20, false)]
    [InlineData(600, 20, false)]
    [InlineData(300, -20, false)]
    [InlineData(300, 20, false)]
    [InlineData(2000, -20, true)]
    [InlineData(2000, 20, true)]
    [InlineData(600, -20, true)]
    [InlineData(600, 20, true)]
    [InlineData(300, -20, true)]
    [InlineData(300, 20, true)]
    public void MatchPairsFastNamesBeforeAndAfterWithoutGlobalDeduplication(int interval, int nameOffset, bool sameName)
    {
        var time = DateTimeOffset.UnixEpoch;
        string?[] expected = sameName ? ["花", "花"] : ["花", "海", "凛"];
        var events = SpeakerRun(time, interval, nameOffset, expected);
        var items = SpeakerItems(events);
        var result = ScenarioTextProcessor.MatchSpeakers(events.Reverse().ToArray(), items, time.AddSeconds(10));
        Assert.Equal(expected, items.Select(item => result[item.Id]));
    }

    /// <summary>未判定の前置き、同名の重複、空白の名前があっても、唯一の明示セリフに名前を割り当てることを確認する。</summary>
    [Fact]
    public void MatchKeepsOnlyOneNameForTheOnlyExplicitDialogue()
    {
        var time = DateTimeOffset.UnixEpoch;
        CaptureReceived[] events =
        [
            Receive(1, " 花 ", CaptureRole.Name, time.AddMilliseconds(-20)),
            Receive(2, "前置き「発言」", time: time),
            Receive(3, " \r\n ", CaptureRole.Name, time.AddMilliseconds(5)),
            Receive(4, "花", CaptureRole.Name, time.AddMilliseconds(20)),
            Receive(5, " 海 ", CaptureRole.Name, time.AddSeconds(2.8)),
            Receive(6, "未判定の本文", time: time.AddSeconds(3))
        ];
        var items = SpeakerItems(events);
        var result = ScenarioTextProcessor.MatchSpeakers(events, items, time.AddSeconds(6));
        Assert.Equal(new string?[] { null, "花", "海" }, items.Select(item => result[item.Id]));
    }

    /// <summary>時刻差が拮抗する、名前が矛盾する、原文内のセリフを一つに絞れない場合に名前を推測しないことを確認する。</summary>
    [Theory]
    [InlineData("「甲」", "「乙」", 150, null, null)]
    [InlineData("「甲」", "「乙」", 100, null, null)]
    [InlineData("「甲」", "「乙」", 99, null, "花")]
    [InlineData("「甲」", null, 20, "海", null)]
    [InlineData("「甲」", null, 20, "花\r\n海", null)]
    [InlineData("「甲」「丙」", "「乙」", 20, null, null)]
    public void MatchDoesNotGuessWhenEvidenceIsAmbiguous(string first, string? second, int nameOffset,
        string? competingName, string? speaker)
    {
        var time = DateTimeOffset.UnixEpoch;
        var events = new List<CaptureReceived>
        {
            Receive(1, first, time: time),
            Receive(2, "花", CaptureRole.Name, time.AddMilliseconds(nameOffset))
        };
        // 窓外で除外された結果と区別できるよう、競合候補はすべて同じ照合窓に入れる。
        if (second is not null)
            events.Add(Receive(3, second, time: time.AddMilliseconds(300)));
        if (competingName is not null)
            events.Add(Receive(4, competingName, CaptureRole.Name, time.AddMilliseconds(200)));
        var items = SpeakerItems(events.ToArray());
        var result = ScenarioTextProcessor.MatchSpeakers(events, items, time.AddSeconds(3));
        Assert.Equal(speaker, result[items[0].Id]);
        Assert.All(items.Skip(1), item => Assert.Null(result[item.Id]));
    }

    /// <summary>名前から本文への対応が明確でも、本文から見て別の名前と距離が拮抗すれば未確定になることを確認する。</summary>
    [Theory]
    [InlineData(210, null)]
    [InlineData(260, "花")]
    public void MatchRequiresSeparationInBothDirections(int rivalOffset, string? firstSpeaker)
    {
        var time = DateTimeOffset.UnixEpoch;
        CaptureReceived[] events =
        [
            Receive(1, "花", CaptureRole.Name, time.AddMilliseconds(-140)),
            Receive(2, "「甲」", time: time),
            Receive(3, "海", CaptureRole.Name, time.AddMilliseconds(rivalOffset)),
            Receive(4, "「乙」", time: time.AddMilliseconds(300))
        ];
        var items = SpeakerItems(events);
        var result = ScenarioTextProcessor.MatchSpeakers(events, items, time.AddSeconds(3));
        Assert.Equal(new[] { firstSpeaker, "海" }, items.Select(item => result[item.Id]));
    }

    /// <summary>SQLiteで本文ごとに別バッチで確定しても、名前が欠けた本文の前後で割当がずれないことを確認する。</summary>
    [Theory]
    [InlineData(2000, -20, "海")]
    [InlineData(2000, 20, "海")]
    [InlineData(600, -20, "海")]
    [InlineData(600, 20, "海")]
    [InlineData(300, -20, "海")]
    [InlineData(300, 20, "海")]
    [InlineData(300, -20, null)]
    [InlineData(300, 20, null)]
    [InlineData(300, -20, "花", true)]
    [InlineData(300, 20, "花", true)]
    public async Task SpeakerResolutionDoesNotShiftOrReuseNamesAcrossBatches(int interval, int nameOffset, string? middle,
        bool twoBodies = false)
    {
        var (_, session) = await StartAsync();
        var time = DateTimeOffset.UnixEpoch;
        string?[] expected = twoBodies ? ["花", middle] : ["花", middle, "凛"];
        var events = SpeakerRun(time, interval, nameOffset, expected);
        var next = 0;
        // 通常の確定処理を再現し、呼び出しごとに確定待ちが終わった本文の連番を一つだけ渡す。
        foreach (var body in events.Where(x => x.Role == CaptureRole.Body))
        {
            var now = body.ReceivedAt.AddSeconds(2);
            while (next < events.Length && events[next].ReceivedAt <= now)
                Assert.True(await _store.AppendCaptureAsync(session, events[next++], new()));
            await _store.ResolveCaptureSpeakersAsync(session, body.ReceivedAt, now, [body.Sequence]);
        }
        Assert.Equal(expected, (await _store.GetCaptureItemsAsync(session)).Select(x => x.Speaker));
    }

    /// <summary>確定対象のバッチ外でも、受信時刻が2秒以内の過去の本文は競合候補に含めることを確認する。</summary>
    [Theory]
    [InlineData(50, null)]
    [InlineData(150, "花")]
    public async Task SpeakerResolutionKeepsNearTiesUndecidedUsingEarlierBody(int otherBodyDistance, string? expected)
    {
        var (_, session) = await StartAsync();
        var time = DateTimeOffset.UnixEpoch;
        var nameTime = time.AddMilliseconds(-800);
        await _store.AppendCaptureAsync(session, Receive(1, "「先の本文」", time: nameTime.AddMilliseconds(-800 - otherBodyDistance)), new());
        await _store.AppendCaptureAsync(session, Receive(2, "花", CaptureRole.Name, nameTime), new());
        await _store.AppendCaptureAsync(session, Receive(3, "「今回の本文」", time: time), new());
        await _store.ResolveCaptureSpeakersAsync(session, time, time.AddSeconds(2), [3]);
        Assert.Equal(new[] { null, expected }, (await _store.GetCaptureItemsAsync(session)).Select(x => x.Speaker));
    }

    /// <summary>SQLite上の通常照合と選択再適用で取得回・プロセスをまたがず、手動話者と手動の未確定を保持することを確認する。</summary>
    [Fact]
    public async Task SpeakerResolutionAndReapplyRespectProcessSessionAndManualValues()
    {
        var (profile, session) = await StartAsync();
        var laterSession = await _store.BeginCaptureSessionAsync(profile.Id);
        await _store.UpsertAsync(new("other", "他の作品", "other.exe", null, null, null, GameCardStatus.Unknown));
        var otherProfile = await _store.GetOrCreateCaptureProfileAsync("other");
        var otherSession = await _store.BeginCaptureSessionAsync(otherProfile.Id);
        var time = DateTimeOffset.UnixEpoch;
        var rules = new CaptureRules();
        await _store.AppendCaptureAsync(session, Receive(1, "前置き「発言」", time: time), rules);
        await _store.AppendCaptureAsync(session, Receive(2, "別プロセス", CaptureRole.Name, time) with
            { Source = Source with { ProcessId = Source.ProcessId + 1 } }, rules);
        await _store.AppendCaptureAsync(laterSession, Receive(2, "別取得回", CaptureRole.Name, time), rules);
        await _store.AppendCaptureAsync(otherSession, Receive(2, "別作品", CaptureRole.Name, time), rules);
        var before = await _store.GetCaptureItemsAsync(session);
        var dialogue = Assert.Single(before, x => x.Kind == CaptureKind.Dialogue);
        await _store.ReapplyCaptureRulesAsync(session, [dialogue.Id], rules);
        Assert.All(await _store.GetCaptureItemsAsync(session), x => Assert.Null(x.Speaker));

        // 手動指定する本文と地の文にも、時刻上は対応し得る名前を用意する。
        await _store.AppendCaptureAsync(session, Receive(3, "花", CaptureRole.Name, time.AddMilliseconds(20)), rules);
        await _store.AppendCaptureAsync(session, Receive(10, " 花 ", CaptureRole.Name, time.AddMilliseconds(-20)), rules);
        await _store.AppendCaptureAsync(session, Receive(11, " \r\n ", CaptureRole.Name, time), rules);
        var later = time.AddSeconds(3);
        foreach (var received in SpeakerRun(later, 300, 20, ["上書きしない", "未設定を埋めない"]))
            await _store.AppendCaptureAsync(session, received with { Sequence = received.Sequence + 3 }, rules);
        var narration = Assert.Single(await _store.GetCaptureLabelsAsync(profile.Id), x => x.Kind == CaptureKind.Narration);
        await _store.AppendCaptureAsync(session, Receive(8, "地の文", time: later.AddSeconds(3)) with { LabelId = narration.Id }, rules);
        await _store.AppendCaptureAsync(session, Receive(9, "地の文に付けない", CaptureRole.Name, later.AddSeconds(3)), rules);

        var items = await _store.GetCaptureItemsAsync(session);
        var edited = items.Where(x => x.Sequence is 4 or 6).ToArray();
        await _store.SetCaptureSpeakerAsync(session, edited[0].Id, "手動名");
        await _store.SetCaptureSpeakerAsync(session, edited[1].Id, null);
        await _store.ResolveCaptureSpeakersAsync(session, time, time.AddSeconds(10));
        Assert.Equal(new string?[] { null, "花", "手動名", null, null },
            (await _store.GetCaptureItemsAsync(session)).Select(x => x.Speaker));

        await _store.AppendCaptureAsync(session, Receive(12, "矛盾", CaptureRole.Name, time.AddMilliseconds(50)), rules);
        await _store.ReapplyCaptureRulesAsync(session, edited.Select(x => x.Id).ToArray(), rules);
        var after = await _store.GetCaptureItemsAsync(session);
        Assert.Equal(new string?[] { null, "花", "手動名", null, null }, after.Select(x => x.Speaker));
        Assert.All(after.Where(x => edited.Any(beforeEdit => beforeEdit.Id == x.Id)), x => Assert.True(x.ManualSpeaker));
        await _store.ReapplyCaptureRulesAsync(session, [dialogue.Id], rules);
        Assert.Null((await _store.GetCaptureItemsAsync(session)).Single(x => x.Id == dialogue.Id).Speaker);
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "ゲーム別の話者候補は全取得回の有効話者だけを名称順・重複なしで返す"
    // oracle = { type = "contract", ref = "IScenarioCaptureStore.GetGameCaptureSpeakersAsync; docs/design/scenario-extraction.md#修正と再適用" }
    // fault = "名前受信原文や別ゲームを混ぜる、取得回を限定する、または手動未確定と地の文の話者を候補へ戻す"
    // observable = "公開store APIが返す話者名一覧と空の取得結果"
    // observation_boundary = "public-boundary"
    // scope = "SQLite game-wide effective speaker candidates"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task SpeakerCandidatesUseDistinctEffectiveNamesAcrossGameSessions()
    {
        var (profile, session) = await StartAsync();
        var time = DateTimeOffset.UtcNow.AddMinutes(-1);
        string[] names = ["美咲", "寿季", "修正前", "未確定前", "地の文前"];
        for (var i = 0; i < names.Length; i++)
        {
            var receivedAt = time.AddSeconds(i * 4);
            await _store.AppendCaptureAsync(session, Receive(i * 2 + 1, names[i], CaptureRole.Name, receivedAt), new());
            await _store.AppendCaptureAsync(session, Receive(i * 2 + 2, "「発言」", time: receivedAt), new());
        }
        await _store.ResolveCaptureSpeakersAsync(session, time, time.AddSeconds(30));
        var items = await _store.GetCaptureItemsAsync(session);
        await _store.SetCaptureSpeakerAsync(session, items[2].Id, "手動名");
        await _store.SetCaptureSpeakerAsync(session, items[3].Id, null);
        var narration = Assert.Single(await _store.GetCaptureLabelsAsync(profile.Id), x => x.Kind == CaptureKind.Narration);
        await _store.SetCaptureLabelsAsync(session, [items[4].Id], narration.Id);
        await _store.AppendCaptureAsync(session, Receive(11, "本文に付かない名前", CaptureRole.Name), new());

        var nextSession = await _store.BeginCaptureSessionAsync(profile.Id);
        await _store.AppendCaptureAsync(nextSession, Receive(1, "「再登場」"), new());
        var repeated = Assert.Single(await _store.GetCaptureItemsAsync(nextSession));
        await _store.SetCaptureSpeakerAsync(nextSession, repeated.Id, "美咲");
        await _store.AppendCaptureAsync(nextSession, Receive(2, "「別表記」"), new());
        var variant = Assert.Single(await _store.GetCaptureItemsAsync(nextSession), x => x.Sequence == 2);
        await _store.SetCaptureSpeakerAsync(nextSession, variant.Id, "美咲ちゃん");

        await _store.UpsertAsync(new("other", "他の作品", "other.exe", null, null, null, GameCardStatus.Unknown));
        var otherProfile = await _store.GetOrCreateCaptureProfileAsync("other");
        var otherSession = await _store.BeginCaptureSessionAsync(otherProfile.Id);
        await _store.AppendCaptureAsync(otherSession, Receive(1, "「他作品」"), new());
        await _store.SetCaptureSpeakerAsync(otherSession, Assert.Single(await _store.GetCaptureItemsAsync(otherSession)).Id, "別作品の話者");

        IScenarioCaptureStore store = _store;
        Assert.Equal(new[] { "寿季", "手動名", "美咲", "美咲ちゃん" }, await store.GetGameCaptureSpeakersAsync(profile.Id));
        Assert.Equal(new[] { "別作品の話者" }, await store.GetGameCaptureSpeakersAsync(otherProfile.Id));
        Assert.Empty(await store.GetGameCaptureSpeakersAsync(long.MaxValue));
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "明示再適用は選択範囲の自動話者だけを再計算し手動未確定と他範囲を維持する"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#修正と再適用" }
    // fault = "再適用を全履歴へ広げる、または手動NULLを自動値で置換する"
    // observable = "再適用後の選択・非選択itemの話者と手動分割した原文"
    // observation_boundary = "public-boundary"
    // scope = "SQLite selected reapply and manual partition"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task SelectedReapplyAndManualPartitionKeepTheirBoundaries()
    {
        var (profile, session) = await StartAsync();
        var time = DateTimeOffset.UtcNow.AddMinutes(-1);
        await _store.AppendCaptureAsync(session, Receive(1, "「最初」", time: time), new());
        await _store.AppendCaptureAsync(session, Receive(3, "「次」", time: time.AddSeconds(5)), new());
        await _store.AppendCaptureAsync(session, Receive(4, "美咲", CaptureRole.Name, time.AddSeconds(5.2)), new());
        await _store.ResolveCaptureSpeakersAsync(session, time, DateTimeOffset.UtcNow);
        var before = await _store.GetCaptureItemsAsync(session);
        Assert.Null(before[0].Speaker);
        Assert.Equal("美咲", before[1].Speaker);
        await _store.AppendCaptureAsync(session, Receive(2, "寿季", CaptureRole.Name, time.AddMilliseconds(200)), new());
        await _store.AppendCaptureAsync(session, Receive(5, "別の名前", CaptureRole.Name, time.AddSeconds(5.3)), new());
        await _store.ReapplyCaptureRulesAsync(session, [before[0].Id], new());
        var after = await _store.GetCaptureItemsAsync(session);
        Assert.Equal("寿季", after[0].Speaker);
        Assert.Equal("美咲", after[1].Speaker);
        await _store.SetCaptureLabelsAsync(session, [after[0].Id], null);
        await _store.SetCaptureSpeakerAsync(session, after[0].Id, null);
        await _store.ReapplyCaptureRulesAsync(session, [after[0].Id], new());
        var intentional = Assert.Single(await _store.GetCaptureItemsAsync(session), x => x.Id == after[0].Id);
        Assert.Null(intentional.LabelId); Assert.Null(intentional.Speaker);
        var dialogue = Assert.Single(await _store.GetCaptureLabelsAsync(profile.Id), x => x.Kind == CaptureKind.Dialogue);
        await _store.SplitCaptureEventAsync(session, 3, [1], [new(null, null), new(dialogue.Id, "手動名")]);
        var manual = (await _store.GetCaptureItemsAsync(session)).Where(x => x.Sequence == 3).ToArray();
        await _store.ReapplyCaptureRulesAsync(session, manual.Select(x => x.Id).ToArray(), new() { SplitDialogue = false });
        var final = (await _store.GetCaptureItemsAsync(session)).Where(x => x.Sequence == 3).ToArray();
        Assert.Equal(manual.Select(x => (x.Id, x.Start, x.Length)), final.Select(x => (x.Id, x.Start, x.Length)));
        Assert.Null(final[0].LabelId); Assert.Null(final[0].Speaker);
        Assert.Equal("手動名", final[1].Speaker);
        Assert.Equal("「次」", string.Concat(final.Select(x => x.Text)));
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "OFF起動は接続と履歴を作らずテスト受信を破棄し確定後の本文だけを一度保存する"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#受信と寿命" }
    // fault = "OFFでも接続する、テスト本文を確定時に保存する、または用途変更で同一受信を二重保存する"
    // observable = "接続要求数、プレイ回件数、元の受信順で保存された本文と終了後の本体生存"
    // observation_boundary = "public-boundary"
    // scope = "capture manager opt-out, preview and confirmation boundary"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task ManagerOptOutAndPreviewRespectRecordingBoundary()
    {
        var (profile, _) = await StartAsync();
        var sessions = (await _store.GetCaptureSessionsAsync(profile.Id)).Count;
        await _store.SaveCaptureProfileAsync(profile with { Enabled = false });
        var host = new FakeHost();
        await using var manager = new ScenarioCaptureService(_store, host, NullLogger<ScenarioCaptureService>.Instance);
        Assert.False(await manager.BeginGameAsync("game"));
        Assert.False(manager.Snapshot.NeedsProcess);
        Assert.Equal(0, host.Connections);
        Assert.Equal(sessions, (await _store.GetCaptureSessionsAsync(profile.Id)).Count);
        await _store.SaveCaptureProfileAsync(profile);
        Assert.True(await manager.BeginGameAsync("game"));
        await manager.SelectProcessAsync(Environment.ProcessId);
        var source = Source with { ProcessId = (uint)Environment.ProcessId };
        host.Emit(source, "「選択前」");
        var selected = new CaptureRules { Selections = [new(source.HookCode, source.HookName, source.Context, source.Context2, CaptureRole.Body)] };
        await manager.SaveRulesAsync(selected);
        await manager.FlushPendingAsync();
        Assert.Null(manager.Snapshot.SessionId);
        Assert.True(manager.Snapshot.Preview);
        Assert.Equal(sessions, (await _store.GetCaptureSessionsAsync(profile.Id)).Count);
        Assert.Null((await _store.GetCaptureProfilesAsync()).Single().BodyExecutablePath);
        await manager.ConfirmProcessAsync();
        Assert.Empty(manager.Snapshot.PreviewItems);
        Assert.All(manager.Snapshot.Candidates, candidate => Assert.Empty(candidate.Samples));
        host.Emit(source, "「選択後」");
        await manager.SaveRulesAsync(new());
        await manager.SaveRulesAsync(selected);
        await manager.FinishAsync();
        var items = await _store.GetCaptureItemsAsync(manager.Snapshot.SessionId!.Value);
        Assert.Equal(new[] { "「選択後」" }, items.Select(x => x.Text));
        Assert.Equal(new long[] { 1 }, items.Select(x => x.Sequence));
        Assert.Equal(1, host.Connections); Assert.Equal(1, host.Detaches);
        Assert.NotNull((await _store.GetCaptureSessionsAsync(profile.Id))[0].EndedAt);
        using var body = Process.GetCurrentProcess();
        Assert.False(body.HasExited);
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "名前取得元の指定だけで新しい名前も記録し、受信済み用途と保存済み設定データを保持する"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#原文と分類" }
    // fault = "登録外の名前を拒否する、用途変更を過去へ遡及する、または設定保存で名前配列を失う"
    // observable = "別々に受信した発言の話者と再読込した設定の名前配列・取得元"
    // observation_boundary = "public-boundary"
    // scope = "capture manager pending speaker matching"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task SelectedNameSourceAcceptsNewNamesWithoutRegistration()
    {
        await StartAsync();
        var host = new FakeHost();
        await using var manager = new ScenarioCaptureService(_store, host, NullLogger<ScenarioCaptureService>.Instance);
        await manager.BeginGameAsync("game");
        await manager.SelectProcessAsync(Environment.ProcessId);
        var body = Source with { ProcessId = (uint)Environment.ProcessId };
        var name = body with { HookName = "name", Address = 101 };
        var rules = new CaptureRules { Selections = [
            new(body.HookCode, body.HookName, body.Context, body.Context2, CaptureRole.Body),
            new(name.HookCode, name.HookName, name.Context, name.Context2, CaptureRole.Name)] };
        await manager.SaveRulesAsync(rules);
        await manager.ConfirmProcessAsync();
        host.Emit(body, "「設定変更前の発言」"); host.Emit(name, "美咲");
        await manager.SaveRulesAsync(rules with { Selections = [] });
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        CaptureTextItem? item;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        do
        {
            await timer.WaitForNextTickAsync();
            item = (await _store.GetCaptureItemsAsync(manager.Snapshot.SessionId!.Value)).SingleOrDefault();
        } while (item?.Speaker is null && DateTimeOffset.UtcNow < deadline);
        Assert.Equal("美咲", item?.Speaker);
        var storedRules = rules with { Names = ["保存済みの名前"], OutsideIsNarration = true };
        await manager.SaveRulesAsync(storedRules);
        host.Emit(body, "「初登場の発言」"); host.Emit(name, "寿季");
        deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        do
        {
            await timer.WaitForNextTickAsync();
            item = (await _store.GetCaptureItemsAsync(manager.Snapshot.SessionId!.Value)).LastOrDefault();
        } while (item?.Speaker != "寿季" && DateTimeOffset.UtcNow < deadline);
        Assert.Equal(new[] { "美咲", "寿季" }, (await _store.GetCaptureItemsAsync(manager.Snapshot.SessionId!.Value)).Select(x => x.Speaker));
        var savedRules = Assert.Single(await _store.GetCaptureProfilesAsync()).Rules;
        Assert.Equal(storedRules.Names, savedRules.Names);
        Assert.Equal(rules.Selections, savedRules.Selections);
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "ゲーム全体の本文とTXTは複数取得回を受信順に含み区間外や他ゲームを混同しない"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#ゲーム単位の本文と任意区間" }
    // fault = "最新回だけを読む、受信時刻で順序を変える、または区間作成で範囲外を消す"
    // observable = "全体と区間の本文順、手動話者、ラベル条件、全件とページの件数、再読込した区間"
    // observation_boundary = "public-boundary"
    // scope = "game-wide SQLite read, range and TXT"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task GameLogAndRangeSpanAcquisitionsWithoutRemovingOutsideText()
    {
        var (profile, first) = await StartAsync();
        await _store.AppendCaptureAsync(first, Receive(2, "「一章」"), new());
        await _store.AppendCaptureAsync(first, Receive(1, "範囲の前"), new());
        var old = (await _store.GetCaptureItemsAsync(first))[1];
        await _store.SetCaptureSpeakerAsync(first, old.Id, "手動名");
        await _store.EndCaptureSessionAsync(first);
        var second = await _store.BeginCaptureSessionAsync(profile.Id);
        await _store.AppendCaptureAsync(second, Receive(1, "「二章」", time: DateTimeOffset.UtcNow.AddDays(-1)), new());
        for (var i = 2; i <= 205; i++) await _store.AppendCaptureAsync(second, Receive(i, $"範囲の後{i}"), new());
        await _store.UpsertAsync(new("other", "別作品", "other.exe", null, null, null, GameCardStatus.Unknown));
        var other = await _store.GetOrCreateCaptureProfileAsync("other");
        var otherSession = await _store.BeginCaptureSessionAsync(other.Id);
        await _store.AppendCaptureAsync(otherSession, Receive(1, "別作品の本文"), new());
        Assert.Empty(await _store.GetCaptureRangesAsync(profile.Id));
        var beforeRangeSchema = await _store.GetGameCaptureItemsAsync(profile.Id, 0);
        // Model an existing capture database without the additive range table, using only this test's database.
        await using (var connection = new SqliteConnection($"Data Source={_database.DatabasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE CaptureRanges";
            await command.ExecuteNonQueryAsync();
        }
        var upgraded = _database.OpenStore();
        Assert.Equal(beforeRangeSchema, await upgraded.GetGameCaptureItemsAsync(profile.Id, 0));
        Assert.Empty(await upgraded.GetCaptureRangesAsync(profile.Id));
        var end = (await _store.GetCaptureItemsAsync(second))[0].EndPosition;
        var id = await _store.SaveCaptureRangeAsync(profile.Id, " 自由な章名 ", old.StartPosition, end);
        await _store.SaveCaptureRangeAsync(profile.Id, "自由な章名", new(first, 0, 0), old.StartPosition);
        var all = await _store.GetGameCaptureItemsAsync(profile.Id, 0);
        Assert.Equal(207, all.Count);
        Assert.Equal(new[] { "範囲の前", "「一章」", "「二章」" }, all.Take(3).Select(x => x.Text));
        Assert.Equal(200, (await _store.GetGameCaptureItemsAsync(profile.Id)).Count);
        Assert.Equal(all.Skip(7).Select(x => x.Id), (await _store.GetGameCaptureItemsAsync(profile.Id, latest: true)).Select(x => x.Id));
        Assert.Equal(all.Skip(200).Select(x => x.Id), (await _store.GetGameCaptureItemsAsync(profile.Id, offset: 200)).Select(x => x.Id));
        var range = await _store.GetGameCaptureItemsAsync(profile.Id, 0, rangeId: id);
        Assert.Equal(new[] { "「一章」", "「二章」" }, range.Select(x => x.Text));
        Assert.Equal("手動名", range[0].Speaker);
        var dialogue = Assert.Single(await _store.GetCaptureLabelsAsync(profile.Id), x => x.Kind == CaptureKind.Dialogue);
        Assert.Equal(range.Select(x => x.Id), (await _store.GetGameCaptureItemsAsync(profile.Id, 0, labelId: dialogue.Id, rangeId: id)).Select(x => x.Id));
        var narration = Assert.Single(await _store.GetCaptureLabelsAsync(profile.Id), x => x.Kind == CaptureKind.Narration);
        Assert.Empty(await _store.GetGameCaptureItemsAsync(profile.Id, 0, labelId: narration.Id, rangeId: id));
        var txt = ScenarioTextProcessor.FormatTxt(range);
        Assert.Contains("[セリフ：手動名]", txt); Assert.Contains("「二章」", txt);
        Assert.DoesNotContain("範囲の", txt); Assert.DoesNotContain("別作品", txt);
        Assert.Equal(205, (await _store.GetGameCaptureItemsAsync(profile.Id, 0, unclassifiedOnly: true)).Count);
        var reopened = _database.OpenStore();
        Assert.Equal(2, (await reopened.GetCaptureRangesAsync(profile.Id)).Count);
        Assert.All(await reopened.GetCaptureRangesAsync(profile.Id), x => Assert.Equal("自由な章名", x.Name));
        Assert.Equal(all, await reopened.GetGameCaptureItemsAsync(profile.Id, 0));
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "新規区間は記録先ごとの半開区間として重複を拒否し、区間未登録の判定は検索・ページ分割より先に行う"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#記録範囲の本文と任意区間" }
    // fault = "重複した同時登録が両方成功する、端の接触や同名を拒否する、全履歴の未登録本文を拾えない"
    // observable = "同一・部分・包含の拒否、接触と他記録先の許可、競合後の保存件数、ページ前後の本文"
    // observation_boundary = "public-boundary"
    // scope = "記録範囲ごとの区間登録と本文の抽出"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task NewRangesRejectOverlapAtomicallyAndUnregisteredFilteringPrecedesPaging()
    {
        var (game, session) = await StartAsync();
        for (var i = 1; i <= 6; i++) await _store.AppendCaptureAsync(session, Receive(i, $"本文{i}abc"), new());
        CapturePosition At(long seq, int offset) => new(session, seq, offset);
        await _store.SaveCaptureRangeAsync(game.Id, "同名", At(3, 1), At(3, 4));
        await _store.SaveCaptureRangeAsync(game.Id, "同名", At(3, 4), At(4, 0));
        foreach (var (start, end) in new[] { (At(3, 1), At(3, 4)), (At(3, 0), At(3, 2)), (At(2, 0), At(4, 1)), (At(3, 2), At(3, 3)), (At(2, 0), At(5, 2)) })
            await Assert.ThrowsAsync<CaptureRangeConflictException>(() => _store.SaveCaptureRangeAsync(game.Id, "重なり", start, end));
        var first = (await _store.GetGameCaptureItemsAsync(game.Id, limit: 2, latest: true, textSearch: "本文", unregisteredOnly: true)).ToArray();
        Assert.Equal(new long[] { 5, 6 }, first.Select(item => item.Sequence));
        var older = await _store.GetGameCaptureItemsAsync(game.Id, limit: 3, latest: true, before: first[0].StartPosition, unregisteredOnly: true);
        Assert.Equal(new long[] { 1, 2, 4 }, older.Select(item => item.Sequence));
        await _store.UpsertAsync(new("range-other", "別記録", "other.exe", null, null, null, GameCardStatus.Unknown));
        var other = await _store.GetOrCreateCaptureProfileAsync("range-other");
        var otherSession = await _store.BeginCaptureSessionAsync(other.Id);
        await _store.AppendCaptureAsync(otherSession, Receive(3, "別記録abc"), new());
        await _store.SaveCaptureRangeAsync(other.Id, "同名", new(otherSession, 3, 1), new(otherSession, 3, 4));
        Assert.Single(await _store.GetCaptureRangesAsync(other.Id));
        var branch = await _store.GetOrCreateBranchRecordIdAsync(game.Id, "synthetic-repository", "refs/heads/other");
        var branchSession = await _store.BeginCaptureSessionAsync(branch);
        await _store.AppendCaptureAsync(branchSession, Receive(3, "別枝の本文"), new());
        await _store.SaveCaptureRangeAsync(branch, "同名", new(branchSession, 3, 1), new(branchSession, 3, 4));
        Assert.Single(await _store.GetCaptureRangesAsync(branch));

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> SaveConcurrentAsync(string name)
        {
            await release.Task;
            try { await _store.SaveCaptureRangeAsync(game.Id, name, At(5, 0), At(6, 0)); return true; }
            catch (CaptureRangeConflictException) { return false; }
        }
        var writers = new[] { Task.Run(() => SaveConcurrentAsync("PC")), Task.Run(() => SaveConcurrentAsync("Web")) };
        release.SetResult();
        Assert.Single(await Task.WhenAll(writers), saved => saved);
        Assert.Equal(3, (await _store.GetCaptureRangesAsync(game.Id)).Count);
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "区間は可変item IDではなく原文位置に結び付き再分割後も同じ文字だけを表示し出力する"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#ゲーム単位の本文と任意区間" }
    // fault = "item再生成で区間が消える、または再分割後のitem全体へ範囲を広げる"
    // observable = "item ID変更後の区間の文字列とTXT、範囲外を含む全体原文"
    // observation_boundary = "public-boundary"
    // scope = "raw-position range persistence and clipping"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task RangeKeepsExactRawPositionsAfterRepartition()
    {
        var (profile, session) = await StartAsync();
        await _store.AppendCaptureAsync(session, Receive(1, "前ABC後"), new());
        var original = Assert.Single(await _store.GetGameCaptureItemsAsync(profile.Id));
        var id = await _store.SaveCaptureRangeAsync(profile.Id, "中間", new(session, 1, 1), new(session, 1, 4));
        await _store.SplitCaptureEventAsync(session, 1, [2], [new(null, null), new(null, null)]);
        var parts = await _store.GetGameCaptureItemsAsync(profile.Id, 0, rangeId: id);
        Assert.DoesNotContain(parts, x => x.Id == original.Id);
        Assert.Equal(new[] { "A", "BC" }, parts.Select(x => x.Text));
        Assert.Equal("前ABC後", string.Concat((await _store.GetGameCaptureItemsAsync(profile.Id)).Select(x => x.Text)));
        Assert.Equal("[未判定]" + Environment.NewLine + "A" + Environment.NewLine + Environment.NewLine
            + "[未判定]" + Environment.NewLine + "BC" + Environment.NewLine, ScenarioTextProcessor.FormatTxt(parts));
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "区間の保存は同じゲームの有効な文字境界と非空範囲と名前を検証し失敗を保存済みにしない"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#ゲーム単位の本文と任意区間" }
    // fault = "他ゲームや未保存本文や文字途中の境界を受理する、または失敗時に部分区間を残す"
    // observable = "無効指定の例外と区間0件、元の本文の保持、別ゲームからの範囲読出し拒否"
    // observation_boundary = "public-boundary"
    // scope = "range write and owner validation"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task InvalidRangeDoesNotWriteOrChangeText()
    {
        var (profile, session) = await StartAsync();
        await _store.AppendCaptureAsync(session, Receive(1, "🌅e\u0301朝"), new());
        var item = Assert.Single(await _store.GetGameCaptureItemsAsync(profile.Id));
        await _store.UpsertAsync(new("other", "別", "other.exe", null, null, null, GameCardStatus.Unknown));
        var other = await _store.GetOrCreateCaptureProfileAsync("other");
        var otherSession = await _store.BeginCaptureSessionAsync(other.Id);
        await _store.AppendCaptureAsync(otherSession, Receive(1, "別"), new());
        foreach (var bad in new[] { new CapturePosition(session, 1, 1), new(session, 1, 3), new(session, 9, 0), new(otherSession, 1, 0) })
            await Assert.ThrowsAsync<ArgumentException>(() => _store.SaveCaptureRangeAsync(profile.Id, "章", bad, item.EndPosition));
        await Assert.ThrowsAsync<ArgumentException>(() => _store.SaveCaptureRangeAsync(profile.Id, "章", item.StartPosition, new(otherSession, 1, 1)));
        await Assert.ThrowsAsync<ArgumentException>(() => _store.SaveCaptureRangeAsync(profile.Id, "章", item.EndPosition, item.StartPosition));
        await Assert.ThrowsAsync<ArgumentException>(() => _store.SaveCaptureRangeAsync(profile.Id, "章", item.EndPosition, item.EndPosition));
        foreach (var name in new[] { " ", "章\n名" })
            await Assert.ThrowsAsync<ArgumentException>(() => _store.SaveCaptureRangeAsync(profile.Id, name, item.StartPosition, item.EndPosition));
        Assert.Empty(await _store.GetCaptureRangesAsync(profile.Id));
        Assert.Equal(item, Assert.Single(await _store.GetGameCaptureItemsAsync(profile.Id)));
        var id = await _store.SaveCaptureRangeAsync(profile.Id, "章", item.StartPosition, item.EndPosition);
        await Assert.ThrowsAsync<ArgumentException>(() => _store.GetGameCaptureItemsAsync(other.Id, rangeId: id));
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "プレイ中の区間は開始後から終了までの受理済み本文に固定され取消や未完了終了でも本文保存を止めない"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#ゲーム単位の本文と任意区間" }
    // fault = "開始前や終了後を区間に混ぜる、未完了を自動保存する、または取消で原文まで捨てる"
    // observable = "固定された区間本文、全体本文、二重開始と空終了の拒否、取消と終了後のdraft状態"
    // observation_boundary = "public-boundary"
    // scope = "capture service live range and writer barrier"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task LiveRangeFixesReceivedPositionsWithoutControllingCapture()
    {
        var (profile, _) = await StartAsync();
        var host = new FakeHost();
        await using var manager = new ScenarioCaptureService(_store, host, NullLogger<ScenarioCaptureService>.Instance);
        Assert.Throws<InvalidOperationException>(manager.StartRange);
        await manager.BeginGameAsync("game"); await manager.SelectProcessAsync(Environment.ProcessId);
        var source = Source with { ProcessId = (uint)Environment.ProcessId };
        await manager.SaveRulesAsync(new() { Selections = [new(source.HookCode, source.HookName, source.Context, source.Context2, CaptureRole.Body)] });
        await manager.ConfirmProcessAsync();
        manager.StartRange();
        Assert.Throws<InvalidOperationException>(manager.StartRange);
        Assert.Throws<InvalidOperationException>(() => manager.EndRange());
        Assert.NotNull(manager.Snapshot.RangeStart);
        host.Emit(source, "先頭の区間");
        var first = manager.EndRange();
        host.Emit(source, "区間外");
        manager.StartRange(); host.Emit(source, "区間内");
        var second = manager.EndRange();
        host.Emit(source, "終了後");
        await manager.FlushPendingAsync();
        var firstId = await _store.SaveCaptureRangeAsync(profile.Id, "先頭", first.Start, first.End);
        var secondId = await _store.SaveCaptureRangeAsync(profile.Id, "途中", second.Start, second.End);
        Assert.Equal("先頭の区間", Assert.Single(await _store.GetGameCaptureItemsAsync(profile.Id, rangeId: firstId)).Text);
        Assert.Equal("区間内", Assert.Single(await _store.GetGameCaptureItemsAsync(profile.Id, rangeId: secondId)).Text);
        manager.StartRange(); manager.CancelRange(); Assert.Null(manager.Snapshot.RangeStart);
        manager.StartRange(); host.Emit(source, "未完了でも保存する本文");
        await manager.FinishAsync();
        Assert.Null(manager.Snapshot.RangeStart);
        Assert.Equal(2, (await _store.GetCaptureRangesAsync(profile.Id)).Count);
        Assert.Equal(new[] { "先頭の区間", "区間外", "区間内", "終了後", "未完了でも保存する本文" }, (await _store.GetGameCaptureItemsAsync(profile.Id)).Select(x => x.Text));
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "接続失敗から再試行できプロセスの選び直しは既存本文と確定済みの紐付けを保つ"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#接続と受信確認" }
    // fault = "失敗後に再接続できない、テスト先を直ちに記憶する、または切替時に既存本文を消す"
    // observable = "再接続後のsnapshot、確定前後の本体パス、再読込した全本文と取得回の終了"
    // observation_boundary = "public-boundary"
    // scope = "capture process retry, confirmation and session separation"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task ProcessRetryAndReselectionPreserveConfirmedHistory()
    {
        var (profile, _) = await StartAsync();
        var host = new FakeHost { FailNextConnection = true };
        await using var manager = new ScenarioCaptureService(_store, host, NullLogger<ScenarioCaptureService>.Instance);
        await manager.BeginGameAsync("game");
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.SelectProcessAsync(Environment.ProcessId));
        Assert.False(manager.Snapshot.Connected);
        Assert.True(manager.Snapshot.NeedsProcess);
        Assert.Null((await _store.GetCaptureProfilesAsync()).Single().BodyExecutablePath);
        await manager.SelectProcessAsync(Environment.ProcessId);
        var source = Source with { ProcessId = (uint)Environment.ProcessId };
        host.Emit(source, "テスト中の文章");
        await manager.SaveRulesAsync(new() { Selections = [new(source.HookCode, source.HookName, source.Context, source.Context2, CaptureRole.Body)] });
        await manager.ConfirmProcessAsync();
        host.Emit(source, "「確定した本文」");
        await manager.FlushPendingAsync();
        var first = manager.Snapshot.SessionId!.Value;
        host.Path = "C:\\different-game.exe";
        await manager.SelectProcessAsync(Environment.ProcessId);
        Assert.True(manager.Snapshot.Preview);
        Assert.Null(manager.Snapshot.SessionId);
        Assert.Equal(Environment.ProcessPath, (await _store.GetCaptureProfilesAsync()).Single().BodyExecutablePath);
        Assert.NotNull((await _store.GetCaptureSessionsAsync(profile.Id)).Single(x => x.Id == first).EndedAt);
        host.Emit(source, "切替後のテスト");
        await manager.ConfirmProcessAsync();
        host.Emit(source, "「切替後の本文」");
        await manager.FinishAsync();
        Assert.Equal(host.Path, (await _store.GetCaptureProfilesAsync()).Single().BodyExecutablePath);
        Assert.Equal(new[] { "「確定した本文」", "「切替後の本文」" }, (await _store.GetGameCaptureItemsAsync(profile.Id, 0)).Select(x => x.Text));
        using var process = Process.GetCurrentProcess();
        Assert.False(process.HasExited);
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "ゲーム本体の検索はウィンドウ名・プロセス名・PID・パスを部分一致で探せる"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#接続と受信確認" }
    // fault = "プロセス名だけを検索する、または英字の大小で該当候補を落とす"
    // observable = "各検索語と非該当語に対するprocess検索の一致結果"
    // observation_boundary = "component-behavior"
    // scope = "capture process search"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public void ProcessSearchFindsWindowNamePidAndPath()
    {
        var process = new CaptureProcess(12345, "story-engine", "C:\\Games\\story.exe", "風待ちの街");
        foreach (var query in new[] { "風待ち", "STORY-ENGINE", "234", "games\\story", "  風待ち  ", "" })
            Assert.True(process.Matches(query));
        Assert.False(process.Matches("another-game"));
    }

    // @test-value v2
    // kind = "compatibility"
    // claim = "固定分類での閲覧とTXTは保存済みの独自分類名と同種別の本文を欠かさない"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#原文と分類" }
    // fault = "分類絞り込みが最初のラベルIDだけを読み同種別の独自名データを除外する"
    // observable = "再読込した分類名と本文、種別指定の全件・ページ・TXT、非該当種別の結果"
    // observation_boundary = "public-boundary"
    // scope = "existing capture label references and fixed-kind retrieval"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task FixedKindFilterKeepsExistingCustomClassification()
    {
        var (profile, session) = await StartAsync();
        long label;
        await using (var connection = new SqliteConnection($"Data Source={_database.DatabasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO CaptureLabels(CaptureGameId,Name,Kind) VALUES($game,'心の声',0) RETURNING Id";
            command.Parameters.AddWithValue("$game", profile.Id);
            label = (long)(await command.ExecuteScalarAsync())!;
        }
        await _store.AppendCaptureAsync(session, Receive(1, "「発言」"), new());
        await _store.AppendCaptureAsync(session, Receive(2, "内心") with { LabelId = label }, new());
        await _store.AppendCaptureAsync(session, Receive(3, "地の文"), new() { OutsideIsNarration = true });
        var reopened = _database.OpenStore();
        var dialogue = await reopened.GetGameCaptureItemsAsync(profile.Id, 0, kind: CaptureKind.Dialogue);
        Assert.Equal(new[] { "「発言」", "内心" }, dialogue.Select(x => x.Text));
        Assert.Equal(new[] { "セリフ", "心の声" }, dialogue.Select(x => x.LabelName));
        Assert.Equal("内心", Assert.Single(await reopened.GetGameCaptureItemsAsync(profile.Id, 1, 1, kind: CaptureKind.Dialogue)).Text);
        Assert.Equal("地の文", Assert.Single(await reopened.GetGameCaptureItemsAsync(profile.Id, 0, kind: CaptureKind.Narration)).Text);
        Assert.Contains("[心の声：話者未確定]", ScenarioTextProcessor.FormatTxt(dialogue));
        Assert.Equal(3, (await reopened.GetGameCaptureItemsAsync(profile.Id, 0)).Count);
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "取得元ごとの受信例は到着順と識別を保ち直近5件・各1500文字・256候補に収まり、切詰め例は判定せず切断で破棄される"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#接続と受信確認" }
    // fault = "候補更新で並べ替える、取得元間で例を混ぜる、上限なく保持する、切詰め本文を判定する、または切断後もテスト本文を残す"
    // observable = "snapshotの候補順・各sampleの連番と本文と切詰め表示・切断後の候補"
    // observation_boundary = "public-boundary"
    // scope = "capture candidate sample retention"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task CandidateSamplesKeepBoundedRecentCallbacksAndSourceOrder()
    {
        await StartAsync();
        var host = new FakeHost();
        await using var manager = new ScenarioCaptureService(_store, host, NullLogger<ScenarioCaptureService>.Instance);
        await manager.BeginGameAsync("game"); await manager.SelectProcessAsync(Environment.ProcessId);
        var source = Source with { ProcessId = (uint)Environment.ProcessId };
        var other = source with { Address = source.Address + 1 };
        host.Emit(source, "最初"); host.Emit(other, "別の取得元");
        for (var i = 0; i < 6; i++) host.Emit(source, $"受信{i}");
        var snapshot = manager.Snapshot;
        Assert.Equal(new[] { source, other }, snapshot.Candidates.Select(x => x.Source));
        Assert.Equal(new[] { "受信1", "受信2", "受信3", "受信4", "受信5" }, snapshot.Candidates[0].Samples.Select(x => x.Text));
        Assert.Equal(new long[] { 4, 5, 6, 7, 8 }, snapshot.Candidates[0].Samples.Select(x => x.Sequence));
        Assert.Equal("別の取得元", Assert.Single(snapshot.Candidates[1].Samples).Text);
        host.Emit(source, new string('長', 1501));
        var last = manager.Snapshot.Candidates[0].Samples[^1];
        Assert.True(last.Truncated); Assert.Equal(1500, last.Text.Length);
        await manager.SaveRulesAsync(new() { Selections = [new(source.HookCode, source.HookName, source.Context, source.Context2, CaptureRole.Body)] }, source);
        Assert.NotEmpty(manager.Snapshot.PreviewItems);
        Assert.DoesNotContain(manager.Snapshot.PreviewItems, item => item.RawText == last.Text);
        Assert.Equal(snapshot.Candidates[0].Samples[^1].ReceivedAt, manager.Snapshot.Candidates[0].Samples[^2].ReceivedAt);
        for (var i = 0; i < 260; i++) host.Emit(source with { Address = (ulong)(1000 + i) }, "候補");
        Assert.Equal(256, manager.Snapshot.Candidates.Length);
        Assert.All(manager.Snapshot.Candidates, candidate => Assert.InRange(candidate.Samples.Length, 1, 5));
        await manager.FinishAsync();
        Assert.Empty(manager.Snapshot.Candidates);
    }

    /// <summary>プレビューとSQLiteの両方で、前後の未判定範囲ではなく唯一の明示セリフに名前を割り当てることを確認する。</summary>
    // @test-value v2
    // kind = "invariant"
    // claim = "テスト結果は現在の用途・分割・固定分類を再計算し、名前登録なしで正式記録と同じ話者・本文・TXTを生成する"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#接続と受信確認" }
    // fault = "試験専用の分類や話者処理を使う、ルール変更前の結果を残す、または試験本文を履歴へ保存する"
    // observable = "snapshotの分割・分類・話者・TXTと同じ入力の正式保存結果、試験中のDB本文件数と確定後の原文"
    // observation_boundary = "public-boundary"
    // scope = "in-memory preview processing and formal recording boundary"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task PreviewRecomputesCurrentRulesUsingFormalTextProcessingWithoutSavingSamples()
    {
        var (profile, oracleSession) = await StartAsync();
        var host = new FakeHost();
        await using var manager = new ScenarioCaptureService(_store, host, NullLogger<ScenarioCaptureService>.Instance);
        await manager.BeginGameAsync("game"); await manager.SelectProcessAsync(Environment.ProcessId);
        var source = Source with { ProcessId = (uint)Environment.ProcessId };
        var nameSource = source with { Address = 101, HookName = "name" };
        var rules = new CaptureRules { Selections = [
            new(source.HookCode, source.HookName, source.Context, source.Context2, CaptureRole.Body),
            new(nameSource.HookCode, nameSource.HookName, nameSource.Context, nameSource.Context2, CaptureRole.Name)] };
        await manager.SaveRulesAsync(rules);
        const string raw = "朝「おはよう」余韻";
        host.Emit(source, raw); host.Emit(nameSource, " 美咲 ");
        Assert.Equal(new CaptureKind?[] { null, CaptureKind.Dialogue, null }, manager.Snapshot.PreviewItems.Select(x => x.Kind));
        await Task.Delay(2100);
        var preview = manager.Snapshot.PreviewItems;
        Assert.Equal(raw, string.Concat(preview.Select(x => x.Text)));
        Assert.Equal("美咲", Assert.Single(preview, x => x.Kind == CaptureKind.Dialogue).Speaker);
        Assert.All(preview.Where(x => x.Kind is null), item => Assert.Null(item.Speaker));
        Assert.Empty(await _store.GetGameCaptureItemsAsync(profile.Id, 0));
        Assert.Empty((await _store.GetCaptureProfilesAsync()).Single().Rules.Selections);
        foreach (var candidate in manager.Snapshot.Candidates)
            foreach (var sample in candidate.Samples)
                await _store.AppendCaptureAsync(oracleSession, new(sample.Sequence, sample.ReceivedAt, candidate.Source, sample.Text, candidate.Role, candidate.LabelId), rules);
        await _store.ResolveCaptureSpeakersAsync(oracleSession, preview[0].ReceivedAt, DateTimeOffset.UtcNow);
        Assert.Equal(ScenarioTextProcessor.FormatTxt(await _store.GetCaptureItemsAsync(oracleSession)), ScenarioTextProcessor.FormatTxt(preview));
        await manager.SaveRulesAsync(rules with { Selections = [rules.Selections[0] with { Role = CaptureRole.None }, rules.Selections[1]] });
        Assert.Empty(manager.Snapshot.PreviewItems);
        var narration = Assert.Single(await _store.GetCaptureLabelsAsync(profile.Id), x => x.Kind == CaptureKind.Narration);
        await manager.SaveRulesAsync(rules with { Selections = [rules.Selections[0] with { LabelId = narration.Id }, rules.Selections[1]] });
        var fixedPreview = manager.Snapshot.PreviewItems;
        Assert.Equal(new[] { "朝", "「おはよう」", "余韻" }, fixedPreview.Select(x => x.Text));
        Assert.All(fixedPreview, x => { Assert.Equal(CaptureKind.Narration, x.Kind); Assert.Null(x.Speaker); });
        await manager.SaveRulesAsync(rules with { SplitDialogue = false });
        var whole = Assert.Single(manager.Snapshot.PreviewItems);
        Assert.Equal(raw, whole.Text); Assert.Null(whole.Kind);
        await manager.ConfirmProcessAsync();
        Assert.Empty(manager.Snapshot.PreviewItems);
        Assert.All(manager.Snapshot.Candidates, candidate => Assert.Empty(candidate.Samples));
        var fullRaw = new string('文', 1600);
        host.Emit(source, fullRaw);
        await manager.FlushPendingAsync();
        var recorded = Assert.Single(await _store.GetCaptureItemsAsync(manager.Snapshot.SessionId!.Value));
        Assert.Equal(fullRaw, recorded.RawText); Assert.Equal(1, recorded.Sequence);
        await manager.SelectProcessAsync(Environment.ProcessId);
        Assert.Empty(manager.Snapshot.Candidates); Assert.Empty(manager.Snapshot.PreviewItems);
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "履歴検索は名前・本文の独立した部分一致と区間・分類をANDで組み合わせ、空条件は制限せず、一致後にページを切る"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#UIとTXT" }
    // fault = "名前と本文をORで照合する、非表示の話者・区間外原文を検索する、検索語をLIKEとして扱う、または検索前にページを切る"
    // observable = "検索・区間・分類・ページ指定で再読込した本文とTXT"
    // observation_boundary = "public-boundary"
    // scope = "capture history search and paging"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task HistorySearchUsesDisplayedTextAndEffectiveSpeakerBeforePaging()
    {
        var (profile, session) = await StartAsync();
        await _store.AppendCaptureAsync(session, Receive(1, "外🌅「ÉCHO%_」末尾"), new() { OutsideIsNarration = true });
        await _store.AppendCaptureAsync(session, Receive(2, "「二番目」"), new());
        await _store.AppendCaptureAsync(session, Receive(3, "「三番目」"), new());
        await _store.AppendCaptureAsync(session, Receive(4, "未判定%_"), new());
        var items = await _store.GetGameCaptureItemsAsync(profile.Id, 0);
        var dialogue = items.Single(x => x.Sequence == 1 && x.Kind == CaptureKind.Dialogue);
        var narration = items.First(x => x.Kind == CaptureKind.Narration);
        foreach (var item in items.Where(x => x.Kind == CaptureKind.Dialogue))
            await _store.SetCaptureSpeakerAsync(session, item.Id, "Alice");
        await _store.SetCaptureSpeakerAsync(session, narration.Id, "Hidden");
        await _store.AppendCaptureAsync(session, Receive(5, "「ÉCHO%_」"), new());
        var otherSpeaker = Assert.Single(await _store.GetGameCaptureItemsAsync(profile.Id, 1, latest: true));
        await _store.SetCaptureSpeakerAsync(session, otherSpeaker.Id, "Bob");
        await _store.AppendCaptureAsync(session, Receive(6, "ALICE本文だけ"), new());
        var range = await _store.SaveCaptureRangeAsync(profile.Id, "引用内", dialogue.StartPosition with { Offset = dialogue.Start + 1 }, dialogue.EndPosition with { Offset = dialogue.Start + dialogue.Length - 1 });
        var combined = await _store.GetGameCaptureItemsAsync(profile.Id, rangeId: range, kind: CaptureKind.Dialogue, textSearch: " écho%_ ", speakerSearch: " lic ");
        Assert.Equal("ÉCHO%_", Assert.Single(combined).Text);
        Assert.Equal("[セリフ：Alice]\nÉCHO%_", ScenarioTextProcessor.FormatTxt(combined).ReplaceLineEndings("\n").TrimEnd());
        Assert.Empty(await _store.GetGameCaptureItemsAsync(profile.Id, rangeId: range, textSearch: "外", speakerSearch: "Alice"));
        Assert.Empty(await _store.GetGameCaptureItemsAsync(profile.Id, rangeId: range, textSearch: "「"));
        Assert.Empty(await _store.GetGameCaptureItemsAsync(profile.Id, rangeId: range, speakerSearch: "Bob"));
        Assert.Empty(await _store.GetGameCaptureItemsAsync(profile.Id, textSearch: "存在しない", speakerSearch: "Alice"));
        Assert.Empty(await _store.GetGameCaptureItemsAsync(profile.Id, textSearch: "ÉCHO", speakerSearch: "存在しない"));
        Assert.Empty(await _store.GetGameCaptureItemsAsync(profile.Id, speakerSearch: "Hidden"));
        Assert.Empty(await _store.GetGameCaptureItemsAsync(profile.Id, textSearch: "Bob"));
        Assert.Equal("ALICE本文だけ", Assert.Single(await _store.GetGameCaptureItemsAsync(profile.Id, textSearch: "alice")).Text);
        Assert.Equal(new[] { "「ÉCHO%_」", "未判定%_", "「ÉCHO%_」" }, (await _store.GetGameCaptureItemsAsync(profile.Id, 0, textSearch: "%_")).Select(x => x.Text));
        Assert.Equal("未判定%_", Assert.Single(await _store.GetGameCaptureItemsAsync(profile.Id, unclassifiedOnly: true, textSearch: "%_")).Text);
        Assert.Equal("「二番目」", Assert.Single(await _store.GetGameCaptureItemsAsync(profile.Id, 1, 1, kind: CaptureKind.Dialogue, speakerSearch: "ALICE")).Text);
        Assert.Equal("「三番目」", Assert.Single(await _store.GetGameCaptureItemsAsync(profile.Id, 1, 1, textSearch: "番目", speakerSearch: "ALICE")).Text);
        Assert.Empty(await _store.GetGameCaptureItemsAsync(profile.Id, 1, 2, textSearch: "番目", speakerSearch: "ALICE"));
        Assert.Equal(new long[] { 2, 3 }, (await _store.GetGameCaptureItemsAsync(profile.Id, 2, latest: true, speakerSearch: "alice")).Select(x => x.Sequence));
        var all = await _store.GetGameCaptureItemsAsync(profile.Id, 0, textSearch: "  ", speakerSearch: "alice");
        Assert.Equal(3, all.Count);
        Assert.Contains("「三番目」", ScenarioTextProcessor.FormatTxt(all));
        Assert.Equal(3, (await _store.GetGameCaptureItemsAsync(profile.Id, 0, labelId: dialogue.LabelId, speakerSearch: "alice")).Count);
        Assert.Empty(await _store.GetGameCaptureItemsAsync(profile.Id, kind: CaptureKind.Narration, speakerSearch: "alice"));
        Assert.Equal(8, (await _store.GetGameCaptureItemsAsync(profile.Id, 0, textSearch: " ", speakerSearch: "\t")).Count);
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "選択削除は選択した分割片の原文全体だけを消し、残る本文・名前受信・区間位置を保持する"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#保存と登録削除" }
    // fault = "選択片だけ消して原文を再適用で復活させる、別原文や名前を消す、または区間を削除する"
    // observable = "削除確認の原文と分割数、再読込した本文・区間・件数と再適用後の本文"
    // observation_boundary = "public-boundary"
    // scope = "capture original-event deletion"
    // lifecycle = "permanent"
    // impact = "利用者が消した原文の復活や別本文の消失を防ぐ"
    // distinction = "既存の分割・再適用testでは原文削除と区間保持を検証できない"
    // @end-test-value
    [Fact]
    public async Task DeletingSelectedPieceRemovesWholeOriginalAndKeepsRangesAndOtherEvents()
    {
        var (profile, session) = await StartAsync();
        const string raw = "朝「会話」余韻";
        await _store.AppendCaptureAsync(session, Receive(1, raw), new() { OutsideIsNarration = true });
        await _store.AppendCaptureAsync(session, Receive(2, "残す本文"), new());
        await _store.AppendCaptureAsync(session, Receive(3, "名前", CaptureRole.Name), new());
        var items = await _store.GetGameCaptureItemsAsync(profile.Id, 0);
        var rangeId = await _store.SaveCaptureRangeAsync(profile.Id, "消える区間", items[0].StartPosition, items[2].EndPosition);
        var range = Assert.Single(await _store.GetCaptureRangesAsync(profile.Id));
        var target = Assert.Single(await _store.GetCaptureDeletionTargetsAsync(profile.Id, [items[0].Id, items[1].Id, items[1].Id]));
        Assert.Equal(new CaptureEventKey(session, 1), target.Key);
        Assert.Equal(raw, target.RawText); Assert.Equal(3, target.ItemCount);
        await _store.DeleteCaptureEventsAsync(profile.Id, [target.Key, target.Key]);
        await _store.ReapplyCaptureRulesAsync(session, items.Select(x => x.Id).ToArray(), new() { SplitDialogue = false });
        var reopened = _database.OpenStore();
        Assert.Equal("残す本文", Assert.Single(await reopened.GetGameCaptureItemsAsync(profile.Id, 0)).Text);
        Assert.Equal(new CaptureHistoryCounts(1, 2, 1), await reopened.GetCaptureHistoryCountsAsync(profile.Id));
        Assert.Equal(range, Assert.Single(await reopened.GetCaptureRangesAsync(profile.Id)));
        Assert.Empty(await reopened.GetGameCaptureItemsAsync(profile.Id, rangeId: rangeId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.SplitCaptureEventAsync(session, 1, []));
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "履歴全削除は対象ゲームの全受信・区間・取得回・取得元だけを消し設定・分類・ゲーム登録と別ゲーム履歴を保つ"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#保存と登録削除" }
    // fault = "名前受信や取得元を残す、設定や分類を消す、または別ゲームを削除する"
    // observable = "全削除前後の履歴件数・取得回・取得元数と設定・分類・登録・別ゲームの公開読出し値"
    // observation_boundary = "public-boundary"
    // scope = "profile-scoped full capture history deletion"
    // lifecycle = "permanent"
    // impact = "消す対象外の利用者設定と履歴の損失を防ぐ"
    // distinction = "schema初期化testは削除処理の所有者境界と関連行の除去を通らない"
    // @end-test-value
    [Fact]
    public async Task ClearHistoryKeepsSettingsRegistrationLabelsAndOtherProfile()
    {
        var (profile, session) = await StartAsync();
        profile = profile with { Enabled = false, BodyExecutablePath = "C:\\game.exe", Rules = new() { Names = ["保存名"], SplitDialogue = false } };
        await _store.SaveCaptureProfileAsync(profile);
        await _store.AppendCaptureAsync(session, Receive(1, "本文"), new());
        await _store.AppendCaptureAsync(session, Receive(2, "名前", CaptureRole.Name), new());
        var item = Assert.Single(await _store.GetGameCaptureItemsAsync(profile.Id));
        await _store.SaveCaptureRangeAsync(profile.Id, "区間", item.StartPosition, item.EndPosition);
        var labels = await _store.GetCaptureLabelsAsync(profile.Id);
        var game = await _store.FindByIdAsync("game");
        await _store.UpsertAsync(new("other", "別作品", "other.exe", null, null, null, GameCardStatus.Unknown));
        var other = await _store.GetOrCreateCaptureProfileAsync("other");
        var otherSession = await _store.BeginCaptureSessionAsync(other.Id);
        await _store.AppendCaptureAsync(otherSession, Receive(1, "別作品の本文"), new());
        Assert.Equal(new CaptureHistoryCounts(1, 2, 1), await _store.GetCaptureHistoryCountsAsync(profile.Id));
        await _store.ClearCaptureHistoryAsync(profile.Id);
        Assert.Equal(new CaptureHistoryCounts(0, 0, 0), await _store.GetCaptureHistoryCountsAsync(profile.Id));
        Assert.Empty(await _store.GetCaptureSessionsAsync(profile.Id));
        Assert.Equal(labels, await _store.GetCaptureLabelsAsync(profile.Id));
        Assert.Equal(game, await _store.FindByIdAsync("game"));
        var saved = (await _store.GetCaptureProfilesAsync()).Single(x => x.Id == profile.Id);
        Assert.Equal(profile.Enabled, saved.Enabled); Assert.Equal(profile.BodyExecutablePath, saved.BodyExecutablePath);
        Assert.False(saved.Rules.SplitDialogue); Assert.Equal(profile.Rules.Names, saved.Rules.Names);
        Assert.Equal("別作品の本文", Assert.Single(await _store.GetGameCaptureItemsAsync(other.Id)).Text);
        await using var connection = new SqliteConnection($"Data Source={_database.DatabasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM CaptureSources WHERE SessionId=$session";
        command.Parameters.AddWithValue("$session", session);
        Assert.Equal(0L, await command.ExecuteScalarAsync());
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "削除集合に別ゲーム・欠落・名前受信が混ざると全体を拒否し、有効な本文を部分削除しない"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#保存と登録削除" }
    // fault = "無効なIDを無視する、所有者を検証しない、または先行する有効対象をcommitする"
    // observable = "確認取得・削除の例外と失敗後の両ゲーム履歴件数・本文"
    // observation_boundary = "public-boundary"
    // scope = "capture deletion ownership and transaction atomicity"
    // lifecycle = "permanent"
    // risk_tags = ["irreversible-data-loss"]
    // @end-test-value
    [Fact]
    public async Task InvalidDeletionTargetsRejectWholeSelectionWithoutPartialWrites()
    {
        var (profile, session) = await StartAsync();
        await _store.AppendCaptureAsync(session, Receive(1, "対象"), new());
        await _store.AppendCaptureAsync(session, Receive(2, "名前", CaptureRole.Name), new());
        var item = Assert.Single(await _store.GetGameCaptureItemsAsync(profile.Id));
        await _store.UpsertAsync(new("other", "別作品", "other.exe", null, null, null, GameCardStatus.Unknown));
        var other = await _store.GetOrCreateCaptureProfileAsync("other");
        var otherSession = await _store.BeginCaptureSessionAsync(other.Id);
        await _store.AppendCaptureAsync(otherSession, Receive(1, "保護対象"), new());
        var otherItem = Assert.Single(await _store.GetGameCaptureItemsAsync(other.Id));
        await Assert.ThrowsAsync<ArgumentException>(() => _store.GetCaptureDeletionTargetsAsync(profile.Id, [item.Id, otherItem.Id]));
        await Assert.ThrowsAsync<ArgumentException>(() => _store.GetCaptureDeletionTargetsAsync(profile.Id, [item.Id, long.MaxValue]));
        foreach (var invalid in new[] { new CaptureEventKey(otherSession, 1), new CaptureEventKey(session, 999), new CaptureEventKey(session, 2) })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => _store.DeleteCaptureEventsAsync(profile.Id, [new(session, 1), invalid]));
            Assert.Equal(new CaptureHistoryCounts(1, 2, 0), await _store.GetCaptureHistoryCountsAsync(profile.Id));
            Assert.Equal("対象", Assert.Single(await _store.GetGameCaptureItemsAsync(profile.Id)).Text);
            Assert.Equal("保護対象", Assert.Single(await _store.GetGameCaptureItemsAsync(other.Id)).Text);
        }
        await Assert.ThrowsAsync<ArgumentException>(() => _store.ClearCaptureHistoryAsync(long.MaxValue));
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "区間の改名・削除は同じゲームの定義だけを変更し、原文と本文を変更しない"
    // oracle = { type = "contract", ref = "docs/design/scenario-extraction.md#ゲーム単位の本文と任意区間" }
    // fault = "別所有者の区間を操作する、不正な名前を保存する、または区間削除で本文を消す"
    // observable = "区間名・位置と不正操作の例外、操作前後の本文・原文件数"
    // observation_boundary = "public-boundary"
    // scope = "capture range definition management"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task RangeRenameAndDeleteOnlyChangeOwnedDefinition()
    {
        var (profile, session) = await StartAsync();
        await _store.AppendCaptureAsync(session, Receive(1, "「本文」"), new());
        var item = Assert.Single(await _store.GetGameCaptureItemsAsync(profile.Id));
        var id = await _store.SaveCaptureRangeAsync(profile.Id, "区間", item.StartPosition, item.EndPosition);
        var original = Assert.Single(await _store.GetCaptureRangesAsync(profile.Id));
        foreach (var invalid in new[] { " ", "a\nb", "a\rb" })
            await Assert.ThrowsAsync<ArgumentException>(() => _store.UpdateCaptureRangeAsync(profile.Id, id, invalid, []));
        await Assert.ThrowsAsync<ArgumentException>(() => _store.UpdateCaptureRangeAsync(long.MaxValue, id, "別", []));
        await Assert.ThrowsAsync<ArgumentException>(() => _store.DeleteCaptureRangeAsync(long.MaxValue, id));
        Assert.Equal(original, Assert.Single(await _store.GetCaptureRangesAsync(profile.Id)));
        await _store.UpdateCaptureRangeAsync(profile.Id, id, "  新しい名前  ", []);
        Assert.Equal(original with { Name = "新しい名前" }, Assert.Single(await _store.GetCaptureRangesAsync(profile.Id)));
        await _store.DeleteCaptureRangeAsync(profile.Id, id);
        Assert.Empty(await _store.GetCaptureRangesAsync(profile.Id));
        Assert.Equal(item, Assert.Single(await _store.GetGameCaptureItemsAsync(profile.Id)));
        Assert.Equal(new CaptureHistoryCounts(1, 1, 0), await _store.GetCaptureHistoryCountsAsync(profile.Id));
    }

    [Fact]
    public async Task RangeBoundariesCanTouchButFailedUpdatesKeepTheSavedDefinition()
    {
        var (profile, session) = await StartAsync();
        const string body = "前🎮中😀後";
        await _store.AppendCaptureAsync(session, Receive(1, body), new());
        var original = Assert.Single(await _store.GetGameCaptureItemsAsync(profile.Id));
        CapturePosition At(int offset) => new(session, 1, offset);

        var first = await _store.SaveCaptureRangeAsync(profile.Id, "前半", At(0), At(1));
        var second = await _store.SaveCaptureRangeAsync(profile.Id, "後半", At(6), At(7));
        await _store.UpdateCaptureRangeAsync(profile.Id, first, "前の区間", ["前"], new(profile.Id, At(0), At(6)));
        await Assert.ThrowsAsync<CaptureRangeConflictException>(() =>
            _store.UpdateCaptureRangeAsync(profile.Id, first, "保存しない", ["変更しない"], new(profile.Id, At(0), At(7))));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _store.UpdateCaptureRangeAsync(profile.Id, first, "保存しない", [], new(profile.Id, At(0), At(2))));

        var ranges = await _store.GetCaptureRangesAsync(profile.Id);
        Assert.Equal(first, ranges[0].Id);
        Assert.Equal("前の区間", ranges[0].Name);
        Assert.Equal(new[] { "前" }, ranges[0].Tags);
        Assert.Equal(second, ranges[1].Id);
        Assert.Equal(ranges[1].Start, ranges[0].End);
        Assert.Equal("前🎮中😀", Assert.Single(await _store.GetGameCaptureItemsAsync(profile.Id, rangeId: first)).Text);
        Assert.Equal("後", Assert.Single(await _store.GetGameCaptureItemsAsync(profile.Id, rangeId: second)).Text);
        Assert.Equal(original, Assert.Single(await _store.GetGameCaptureItemsAsync(profile.Id)));
    }

    private sealed class FakeHost : ILunaCaptureHost
    {
        public event Action<CaptureSource, string>? Output;
        public event Action<uint, bool>? ConnectionChanged;
        public int Connections, Detaches;
        public bool FailNextConnection;
        public string Path = Environment.ProcessPath!;
        public Task ConnectAsync(int processId) { Connections++; if (FailNextConnection) { FailNextConnection = false; throw new InvalidOperationException("test failure"); } ConnectionChanged?.Invoke((uint)processId, true); return Task.CompletedTask; }
        public void Detach(int processId) { Detaches++; ConnectionChanged?.Invoke((uint)processId, false); }
        public IReadOnlyList<CaptureProcess> GetProcesses() => [new(Environment.ProcessId, "test-body", Path, "テスト用ゲーム")];
        public CaptureProcess? GetForegroundProcess() => GetProcesses()[0];
        public void Emit(CaptureSource source, string text) => Output?.Invoke(source, text);
    }

    // @test-value v2
    // kind = "compatibility"
    // claim = "抽出テーブルの追加初期化は既存のゲーム・セーブリンク・同期履歴を保持する"
    // oracle = { type = "contract", ref = "README.md#互換性とデータ保護" }
    // fault = "新機能の初期化で既存テーブルや行を作り直す"
    // observable = "初期化前後のゲーム・リンク・履歴の公開store読出し値"
    // observation_boundary = "public-boundary"
    // scope = "existing SQLite schema initialization"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task CaptureSchemaAdditionPreservesExistingLibraryData()
    {
        await StartAsync();
        var game = (await _store.FindByIdAsync("game"))! with { RelatedRepositoryPath = "C:\\repository", IsPinned = true };
        GameSaveLinkItem[] links = [new("link", "game", "セーブ", "C:\\local", "C:\\target", 0, true)];
        await _store.SetPinnedAsync(game.Id, game.IsPinned);
        await _store.UpdateAsync(game, links);
        var time = DateTimeOffset.UtcNow;
        await _store.AppendAsync(new(0, "repo", RepositorySyncHistoryStatus.Succeeded, time, time, 0, "pull", "fixture"));
        var history = (await _store.GetLatestByRepositoryIdsAsync(["repo"], 10))["repo"];
        // Remove only capture tables in this test-owned database to model the deployed pre-capture schema.
        await using (var connection = new SqliteConnection($"Data Source={_database.DatabasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA foreign_keys=OFF;
                DROP TABLE ScenarioSceneConnections; DROP TABLE ScenarioSceneTags; DROP TABLE ScenarioSceneRanges; DROP TABLE ScenarioScenes;
                DROP TABLE CaptureRangeTags; DROP TABLE ScenarioGameTags;
                DROP TABLE ScenarioMatchProgress; DROP TABLE ScenarioMatchRanges; DROP TABLE ScenarioSequenceIndex; DROP TABLE ScenarioMaterialState;
                DROP TABLE ScenarioFlowRegions; DROP TABLE ScenarioFlowCuts;
                DROP TABLE CaptureEventImages; DROP TABLE CaptureImages;
                DROP TABLE CaptureRanges; DROP TABLE CaptureItems; DROP TABLE CaptureEvents; DROP TABLE CaptureSources;
                DROP TABLE CaptureSessions; DROP TABLE CaptureLabels; DROP TABLE CaptureGames;
                """;
            await command.ExecuteNonQueryAsync();
        }
        var upgraded = _database.OpenStore();
        var profile = await upgraded.GetOrCreateCaptureProfileAsync("game");
        Assert.Equal(game, await upgraded.FindByIdAsync("game"));
        Assert.Equal(links, await upgraded.GetByGameIdAsync("game"));
        Assert.Equal(history, (await upgraded.GetLatestByRepositoryIdsAsync(["repo"], 10))["repo"]);
        Assert.Equal(new[] { CaptureKind.Dialogue, CaptureKind.Narration }, (await upgraded.GetCaptureLabelsAsync(profile.Id)).Select(x => x.Kind));
    }

    public void Dispose() => _database.Dispose();
}
