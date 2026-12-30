using System.Text;
using System.Text.RegularExpressions;

namespace TingNote.Core;

public enum Kind { None, CheckIn, Roll, Question, Homework, Keyword }

public sealed record EventScore(Kind Kind, int Percent)
{
    public Alert ToAlert(double time, bool reviewed = false) =>
        new(time, Events.Title(Kind), reviewed, Kind == Kind.Keyword ? null : Percent);
}

public sealed record EventResult(IReadOnlyList<EventScore> Alerts, Kind? Review);

// Construct the exact same input for streaming, recording replay and
// transcription. A draft can replace itself but never enters history.
public sealed class ActivityContext(Preferences prefs)
{
    private readonly Queue<Segment> history = new();

    public string Push(Recognition update)
    {
        var part = update.Sentence;
        while (history.TryPeek(out var first) && (part.Time - first.Time > prefs.ContextWindow ||
            part.Time < first.Time || prefs.ContextWindow == 0)) history.Dequeue();
        string text = history.Count == 0 ? part.Text :
            string.Join('\n', history.Select(s => s.Text).Append(part.Text));
        if (update.Final) history.Enqueue(part);
        return text;
    }
}

public sealed partial class Events(Preferences prefs)
{
    private readonly Dictionary<Kind, double> last = [];
    private readonly HashSet<Kind> active = [], stable = [];
    private bool keywordDraft;
    private double? previous;
    private readonly string[] keywords = prefs.Keywords.Split([',', '，', ';', '；', '、', '\n'],
        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Normalize).ToArray();

    public static string Title(Kind kind) => kind switch
    {
        Kind.CheckIn => "签到提醒", Kind.Roll => "开始点名", Kind.Question => "课堂提问",
        Kind.Homework => "布置作业", Kind.Keyword => "提到关注词", _ => ""
    };

    public static string Name(Kind kind) => kind switch
    {
        Kind.CheckIn => "签到", Kind.Roll => "点名", Kind.Question => "提问",
        Kind.Homework => "作业", Kind.Keyword => "关注词", _ => ""
    };

    [GeneratedRegex(@"(?<=[\u3400-\u9fff])\s+|\s+(?=[\u3400-\u9fff])")]
    private static partial Regex Spaces();
    private static string Normalize(string text) =>
        Spaces().Replace(text.Normalize(NormalizationForm.FormKC).ToLowerInvariant(), "");

    private bool Personal(Segment part)
    {
        if (keywords.Length == 0) return false;
        string normalized = Normalize(part.Text);
        return keywords.Any(k => normalized.Contains(k, StringComparison.Ordinal));
    }

    public Alert? Keyword(Segment part, bool final = true)
    {
        bool matched = Personal(part);
        bool ready = final || keywordDraft;
        keywordDraft = !final && matched;
        if (!ready || !matched || CoolingDown(Kind.Keyword, part.Time)) return null;
        last[Kind.Keyword] = part.Time;
        return new Alert(part.Time, Title(Kind.Keyword), false);
    }

    // Keep the underlying continuous probabilities. Compare before rounding.
    // Only display positive predictions or ones the user wants to be alerted to.
    public static Dictionary<Kind, int> VisibleScores(Segment part, int threshold = 75)
    {
        Dictionary<Kind, int> result = [];
        if (part.Activities is { } model)
            foreach (var (kind, p) in model.All())
                if (p >= .5 || p * 100 >= threshold) result[kind] = Percent(p);
        if (part.ReviewedEvent is { } reviewed) result[reviewed.Kind] = reviewed.Percent;
        return result;
    }

    // Truncate, so a below-threshold score never appears to reach the
    // threshold, and changing the user's setting cannot change the score.
    private static int Percent(double p) => (int)Math.Floor(p * 100);

    private bool CoolingDown(Kind kind, double now)
    {
        double seconds = kind switch { Kind.Keyword => 5, Kind.Question => 12, Kind.CheckIn => 40, _ => 30 };
        return last.TryGetValue(kind, out double prior) && now - prior < seconds;
    }

    public bool TryAcceptReview(EventScore score, double now)
    {
        if (!prefs.Review || score.Kind is Kind.None or Kind.Keyword ||
            score.Percent < prefs.EventThreshold || CoolingDown(score.Kind, now) || active.Contains(score.Kind)) return false;
        last[score.Kind] = now;
        return true;
    }

    // Never use a transcription confidence, a text match or a prior local
    // rule score to infer a classroom action. Missing model = no prediction.
    public EventResult Evaluate(Recognition update)
    {
        var part = update.Sentence;
        List<EventScore> alerts = [];
        Kind? review = null;
        double candidate = 0;
        if (part.Activities is not { } model) return new(alerts, null);
        if (previous is double time && part.Time - time > prefs.ContextWindow)
        {
            active.Clear();
            stable.Clear();
        }
        previous = part.Time;
        foreach (var (kind, probability) in model.All())
        {
            // Assignment instructions are often qualified later in the same
            // sentence. Only time-sensitive actions can alert on a draft.
            if (kind == Kind.Homework && !update.Final) continue;
            bool positive = probability * 100 >= prefs.EventThreshold;
            bool repeated = stable.Contains(kind);
            if (positive && !update.Final) stable.Add(kind);
            else stable.Remove(kind);
            if (!positive && update.Final) active.Remove(kind);
            if (active.Contains(kind) || CoolingDown(kind, part.Time)) continue;
            if (!positive)
            {
                if (prefs.Review && update.Final && probability >= .5 && probability > candidate && !Personal(part))
                    (review, candidate) = (kind, probability);
                continue;
            }
            if (!update.Final && !repeated) continue;
            alerts.Add(new(kind, Percent(probability)));
            last[kind] = part.Time;
            active.Add(kind);
        }
        return new(alerts, review);
    }
}
