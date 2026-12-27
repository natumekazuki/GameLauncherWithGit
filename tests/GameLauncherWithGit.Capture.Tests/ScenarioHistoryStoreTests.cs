using System.IO.Compression;
using System.Text.Json;
using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Infrastructure.Abstractions;
using GameLauncherWithGit.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GameLauncherWithGit.Capture.Tests;

public sealed class ScenarioHistoryStoreTests : IDisposable
{
    private const string Repo = "synthetic/repo";
    private const string Main = "refs/heads/main";
    private const string Alternate = "refs/heads/route/alternate";
    private static readonly CaptureSource Source = new(1, 2, 3, 0, "hook", "body");
    private static readonly DateTimeOffset Time = new(2026, 11, 26, 0, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/l1sAAAAASUVORK5CYII=");
    private readonly string _directory = Path.Combine(Environment.GetEnvironmentVariable("SCENARIO_TEST_ROOT") ?? Path.GetTempPath(),
        "branch-history-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_directory, "synthetic.db");

    // @test-value v2
    // kind = "compatibility"
    // claim = "枝対応前の親記録と保存設定をそのまま読み、枝の記録IDを作品・repo・完全refの組で永続化する"
    // oracle = { type = "contract", ref = "IScenarioHistoryStore; Session Graph play-recording-web: scenario-branch-record-vs-profile; README.md#互換性とデータ保護" }
    // fault = "旧履歴をいずれかの枝へ移す、設定を子で上書きする、ref末尾だけで突き合わせる、または記録rootを作品一覧に出す"
    // observable = "旧スコープの資料版・本文・区間、再読込後の作品設定・作品一覧・記録IDと枝本文、別repo/ref/作品のID"
    // observation_boundary = "public-boundary"
    // scope = "SQLite upgrade and persistent scenario history identity"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task UpgradeKeepsLegacyAndReenteringExactIdentityReusesRecord()
    {
        CaptureProfile profile;
        CaptureTextItem legacy;
        ScenarioMaterialVersion legacyVersion;
        using (var before = OpenStore())
        {
            profile = await AddProfileAsync(before, "first");
            await before.SaveCaptureProfileAsync(profile with { BodyExecutablePath = "configured.exe", Rules = new() { Names = ["登録済み候補"] } });
            legacy = await RecordAsync(before, profile.Id, "「従来記録」");
            legacyVersion = (await before.ReadMaterialForTestAsync(profile.Id)).Version;
        }
        // Recreate the preceding schema boundary in this synthetic database, leaving legacy rows and IDs untouched.
        await ExecuteAsync("""
            DROP TRIGGER ScenarioMaterial_SharedTitleUpdate;
            DROP TRIGGER ScenarioMaterial_SharedLabelUpdate;
            DROP TABLE ScenarioBranchHistory;
            CREATE TRIGGER ScenarioMaterial_LabelUpdate AFTER UPDATE ON CaptureLabels
            WHEN OLD.Name IS NOT NEW.Name OR OLD.Kind IS NOT NEW.Kind BEGIN
                UPDATE ScenarioMaterialState SET Revision=Revision+1,Dirty=1 WHERE CaptureGameId=NEW.CaptureGameId;
            END;
            """);

        using var store = OpenStore();
        IScenarioHistoryStore history = store;
        Assert.Equal(new ScenarioHistoryScope(profile.Id, profile.Id, null, null), Assert.Single(await history.GetScenarioHistoryScopesAsync(profile.Id)));
        var main = await history.GetOrCreateBranchRecordIdAsync(profile.Id, Repo, Main);
        var nested = await history.GetOrCreateBranchRecordIdAsync(profile.Id, Repo, "refs/heads/route/main");
        var caseVariant = await history.GetOrCreateBranchRecordIdAsync(profile.Id, Repo, "refs/heads/Main");
        var otherRepo = await history.GetOrCreateBranchRecordIdAsync(profile.Id, "synthetic/other", Main);
        var other = await AddProfileAsync(store, "second");
        var otherRecord = await history.GetOrCreateBranchRecordIdAsync(other.Id, Repo, Main);
        Assert.Equal(6, new[] { profile.Id, main, nested, caseVariant, otherRepo, otherRecord }.Distinct().Count());
        Assert.Equal(new[] { profile.Id, other.Id }, (await store.GetCaptureProfilesAsync()).Select(x => x.Id));
        await Assert.ThrowsAsync<ArgumentException>(() => history.GetOrCreateBranchRecordIdAsync(main, Repo, Main));
        await Assert.ThrowsAsync<ArgumentException>(() => history.GetOrCreateBranchRecordIdAsync(profile.Id, Repo, "main"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveCaptureProfileAsync(profile with { Id = main }));
        Assert.Empty(await store.ReadRecordForTestAsync(main));
        Assert.Equal(legacyVersion, await store.ReadVersionForTestAsync(profile.Id));
        var branchItem = await RecordAsync(store, main, "「再入する枝の記録」");

        using var reopened = OpenStore();
        var saved = (await reopened.FindCaptureProfileAsync("first"))!;
        Assert.Equal("configured.exe", saved.BodyExecutablePath);
        Assert.Equal(new[] { "登録済み候補" }, saved.Rules.Names);
        Assert.Equal(legacy, Assert.Single(await reopened.ReadRecordForTestAsync(profile.Id)));
        var reentered = await reopened.GetOrCreateBranchRecordIdAsync(profile.Id, Repo, Main);
        Assert.Equal(main, reentered);
        Assert.Equal(branchItem, Assert.Single(await reopened.ReadRecordForTestAsync(reentered)));
        Assert.Empty(await reopened.ReadRecordForTestAsync(nested));
        var scopes = await reopened.GetScenarioHistoryScopesAsync(profile.Id);
        Assert.Equal(5, scopes.Count);
        Assert.Contains(new ScenarioHistoryScope(main, profile.Id, Repo, Main), scopes);
        Assert.Equal(otherRecord, Assert.Single(await reopened.GetScenarioHistoryScopesAsync(other.Id), x => x.BranchRef is not null).RecordId);
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "親の分類と題名を子で使い、ラベル名変更ではそのラベルが有効な記録範囲の資料版だけを進める"
    // oracle = { type = "contract", ref = "IScenarioCaptureStore.GetCaptureLabelsAsync; Session Graph play-recording-web: scenario-branch-record-vs-profile" }
    // fault = "枝に分類を複製する、他作品の分類を適用する、ラベル名を変更しても参照資料を失効させない、またはZIPに子レコード内部の空の題名を出す"
    // observable = "親と子の分類ID・更新後分類名、適用拒否、参照有無で分かれる資料版、ZIP manifestの作品タイトルと記録ID"
    // observation_boundary = "public-boundary"
    // scope = "SQLite shared classification and archive profile metadata"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task BranchUsesParentLabelsAndArchiveTitleWithoutInvalidatingAnUnusedClassification()
    {
        using var store = OpenStore();
        var profile = await AddProfileAsync(store, "first");
        var other = await AddProfileAsync(store, "second");
        var main = await store.GetOrCreateBranchRecordIdAsync(profile.Id, Repo, Main);
        var alternate = await store.GetOrCreateBranchRecordIdAsync(profile.Id, Repo, Alternate);
        var label = Assert.Single(await store.GetCaptureLabelsAsync(profile.Id), x => x.Kind == CaptureKind.Dialogue);
        Assert.Contains(label, await store.GetCaptureLabelsAsync(main));
        var item = await RecordAsync(store, main, "「台詞」");
        Assert.Equal(label.Id, item.LabelId);
        var unclassified = await RecordAsync(store, alternate, "括弧のない本文");
        Assert.Null(unclassified.LabelId);
        var otherLabel = Assert.Single(await store.GetCaptureLabelsAsync(other.Id), x => x.Kind == CaptureKind.Dialogue);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SetCaptureLabelsAsync(item.SessionId, [item.Id], otherLabel.Id));
        var before = (await store.ReadMaterialForTestAsync(main)).Version;
        var untouched = await store.ReadVersionForTestAsync(alternate);
        var legacy = await store.ReadVersionForTestAsync(profile.Id);
        await ExecuteAsync("UPDATE CaptureLabels SET Name='会話' WHERE Id=$id", label.Id);
        var after = await store.ReadMaterialForTestAsync(main);
        Assert.Equal("会話", Assert.Single(after.Occurrences).LabelName);
        Assert.Equal(before.Revision + 1, after.Version.Revision);
        Assert.Equal(before.MatchingRevision, after.Version.MatchingRevision);
        Assert.Equal(untouched, await store.ReadVersionForTestAsync(alternate));
        Assert.Equal(legacy, await store.ReadVersionForTestAsync(profile.Id));

        await store.UpsertAsync(new("first", "改名した作品", "synthetic.exe", null, null, null, GameCardStatus.Unknown));
        Assert.Equal(after.Version.Revision + 1, (await store.ReadVersionForTestAsync(main)).Revision);
        var result = await store.ExportWorkArchivesAsync(profile.Id, _directory, ScenarioWorkArchiveFormat.LocalOnlyFull);
        using var zip = ZipFile.OpenRead(result.LocalOnlyFull!);
        using var stream = zip.GetEntry("work.json")!.Open();
        using var document = await JsonDocument.ParseAsync(stream);
        Assert.Equal("改名した作品", document.RootElement.GetProperty("title").GetString());
    }

    private SqliteGameLibraryStore OpenStore()
    {
        Directory.CreateDirectory(_directory);
        return new(NullLogger<SqliteGameLibraryStore>.Instance, Database);
    }

    private static async Task<CaptureProfile> AddProfileAsync(SqliteGameLibraryStore store, string id)
    {
        await store.UpsertAsync(new(id, id, "synthetic.exe", null, null, null, GameCardStatus.Unknown));
        return await store.GetOrCreateCaptureProfileAsync(id);
    }

    private static async Task<CaptureTextItem> RecordAsync(SqliteGameLibraryStore store, long recordId, string text, string? speaker = null)
    {
        var session = await store.BeginCaptureSessionAsync(recordId);
        Assert.True(await store.AppendCaptureAsync(session, new(1, Time, Source, text, CaptureRole.Body), new()));
        if (speaker is not null)
            await store.SetCaptureSpeakerAsync(session, Assert.Single(await store.GetCaptureItemsAsync(session)).Id, speaker);
        await store.EndCaptureSessionAsync(session);
        return Assert.Single(await store.GetCaptureItemsAsync(session));
    }

    private static Task<ScenarioScreenshot> SaveImageAsync(SqliteGameLibraryStore store, long recordId, CaptureEventKey key) =>
        store.SaveScreenshotAsync(new(recordId, key), new(1, 1, new string('a', 64), Png), Time);

    private async Task ExecuteAsync(string sql, long? id = null)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, ForeignKeys = true }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        if (id is not null) command.Parameters.AddWithValue("$id", id.Value);
        await command.ExecuteNonQueryAsync();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
