using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Capture.Tests.Fixtures;
using GameLauncherWithGit.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace GameLauncherWithGit.Capture.Tests;

public sealed class ScenarioScreenshotStoreTests : IDisposable
{
    private readonly ScenarioTestDatabase _database = new("screenshots-");
    private readonly string _directory;
    private readonly SqliteGameLibraryStore _store;
    private static readonly CaptureSource Source = new(1, 2, 3, 0, "hook", "body");
    private static readonly DateTimeOffset Time = DateTimeOffset.Parse("2026-11-06T12:00:00+09:00");
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/l1sAAAAASUVORK5CYII=");
    private static ScreenshotImageData Image(char hash = 'a') => new(1, 1, new string(hash, 64), Png);
    public ScenarioScreenshotStoreTests()
    {
        _directory = _database.DirectoryPath;
        _store = _database.OpenStore();
    }
    private async Task<(long Game, long Session)> StartAsync(string game = "game")
    {
        await _store.UpsertAsync(new(game, game, "game.exe", null, null, null, GameCardStatus.Unknown));
        var profile = await _store.GetOrCreateCaptureProfileAsync(game);
        return (profile.Id, await _store.BeginCaptureSessionAsync(profile.Id));
    }
    private Task<bool> Append(long session, long sequence, string text = "本文", CaptureRole role = CaptureRole.Body) =>
        _store.AppendCaptureAsync(session, new(sequence, Time.AddSeconds(-sequence), Source, text, role), new());

    [Fact]
    public async Task DeduplicatesPixelsAndPreservesLinksForOneReceiveWithSeveralRows()
    {
        var (game, session) = await StartAsync();
        await Append(session, 1, "「合成の最初の本文」「合成の次の本文」");
        await Append(session, 2);
        var first = await _store.SaveScreenshotAsync(new(game, new(session, 1)), Image(), Time);
        var repeat = await _store.SaveScreenshotAsync(new(game, new(session, 1)), Image(), Time.AddMinutes(1));
        var second = await _store.SaveScreenshotAsync(new(game, new(session, 2)), Image(), Time.AddMinutes(2));
        await _store.SaveScreenshotAsync(new(game, new(session, 1)), Image('b'), Time.AddMinutes(3));
        Assert.Equal(2, (await _store.GetCaptureItemsAsync(session)).Count(row => row.Sequence == 1));
        Assert.Equal(first.ImageId, repeat.ImageId);
        Assert.Equal(Time, repeat.CapturedAt);
        Assert.Equal(first.ImageId, second.ImageId);
        Assert.Equal(Time.AddMinutes(2), second.CapturedAt);
        Assert.Equal(2, (await _store.GetEventScreenshotsAsync(game, new(session, 1))).Count);
        Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(first.FilePath)!, "*.png").Length);
        await _store.DeleteAsync("game");
        Assert.Equal(first.ImageId, Assert.Single(await _store.GetEventScreenshotsAsync(game, new(session, 2))).ImageId);
    }

    [Fact]
    public async Task ReadsScreenshotMetadataPerEventWithoutOpeningPng()
    {
        var (game, session) = await StartAsync();
        var (_, otherSession) = await StartAsync("other");
        await Append(session, 1, "一枚と二枚");
        await Append(session, 2, "添付なし");
        await Append(session, 3, "共有画像の別出現");
        await Append(otherSession, 1, "別ゲーム");

        var shared = await _store.SaveScreenshotAsync(new(game, new(session, 1)), Image(), Time);
        var additional = await _store.SaveScreenshotAsync(new(game, new(session, 1)), Image('b'), Time.AddMinutes(1));
        await _store.SaveScreenshotAsync(new(game, new(session, 3)), Image(), Time.AddMinutes(2));

        var requested = new[] { new CaptureEventKey(session, 2), new(session, 1), new(session, 3), new(session, 1) };
        var metadata = await _store.GetEventScreenshotMetadataAsync(game, requested);

        Assert.Equal(new[] { requested[0], requested[1], requested[2] }, metadata.Select(x => x.Event));
        Assert.Empty(metadata[0].Images);
        Assert.Equal(new[] { shared.ImageId, additional.ImageId }, metadata[1].Images.Select(x => x.ImageId));
        Assert.Equal(new[] { Time, Time.AddMinutes(1) }, metadata[1].Images.Select(x => x.CapturedAt));
        Assert.Equal(shared.ImageId, Assert.Single(metadata[2].Images).ImageId);

        File.Delete(shared.FilePath);
        var withoutPng = await _store.GetEventScreenshotMetadataAsync(game, [new(session, 1), new(session, 3)]);
        Assert.Equal(new[] { shared.ImageId, additional.ImageId }, withoutPng[0].Images.Select(x => x.ImageId));
        Assert.Equal(shared.ImageId, Assert.Single(withoutPng[1].Images).ImageId);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _store.GetEventScreenshotMetadataAsync(game, [new(session, 99)]));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _store.GetEventScreenshotMetadataAsync(game, [new(otherSession, 1)]));
    }

    [Fact]
    public async Task RejectsInvalidTargetsWithoutDamagingExistingImage()
    {
        var (game, session) = await StartAsync();
        var (other, _) = await StartAsync("other");
        await Append(session, 1);
        await Append(session, 2, "名前", CaptureRole.Name);
        await Append(session, 3, "  ");
        var saved = await _store.SaveScreenshotAsync(new(game, new(session, 1)), Image(), Time);
        foreach (var target in new ScreenshotTarget[] { new(game, new(session, 99)), new(game, new(session, 2)), new(game, new(session, 3)), new(other, new(session, 1)) })
            await Assert.ThrowsAsync<ArgumentException>(() => _store.SaveScreenshotAsync(target, Image(), Time));
        Assert.Equal(Png, await File.ReadAllBytesAsync(saved.FilePath));
        Assert.Single(await _store.GetEventScreenshotsAsync(game, new(session, 1)));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(saved.FilePath)!, "*.tmp"));
    }

    [Fact]
    public async Task CancelledSaveDoesNotCreateAnImageOrLink()
    {
        var (game, session) = await StartAsync();
        await Append(session, 1);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _store.SaveScreenshotAsync(new(game, new(session, 1)), Image(), Time, cancelled.Token));
        Assert.Single(await _store.ReadRecordForTestAsync(game));
        Assert.Empty(await _store.GetEventScreenshotsAsync(game, new(session, 1)));
        Assert.Empty(Directory.GetFiles(_directory, "*.png", SearchOption.AllDirectories));
    }

    public void Dispose()
    {
        _store.Dispose();
        _database.Dispose();
    }
}
