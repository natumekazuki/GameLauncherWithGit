using System.Globalization;
using GameLauncherWithGit.Application.Models;

namespace GameLauncherWithGit.Application.Services;

public static class ScenarioMaterialIds
{
    public static string Occurrence(ScenarioOccurrenceRef source) => string.Create(CultureInfo.InvariantCulture,
        $"occ:{source.CaptureGameId}:{source.SessionId}:{source.ReceiveSequence}:{source.StartUtf16}:{source.LengthUtf16}");
    public static string Content(ScenarioOccurrenceRef selectedRepresentative) => "content:" + Occurrence(selectedRepresentative);
}
