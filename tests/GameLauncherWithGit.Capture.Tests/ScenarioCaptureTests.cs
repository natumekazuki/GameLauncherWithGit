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
        var profile = (await _store.GetOrCreateCaptureProfileAsync("game")) with { Enabled = true };
        await _store.SaveCaptureProfileAsync(profile);
        return (profile, await _store.BeginCaptureSessionAsync(profile.Id));
    }
    private static CaptureReceived Receive(long sequence, string text, CaptureRole role = CaptureRole.Body, DateTimeOffset? time = null) =>
        new(sequence, time ?? DateTimeOffset.UtcNow, Source, text, role);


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
        Assert.Equal(new[] { "「確定した本文」", "「切替後の本文」" }, (await _store.ReadRecordForTestAsync(profile.Id)).Select(x => x.Text));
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
        Assert.Empty(await _store.ReadRecordForTestAsync(profile.Id));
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
                DROP TABLE ScenarioMatchProgress; DROP TABLE ScenarioMatchRanges; DROP TABLE ScenarioSequenceIndex; DROP TABLE ScenarioMaterialState;
                DROP TABLE CaptureDiscontinuities; DROP TABLE CaptureBookmarks; DROP TABLE CaptureDeletedSpans;
                DROP TABLE CaptureEventImages; DROP TABLE CaptureImages;
                DROP TABLE CaptureItems; DROP TABLE CaptureEvents; DROP TABLE CaptureSources;
                DROP TABLE CaptureSessions; DROP TABLE CaptureLabels; DROP TABLE ScenarioBranchHistory; DROP TABLE CaptureGames;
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

    [Fact]
    public async Task NameCapturedAfterPauseDoesNotFillEarlierDialogue()
    {
        var (profile, session) = await StartAsync();
        var moment = DateTimeOffset.UtcNow.AddSeconds(-10);
        var source = new CaptureSource(100, 1, 2, 0, "body", "body");
        var name = source with { Address = 9, HookName = "name" };
        var rules = new CaptureRules();
        await _store.AppendCaptureAsync(session, new(1, moment, source, "「合成の発言」", CaptureRole.Body), rules);
        await _store.AppendCaptureAsync(session, new(2, moment.AddMilliseconds(20), name, "別の話者", CaptureRole.Name), rules, startsAfterGap: true);
        await _store.ResolveCaptureSpeakersAsync(session, moment, DateTimeOffset.UtcNow);
        var item = Assert.Single(await _store.ReadRecordForTestAsync(profile.Id));
        Assert.Null(item.Speaker);
    }

    public void Dispose() => _database.Dispose();
}
