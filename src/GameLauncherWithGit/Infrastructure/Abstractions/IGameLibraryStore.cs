using GameLauncherWithGit.Application.Models;

namespace GameLauncherWithGit.Infrastructure.Abstractions;

public interface IGameLibraryStore
{
	Task<IReadOnlyList<GameCardItem>> GetAllAsync(CancellationToken cancellationToken = default);

	Task<GameCardItem?> FindByIdAsync(string gameId, CancellationToken cancellationToken = default);

	Task SetLastPlayedAtAsync(string gameId, DateTimeOffset lastPlayedAt, CancellationToken cancellationToken = default);

	Task SetStatusAsync(string gameId, GameCardStatus status, CancellationToken cancellationToken = default);

	Task SetPinnedAsync(string gameId, bool isPinned, CancellationToken cancellationToken = default);

	/// <summary>
	/// Inserts a new game and its validated links in one transaction. An existing game ID or a link write failure aborts the insert.
	/// </summary>
	Task InsertWithSaveLinksAsync(
		GameCardItem game,
		IReadOnlyList<GameSaveLinkItem> links,
		CancellationToken cancellationToken = default);

	Task<GameCardItem?> UpdateAsync(
		GameCardItem game,
		IReadOnlyList<GameSaveLinkItem>? links,
		CancellationToken cancellationToken = default);

	Task DeleteAsync(string gameId, CancellationToken cancellationToken = default);
}
