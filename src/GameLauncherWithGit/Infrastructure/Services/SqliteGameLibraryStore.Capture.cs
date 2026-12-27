using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Application.Services;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;

namespace GameLauncherWithGit.Infrastructure.Services;

public sealed partial class SqliteGameLibraryStore
{
    private static async Task EnsureCaptureSchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS CaptureGames (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                CurrentGameId TEXT NULL UNIQUE REFERENCES Games(Id) ON DELETE SET NULL,
                Title TEXT NOT NULL, Enabled INTEGER NOT NULL DEFAULT 0,
                BodyExecutablePath TEXT NULL, SettingsJson TEXT NOT NULL DEFAULT '{}');
            CREATE TABLE IF NOT EXISTS ScenarioBranchHistory (
                RecordId INTEGER PRIMARY KEY REFERENCES CaptureGames(Id),
                ProfileId INTEGER NOT NULL REFERENCES CaptureGames(Id),
                RepositoryKey TEXT NOT NULL COLLATE BINARY,
                BranchRef TEXT NOT NULL COLLATE BINARY,
                CHECK(RecordId<>ProfileId), UNIQUE(ProfileId,RepositoryKey,BranchRef));
            CREATE TABLE IF NOT EXISTS CaptureSessions (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                CaptureGameId INTEGER NOT NULL REFERENCES CaptureGames(Id),
                StartedAt TEXT NOT NULL, EndedAt TEXT NULL);
            CREATE INDEX IF NOT EXISTS IX_CaptureSessions_Game ON CaptureSessions(CaptureGameId, StartedAt);
            CREATE TABLE IF NOT EXISTS CaptureSources (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                SessionId INTEGER NOT NULL REFERENCES CaptureSessions(Id),
                SourceKey TEXT NOT NULL, ProcessId INTEGER NOT NULL,
                HookCode TEXT NOT NULL, HookName TEXT NOT NULL,
                Address TEXT NOT NULL, Context TEXT NOT NULL, Context2 TEXT NOT NULL,
                UNIQUE(SessionId, SourceKey), UNIQUE(SessionId, Id));
            CREATE TABLE IF NOT EXISTS CaptureEvents (
                SessionId INTEGER NOT NULL REFERENCES CaptureSessions(Id),
                ReceiveSequence INTEGER NOT NULL, SourceId INTEGER NOT NULL,
                ReceivedAt TEXT NOT NULL, InputRole INTEGER NOT NULL, RawText TEXT NOT NULL,
                HasManualBoundaries INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(SessionId, ReceiveSequence),
                FOREIGN KEY(SessionId, SourceId) REFERENCES CaptureSources(SessionId, Id));
            CREATE INDEX IF NOT EXISTS IX_CaptureEvents_Time ON CaptureEvents(SessionId, ReceivedAt);
            CREATE TABLE IF NOT EXISTS CaptureLabels (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                CaptureGameId INTEGER NOT NULL REFERENCES CaptureGames(Id),
                Name TEXT NOT NULL, Kind INTEGER NOT NULL,
                UNIQUE(CaptureGameId, Name));
            CREATE TABLE IF NOT EXISTS CaptureItems (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                SessionId INTEGER NOT NULL, ReceiveSequence INTEGER NOT NULL,
                StartUtf16 INTEGER NOT NULL CHECK(StartUtf16 >= 0),
                LengthUtf16 INTEGER NOT NULL CHECK(LengthUtf16 > 0),
                AutoLabelId INTEGER NULL REFERENCES CaptureLabels(Id),
                HasManualLabel INTEGER NOT NULL DEFAULT 0,
                ManualLabelId INTEGER NULL REFERENCES CaptureLabels(Id),
                AutoSpeakerText TEXT NULL, HasManualSpeaker INTEGER NOT NULL DEFAULT 0,
                ManualSpeakerText TEXT NULL,
                FOREIGN KEY(SessionId, ReceiveSequence) REFERENCES CaptureEvents(SessionId, ReceiveSequence),
                UNIQUE(SessionId, ReceiveSequence, StartUtf16));
            CREATE TABLE IF NOT EXISTS CaptureDeletedSpans (
                SessionId INTEGER NOT NULL, ReceiveSequence INTEGER NOT NULL,
                StartUtf16 INTEGER NOT NULL CHECK(StartUtf16 >= 0),
                EndUtf16 INTEGER NOT NULL CHECK(EndUtf16 > StartUtf16),
                PRIMARY KEY(SessionId, ReceiveSequence, StartUtf16),
                FOREIGN KEY(SessionId, ReceiveSequence) REFERENCES CaptureEvents(SessionId, ReceiveSequence) ON DELETE CASCADE);
            CREATE TABLE IF NOT EXISTS CaptureImages (
                Id TEXT PRIMARY KEY, PixelHash TEXT NOT NULL UNIQUE,
                Width INTEGER NOT NULL, Height INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS CaptureEventImages (
                SessionId INTEGER NOT NULL, ReceiveSequence INTEGER NOT NULL,
                ImageId TEXT NOT NULL REFERENCES CaptureImages(Id), CapturedAt TEXT NOT NULL,
                PRIMARY KEY(SessionId,ReceiveSequence,ImageId),
                FOREIGN KEY(SessionId,ReceiveSequence) REFERENCES CaptureEvents(SessionId,ReceiveSequence) ON DELETE CASCADE);
            CREATE INDEX IF NOT EXISTS IX_CaptureEventImages_Image ON CaptureEventImages(ImageId);
            CREATE TABLE IF NOT EXISTS CaptureDiscontinuities (
                SessionId INTEGER NOT NULL REFERENCES CaptureSessions(Id),
                ReceiveSequence INTEGER NOT NULL,
                PRIMARY KEY(SessionId,ReceiveSequence));
            CREATE TABLE IF NOT EXISTS CaptureBookmarks (
                SessionId INTEGER NOT NULL,
                ReceiveSequence INTEGER NOT NULL,
                MarkedAt TEXT NOT NULL,
                PRIMARY KEY(SessionId,ReceiveSequence),
                FOREIGN KEY(SessionId,ReceiveSequence) REFERENCES CaptureEvents(SessionId,ReceiveSequence) ON DELETE CASCADE);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await EnsureScenarioMatchingSchemaAsync(connection, cancellationToken);
    }

    private static SqliteCommand CaptureCommand(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, params (string Name, object? Value)[] values)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    public async Task<CaptureProfile> GetOrCreateCaptureProfileAsync(string gameId)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var transaction = connection.BeginTransaction();
        await using var insert = CaptureCommand(connection, transaction, """
            INSERT INTO CaptureGames(CurrentGameId,Title,Enabled)
            SELECT Id,Title,0 FROM Games WHERE Id=$game
            ON CONFLICT(CurrentGameId) DO NOTHING;
            """, ("$game", gameId));
        var created = await insert.ExecuteNonQueryAsync() == 1;
        await using var query = CaptureCommand(connection, transaction,
            "SELECT Id,CurrentGameId,Title,Enabled,BodyExecutablePath,SettingsJson FROM CaptureGames WHERE CurrentGameId=$game", ("$game", gameId));
        CaptureProfile profile;
        await using (var reader = await query.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync()) throw new InvalidOperationException("ゲーム登録が見つかりません。");
            profile = ReadCaptureProfile(reader);
        }
        if (created)
        {
            foreach (var (name, kind) in new[] { ("セリフ", CaptureKind.Dialogue), ("地の文", CaptureKind.Narration) })
            {
                await using var label = CaptureCommand(connection, transaction,
                    "INSERT INTO CaptureLabels(CaptureGameId,Name,Kind) VALUES($game,$name,$kind)",
                    ("$game", profile.Id), ("$name", name), ("$kind", (int)kind));
                await label.ExecuteNonQueryAsync();
            }
        }
        await transaction.CommitAsync();
        return profile;
    }

    private static CaptureProfile ReadCaptureProfile(SqliteDataReader reader)
    {
        var rules = JsonSerializer.Deserialize<CaptureRules>(reader.GetString(5), JsonOptions) ?? new();
        var bodyPath = reader.IsDBNull(4) ? null : reader.GetString(4);
        // Before explicit preferences, the only positive evidence was confirming a body and its extraction source.
        var confirmed = !string.IsNullOrWhiteSpace(bodyPath) && rules.Selections.Any(selection => selection.Role == CaptureRole.Body);
        return new(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2),
            reader.GetBoolean(3) && (rules.PreferenceSaved || confirmed), bodyPath, rules);
    }

    public async Task<IReadOnlyList<CaptureProfile>> GetCaptureProfilesAsync()
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var command = CaptureCommand(connection, null, """
            SELECT Id,CurrentGameId,Title,Enabled,BodyExecutablePath,SettingsJson FROM CaptureGames g
            WHERE NOT EXISTS(SELECT 1 FROM ScenarioBranchHistory WHERE RecordId=g.Id) ORDER BY Title,Id
            """);
        var result = new List<CaptureProfile>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result.Add(ReadCaptureProfile(reader));
        return result;
    }

    public async Task<CaptureProfile?> FindCaptureProfileAsync(string gameId)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var command = CaptureCommand(connection, null, """
            SELECT Id,CurrentGameId,Title,Enabled,BodyExecutablePath,SettingsJson FROM CaptureGames WHERE CurrentGameId=$game
            """, ("$game", gameId));
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadCaptureProfile(reader) : null;
    }

    public async Task<CaptureProfile?> FindRetainedCaptureProfileAsync(long id)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var command = CaptureCommand(connection, null, """
            SELECT Id,CurrentGameId,Title,Enabled,BodyExecutablePath,SettingsJson FROM CaptureGames g
            WHERE Id=$id AND CurrentGameId IS NULL AND NOT EXISTS(SELECT 1 FROM ScenarioBranchHistory WHERE RecordId=g.Id)
            """, ("$id", id));
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadCaptureProfile(reader) : null;
    }

    public async Task SaveCaptureProfileAsync(CaptureProfile profile)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var command = CaptureCommand(connection, null, """
            UPDATE CaptureGames SET Enabled=$enabled,BodyExecutablePath=$path,SettingsJson=$rules WHERE Id=$id
            AND NOT EXISTS(SELECT 1 FROM ScenarioBranchHistory WHERE RecordId=$id)
            """, ("$enabled", profile.Enabled), ("$path", profile.BodyExecutablePath),
            ("$rules", JsonSerializer.Serialize(profile.Rules with { PreferenceSaved = true }, JsonOptions)), ("$id", profile.Id));
        if (await command.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("抽出設定が見つかりません。");
    }

    public async Task<IReadOnlyList<CaptureLabel>> GetCaptureLabelsAsync(long profileId)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        return await ReadCaptureLabelsAsync(connection, null, profileId);
    }

    private static async Task<List<CaptureLabel>> ReadCaptureLabelsAsync(SqliteConnection connection, SqliteTransaction? transaction, long recordId)
    {
        var profileId = await ProfileForRecordAsync(connection, transaction, recordId);
        await using var command = CaptureCommand(connection, transaction,
            "SELECT Id,Name,Kind FROM CaptureLabels WHERE CaptureGameId=$id ORDER BY Id", ("$id", profileId));
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<CaptureLabel>();
        while (await reader.ReadAsync()) result.Add(new(reader.GetInt64(0), profileId, reader.GetString(1), (CaptureKind)reader.GetInt32(2)));
        return result;
    }

    public async Task<long> BeginCaptureSessionAsync(long profileId)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var command = CaptureCommand(connection, null,
            "INSERT INTO CaptureSessions(CaptureGameId,StartedAt) VALUES($id,$time) RETURNING Id",
            ("$id", profileId), ("$time", DateTimeOffset.UtcNow.ToString("O")));
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public async Task EndCaptureSessionAsync(long sessionId)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var command = CaptureCommand(connection, null,
            "UPDATE CaptureSessions SET EndedAt=$time WHERE Id=$id", ("$id", sessionId), ("$time", DateTimeOffset.UtcNow.ToString("O")));
        await command.ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyList<CaptureSession>> GetCaptureSessionsAsync(long profileId)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var command = CaptureCommand(connection, null,
            "SELECT Id,StartedAt,EndedAt FROM CaptureSessions WHERE CaptureGameId=$id ORDER BY StartedAt DESC,Id DESC", ("$id", profileId));
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<CaptureSession>();
        while (await reader.ReadAsync()) result.Add(new(reader.GetInt64(0), profileId,
            DateTimeOffset.Parse(reader.GetString(1)), reader.IsDBNull(2) ? null : DateTimeOffset.Parse(reader.GetString(2))));
        return result;
    }

    private static async Task<long> CaptureOwnerAsync(SqliteConnection connection, SqliteTransaction? transaction, long sessionId)
    {
        await using var command = CaptureCommand(connection, transaction,
            "SELECT CaptureGameId FROM CaptureSessions WHERE Id=$id", ("$id", sessionId));
        return await command.ExecuteScalarAsync() is long id ? id : throw new InvalidOperationException("プレイ回が見つかりません。");
    }

    private static void ValidateCaptureLabel(IReadOnlyList<CaptureLabel> labels, long? labelId)
    {
        if (labelId is not null && !labels.Any(x => x.Id == labelId)) throw new ArgumentException("対象ゲームのラベルを選んでください。");
    }

    private static async Task InsertCaptureItemsAsync(SqliteConnection connection, SqliteTransaction transaction,
        long sessionId, CaptureReceived received, CaptureRules rules, IReadOnlyList<CaptureLabel> labels)
    {
        if (received.Role == CaptureRole.Name || received.Text.Length == 0) return;
        ValidateCaptureLabel(labels, received.LabelId);
        var sourceLabel = labels.FirstOrDefault(x => x.Id == received.LabelId);
        var segments = ScenarioTextProcessor.Split(received.Text, rules, sourceLabel?.Kind);
        foreach (var segment in segments)
        {
            var labelId = received.LabelId ?? labels.FirstOrDefault(x => x.Kind == segment.Kind)?.Id;
            await using var command = CaptureCommand(connection, transaction, """
                INSERT INTO CaptureItems(SessionId,ReceiveSequence,StartUtf16,LengthUtf16,AutoLabelId,AutoSpeakerText)
                VALUES($session,$sequence,$start,$length,$label,$speaker)
                """, ("$session", sessionId), ("$sequence", received.Sequence),
                ("$start", segment.Start), ("$length", segment.Length), ("$label", labelId), ("$speaker", segment.Speaker));
            await command.ExecuteNonQueryAsync();
        }
    }

    public async Task<bool> AppendCaptureAsync(long sessionId, CaptureReceived received, CaptureRules rules)
    {
        Interlocked.Increment(ref _captureWritesPending);
        try
        {
            await EnsureInitializedAsync(default);
            await using var connection = await OpenConnectionAsync(default);
            await using var transaction = connection.BeginTransaction();
            var owner = await CaptureOwnerAsync(connection, transaction, sessionId);
            var labels = await ReadCaptureLabelsAsync(connection, transaction, owner);
            var source = received.Source;
            await using var addSource = CaptureCommand(connection, transaction, """
                INSERT INTO CaptureSources(SessionId,SourceKey,ProcessId,HookCode,HookName,Address,Context,Context2)
                VALUES($session,$key,$pid,$code,$name,$address,$context,$context2)
                ON CONFLICT(SessionId,SourceKey) DO NOTHING;
                SELECT Id FROM CaptureSources WHERE SessionId=$session AND SourceKey=$key;
                """, ("$session", sessionId), ("$key", source.Key), ("$pid", source.ProcessId),
                ("$code", source.HookCode), ("$name", source.HookName), ("$address", source.Address.ToString("x")),
                ("$context", source.Context.ToString("x")), ("$context2", source.Context2.ToString("x")));
            var sourceId = await addSource.ExecuteScalarAsync();
            await using var addEvent = CaptureCommand(connection, transaction, """
                INSERT INTO CaptureEvents(SessionId,ReceiveSequence,SourceId,ReceivedAt,InputRole,RawText)
                VALUES($session,$sequence,$source,$time,$role,$text) ON CONFLICT(SessionId,ReceiveSequence) DO NOTHING
                """, ("$session", sessionId), ("$sequence", received.Sequence), ("$source", sourceId),
                ("$time", received.ReceivedAt.ToUniversalTime().ToString("O")), ("$role", (int)received.Role), ("$text", received.Text));
            var inserted = await addEvent.ExecuteNonQueryAsync() == 1;
            if (inserted) await InsertCaptureItemsAsync(connection, transaction, sessionId, received, rules, labels);
            await transaction.CommitAsync();
            if (inserted) ScheduleScenarioMatching(owner);
            return inserted;
        }
        finally { Interlocked.Decrement(ref _captureWritesPending); }
    }

    public async Task RecordCaptureDiscontinuitiesAsync(IReadOnlyCollection<CaptureEventKey> gaps)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var transaction = connection.BeginTransaction();
        var changed = new HashSet<long>();
        foreach (var session in gaps.GroupBy(gap => gap.SessionId))
        {
            var owner = await CaptureOwnerAsync(connection, transaction, session.Key);
            foreach (var gap in session)
            {
                // The lost position may have no event, and replayed samples can reach the writer out of order.
                await using var insert = CaptureCommand(connection, transaction, """
                    INSERT INTO CaptureDiscontinuities(SessionId,ReceiveSequence) VALUES($session,$sequence)
                    ON CONFLICT DO NOTHING;
                    """, ("$session", session.Key), ("$sequence", gap.Sequence));
                if (await insert.ExecuteNonQueryAsync() == 0) continue;
                changed.Add(owner);
                await using var invalidate = CaptureCommand(connection, transaction, """
                    UPDATE ScenarioMaterialState SET Revision=Revision+1,
                        Dirty=CASE WHEN ($session,$sequence)<=(CursorSession,CursorSequence) THEN 1 ELSE Dirty END
                    WHERE CaptureGameId=$game
                    """, ("$session", session.Key), ("$sequence", gap.Sequence), ("$game", owner));
                await invalidate.ExecuteNonQueryAsync();
            }
        }
        await transaction.CommitAsync();
        foreach (var owner in changed) ScheduleScenarioMatching(owner);
    }

    private const string CaptureItemColumns = """
        i.Id,i.SessionId,i.ReceiveSequence,e.ReceivedAt,e.RawText,i.StartUtf16,i.LengthUtf16,
        l.Id,l.Name,l.Kind,CASE WHEN l.Kind=1 THEN NULL WHEN i.HasManualSpeaker=1 THEN i.ManualSpeakerText ELSE i.AutoSpeakerText END AS Speaker,
        i.HasManualLabel,i.HasManualSpeaker,e.HasManualBoundaries
        """;
    private const string CaptureItemSource = """

        FROM CaptureItems i JOIN CaptureEvents e ON e.SessionId=i.SessionId AND e.ReceiveSequence=i.ReceiveSequence
        LEFT JOIN CaptureLabels l ON l.Id=CASE WHEN i.HasManualLabel=1 THEN i.ManualLabelId ELSE i.AutoLabelId END
        """;
    private const string CaptureItemQuery = "SELECT " + CaptureItemColumns + CaptureItemSource;

    private static CaptureTextItem ReadCaptureItem(SqliteDataReader r) => new(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2),
        DateTimeOffset.Parse(r.GetString(3)), r.GetString(4), r.GetInt32(5), r.GetInt32(6),
        r.IsDBNull(7) ? null : r.GetInt64(7), r.IsDBNull(8) ? null : r.GetString(8),
        r.IsDBNull(9) ? null : (CaptureKind)r.GetInt32(9), r.IsDBNull(10) ? null : r.GetString(10),
        r.GetBoolean(11), r.GetBoolean(12), r.GetBoolean(13));

    private static async Task<CaptureTextItem?> FindCaptureItemAsync(SqliteConnection connection, SqliteTransaction? transaction,
        long profileId, long itemId)
    {
        await using var command = CaptureCommand(connection, transaction, CaptureItemQuery + """
             JOIN CaptureSessions s ON s.Id=i.SessionId WHERE s.CaptureGameId=$game AND i.Id=$item
            """, ("$game", profileId), ("$item", itemId));
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadCaptureItem(reader) : null;
    }

    public async Task CorrectCaptureSpeakerAsync(long recordId, CaptureTextItem expected, string? speaker)
    {
        speaker = string.IsNullOrWhiteSpace(speaker) ? null : speaker.Trim();
        if (speaker?.IndexOfAny(['\r', '\n']) >= 0) throw new ArgumentException("話者名は1行で入力してください。");
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        await using var transaction = connection.BeginTransaction();
        if (await FindCaptureItemAsync(connection, transaction, recordId, expected.Id) != expected)
            throw new InvalidOperationException("本文が更新されました。読み込み直してから訂正してください。");
        await using var command = CaptureCommand(connection, transaction, """
            UPDATE CaptureItems SET HasManualSpeaker=1,ManualSpeakerText=$speaker WHERE Id=$id
            """, ("$speaker", speaker), ("$id", expected.Id));
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    public async Task<IReadOnlyList<CaptureTextItem>> GetCaptureItemsAsync(long sessionId, int limit = 200,
        int offset = 0, long? labelId = null, bool unclassifiedOnly = false, bool latest = false)
    {
        if (limit < 0 || offset < 0) throw new ArgumentOutOfRangeException(nameof(limit));
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        var order = latest ? " ORDER BY i.ReceiveSequence DESC,i.StartUtf16 DESC" : " ORDER BY i.ReceiveSequence,i.StartUtf16";
        await using var command = CaptureCommand(connection, null, CaptureItemQuery + """
             WHERE i.SessionId=$session AND ($label IS NULL OR l.Id=$label) AND ($unclassified=0 OR l.Id IS NULL)
            """ + order + " LIMIT $limit OFFSET $offset", ("$session", sessionId), ("$label", labelId), ("$unclassified", unclassifiedOnly),
            ("$limit", limit == 0 ? -1 : limit), ("$offset", offset));
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<CaptureTextItem>();
        while (await reader.ReadAsync()) result.Add(ReadCaptureItem(reader));
        if (latest) result.Reverse();
        return result;
    }

    public async Task ResolveCaptureSpeakersAsync(long sessionId, DateTimeOffset since,
        DateTimeOffset now, IReadOnlyCollection<long>? sequences = null)
    {
        await EnsureInitializedAsync(default);
        await using var connection = await OpenConnectionAsync(default);
        // 最も早い対象本文より照合窓一つ分前に名前、そのさらに一つ分前に競合する本文があり得る。
        var contextSince = (since - ScenarioTextProcessor.SpeakerResolutionDelay).ToUniversalTime().ToString("O");
        var events = new List<CaptureReceived>();
        var gaps = new Dictionary<long, long>();
        await using (var query = CaptureCommand(connection, null, """
            SELECT e.ReceiveSequence,e.ReceivedAt,e.RawText,e.InputRole,s.ProcessId,s.Address,s.Context,s.Context2,s.HookCode,s.HookName,
                COALESCE((SELECT MAX(g.ReceiveSequence) FROM CaptureDiscontinuities g
                    WHERE g.SessionId=e.SessionId AND g.ReceiveSequence<=e.ReceiveSequence),0)
            FROM CaptureEvents e JOIN CaptureSources s ON s.Id=e.SourceId
            WHERE e.SessionId=$session AND e.ReceivedAt >= $since ORDER BY e.ReceiveSequence
            """, ("$session", sessionId), ("$since", contextSince)))
        await using (var reader = await query.ExecuteReaderAsync())
            while (await reader.ReadAsync())
            {
                var sequence = reader.GetInt64(0);
                gaps.Add(sequence, reader.GetInt64(10));
                events.Add(new(sequence, DateTimeOffset.Parse(reader.GetString(1)),
                new((uint)reader.GetInt64(4), ulong.Parse(reader.GetString(5), NumberStyles.HexNumber),
                    ulong.Parse(reader.GetString(6), NumberStyles.HexNumber), ulong.Parse(reader.GetString(7), NumberStyles.HexNumber),
                    reader.GetString(8), reader.GetString(9)), reader.GetString(2), (CaptureRole)reader.GetInt32(3)));
            }
        var items = new List<CaptureTextItem>();
        await using (var query = CaptureCommand(connection, null, CaptureItemQuery +
            " WHERE i.SessionId=$session AND e.ReceivedAt >= $since ORDER BY i.ReceiveSequence,i.StartUtf16",
            ("$session", sessionId), ("$since", contextSince)))
        await using (var reader = await query.ExecuteReaderAsync())
            while (await reader.ReadAsync()) items.Add(ReadCaptureItem(reader));
        await using var transaction = connection.BeginTransaction();
        var selected = sequences?.ToHashSet();
        var pendingIds = selected is null ? null : items.Where(x => selected.Contains(x.Sequence)).Select(x => x.Id).ToHashSet();
        // 前後の原文を含めて比較し、確定待ちの終了した項目または明示選択された項目だけを書き込む。
        var itemsByGap = items.Where(x => gaps.ContainsKey(x.Sequence)).ToLookup(x => gaps[x.Sequence]);
        foreach (var segment in events.GroupBy(x => gaps[x.Sequence]))
        foreach (var (id, speaker) in ScenarioTextProcessor.MatchSpeakers(segment.ToArray(), itemsByGap[segment.Key].ToArray(), now))
        {
            // 照合のためだけに読み込んだ項目には書き込まない。
            if (pendingIds?.Contains(id) == false) continue;
            await using var update = CaptureCommand(connection, transaction,
                "UPDATE CaptureItems SET AutoSpeakerText=$speaker WHERE Id=$id AND HasManualSpeaker=0", ("$id", id), ("$speaker", speaker));
            await update.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }
}
