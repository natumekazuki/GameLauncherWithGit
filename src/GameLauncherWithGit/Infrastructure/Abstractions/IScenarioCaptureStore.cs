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
    Task<bool> AppendCaptureAsync(long sessionId, CaptureReceived received, CaptureRules rules);
    Task RecordCaptureDiscontinuitiesAsync(IReadOnlyCollection<CaptureEventKey> gaps);
    Task<IReadOnlyList<CaptureTextItem>> GetCaptureItemsAsync(long sessionId, int limit = 200, int offset = 0, long? labelId = null, bool unclassifiedOnly = false, bool latest = false);
    Task CorrectCaptureSpeakerAsync(long recordId, CaptureTextItem expected, string? speaker);
    Task ResolveCaptureSpeakersAsync(long sessionId, DateTimeOffset since, DateTimeOffset now, IReadOnlyCollection<long>? sequences = null);
}
