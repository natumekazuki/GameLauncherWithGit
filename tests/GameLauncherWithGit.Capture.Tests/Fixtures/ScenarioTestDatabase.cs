using GameLauncherWithGit.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace GameLauncherWithGit.Capture.Tests.Fixtures;

internal sealed class ScenarioTestDatabase : IDisposable
{
    private readonly string _directory;
    public string DatabasePath { get; }

    public ScenarioTestDatabase(string prefix, string fileName = "library.db")
    {
        var root = Environment.GetEnvironmentVariable("SCENARIO_TEST_ROOT") ?? Path.GetTempPath();
        _directory = Path.Combine(root, prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        DatabasePath = Path.Combine(_directory, fileName);
    }

    public SqliteGameLibraryStore OpenStore() => new(NullLogger<SqliteGameLibraryStore>.Instance, DatabasePath);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, true);
    }
}
