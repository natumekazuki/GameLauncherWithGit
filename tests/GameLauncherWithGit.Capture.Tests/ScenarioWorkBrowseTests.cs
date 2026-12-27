using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Capture.Tests.Fixtures;
using GameLauncherWithGit.Infrastructure.Services;
using Xunit;

namespace GameLauncherWithGit.Capture.Tests;

public sealed class ScenarioWorkBrowseTests : IAsyncDisposable
{
    private readonly ScenarioTestDatabase _database = new("work-browse-");
    private readonly SqliteGameLibraryStore _store;

    public ScenarioWorkBrowseTests() => _store = _database.OpenStore();

    [Fact]
    public async Task OverviewSearchAndContextFollowTheWorkAndKeepEachOccurrenceSeparate()
    {
        var work = await CreateWorkAsync("one");
        var other = await CreateWorkAsync("two");
        var branch = await _store.GetOrCreateBranchRecordIdAsync(work, "synthetic-repository", "refs/heads/fiction");
        var first = await CaptureAsync(work, "初回の直前", "アキ「合成の発言」", "初回の直後");
        var revisit = await CaptureAsync(branch, "再訪の直前", "アキ「合成の発言」", "再訪の直後", "「名乗らない発言」");
        await CaptureAsync(other, "ベツ「合成の発言」");

        var overview = await _store.GetWorkOverviewAsync(work);
        Assert.Equal((2, 7, 0), (overview.Runs, overview.TextCount, overview.Bookmarks));
        Assert.Equal(new ScenarioSpeakerCount[] { new("アキ", 2), new(null, 1) }, overview.Speakers);
        var found = (await _store.GetWorkPageAsync(work, ScenarioWorkRows.Text, "合成の発言")).Items;
        Assert.Equal(new[] { revisit, first }, found.Select(row => row.Item.SessionId));
        var selected = found[0];
        var context = await _store.GetWorkContextAsync(work, selected);
        Assert.Equal(new[] { "再訪の直前", "「合成の発言」", "再訪の直後", "「名乗らない発言」" }, context.Select(row => row.Item.Text));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.GetWorkContextAsync(other, selected));

        await _store.CorrectCaptureSpeakerAsync(branch, selected.Item, "訂正話者");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _store.CorrectCaptureSpeakerAsync(branch, selected.Item, "古い表示"));
        var corrected = Assert.Single((await _store.GetWorkPageAsync(work, ScenarioWorkRows.Speaker, speaker: "訂正話者")).Items);
        Assert.Equal(selected.Item.Id, corrected.Item.Id);
        Assert.Equal(first, Assert.Single((await _store.GetWorkPageAsync(work, ScenarioWorkRows.Speaker, speaker: "アキ")).Items).Item.SessionId);
        Assert.Null(Assert.Single((await _store.GetWorkPageAsync(work, ScenarioWorkRows.Speaker)).Items).Item.Speaker);
    }

    [Fact]
    public async Task RemovingOneBookmarkLeavesItsTextAndOtherOccurrencesAvailable()
    {
        var work = await CreateWorkAsync("one");
        var other = await CreateWorkAsync("two");
        var branch = await _store.GetOrCreateBranchRecordIdAsync(work, "synthetic-repository", "refs/heads/fiction");
        var first = await CaptureAsync(work, "合成の本文");
        var revisit = await CaptureAsync(branch, "合成の本文");
        var key = new CaptureEventKey(revisit, 1);
        await _store.SaveCaptureBookmarkAsync(new(work, new(first, 1)), DateTimeOffset.UtcNow);
        await _store.SaveCaptureBookmarkAsync(new(branch, key), DateTimeOffset.UtcNow);
        Assert.Equal(2, (await _store.GetWorkOverviewAsync(work)).Bookmarks);
        Assert.Equal(new[] { revisit, first }, (await _store.GetWorkPageAsync(work, ScenarioWorkRows.Bookmarks)).Items.Select(row => row.Item.SessionId));
        await Assert.ThrowsAsync<ArgumentException>(() => _store.RemoveWorkBookmarkAsync(other, key));
        await _store.RemoveWorkBookmarkAsync(work, key);
        Assert.Equal(first, Assert.Single((await _store.GetWorkPageAsync(work, ScenarioWorkRows.Bookmarks)).Items).Item.SessionId);
        Assert.Equal(2, (await _store.GetWorkPageAsync(work, ScenarioWorkRows.Text)).Items.Count);
    }

    [Fact]
    public async Task RemovingRegistrationKeepsTheRetainedWorkAndItsBranchRecordsReachable()
    {
        var work = await CreateWorkAsync("one");
        var branch = await _store.GetOrCreateBranchRecordIdAsync(work, "synthetic-repository", "refs/heads/fiction");
        await CaptureAsync(branch, "登録解除前の合成本文");
        Assert.Null(await _store.FindRetainedCaptureProfileAsync(work));
        await _store.DeleteAsync("one");
        var retained = Assert.IsType<CaptureProfile>(await _store.FindRetainedCaptureProfileAsync(work));
        Assert.Null(retained.GameId);
        Assert.Null(await _store.FindRetainedCaptureProfileAsync(branch));
        Assert.Equal("登録解除前の合成本文", Assert.Single((await _store.GetWorkPageAsync(retained.Id, ScenarioWorkRows.Text)).Items).Item.Text);
    }

    private async Task<long> CreateWorkAsync(string id)
    {
        await _store.UpsertAsync(new(id, id, "fixture.exe", null, null, null, GameCardStatus.Unknown));
        return (await _store.GetOrCreateCaptureProfileAsync(id)).Id;
    }

    private async Task<long> CaptureAsync(long record, params string[] texts)
    {
        var session = await _store.BeginCaptureSessionAsync(record);
        var source = new CaptureSource(10, 100, 200, 0, "fixture-hook", "fixture-source");
        var rules = new CaptureRules { SpeakerBeforeDialogue = true, OutsideIsNarration = true };
        for (var i = 0; i < texts.Length; i++)
            await _store.AppendCaptureAsync(session, new(i + 1, DateTimeOffset.UtcNow, source, texts[i], CaptureRole.Body), rules);
        await _store.EndCaptureSessionAsync(session);
        return session;
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }
}
