namespace GameLauncherWithGit.Application.Models;

public enum ScenarioWorkRows { Text, Bookmarks, Speaker }

public sealed record ScenarioSpeakerCount(string? Speaker, int DialogueCount);

public sealed record ScenarioWorkOverview(int Runs, int TextCount, int Bookmarks, IReadOnlyList<ScenarioSpeakerCount> Speakers);

public sealed record ScenarioWorkEntry(long RecordId, CaptureTextItem Item, DateTimeOffset? MarkedAt, int ImageCount);

public sealed record ScenarioWorkPage(IReadOnlyList<ScenarioWorkEntry> Items, CapturePosition? Before);
