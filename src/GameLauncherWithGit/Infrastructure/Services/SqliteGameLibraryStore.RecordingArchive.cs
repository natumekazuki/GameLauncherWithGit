using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Application.Services;
using Microsoft.Data.Sqlite;

namespace GameLauncherWithGit.Infrastructure.Services;

public sealed partial class SqliteGameLibraryStore
{
    private sealed record WorkRecordVersion(string RecordId, long Revision, long MatchingRevision, bool MatchingComplete);
    private sealed record WorkOccurrence(string Id, string RecordId, string RunId, long Sequence,
        int OffsetUtf16, int LengthUtf16, string? Kind, int? SpeakerId, int ImageCount, bool Marked, string? RevisitOf);
    private sealed record WorkBody(WorkOccurrence Reference, string Text, string? Speaker,
        IReadOnlyList<ScenarioOccurrenceImage> Images);
    private sealed record WorkOriginal(string RecordId, string RunId, long Sequence, int OffsetUtf16, CaptureRole Role, string Text, string ReceivedAt);
    private sealed record WorkSpeaker(int Id, int DialogueCount);
    private sealed record WorkSnapshot(string Title, IReadOnlyList<WorkRecordVersion> RecordVersion,
        IReadOnlyList<WorkBody> Rows, IReadOnlyList<WorkSpeaker> Speakers, IReadOnlyList<WorkOriginal> Originals,
        IReadOnlyDictionary<string, ScenarioScreenshotAsset> Images);

    public async Task<ScenarioWorkArchives> ExportWorkArchivesAsync(long profileId, string destination, ScenarioWorkArchiveFormat format,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(format)) throw new ArgumentOutOfRangeException(nameof(format));
        var wantFull = format != ScenarioWorkArchiveFormat.CloudStructure;
        var wantStructure = format != ScenarioWorkArchiveFormat.LocalOnlyFull;
        destination = Path.GetFullPath(destination);
        foreach (var scope in await GetScenarioHistoryScopesAsync(profileId))
            await PrepareScenarioMaterialAsync(scope.RecordId, cancellationToken);

        await _screenshotFilesLock.WaitAsync(cancellationToken);
        try
        {
            var snapshot = await ReadWorkSnapshotAsync(profileId, wantFull, cancellationToken);
            var suffix = Guid.NewGuid().ToString("N");
            var full = wantFull ? Path.Combine(destination, $"LocalOnly_Full_{suffix}.zip") : null;
            var structure = wantStructure ? Path.Combine(destination, $"Cloud_Structure_{suffix}.zip") : null;
            var staged = new List<(string Temporary, string Output)>();
            var published = new List<string>();
            try
            {
                foreach (var (path, local) in new[] { (full, true), (structure, false) })
                {
                    if (path is null) continue;
                    var temporary = path + ".tmp";
                    await using var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    staged.Add((temporary, path));
                    using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
                    await WriteWorkArchiveAsync(archive, snapshot, local, cancellationToken);
                }
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var (temporary, output) in staged)
                {
                    File.Move(temporary, output);
                    published.Add(output);
                }
                return new(full, structure);
            }
            catch
            {
                foreach (var output in published) File.Delete(output);
                throw;
            }
            finally
            {
                foreach (var (temporary, _) in staged) File.Delete(temporary);
            }
        }
        finally { _screenshotFilesLock.Release(); }
    }

    private async Task<WorkSnapshot> ReadWorkSnapshotAsync(long profileId, bool local, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: true);
        await RequireCaptureProfileAsync(connection, transaction, profileId);
        await using var titleQuery = CaptureCommand(connection, transaction,
            "SELECT Title FROM CaptureGames WHERE Id=$profile", ("$profile", profileId));
        var title = (string)(await titleQuery.ExecuteScalarAsync(cancellationToken))!;
        var records = new List<long> { profileId };
        await using (var children = CaptureCommand(connection, transaction,
            "SELECT RecordId FROM ScenarioBranchHistory WHERE ProfileId=$profile ORDER BY RecordId", ("$profile", profileId)))
        await using (var reader = await children.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) records.Add(reader.GetInt64(0));

        var versions = new List<WorkRecordVersion>();
        var rows = new List<WorkBody>();
        var originals = new List<WorkOriginal>();
        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var record in records.Order())
        {
            var items = await ReadRecordItemsAsync(connection, transaction, record, cancellationToken);
            var evidence = await ReadScenarioEvidenceAsync(connection, transaction, record, items, cancellationToken);
            var recordId = FormatScenarioId(record);
            versions.Add(new(recordId, evidence.Version.Revision, evidence.Version.MatchingRevision, evidence.MatchingComplete));
            var marks = new HashSet<CaptureEventKey>();
            await using (var query = CaptureCommand(connection, transaction, """
                SELECT b.SessionId,b.ReceiveSequence FROM CaptureBookmarks b
                JOIN CaptureSessions s ON s.Id=b.SessionId WHERE s.CaptureGameId=$record
                """, ("$record", record)))
            await using (var reader = await query.ExecuteReaderAsync(cancellationToken))
                while (await reader.ReadAsync(cancellationToken)) marks.Add(new(reader.GetInt64(0), reader.GetInt64(1)));
            var revisits = evidence.Matches.SelectMany(match => match.Items)
                .ToDictionary(pair => pair.Revisit, pair => ScenarioMaterialIds.Occurrence(pair.Representative));

            foreach (var (item, occurrence) in items.Zip(evidence.Occurrences))
            {
                int? speakerId = null;
                if (item.Kind != CaptureKind.Narration && !string.IsNullOrWhiteSpace(item.Speaker))
                {
                    if (!names.TryGetValue(item.Speaker, out var id)) names.Add(item.Speaker, id = names.Count + 1);
                    speakerId = id;
                }
                var position = new WorkOccurrence(occurrence.Id, recordId, FormatScenarioId(item.SessionId), item.Sequence,
                    item.Start, item.Length, item.Kind switch { CaptureKind.Dialogue => "dialogue", CaptureKind.Narration => "narration",
                        CaptureKind.Other => "other", _ => null }, speakerId, occurrence.Images.Count,
                    marks.Contains(new(item.SessionId, item.Sequence)), revisits.GetValueOrDefault(occurrence.Source));
                rows.Add(new(position, local ? item.Text : "", local ? item.Speaker : null, local ? occurrence.Images : []));
            }

            if (!local) continue;
            await using var originalsQuery = CaptureCommand(connection, transaction, """
                SELECT e.SessionId,e.ReceiveSequence,e.InputRole,e.RawText,e.ReceivedAt,
                    EXISTS(SELECT 1 FROM CaptureDeletedSpans d WHERE d.SessionId=e.SessionId AND d.ReceiveSequence=e.ReceiveSequence)
                FROM CaptureEvents e
                JOIN CaptureSessions s ON s.Id=e.SessionId WHERE s.CaptureGameId=$record
                ORDER BY e.SessionId,e.ReceiveSequence
                """, ("$record", record));
            await using var originalReader = await originalsQuery.ExecuteReaderAsync(cancellationToken);
            var edited = new List<(long Session, WorkOriginal Row)>();
            while (await originalReader.ReadAsync(cancellationToken))
            {
                var session = originalReader.GetInt64(0);
                var row = new WorkOriginal(recordId, FormatScenarioId(session), originalReader.GetInt64(1), 0,
                    (CaptureRole)originalReader.GetInt32(2), originalReader.GetString(3), originalReader.GetString(4));
                if (originalReader.GetBoolean(5)) edited.Add((session, row));
                else originals.Add(row);
            }
            await originalReader.DisposeAsync();
            var visibleEvents = items.Select(item => new CaptureEventKey(item.SessionId, item.Sequence)).ToHashSet();
            foreach (var (session, row) in edited)
            {
                if (!visibleEvents.Contains(new(session, row.Sequence))) continue;
                var deleted = await ReadDeletedCaptureSpansAsync(connection, transaction, session, row.Sequence);
                foreach (var (start, length) in RetainedCaptureSlices(0, row.Text.Length, deleted))
                    originals.Add(row with { OffsetUtf16 = start, Text = row.Text.Substring(start, length) });
            }
        }
        var speakers = rows.Where(row => row.Reference.SpeakerId is not null).GroupBy(row => row.Reference.SpeakerId!.Value)
            .Select(group => new WorkSpeaker(group.Key, group.Count())).ToArray();
        var images = local
            ? await ReadScreenshotAssetsAsync(connection, transaction, rows.SelectMany(row => row.Images).Distinct().ToArray(), cancellationToken)
            : new Dictionary<string, ScenarioScreenshotAsset>();
        await transaction.CommitAsync(cancellationToken);
        return new(title, versions, rows, speakers, originals, images);
    }

    private static async Task WriteWorkArchiveAsync(ZipArchive archive, WorkSnapshot snapshot, bool local, CancellationToken cancellationToken)
    {
        var utf8 = new UTF8Encoding(false);
        await using (var readme = new StreamWriter(archive.CreateEntry("README.md").Open(), utf8))
        {
            await readme.WriteAsync((local ? """
                # LocalOnly_Full
                原文・話者名・画像を含むローカル資料です。クラウドへ送らないでください。
                originals.jsonl は取得した原文です。一部を削除した受信は残った部分だけを取得時のUTF-16位置とともに載せます。
                local.jsonl は出現IDごとの本文・話者・画像参照です。
                """ : """
                # Cloud_Structure
                本文・話者名・画像を含まない構造資料です。話者は数値IDです。
                """).AsMemory(), cancellationToken);
            await readme.WriteAsync("""

                manifest.json の recordVersion と occurrences.jsonl の id は、同じ記録版の両ZIPで照合できます。
                occurrences.jsonl は一行一出現。runId / sequence / offsetUtf16 が取得順と位置を表します。
                marked は★、imageCount は添付数、revisitOf は照合済みの重複元の出現IDです。
                matchingComplete が false の場合、未照合の箇所を重複なしとは判断できません。
                speakers.json は話者IDごとの発言の出現数です。本文分類が未判定でも話者のある行は含み、未確定の話者にIDはありません。
                """.AsMemory(), cancellationToken);
        }
        await using (var manifest = archive.CreateEntry("manifest.json").Open())
            await JsonSerializer.SerializeAsync(manifest, new {
                schemaVersion = 1,
                format = local ? "LocalOnly_Full" : "Cloud_Structure",
                recordVersion = snapshot.RecordVersion,
                occurrenceCount = snapshot.Rows.Count,
                speakerCount = snapshot.Speakers.Count
            }, JsonOptions, cancellationToken);
        await using (var speakers = archive.CreateEntry("speakers.json").Open())
            await JsonSerializer.SerializeAsync(speakers, snapshot.Speakers, JsonOptions, cancellationToken);
        await WriteWorkRowsAsync(archive, "occurrences.jsonl", snapshot.Rows.Select(row => row.Reference), cancellationToken);
        if (!local) return;
        await using (var work = archive.CreateEntry("work.json").Open())
            await JsonSerializer.SerializeAsync(work, new { snapshot.Title }, JsonOptions, cancellationToken);
        await WriteWorkRowsAsync(archive, "originals.jsonl", snapshot.Originals.OrderBy(row => long.Parse(row.RecordId, CultureInfo.InvariantCulture))
            .ThenBy(row => long.Parse(row.RunId, CultureInfo.InvariantCulture)).ThenBy(row => row.Sequence).ThenBy(row => row.OffsetUtf16), cancellationToken);
        await WriteWorkRowsAsync(archive, "local.jsonl", snapshot.Rows.Select(row => new
        {
            row.Reference.Id, row.Text, row.Speaker,
            images = row.Images.Select(image => new { path = $"images/{image.ImageId}.png", image.CapturedAt })
        }), cancellationToken);
        foreach (var image in snapshot.Images.Values)
        {
            if (!Guid.TryParseExact(image.ImageId, "N", out _)) throw new InvalidDataException("画像IDが不正です。");
            await using var input = File.OpenRead(image.FilePath);
            await using var output = archive.CreateEntry($"images/{image.ImageId}.png", CompressionLevel.NoCompression).Open();
            await input.CopyToAsync(output, cancellationToken);
        }
    }

    private static async Task WriteWorkRowsAsync<T>(ZipArchive archive, string name, IEnumerable<T> rows, CancellationToken cancellationToken)
    {
        await using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(false));
        foreach (var row in rows)
            await writer.WriteLineAsync(JsonSerializer.Serialize(row, JsonOptions).AsMemory(), cancellationToken);
    }
}
