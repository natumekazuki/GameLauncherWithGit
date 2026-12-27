namespace GameLauncherWithGit.Application.Models;

public enum ScenarioWorkArchiveFormat { LocalOnlyFull, CloudStructure, Both }

public sealed record ScenarioWorkArchives(string? LocalOnlyFull, string? CloudStructure);
