using System.IO.Compression;
using System.Text.Json;
using GameLauncherWithGit.Application.Models;
using GameLauncherWithGit.Capture.Tests.Fixtures;
using GameLauncherWithGit.Infrastructure.Services;
using Xunit;

namespace GameLauncherWithGit.Capture.Tests;

public sealed class ScenarioWorkArchiveTests : IAsyncDisposable
{
    private readonly ScenarioTestDatabase _database = new("work-archive-");
    private readonly SqliteGameLibraryStore _store;
    private static readonly CaptureSource Source = new(10, 100, 200, 0, "PRIVATE-hook", "PRIVATE-source");
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/l1sAAAAASUVORK5CYII=");

    public ScenarioWorkArchiveTests() => _store = _database.OpenStore();

    [Fact]
    public async Task RealZipsShareAnAllowlistedSnapshotWithoutDroppingUnmarkedTextOrCrossingImageOccurrences()
    {
        var work = await CreateWorkAsync("fixture");
        var other = await CreateWorkAsync("other");
        var branch = await _store.GetOrCreateBranchRecordIdAsync(work, "PRIVATE-repository", "refs/heads/PRIVATE-branch");
        string[] text = ["PRIVATE-narration 冒頭の合成文章です", "PRIVATE-speaker「PRIVATE-dialogue ここの長い合成セリフです。」",
            "PRIVATE-narration 二つ目の地の文が続きます", "「PRIVATE-unknown」"];
        var first = await CaptureAsync(work, text);
        var revisit = await CaptureAsync(work, text);
        var branchRun = await CaptureAsync(branch, ["PRIVATE-branch-only"]);
        await CaptureAsync(other, ["PRIVATE-other-work"]);
        var now = DateTimeOffset.UtcNow;
        await _store.SaveCaptureBookmarkAsync(new(work, new(first, 2)), now);
        await _store.SaveCaptureBookmarkAsync(new(work, new(revisit, 2)), now);
        var image = await _store.SaveScreenshotAsync(new(work, new(revisit, 2)), new(1, 1, new string('a', 64), Png), now);

        var paired = await _store.ExportWorkArchivesAsync(work, _database.DirectoryPath, ScenarioWorkArchiveFormat.Both);
        using var full = ZipFile.OpenRead(paired.LocalOnlyFull!);
        using var cloud = ZipFile.OpenRead(paired.CloudStructure!);
        Assert.StartsWith("LocalOnly_Full_", Path.GetFileName(paired.LocalOnlyFull));
        Assert.StartsWith("Cloud_Structure_", Path.GetFileName(paired.CloudStructure));
        Assert.All(new[] { paired.LocalOnlyFull!, paired.CloudStructure! }, path => Assert.DoesNotContain("PRIVATE", Path.GetFileName(path)));
        Assert.Equal(new[] { "README.md", "manifest.json", "occurrences.jsonl", "speakers.json" },
            cloud.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal));
        foreach (var entry in cloud.Entries)
        {
            Assert.DoesNotContain("PRIVATE", entry.FullName);
            using var reader = new StreamReader(entry.Open());
            Assert.DoesNotContain("PRIVATE", await reader.ReadToEndAsync());
        }

        var manifest = await JsonAsync(full, "manifest.json");
        var structureManifest = await JsonAsync(cloud, "manifest.json");
        Assert.Equal("LocalOnly_Full", manifest.GetProperty("format").GetString());
        Assert.Equal("Cloud_Structure", structureManifest.GetProperty("format").GetString());
        Assert.Equal(manifest.GetProperty("recordVersion").GetRawText(), structureManifest.GetProperty("recordVersion").GetRawText());
        Assert.Equal(2, structureManifest.GetProperty("recordVersion").GetArrayLength());
        Assert.Equal(await TextAsync(full, "occurrences.jsonl"), await TextAsync(cloud, "occurrences.jsonl"));
        var rows = await RowsAsync(cloud, "occurrences.jsonl");
        Assert.Equal(text.Length * 2 + 1, rows.Length);
        Assert.Equal(2, rows.Count(row => row.GetProperty("marked").GetBoolean()));
        Assert.Contains(rows, row => row.GetProperty("runId").GetString() == branchRun.ToString());
        var photographed = Assert.Single(rows, row => row.GetProperty("imageCount").GetInt32() == 1);
        Assert.Equal(revisit.ToString(), photographed.GetProperty("runId").GetString());
        var markedWithoutImage = Assert.Single(rows, row => row.GetProperty("marked").GetBoolean() && row.GetProperty("imageCount").GetInt32() == 0);
        Assert.Equal(first.ToString(), markedWithoutImage.GetProperty("runId").GetString());
        Assert.Equal(markedWithoutImage.GetProperty("id").GetString(), photographed.GetProperty("revisitOf").GetString());
        Assert.Equal(JsonValueKind.Number, photographed.GetProperty("speakerId").ValueKind);
        Assert.All(rows.Where(row => row.GetProperty("sequence").GetInt32() == 4),
            row => Assert.Equal(JsonValueKind.Null, row.GetProperty("speakerId").ValueKind));
        var person = Assert.Single((await JsonAsync(cloud, "speakers.json")).EnumerateArray());
        Assert.Equal(2, person.GetProperty("dialogueCount").GetInt32());

        var originalRows = await RowsAsync(full, "originals.jsonl");
        Assert.Equal(text, originalRows.Where(row => row.GetProperty("runId").GetString() == first.ToString())
            .Select(row => row.GetProperty("text").GetString()));
        var locals = await RowsAsync(full, "local.jsonl");
        Assert.Equal(rows.Select(row => row.GetProperty("id").GetString()), locals.Select(row => row.GetProperty("id").GetString()));
        var picturedText = Assert.Single(locals, row => row.GetProperty("images").GetArrayLength() == 1);
        Assert.Equal("PRIVATE-speaker", picturedText.GetProperty("speaker").GetString());
        Assert.Contains("PRIVATE-dialogue", picturedText.GetProperty("text").GetString());
        Assert.Equal(photographed.GetProperty("id").GetString(), picturedText.GetProperty("id").GetString());
        using var bytes = new MemoryStream();
        await using (var stream = full.GetEntry($"images/{image.ImageId}.png")!.Open())
            await stream.CopyToAsync(bytes);
        Assert.Equal(Png, bytes.ToArray());
        Assert.DoesNotContain("PRIVATE-other-work", await TextAsync(full, "originals.jsonl"));
    }

    [Fact]
    public async Task EachZipCanBeSavedAloneWithoutAnyBookmarks()
    {
        var work = await CreateWorkAsync("fixture");
        await CaptureAsync(work, ["PRIVATE-body"]);
        var local = await _store.ExportWorkArchivesAsync(work, _database.DirectoryPath, ScenarioWorkArchiveFormat.LocalOnlyFull);
        var cloud = await _store.ExportWorkArchivesAsync(work, _database.DirectoryPath, ScenarioWorkArchiveFormat.CloudStructure);
        Assert.Null(local.CloudStructure);
        Assert.Null(cloud.LocalOnlyFull);
        using var localZip = ZipFile.OpenRead(local.LocalOnlyFull!);
        using var cloudZip = ZipFile.OpenRead(cloud.CloudStructure!);
        Assert.Equal((await JsonAsync(localZip, "manifest.json")).GetProperty("recordVersion").GetRawText(),
            (await JsonAsync(cloudZip, "manifest.json")).GetProperty("recordVersion").GetRawText());
        Assert.False(Assert.Single(await RowsAsync(cloudZip, "occurrences.jsonl")).GetProperty("marked").GetBoolean());
        Assert.Contains("PRIVATE-body", await TextAsync(localZip, "local.jsonl"));
    }

    [Fact]
    public async Task KnownSpeakerOnUnclassifiedTextRemainsOpaqueAndNameOnlyReceiveChangesVersion()
    {
        var work = await CreateWorkAsync("fixture");
        var session = await _store.BeginCaptureSessionAsync(work);
        var rules = new CaptureRules { SplitDialogue = false };
        await _store.AppendCaptureAsync(session, new(1, DateTimeOffset.UtcNow, Source, "PRIVATE-unclassified", CaptureRole.Body), rules);
        var item = Assert.Single(await _store.GetCaptureItemsAsync(session));
        Assert.Null(item.Kind);
        await _store.CorrectCaptureItemAsync(work, item, false, null, true, "PRIVATE-corrected-name");
        var first = await _store.ExportWorkArchivesAsync(work, _database.DirectoryPath, ScenarioWorkArchiveFormat.CloudStructure);
        using var cloud = ZipFile.OpenRead(first.CloudStructure!);
        var attributed = Assert.Single(await RowsAsync(cloud, "occurrences.jsonl"));
        var speakerId = attributed.GetProperty("speakerId").GetInt32();
        var speaker = Assert.Single((await JsonAsync(cloud, "speakers.json")).EnumerateArray());
        Assert.Equal(speakerId, speaker.GetProperty("id").GetInt32());
        Assert.Equal(1, speaker.GetProperty("dialogueCount").GetInt32());
        Assert.DoesNotContain("PRIVATE", await TextAsync(cloud, "occurrences.jsonl"));

        await _store.AppendCaptureAsync(session, new(2, DateTimeOffset.UtcNow, Source, "PRIVATE-name-only", CaptureRole.Name), rules);
        var after = await _store.ExportWorkArchivesAsync(work, _database.DirectoryPath, ScenarioWorkArchiveFormat.LocalOnlyFull);
        using var local = ZipFile.OpenRead(after.LocalOnlyFull!);
        Assert.Contains("PRIVATE-name-only", await TextAsync(local, "originals.jsonl"));
        Assert.NotEqual((await JsonAsync(cloud, "manifest.json")).GetProperty("recordVersion").GetRawText(),
            (await JsonAsync(local, "manifest.json")).GetProperty("recordVersion").GetRawText());
    }

    [Fact]
    public async Task PartlyDeletedReceiveRetainsOnlySurvivingOriginalSpansAtTheirOriginalCoordinates()
    {
        var work = await CreateWorkAsync("fixture");
        var session = await CaptureAsync(work, ["「PRIVATE-remove」\n「PRIVATE-keep」"]);
        var items = await _store.GetCaptureItemsAsync(session);
        var removed = Assert.Single(items, row => row.Text.Contains("PRIVATE-remove"));
        var kept = Assert.Single(items, row => row.Text.Contains("PRIVATE-keep"));
        await _store.SeedLegacyExclusionForTestAsync(removed);
        var result = await _store.ExportWorkArchivesAsync(work, _database.DirectoryPath, ScenarioWorkArchiveFormat.LocalOnlyFull);
        using var local = ZipFile.OpenRead(result.LocalOnlyFull!);
        var original = Assert.Single(await RowsAsync(local, "originals.jsonl"));
        var fragment = original.GetProperty("text").GetString()!;
        var start = kept.Start - original.GetProperty("offsetUtf16").GetInt32();
        Assert.Equal(kept.Text, fragment.Substring(start, kept.Length));
        Assert.DoesNotContain("PRIVATE-remove", fragment);
    }

    [Fact]
    public async Task AFailedFullExportDoesNotPublishHalfOfThePairAndDoesNotBlockStructureAlone()
    {
        var work = await CreateWorkAsync("fixture");
        var session = await CaptureAsync(work, ["合成の本文"]);
        var image = await _store.SaveScreenshotAsync(new(work, new(session, 1)),
            new(1, 1, new string('a', 64), Png), DateTimeOffset.UtcNow);
        File.Delete(image.FilePath);
        await Assert.ThrowsAsync<FileNotFoundException>(() => _store.ExportWorkArchivesAsync(work,
            _database.DirectoryPath, ScenarioWorkArchiveFormat.Both));
        Assert.Empty(Directory.GetFiles(_database.DirectoryPath, "*.zip*"));

        var output = await _store.ExportWorkArchivesAsync(work, _database.DirectoryPath, ScenarioWorkArchiveFormat.CloudStructure);
        using var archive = ZipFile.OpenRead(output.CloudStructure!);
        Assert.Equal(1, Assert.Single(await RowsAsync(archive, "occurrences.jsonl")).GetProperty("imageCount").GetInt32());
    }

    private async Task<long> CreateWorkAsync(string id)
    {
        await _store.UpsertAsync(new(id, $"PRIVATE-title-{id}", "PRIVATE-executable.exe", null, null, null, GameCardStatus.Unknown));
        return (await _store.GetOrCreateCaptureProfileAsync(id)).Id;
    }

    private async Task<long> CaptureAsync(long record, IEnumerable<string> texts)
    {
        var session = await _store.BeginCaptureSessionAsync(record);
        var rules = new CaptureRules { SpeakerBeforeDialogue = true, OutsideIsNarration = true };
        long sequence = 0;
        foreach (var text in texts)
            await _store.AppendCaptureAsync(session, new(++sequence, DateTimeOffset.UtcNow, Source, text, CaptureRole.Body), rules);
        await _store.EndCaptureSessionAsync(session);
        return session;
    }

    private static async Task<string> TextAsync(ZipArchive archive, string path)
    {
        using var reader = new StreamReader(archive.GetEntry(path)!.Open());
        return await reader.ReadToEndAsync();
    }

    private static JsonElement Parse(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<JsonElement> JsonAsync(ZipArchive archive, string path) => Parse(await TextAsync(archive, path));
    private static async Task<JsonElement[]> RowsAsync(ZipArchive archive, string path) =>
        (await TextAsync(archive, path)).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(Parse).ToArray();

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
        _database.Dispose();
    }
}
