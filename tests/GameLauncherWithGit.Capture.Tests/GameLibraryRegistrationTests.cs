using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Application.Services;
using GameLauncherWithGit.Infrastructure.Abstractions;
using GameLauncherWithGit.Infrastructure.Models;
using GameLauncherWithGit.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GameLauncherWithGit.Capture.Tests;

public sealed class GameLibraryRegistrationTests : IAsyncDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("game-registration-");
    private readonly SqliteGameLibraryStore _store;

    public GameLibraryRegistrationTests()
    {
        _store = new(NullLogger<SqliteGameLibraryStore>.Instance, Path.Combine(_directory.FullName, "library.db"));
    }

    [Fact]
    public async Task RepositoryPathsReadLegacyDataAndSaveOnlyTheCurrentColumn()
    {
        var databasePath = Path.Combine(_directory.FullName, "library.db");
        var legacy = Game("legacy");
        var legacyToClear = Game("legacy-to-clear");
        var oldPath = Path.Combine(_directory.FullName, "old-repository");
        var newPath = Path.Combine(_directory.FullName, "new-repository");
        var current = Game("current") with { RelatedRepositoryPath = newPath };
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false
        }.ConnectionString);
        await connection.OpenAsync();
        await using (var seed = connection.CreateCommand())
        {
            seed.CommandText = """
                CREATE TABLE Games (
                    Id TEXT NOT NULL PRIMARY KEY, Title TEXT NOT NULL, ExecutablePath TEXT NOT NULL,
                    RelatedRepositoryPathsJson TEXT NOT NULL, LastPlayedAt TEXT NULL, Status INTEGER NOT NULL,
                    CreatedAt TEXT NOT NULL, UpdatedAt TEXT NOT NULL
                );
                INSERT INTO Games (Id, Title, ExecutablePath, RelatedRepositoryPathsJson, Status, CreatedAt, UpdatedAt)
                VALUES ($changeId, $changeId, '', $legacy, 0, '', ''), ($clearId, $clearId, '', $legacy, 0, '', '');
                """;
            seed.Parameters.AddWithValue("$legacy", System.Text.Json.JsonSerializer.Serialize(new[] { oldPath }));
            seed.Parameters.AddWithValue("$changeId", legacy.Id);
            seed.Parameters.AddWithValue("$clearId", legacyToClear.Id);
            await seed.ExecuteNonQueryAsync();
        }

        await using (var reopened = new SqliteGameLibraryStore(NullLogger<SqliteGameLibraryStore>.Instance, databasePath))
        {
            var inherited = await reopened.FindByIdAsync(legacy.Id);
            Assert.NotNull(inherited);
            Assert.Equal(oldPath, inherited.RelatedRepositoryPath);
            await reopened.UpdateAsync(inherited with { RelatedRepositoryPath = newPath }, []);
            Assert.Equal(oldPath, (await reopened.FindByIdAsync(legacyToClear.Id))?.RelatedRepositoryPath);
            await reopened.UpdateAsync(legacyToClear, []);
        }
        await _store.InsertWithSaveLinksAsync(current, []);
        await AssertSavedPathAsync(current.Id, newPath);
        await AssertSavedPathAsync(legacy.Id, newPath);
        await AssertSavedPathAsync(legacyToClear.Id, null);

        async Task AssertSavedPathAsync(string id, string? expectedPath)
        {
            await using var reopened = new SqliteGameLibraryStore(NullLogger<SqliteGameLibraryStore>.Instance, databasePath);
            var saved = await reopened.FindByIdAsync(id);
            Assert.NotNull(saved);
            Assert.Equal(expectedPath, saved.RelatedRepositoryPath);

            await using var query = connection.CreateCommand();
            query.CommandText = "SELECT RelatedRepositoryPath, RelatedRepositoryPathsJson FROM Games WHERE Id = $id";
            query.Parameters.AddWithValue("$id", id);
            await using var row = await query.ExecuteReaderAsync();
            Assert.True(await row.ReadAsync());
            Assert.Equal(expectedPath, row.IsDBNull(0) ? null : row.GetString(0));
            Assert.Equal("", row.GetString(1));
        }
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "新規登録の成功後、ゲームとセーブリンク定義を読み出せるが実リンクは存在しない"
    // oracle = { type = "contract", ref = "docs/design/game-save-link-manager.md §8.1 ゲーム新規作成時の保存整合性" }
    // fault = "ゲームだけ登録してリンク定義を保存しない、または保存時にリンクを適用する"
    // observable = "ストアから読み出した新規行とリンク定義、リンク操作代替の呼び出し数、対象パスの有無"
    // observation_boundary = "public-boundary"
    // scope = "SQLite game registration with save links"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task CreatePersistsGameAndLinkDefinitionWithoutApplyingLink()
    {
        var game = Game("new");
        var link = Link("link", game.Id, 0);

        var dependencies = new RegistrationDependencies();
        var saveLinks = new SaveLinkService(_store, dependencies, NullLogger<SaveLinkService>.Instance);
        var games = new GameLibraryService(_store, saveLinks, dependencies, dependencies,
            NullLogger<GameLibraryService>.Instance, Path.Combine(_directory.FullName, "thumbnails"));

        var created = await games.CreateWithSaveLinksAsync(new(game.Title, "", null, null, false),
            [new(link.Id, link.DisplayName, link.LocalPath, link.TargetPath, link.EnsureOnLaunch)]);

        Assert.Equal(game, created);
        Assert.Equal(game, await _store.FindByIdAsync(game.Id));
        Assert.Equal(link, Assert.Single(await _store.GetByGameIdAsync(game.Id)));
        Assert.Equal(0, dependencies.LinkOperations);
        Assert.Null(new DirectoryInfo(link.LocalPath).LinkTarget);
        Assert.False(Directory.Exists(link.LocalPath));
        Assert.False(Directory.Exists(link.TargetPath));
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "リンク書き込みが途中で失敗しても新規ゲームと先行リンクは残らず、既存登録は保持される"
    // oracle = { type = "contract", ref = "docs/design/game-save-link-manager.md §8.1 ゲーム新規作成時の保存整合性" }
    // fault = "ゲームまたは先行リンクを別取引で確定したままリンク挿入に失敗する"
    // observable = "リンク ID 衝突での保存失敗とストアから読み出した新規・既存ゲームおよびリンク"
    // observation_boundary = "public-boundary"
    // scope = "SQLite transaction rollback during game registration"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task ConflictingLinkIdRollsBackGameAndEarlierLink()
    {
        var existing = Game("existing");
        var existingLink = Link("taken", existing.Id, 0);
        await _store.InsertWithSaveLinksAsync(existing, [existingLink]);
        var game = Game("new");

        var failure = await Assert.ThrowsAsync<SqliteException>(() =>
            _store.InsertWithSaveLinksAsync(game, [Link("first", game.Id, 0), Link(existingLink.Id, game.Id, 1)]));

        Assert.Equal(19, failure.SqliteErrorCode);
        Assert.Null(await _store.FindByIdAsync(game.Id));
        Assert.Empty(await _store.GetByGameIdAsync(game.Id));
        Assert.Equal(existing, await _store.FindByIdAsync(existing.Id));
        Assert.Equal(existingLink, Assert.Single(await _store.GetByGameIdAsync(existing.Id)));
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "先行リンク解除後に編集を中断すると、元のリンク定義を保持し、復元可能な先行解除分を復元する"
    // oracle = { type = "contract", ref = "docs/design/game-save-link-manager.md §8.2; src/GameLauncherWithGit/Application/Abstractions/ISaveLinkService.cs: UnlinkRemovedLinksAsync" }
    // fault = "呼び出しがキャンセルされたため、既に解除したリンクの復元まで省略する"
    // observable = "中断例外、ローカル操作代替の有効リンク集合とSQLiteのリンク定義"
    // observation_boundary = "component-behavior"
    // scope = "save-link edit cancellation and compensation"
    // lifecycle = "permanent"
    // @end-test-value
    [Fact]
    public async Task CanceledUnlinkRestoresEarlierRemoval()
    {
        var game = Game("saved");
        GameSaveLinkItem[] links = [Link("first", game.Id, 0), Link("second", game.Id, 1)];
        await _store.InsertWithSaveLinksAsync(game, links);
        using var cancel = new CancellationTokenSource();
        var filesystem = new CancelAfterFirstUnlink(links, cancel);
        var service = new SaveLinkService(_store, filesystem, NullLogger<SaveLinkService>.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.UnlinkRemovedLinksAsync(game.Id, [], cancel.Token));

        Assert.All(links, link => Assert.Contains(link.LocalPath, filesystem.ActiveLinks));
        Assert.Equal(links, await _store.GetByGameIdAsync(game.Id));
    }

    // @test-value v2
    // kind = "invariant"
    // claim = "通常フォルダがある場合の復元は手動確認を返してローカルセーブを保持し、未存在の場合だけ再作成へ進む"
    // oracle = { type = "contract", ref = "docs/design/game-save-link-manager.md §8.2 リンク解除フロー（ローカル通常フォルダ復元）" }
    // fault = "解除後の通常フォルダを削除してリンクを再作成する、または復元できないのに成功とする"
    // observable = "復元結果、手動確認の文言、合成ファイルの内容、再作成代替へのパス、旧DB定義"
    // observation_boundary = "component-behavior"
    // scope = "save-link rollback with existing local directory or missing local path"
    // lifecycle = "permanent"
    // @end-test-value
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestorePreservesSaveDataAndOnlyRecreatesAtMissingLocalPath(bool localExists)
    {
        var game = Game("saved");
        var link = Link("first", game.Id, 0);
        await _store.InsertWithSaveLinksAsync(game, [link]);
        Directory.CreateDirectory(link.TargetPath);
        var targetSave = Path.Combine(link.TargetPath, "save.dat");
        await File.WriteAllTextAsync(targetSave, "original");
        var localSave = Path.Combine(link.LocalPath, "save.dat");
        if (localExists)
        {
            Directory.CreateDirectory(link.LocalPath);
            await File.WriteAllTextAsync(localSave, "saved after unlink");
        }

        var creates = new List<(string Local, string Target)>();
        var filesystem = new LocalSaveLinkOperator(NullLogger<LocalSaveLinkOperator>.Instance, (local, target, _) =>
        {
            creates.Add((local, target));
            return Task.FromResult(new JunctionEnsureResult(true, "fixture"));
        });
        var saveLinks = new SaveLinkService(_store, filesystem, NullLogger<SaveLinkService>.Instance);

        var error = await saveLinks.RollbackUnlinkedLinksAsync(game.Id, [link]);

        if (localExists)
        {
            Assert.Contains("手動で確認", error);
            Assert.Equal("saved after unlink", await File.ReadAllTextAsync(localSave));
            Assert.Empty(creates);
        }
        else
        {
            Assert.Null(error);
            Assert.Equal((link.LocalPath, link.TargetPath), Assert.Single(creates));
        }

        Assert.Equal("original", await File.ReadAllTextAsync(targetSave));
        Assert.Equal(link, Assert.Single(await _store.GetByGameIdAsync(game.Id)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task EditPreservesLaterCardUpdatesAndCannotRecreateADeletedGame(bool withLinks, bool deleted)
    {
        var game = Game("editing");
        await _store.InsertWithSaveLinksAsync(game, []);
        await _store.GetOrCreateCaptureProfileAsync(game.Id);
        var link = Link("new-link", game.Id, 0);
        var dependencies = new RegistrationDependencies();
        var saveLinks = new SaveLinkService(_store, dependencies, NullLogger<SaveLinkService>.Instance);
        var games = new GameLibraryService(_store, saveLinks, dependencies, dependencies,
            NullLogger<GameLibraryService>.Instance, Path.Combine(_directory.FullName, "thumbnails"));
        var beforeLaunch = DateTimeOffset.Now;

        // Thumbnail preparation runs after the edit has read the original card, but before it writes to SQLite.
        Task<string?>? concurrentUpdate = null;
        dependencies.CreateThumbnail = () => concurrentUpdate = UpdateBeforeSaveAsync();

        var input = new GameEditInput("renamed", "new.exe", null, "synthetic.jpg", false);
        var saved = withLinks
            ? await games.UpdateWithSaveLinksAsync(game.Id, input, [new(link.Id, link.DisplayName, link.LocalPath, link.TargetPath, link.EnsureOnLaunch)])
            : await games.UpdateAsync(game.Id, input);
        Assert.NotNull(concurrentUpdate);
        await concurrentUpdate;

        if (deleted)
        {
            Assert.Null(saved);
            Assert.Null(await _store.FindByIdAsync(game.Id));
            Assert.Empty(await _store.GetByGameIdAsync(game.Id));
            return;
        }

        Assert.NotNull(saved);
        Assert.Equal(saved, await _store.FindByIdAsync(game.Id));
        Assert.Equal(input.Title, saved.Title);
        Assert.Equal(input.ExecutablePath, saved.ExecutablePath);
        Assert.True(saved.IsPinned);
        Assert.Equal(GameCardStatus.Synced, saved.Status);
        Assert.InRange(saved.LastPlayedAt!.Value, beforeLaunch, DateTimeOffset.Now);
        Assert.Equal(withLinks ? new[] { link } : [], await _store.GetByGameIdAsync(game.Id));

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_directory.FullName, "library.db"),
            Pooling = false
        }.ConnectionString);
        await connection.OpenAsync();
        await using var query = connection.CreateCommand();
        query.CommandText = "SELECT Title FROM CaptureGames WHERE CurrentGameId = $id";
        query.Parameters.AddWithValue("$id", game.Id);
        Assert.Equal(input.Title, await query.ExecuteScalarAsync());

        async Task<string?> UpdateBeforeSaveAsync()
        {
            if (deleted)
                Assert.True(await games.DeleteAsync(game.Id));
            await games.SetPinnedAsync(game.Id, true);
            await games.SetStatusAsync(game.Id, GameCardStatus.Synced);
            await games.MarkLaunchedAsync(game.Id);
            return null;
        }
    }

    [Fact]
    public async Task DeleteDuringLinkedEditRestoresTheUnlinkedFolderWithoutRecreatingTheGame()
    {
        var game = Game("editing");
        var link = Link("old-link", game.Id, 0);
        await _store.InsertWithSaveLinksAsync(game, [link]);
        var dependencies = new RegistrationDependencies
        {
            Unlink = () => _store.DeleteAsync(game.Id),
            ActiveLinks = [link.LocalPath]
        };
        var saveLinks = new SaveLinkService(_store, dependencies, NullLogger<SaveLinkService>.Instance);
        var games = new GameLibraryService(_store, saveLinks, dependencies, dependencies,
            NullLogger<GameLibraryService>.Instance, Path.Combine(_directory.FullName, "thumbnails"));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            games.UpdateWithSaveLinksAsync(game.Id, new("renamed", "", null, null, false), []));

        Assert.Contains("リンク解除をロールバック", failure.Message);
        Assert.Equal(link.LocalPath, Assert.Single(dependencies.ActiveLinks!));
        Assert.Null(await _store.FindByIdAsync(game.Id));
        Assert.Empty(await _store.GetByGameIdAsync(game.Id));
    }

    private sealed class RegistrationDependencies : ILocalSaveLinkOperator, IGitService, IThumbnailService
    {
        public int LinkOperations { get; private set; }
        public Func<Task<string?>>? CreateThumbnail { get; set; }
        public Func<Task>? Unlink { get; init; }
        public HashSet<string>? ActiveLinks { get; init; }

        private Task<T> UnexpectedLinkOperation<T>()
        {
            LinkOperations++;
            throw new InvalidOperationException("Registration must not operate on links.");
        }

        public Task<JunctionEnsureResult> EnsureJunctionAsync(string localPath, string targetPath, CancellationToken cancellationToken) =>
            UnexpectedLinkOperation<JunctionEnsureResult>();
        public async Task<JunctionRemoveResult> RemoveJunctionWithRestoreAsync(string localPath, string targetPath, CancellationToken cancellationToken)
        {
            if (ActiveLinks is null) return await UnexpectedLinkOperation<JunctionRemoveResult>();
            var removed = ActiveLinks.Remove(localPath);
            if (Unlink is not null) await Unlink();
            return new(true, "removed", DidChangeLocalPath: removed);
        }
        public Task<JunctionEnsureResult> RestoreJunctionAsync(string localPath, string targetPath, CancellationToken cancellationToken)
        {
            if (ActiveLinks is null) return UnexpectedLinkOperation<JunctionEnsureResult>();
            ActiveLinks.Add(localPath);
            return Task.FromResult(new JunctionEnsureResult(true, "restored"));
        }
        public Task<DirectoryHydrationResult> HydrateDirectoryAsync(string targetPath, CancellationToken cancellationToken) =>
            UnexpectedLinkOperation<DirectoryHydrationResult>();
        public Task<GitCommandResult> CheckAvailabilityAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<GitCommandResult> RunAsync(string repositoryPath, IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<string?> CreateThumbnailAsync(string sourceImagePath, CancellationToken cancellationToken) =>
            CreateThumbnail?.Invoke() ?? throw new NotSupportedException();
    }

    private sealed class CancelAfterFirstUnlink(GameSaveLinkItem[] links, CancellationTokenSource cancellation)
        : ILocalSaveLinkOperator
    {
        public HashSet<string> ActiveLinks { get; } = links.Select(link => link.LocalPath).ToHashSet();

        public Task<JunctionRemoveResult> RemoveJunctionWithRestoreAsync(string localPath, string targetPath,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ActiveLinks.Remove(localPath);
            cancellation.Cancel();
            return Task.FromResult(new JunctionRemoveResult(true, "removed", DidChangeLocalPath: true));
        }

        public Task<JunctionEnsureResult> RestoreJunctionAsync(string localPath, string targetPath,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ActiveLinks.Add(localPath);
            return Task.FromResult(new JunctionEnsureResult(true, "restored"));
        }

        public Task<JunctionEnsureResult> EnsureJunctionAsync(string localPath, string targetPath,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<DirectoryHydrationResult> HydrateDirectoryAsync(string targetPath,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static GameCardItem Game(string id) =>
        new(id, id, string.Empty, null, null, null, GameCardStatus.Unknown);

    private GameSaveLinkItem Link(string id, string gameId, int order) =>
        new(id, gameId, id, Path.Combine(_directory.FullName, $"{gameId}-local-{order}"),
            Path.Combine(_directory.FullName, $"{gameId}-target-{order}"), order, true);

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_directory.FullName, "library.db"),
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true
        }.ConnectionString);
        SqliteConnection.ClearPool(connection);
        _directory.Delete(recursive: true);
    }
}
