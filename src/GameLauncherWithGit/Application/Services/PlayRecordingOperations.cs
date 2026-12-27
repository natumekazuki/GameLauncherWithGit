using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Infrastructure.Abstractions;

namespace GameLauncherWithGit.Application.Services;

/// <summary>A server-side rendering token. Keep the displayed value with its callbacks; do not retry stale operations against a new token.</summary>
public sealed record PlayRecordingTarget
{
    internal PlayRecordingTarget(long profileId, long? sessionId, long version, string? gameId = null, long? recordId = null,
        long scopeVersion = 0)
        => (ProfileId, SessionId, Version, GameId, RecordId, ScopeVersion) =
            (profileId, sessionId, version, gameId, recordId, scopeVersion);

    public long ProfileId { get; }
    public long? SessionId { get; }
    public long? RecordId { get; }
    internal string? GameId { get; }
    internal long Version { get; }
    internal long ScopeVersion { get; }
    internal long HistoryRoot => RecordId ?? ProfileId;
}

public sealed record PlayRecordingState(PlayRecordingTarget Target, string Title, bool Recording, bool Paused,
    bool CanStart)
{
    public string GameId { get; init; } = "";
    /// <summary>The current Web recording root's branch, if it is branch-specific.</summary>
    public string? RecordingBranchRef { get; init; }
    /// <summary>The verified recording destination label used by both in-process views.</summary>
    internal string RecordingDestinationLabel { get; init; } = ScenarioRecordLabels.Unresolved;
    public bool CanTakeScreenshot { get; init; }
    public bool CanPauseOrResume => Recording || Paused;
    public bool BlockedByOtherGame { get; init; }
}

/// <summary>
/// Operations on the existing capture and stores. The host must authorize and serialize the supplied game ID
/// with grant changes. This boundary revalidates the selected profile and recording under the desktop capture gate.
/// </summary>
public sealed partial class PlayRecordingOperations(ScenarioCaptureService capture, IScenarioCaptureStore store,
    ScenarioScreenshotService screenshots)
{
    private ScenarioCaptureService Capture => capture;
    private IScenarioCaptureStore Store => store;
    private ScenarioScreenshotService Screenshots => screenshots;

    private static InvalidOperationException Stale() => new("記録対象または表示が変わりました。更新してから操作してください。");

    private async Task<CaptureProfile> RequireProfileAsync(string gameId)
        => await store.FindCaptureProfileAsync(gameId) ?? throw new InvalidOperationException("設定済みのゲームが見つかりません。");

    private PlayRecordingTarget CurrentTarget(long recordId, string? gameId = null)
    {
        var state = capture.OperationState;
        var play = capture.CurrentPlayTarget;
        if (gameId is null && play.RecordId == recordId)
            gameId = play.Profile?.GameId;
        return new(recordId, state.RecordId == recordId ? state.SessionId : null, state.Version, gameId, recordId, play.ScopeVersion);
    }

    private void RequireGameTarget(string gameId, PlayRecordingTarget expected, long profileId)
    {
        var state = capture.OperationState;
        if (!capture.UsesPcPlayTarget)
        {
            if (CurrentTarget(profileId) != expected || (state.Active && state.ProfileId != profileId)) throw Stale();
            return;
        }
        var selected = capture.CurrentPlayTarget;
        if (selected.Profile?.GameId != gameId || selected.Profile.Id != profileId || selected.RecordId is not { } root
            || CurrentTarget(root, gameId) != expected) throw Stale();
    }

    private Task<T> ForGameAsync<T>(string gameId, PlayRecordingTarget expected, Func<Task<T>> action)
        => capture.RunOperationAsync(async () =>
        {
            await capture.RefreshPlayTargetCoreAsync();
            var profile = await RequireProfileAsync(gameId);
            RequireGameTarget(gameId, expected, profile.Id);
            return await action();
        });

    private Task ForGameAsync(string gameId, PlayRecordingTarget expected, Func<Task> action)
        => ForGameAsync(gameId, expected, async () => { await action(); return true; });

    /// <summary>Returns only the PC's current, resolved play target; null means wait for a valid selection.</summary>
    public Task<PlayRecordingState?> GetCurrentStateAsync() => capture.RunOperationAsync<PlayRecordingState?>(async () =>
    {
        await capture.RefreshPlayTargetCoreAsync();
        var selected = capture.CurrentPlayTarget;
        if (selected.Profile?.GameId is not { } gameId || selected.RecordId is not { } recordId) return null;
        var profile = await store.FindCaptureProfileAsync(gameId);
        if (profile is null || capture.CurrentPlayTarget.RecordId != recordId) return null;
        // Use metadata for the same recording root; never resolve or open another branch.
        IReadOnlyList<ScenarioHistoryScope>? scopes = null;
        if (recordId != profile.Id && store is IScenarioHistoryStore history)
        {
            scopes = await history.GetScenarioHistoryScopesAsync(profile.Id);
        }
        var after = capture.CurrentPlayTarget;
        if (after.RecordId != recordId || after.ScopeVersion != selected.ScopeVersion)
            return null;
        return BuildState(profile, recordId) with
        {
            RecordingBranchRef = scopes?.FirstOrDefault(scope => scope.ProfileId == profile.Id && scope.RecordId == recordId)?.BranchRef,
            RecordingDestinationLabel = ScenarioRecordLabels.ForRecord(profile.Id, recordId, scopes)
        };
    });

    /// <summary>Reads state for a known game. In the app, a non-current or unresolved game cannot be operated.</summary>
    public Task<PlayRecordingState> GetStateAsync(string gameId) => capture.RunOperationAsync(async () =>
    {
        await capture.RefreshPlayTargetCoreAsync();
        var profile = await RequireProfileAsync(gameId);
        if (!capture.UsesPcPlayTarget) return BuildState(profile, profile.Id);
        var selected = capture.CurrentPlayTarget;
        if (selected.Profile?.GameId == gameId && selected.RecordId is { } recordId) return BuildState(profile, recordId);
        return new PlayRecordingState(new(0, null, capture.OperationState.Version, gameId, scopeVersion: selected.ScopeVersion), profile.Title,
            false, false, false) { GameId = gameId, BlockedByOtherGame = true };
    });

    private PlayRecordingState BuildState(CaptureProfile profile, long recordId)
    {
        var live = capture.OperationState;
        var ours = live.RecordId == recordId;
        var recording = ours && live.Formal && !live.Paused;
        var gameId = profile.GameId ?? "";
        return new PlayRecordingState(CurrentTarget(recordId, capture.UsesPcPlayTarget ? gameId : null), profile.Title, recording, ours && live.Formal && live.Paused,
            capture.CanStartConfigured(profile))
        {
            GameId = gameId,
            CanTakeScreenshot = recording && live.LastBody is { Sequence: > 0 },
            BlockedByOtherGame = live.Active && !ours
        };
    }

    public Task StartAsync(string gameId, PlayRecordingTarget expected) => capture.RunOperationAsync(async () =>
    {
        await capture.RefreshPlayTargetCoreAsync();
        var profile = await RequireProfileAsync(gameId);
        RequireGameTarget(gameId, expected, profile.Id);
        try { await capture.StartConfiguredCoreAsync(profile); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException("設定済みのゲームに接続できませんでした。PCで対象ゲームと取得設定を確認してください。");
        }
    });

    public Task PauseAsync(string gameId, PlayRecordingTarget expected, Func<bool>? isAllowed = null) =>
        ForGameAsync(gameId, expected, () => PauseCore(expected, true, isAllowed));
    public Task ResumeAsync(string gameId, PlayRecordingTarget expected, Func<bool>? isAllowed = null) =>
        ForGameAsync(gameId, expected, () => PauseCore(expected, false, isAllowed));
    private void RequireFormal(PlayRecordingTarget expected)
    {
        var state = capture.OperationState;
        if (!state.Formal || state.RecordId != expected.HistoryRoot || state.SessionId != expected.SessionId) throw Stale();
    }

    private static void RequireRemoteConnection(Func<bool>? isAllowed)
    {
        if (isAllowed?.Invoke() == false) throw new InvalidOperationException("記録Webの接続が変わりました。");
    }

    private Task PauseCore(PlayRecordingTarget expected, bool pause, Func<bool>? isAllowed = null)
    {
        RequireFormal(expected);
        RequireRemoteConnection(isAllowed);
        if (pause) capture.PauseRecording(); else capture.ResumeRecording();
        return Task.CompletedTask;
    }

    internal static PlayRecordingTarget DesktopTarget(CaptureSnapshot displayed, long profileId)
    {
        var matches = displayed.Profile?.Id == profileId || displayed.RecordId == profileId;
        return new(profileId, matches ? displayed.SessionId : null, displayed.OperationVersion,
            matches ? displayed.Profile?.GameId : null, matches ? displayed.RecordId : profileId, displayed.PlayScopeVersion);
    }

    private Task<T> ForDesktopAsync<T>(PlayRecordingTarget expected, Func<Task<T>> action)
        => capture.RunOperationAsync(async () =>
        {
            await capture.RefreshPlayTargetCoreAsync();
            var shown = capture.Snapshot;
            if (DesktopTarget(shown, expected.ProfileId) != expected
                || (shown.Active && shown.Profile?.Id != expected.ProfileId && shown.RecordId != expected.ProfileId)
                || (capture.UsesPcPlayTarget && (expected.GameId is null || expected.GameId != shown.Profile?.GameId)))
                throw Stale();
            return await action();
        });

    private Task ForDesktopAsync(PlayRecordingTarget expected, Func<Task> action)
        => ForDesktopAsync(expected, async () => { await action(); return true; });

    internal Task PauseDesktopAsync(PlayRecordingTarget expected, bool pause) => ForDesktopAsync(expected, () => PauseCore(expected, pause));
    internal Task ConnectDesktopAsync(PlayRecordingTarget expected, int processId) => ForDesktopAsync(expected, () => capture.SelectProcessCoreAsync(processId));
    internal Task ConfirmDesktopAsync(PlayRecordingTarget expected) => ForDesktopAsync(expected, () => capture.ConfirmProcessCoreAsync());
    internal Task SaveDesktopRulesAsync(PlayRecordingTarget expected, CaptureRules rules, CaptureSource? source)
        => ForDesktopAsync(expected, () => capture.SaveRulesCoreAsync(rules, source));
}
