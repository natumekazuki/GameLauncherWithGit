using GameLauncherWithGit.Application.Models;
using System.Text;
using System.Globalization;

namespace GameLauncherWithGit.Application.Services;

public static class ScenarioTextProcessor
{
    private static readonly TimeSpan SpeakerWindow = TimeSpan.FromSeconds(1);
    // Preserve ambiguous near-ties while allowing a close pair in the middle of a fast run.
    private static readonly TimeSpan SpeakerSeparation = TimeSpan.FromMilliseconds(100);
    internal static readonly TimeSpan SpeakerResolutionDelay = SpeakerWindow + SpeakerWindow;

    public static IReadOnlyList<CaptureSegment> Split(string text, CaptureRules rules)
    {
        if (text.Length == 0) return [];
        if (!rules.SplitDialogue) return [new(0, text.Length, null)];
        var result = new List<CaptureSegment>();
        var cursor = 0;
        var start = -1;
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '「')
            {
                if (depth++ == 0) start = i;
            }
            else if (text[i] == '」' && depth > 0 && --depth == 0)
            {
                if (start > cursor) result.Add(new(cursor, start - cursor, rules.OutsideIsNarration ? CaptureKind.Narration : null));
                result.Add(new(start, i - start + 1, CaptureKind.Dialogue));
                cursor = i + 1;
            }
        }
        if (cursor < text.Length)
            result.Add(new(cursor, text.Length - cursor, depth == 0 && rules.OutsideIsNarration ? CaptureKind.Narration : null));
        return result;
    }

    public static void ValidateBoundaries(string raw, IReadOnlyList<int> boundaries)
    {
        var previous = 0;
        var textElements = StringInfo.ParseCombiningCharacters(raw).ToHashSet();
        foreach (var position in boundaries)
        {
            if (position <= previous || position >= raw.Length
                || !textElements.Contains(position))
                throw new ArgumentException("分割位置が不正です。文字の途中は指定できません。");
            previous = position;
        }
    }

    /// <summary>Finds automatic speaker updates for a single capture round, without crossing process boundaries.</summary>
    /// <remarks>Supply each item's original event and neighboring events even if some items will not be updated.</remarks>
    public static Dictionary<long, string?> MatchSpeakers(IReadOnlyList<CaptureReceived> events,
        IReadOnlyList<CaptureTextItem> items, DateTimeOffset now)
    {
        var result = new Dictionary<long, string?>();
        var candidates = items.Where(x => x.Kind is CaptureKind.Dialogue or null).ToLookup(x => x.Sequence);
        // Associate each original with its source process before comparing receive times.
        foreach (var process in events.GroupBy(x => x.Source.ProcessId))
        {
            var bodies = process.Where(x => x.Role == CaptureRole.Body && candidates.Contains(x.Sequence))
                .OrderBy(x => x.ReceivedAt).Select(x => new SpeakerBody(x, candidates[x.Sequence])).ToArray();
            var names = process.Where(x => x.Role == CaptureRole.Name && !string.IsNullOrWhiteSpace(x.Text))
                .OrderBy(x => x.ReceivedAt);
            CompareSpeakerCandidates(bodies, names);

            // Wait until both sides of any possible name's own search window are observable.
            foreach (var body in bodies.Where(x => now - x.ReceivedAt >= SpeakerResolutionDelay))
            {
                // Clear obsolete automatic values on non-target segments as well; manual values stay untouched.
                foreach (var item in body.Items.Where(x => !x.ManualSpeaker))
                    result[item.Id] = item.Id == body.Target?.Id ? body.Match : null;
            }
        }
        return result;
    }

    /// <summary>Assigns each name event to at most one clearly closest original and records competing evidence.</summary>
    private static void CompareSpeakerCandidates(SpeakerBody[] bodies, IEnumerable<CaptureReceived> names)
    {
        var start = 0;
        // The left edge moves forward as name times advance, so only nearby originals are compared.
        foreach (var received in names)
        {
            while (start < bodies.Length && received.ReceivedAt - bodies[start].ReceivedAt > SpeakerWindow)
                start++;

            var end = start;
            var owner = -1;
            var best = TimeSpan.MaxValue;
            var next = TimeSpan.MaxValue;
            // Ambiguous originals and manually assigned bodies still compete for their own name events.
            for (; end < bodies.Length && bodies[end].ReceivedAt - received.ReceivedAt <= SpeakerWindow; end++)
            {
                var distance = (received.ReceivedAt - bodies[end].ReceivedAt).Duration();
                if (distance < best)
                {
                    // Retain the displaced closest body as the next closest competitor.
                    next = best;
                    best = distance;
                    owner = end;
                }
                else if (distance < next)
                {
                    // A tie is a competitor too; do not break it using input order.
                    next = distance;
                }
            }
            if (next - best <= SpeakerSeparation)
            {
                // No clear owner: the name may block an assignment, but cannot supply one.
                owner = -1;
            }

            var name = received.Text.Trim();
            // Check the reverse direction against other names, including malformed nonblank input.
            for (var index = start; index < end; index++)
            {
                var body = bodies[index];
                if (index == owner)
                {
                    // Only copies with the same clear owner can agree as one name.
                    body.AddOwnedName(name, best);
                }
                else
                {
                    // This name is not available to this body, but may be too close to its own name.
                    body.AddRival((received.ReceivedAt - body.ReceivedAt).Duration());
                }
            }
        }
    }

    /// <summary>One time candidate per received original, even when its segments do not allow a unique update target.</summary>
    private sealed class SpeakerBody
    {
        private string? _name;
        private bool _conflict;
        private TimeSpan _owned = TimeSpan.MaxValue;
        private TimeSpan _rival = TimeSpan.MaxValue;

        /// <summary>Prefers a sole explicit dialogue, falling back to a sole unclassified segment only without dialogue.</summary>
        public SpeakerBody(CaptureReceived received, IEnumerable<CaptureTextItem> items)
        {
            ReceivedAt = received.ReceivedAt;
            Items = items.ToArray();
            var dialogue = Items.Where(x => x.Kind == CaptureKind.Dialogue).ToArray();
            Target = dialogue.Length == 1 ? dialogue[0] : Items.Length == 1 ? Items[0] : null;
        }

        public DateTimeOffset ReceivedAt { get; }
        public CaptureTextItem[] Items { get; }
        public CaptureTextItem? Target { get; }
        public string? Match => !_conflict && _rival - _owned > SpeakerSeparation ? _name : null;

        /// <summary>Combines only identical, single-line names that clearly belong to this original.</summary>
        public void AddOwnedName(string name, TimeSpan distance)
        {
            if (name.IndexOfAny(['\r', '\n']) >= 0 || (_name is not null && _name != name))
            {
                // Different names or multiple lines for the same body cannot be resolved by timing alone.
                _conflict = true;
                return;
            }

            _name = name;
            if (distance < _owned)
            {
                // The nearest copy is the distance that the reverse check must beat.
                _owned = distance;
            }
        }

        /// <summary>Keeps the closest non-owned name regardless of its text.</summary>
        public void AddRival(TimeSpan distance)
        {
            if (distance < _rival)
            {
                // A non-owned duplicate is also a competitor, not an independently usable copy.
                _rival = distance;
            }
        }
    }

    public static string FormatTxt(IEnumerable<CaptureTextItem> items)
    {
        var output = new StringBuilder();
        foreach (var item in items)
        {
            if (output.Length > 0) output.AppendLine();
            var label = item.LabelName ?? "未判定";
            if (item.Kind == CaptureKind.Dialogue || (item.Kind is null && item.Speaker is not null))
                output.Append('[').Append(label).Append('：').Append(item.Speaker ?? "話者未確定").AppendLine("]");
            else output.Append('[').Append(label).AppendLine("]");
            output.AppendLine(item.Text);
        }
        return output.ToString();
    }
}
