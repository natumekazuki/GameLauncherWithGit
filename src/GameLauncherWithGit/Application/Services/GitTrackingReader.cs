using GameLauncherWithGit.Infrastructure.Models;

namespace GameLauncherWithGit.Application.Services;

internal static class GitTrackingReader
{
	internal sealed record Result(
		(string RemoteName, string MergeTarget)? Target = null,
		bool IsDetachedHead = false,
		(string Command, GitCommandResult Result)? Failure = null);

	internal static async Task<Result> ReadAsync(
		Func<string, IReadOnlyList<string>, CancellationToken, Task<GitCommandResult>> run,
		string repositoryPath,
		CancellationToken cancellationToken)
	{
		string[] branchCommand = ["branch", "--show-current"];
		var branch = await run(repositoryPath, branchCommand, cancellationToken);
		if (!branch.IsSuccess) return new(Failure: (string.Join(' ', branchCommand), branch));
		if (GitCommandResult.FirstNonEmptyLine(branch.StandardOutput) is not { } branchName)
			return new(IsDetachedHead: true);

		string[] remoteCommand = ["config", "--get", $"branch.{branchName}.remote"];
		var remote = await run(repositoryPath, remoteCommand, cancellationToken);
		if (!remote.IsSuccess)
			return remote.IsMissingValue() ? new() : new(Failure: (string.Join(' ', remoteCommand), remote));
		if (GitCommandResult.FirstNonEmptyLine(remote.StandardOutput) is not { } remoteName)
			return new();

		string[] mergeCommand = ["config", "--get", $"branch.{branchName}.merge"];
		var merge = await run(repositoryPath, mergeCommand, cancellationToken);
		if (!merge.IsSuccess)
			return merge.IsMissingValue() ? new() : new(Failure: (string.Join(' ', mergeCommand), merge));

		const string headsPrefix = "refs/heads/";
		var mergeTarget = GitCommandResult.FirstNonEmptyLine(merge.StandardOutput) ?? "";
		if (mergeTarget.StartsWith(headsPrefix, StringComparison.OrdinalIgnoreCase))
			mergeTarget = mergeTarget[headsPrefix.Length..];

		return string.IsNullOrWhiteSpace(mergeTarget) ? new() : new(Target: (remoteName, mergeTarget));
	}
}
