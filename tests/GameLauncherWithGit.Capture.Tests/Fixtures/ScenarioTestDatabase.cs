using GameLauncherWithGit.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace GameLauncherWithGit.Capture.Tests.Fixtures;

internal sealed class ScenarioTestDatabase : IDisposable
{
    public string DirectoryPath { get; }
    public string DatabasePath { get; }

    public ScenarioTestDatabase(string prefix, string fileName = "library.db")
    {
        var root = Environment.GetEnvironmentVariable("SCENARIO_TEST_ROOT") ?? Path.GetTempPath();
        DirectoryPath = Path.Combine(root, prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DirectoryPath);
        DatabasePath = Path.Combine(DirectoryPath, fileName);
    }

    public SqliteGameLibraryStore OpenStore() => new(NullLogger<SqliteGameLibraryStore>.Instance, DatabasePath);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(DirectoryPath, true);
    }
}
