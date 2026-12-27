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
    /// <summary>指定された記録範囲の有効話者を重複なし・名称順で返す。別の記録範囲、未確定、空白のみの値は除く。</summary>
    Task<IReadOnlyList<string>> GetGameCaptureSpeakersAsync(long profileId);
    /// <summary>Reads saved text or one temporary half-open interval from the same record, clipped before searching.</summary>
    Task<IReadOnlyList<CaptureTextItem>> GetGameCaptureItemsAsync(long profileId, int limit = 200, int offset = 0, long? labelId = null, bool unclassifiedOnly = false, bool latest = false, long? rangeId = null, CaptureKind? kind = null, string? textSearch = null, string? speakerSearch = null, CapturePosition? before = null, CaptureRangeSelection? interval = null, bool unregisteredOnly = false, CapturePosition? from = null);
    Task<IReadOnlyList<CaptureDeletionTarget>> GetCaptureDeletionTargetsAsync(long profileId, IReadOnlyCollection<long> itemIds);
    Task<CaptureDeletionResult> DeleteCaptureEventsAsync(long profileId, IReadOnlyCollection<CaptureEventKey> events);
    /// <summary>Resolves a full saved item from the displayed row identity and possibly clipped positions.</summary>
    Task<CaptureOccurrenceDeletionTarget> GetCaptureOccurrenceDeletionTargetAsync(long recordId, CaptureOccurrenceDeletionRequest request);
    /// <summary>Deletes one still-current confirmed item. The caller must hold the desktop history gate and reject active capture for this record.</summary>
    Task<CaptureDeletionResult> DeleteCaptureOccurrenceAsync(long recordId, CaptureOccurrenceDeletionTarget target);
    Task<CaptureHistoryCounts> GetCaptureHistoryCountsAsync(long profileId);
    Task<CaptureDeletionResult> ClearCaptureHistoryAsync(long profileId);
    Task UpdateCaptureRangeAsync(long profileId, long rangeId, string name, IReadOnlyCollection<string> tags,
        CaptureRangeSelection? interval = null);
    Task DeleteCaptureRangeAsync(long profileId, long rangeId);
    Task<IReadOnlyList<CaptureRange>> GetCaptureRangesAsync(long profileId);
    Task<long> SaveCaptureRangeAsync(long profileId, string name, CapturePosition start, CapturePosition end, IReadOnlyCollection<string>? tags = null);
    Task<IReadOnlyList<CaptureTextItem>> GetCaptureExportItemsAsync(long profileId, ScenarioArchiveSelection selection);
    Task<bool> AppendCaptureAsync(long sessionId, CaptureReceived received, CaptureRules rules, bool startNewPath = false);
    Task<ScenarioFlowOverrides> GetScenarioFlowOverridesAsync(long profileId);
    Task SetScenarioFlowCutAsync(long profileId, CapturePosition before);
    Task<long> CreateIndependentScenarioFlowAsync(long profileId, CapturePosition start, CapturePosition end);
    Task<IReadOnlyList<CaptureTextItem>> GetCaptureItemsAsync(long sessionId, int limit = 200, int offset = 0, long? labelId = null, bool unclassifiedOnly = false, bool latest = false);
    Task<CaptureTextItem?> FindCaptureItemAsync(long profileId, long itemId);
    Task<CaptureTextItem?> FindCaptureItemAtAsync(long profileId, CapturePosition position);
    Task CorrectCaptureItemAsync(long profileId, CaptureTextItem expected, bool changeLabel, long? labelId,
        bool changeSpeaker, string? speaker);
    Task SetCaptureLabelsAsync(long sessionId, IReadOnlyCollection<long> itemIds, long? labelId);
    Task SetCaptureSpeakerAsync(long sessionId, long itemId, string? speaker);
    Task SplitCaptureEventAsync(long sessionId, long sequence, IReadOnlyList<int> boundaries, IReadOnlyList<CaptureManualPart>? parts = null);
    Task ReapplyCaptureRulesAsync(long sessionId, IReadOnlyCollection<long> itemIds, CaptureRules rules);
    Task ResolveCaptureSpeakersAsync(long sessionId, DateTimeOffset since, DateTimeOffset now, IReadOnlyCollection<long>? sequences = null);
}
