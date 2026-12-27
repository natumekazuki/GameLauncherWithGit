using GameLauncherWithGit.Application.Models;
using System.Text;
using System.Globalization;

namespace GameLauncherWithGit.Application.Services;

public static class ScenarioTextProcessor
{
    private static readonly TimeSpan SpeakerWindow = TimeSpan.FromSeconds(1);
    // 速送り中でも明確に近い組は採用し、距離差が小さい組は未確定にする。
    private static readonly TimeSpan SpeakerSeparation = TimeSpan.FromMilliseconds(100);
    internal static readonly TimeSpan SpeakerResolutionDelay = SpeakerWindow + SpeakerWindow;
    private static readonly CaptureRules InlineSpeakerRules = new() { SpeakerBeforeDialogue = true };

    internal static CaptureRules SuggestPreviewSources(CaptureRules rules, IEnumerable<CaptureCandidate> candidates)
    {
        // Suggestions are shown only in the trial. Competing streams are left for the user to disambiguate.
        var streams = candidates.Select(candidate => (candidate.Source, Samples: candidate.Samples
            .Where(sample => !sample.Truncated && !string.IsNullOrWhiteSpace(sample.Text)).ToArray())).ToArray();
        var bodies = streams.Where(stream => stream.Samples
            .Where(sample => HasDialogue(sample.Text) ||
                (sample.Text.Trim().Length >= 12 && sample.Text.IndexOfAny(['。', '！', '？', '.', '!', '?']) >= 0))
            .Select(sample => sample.Text).Distinct(StringComparer.Ordinal).Take(2).Count() == 2).Take(2).ToArray();
        if (bodies.Length != 1) return rules with { Selections = [], SpeakerBeforeDialogue = false };
        var body = bodies[0];
        var selections = new List<CaptureSelection> { Selection(body.Source, CaptureRole.Body) };
        var quoted = body.Samples.Where(sample => HasDialogue(sample.Text)).ToArray();
        var prefixed = quoted.Select(sample => sample.Text[..sample.Text.IndexOf('「')].Trim()).ToArray();
        var inline = prefixed.Length >= 3 && prefixed.All(IsShortName);
        if (!inline && quoted.Length >= 3)
        {
            var names = streams.Where(stream => stream.Source.Key != body.Source.Key && stream.Samples.Length >= 3
                && stream.Samples.All(name => IsShortName(name.Text.Trim()) && quoted.Any(line =>
                    name.Sequence + 1 == line.Sequence && line.ReceivedAt - name.ReceivedAt <= SpeakerWindow)))
                .Take(2).ToArray();
            if (names.Length == 1) selections.Add(Selection(names[0].Source, CaptureRole.Name));
        }
        return rules with { Selections = selections.ToArray(), SpeakerBeforeDialogue = inline };
    }

    private static bool HasDialogue(string text) => text.IndexOf('「') is >= 0 and var start && text.LastIndexOf('」') > start;
    private static bool IsShortName(string text) => text.Length is > 0 and <= 16
        && text.All(character => char.IsLetter(character) || character is ' ' or '・' or 'ー');
    private static CaptureSelection Selection(CaptureSource source, CaptureRole role) =>
        new(source.HookCode, source.HookName, source.Context, source.Context2, role);

    public static IReadOnlyList<CaptureSegment> Split(string text, CaptureRules rules, CaptureKind? fixedKind = null)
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
        if (rules.SpeakerBeforeDialogue && (fixedKind is null or CaptureKind.Dialogue) &&
            result is [{ Kind: not CaptureKind.Dialogue } prefix, var dialogue] && text.AsSpan(cursor).Trim().IsEmpty)
        {
            var name = text.AsSpan(prefix.Start, prefix.Length).Trim();
            if (!name.IsEmpty && name.IndexOfAny('\r', '\n', '」') < 0)
                return [dialogue with { Speaker = name.ToString() }];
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

    /// <summary>同じ取得回・プロセス内の受信から、話者の自動更新値を求める。</summary>
    /// <remarks>更新対象外の項目も比較できるよう、各項目の原文イベントとその前後のイベントを渡す。</remarks>
    public static Dictionary<long, string?> MatchSpeakers(IReadOnlyList<CaptureReceived> events,
        IReadOnlyList<CaptureTextItem> items, DateTimeOffset now)
    {
        var result = new Dictionary<long, string?>();
        var rowsByEvent = items.ToLookup(x => x.Sequence);
        // 受信時刻を比較する前に、各原文を取得元のプロセスに対応付ける。
        foreach (var process in events.GroupBy(x => x.Source.ProcessId))
        {
            var bodies = process.Where(x => x.Role == CaptureRole.Body && rowsByEvent.Contains(x.Sequence))
                .OrderBy(x => x.ReceivedAt).Select(x => new SpeakerBody(x, rowsByEvent[x.Sequence]))
                .Where(x => x.Items.Length > 0).ToArray();
            var names = process.Where(x => x.Role == CaptureRole.Name && !string.IsNullOrWhiteSpace(x.Text))
                .OrderBy(x => x.ReceivedAt);
            CompareSpeakerCandidates(bodies, names);

            // 候補になる名前の前後にある本文まで確認できる時刻を待つ。
            foreach (var body in bodies.Where(x => now - x.ReceivedAt >= SpeakerResolutionDelay))
            {
                // 照合対象外になった範囲の古い自動話者も解除する。手動話者は変更しない。
                foreach (var item in body.Items.Where(x => !x.ManualSpeaker && !body.HasInlineSpeaker(x)))
                    result[item.Id] = item.Id == body.Target?.Id ? body.Match : null;
            }
        }
        return result;
    }

    /// <summary>名前に最も近い原文が次点と十分離れている場合だけ対応付け、他の候補までの距離も記録する。</summary>
    private static void CompareSpeakerCandidates(SpeakerBody[] bodies, IEnumerable<CaptureReceived> names)
    {
        var start = 0;
        // 名前の受信時刻に合わせて窓の左端を進め、近い原文だけを比較する。
        foreach (var received in names)
        {
            while (start < bodies.Length && received.ReceivedAt - bodies[start].ReceivedAt > SpeakerWindow)
                start++;

            var end = start;
            var owner = -1;
            var best = TimeSpan.MaxValue;
            var next = TimeSpan.MaxValue;
            // 割当先が曖昧な原文や手動話者がある原文も、名前を別の原文へ誤割当しないよう比較に残す。
            for (; end < bodies.Length && bodies[end].ReceivedAt - received.ReceivedAt <= SpeakerWindow; end++)
            {
                var distance = (received.ReceivedAt - bodies[end].ReceivedAt).Duration();
                if (distance < best)
                {
                    // それまでの最短距離を次点として残す。
                    next = best;
                    best = distance;
                    owner = end;
                }
                else if (distance < next)
                {
                    // 同距離の原文も次点に含め、入力順では決めない。
                    next = distance;
                }
            }
            if (next - best <= SpeakerSeparation)
            {
                // 対応先が明確でない名前は割り当てず、他の名前との競合判定にだけ残す。
                owner = -1;
            }

            var name = received.Text.Trim();
            // 本文から名前への距離も比較できるよう、空白以外の不正な名前も競合判定に含める。
            for (var index = start; index < end; index++)
            {
                var body = bodies[index];
                if (index == owner)
                {
                    // 同じ原文への対応が明確な受信だけを、同名の重複として扱える。
                    body.AddOwnedName(name, best);
                }
                else
                {
                    // この原文には割り当てられないが、対応付いた名前との距離差が小さければ競合する。
                    body.AddRival((received.ReceivedAt - body.ReceivedAt).Duration());
                }
            }
        }
    }

    /// <summary>更新対象の範囲を一つに絞れない場合も、受信原文ごとに一つの時刻候補を保持する。</summary>
    private sealed class SpeakerBody
    {
        private string? _name;
        private bool _conflict;
        private TimeSpan _owned = TimeSpan.MaxValue;
        private TimeSpan _rival = TimeSpan.MaxValue;
        private readonly CaptureSegment? _inlineDialogue;

        /// <summary>明示セリフが1件ならそれを選び、明示セリフがなければ未判定範囲が1件のときだけ選ぶ。</summary>
        public SpeakerBody(CaptureReceived received, IEnumerable<CaptureTextItem> items)
        {
            ReceivedAt = received.ReceivedAt;
            var rows = items.ToArray();
            Items = rows.Where(x => x.Kind is CaptureKind.Dialogue or null).ToArray();
            // A consumed prefix has no saved row. Reuse the parser so nearby name events cannot overwrite it.
            if (rows.All(x => x.Start > 0) && Items.Any(x => x.Speaker is not null) &&
                Split(received.Text, InlineSpeakerRules) is [{ Speaker: not null } inline])
                _inlineDialogue = inline;
            var dialogue = Items.Where(x => x.Kind == CaptureKind.Dialogue).ToArray();
            Target = dialogue.Length == 1 ? dialogue[0] : Items.Length == 1 ? Items[0] : null;
        }

        public DateTimeOffset ReceivedAt { get; }
        public CaptureTextItem[] Items { get; }
        public CaptureTextItem? Target { get; }
        public string? Match => !_conflict && _rival - _owned > SpeakerSeparation ? _name : null;

        public bool HasInlineSpeaker(CaptureTextItem item) =>
            _inlineDialogue is { } inline && item.Speaker == inline.Speaker &&
            item.Start >= inline.Start && item.Start + item.Length <= inline.Start + inline.Length;

        /// <summary>この原文に明確に対応付いた、同じ1行の名前だけをまとめる。</summary>
        public void AddOwnedName(string name, TimeSpan distance)
        {
            if (name.IndexOfAny(['\r', '\n']) >= 0 || (_name is not null && _name != name))
            {
                // 同じ原文に異なる名前や複数行の名前が対応する場合、時刻だけでは決めない。
                _conflict = true;
                return;
            }

            _name = name;
            if (distance < _owned)
            {
                // 同名の重複のうち、原文から最も近い受信の距離を競合との比較に使う。
                _owned = distance;
            }
        }

        /// <summary>この原文に対応付かなかった名前のうち、文面を問わず最短距離を保持する。</summary>
        public void AddRival(TimeSpan distance)
        {
            if (distance < _rival)
            {
                // 同名でも、この原文に対応付かなかった受信はまとめず、競合に含める。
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
