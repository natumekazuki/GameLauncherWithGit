using GameLauncherWithGit.Application.Models;

namespace GameLauncherWithGit.Infrastructure.Abstractions;

public interface IScenarioCaptureStore
{
    Task<ScenarioWorkOverview> GetWorkOverviewAsync(long workId);
    Task<ScenarioWorkPage> GetWorkPageAsync(long workId, ScenarioWorkRows mode, string? search = null,
        string? speaker = null, CapturePosition? before = null);
    Task<IReadOnlyList<ScenarioWorkEntry>> GetWorkContextAsync(long workId, ScenarioWorkEntry selected);
    Task RemoveWorkBookmarkAsync(long workId, CaptureEventKey key);
    Task<CaptureProfile> GetOrCreateCaptureProfileAsync(string gameId);
    Task<IReadOnlyList<CaptureProfile>> GetCaptureProfilesAsync();
    Task<CaptureProfile?> FindCaptureProfileAsync(string gameId);
    Task<CaptureProfile?> FindRetainedCaptureProfileAsync(long id);
    Task SaveCaptureProfileAsync(CaptureProfile profile);
    /// <summary>Returns the profile's shared classification definitions for a profile or record ID.</summary>
    Task<IReadOnlyList<CaptureLabel>> GetCaptureLabelsAsync(long profileId);
    Task<long> BeginCaptureSessionAsync(long profileId);
    Task EndCaptureSessionAsync(long sessionId);
    Task<IReadOnlyList<CaptureSession>> GetCaptureSessionsAsync(long profileId);
    Task<CaptureTextItem?> GetLatestCaptureTextAsync(long recordId, long? sessionId);
    Task<bool> AppendCaptureAsync(long sessionId, CaptureReceived received, CaptureRules rules, bool startsAfterGap = false);
    Task<IReadOnlyList<CaptureTextItem>> GetCaptureItemsAsync(long sessionId, int limit = 200, int offset = 0, long? labelId = null, bool unclassifiedOnly = false, bool latest = false);
    Task<CaptureTextItem?> FindCaptureItemAsync(long profileId, long itemId);
    Task CorrectCaptureItemAsync(long profileId, CaptureTextItem expected, bool changeLabel, long? labelId,
        bool changeSpeaker, string? speaker);
    Task SetCaptureLabelsAsync(long sessionId, IReadOnlyCollection<long> itemIds, long? labelId);
    Task SetCaptureSpeakerAsync(long sessionId, long itemId, string? speaker);
    Task SplitCaptureEventAsync(long sessionId, long sequence, IReadOnlyList<int> boundaries, IReadOnlyList<CaptureManualPart>? parts = null);
    Task ReapplyCaptureRulesAsync(long sessionId, IReadOnlyCollection<long> itemIds, CaptureRules rules);
    Task ResolveCaptureSpeakersAsync(long sessionId, DateTimeOffset since, DateTimeOffset now, IReadOnlyCollection<long>? sequences = null);
}
