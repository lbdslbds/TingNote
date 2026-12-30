namespace TingNote.Core;

// Shared by retranscription and reanalysis. Avoid sending notifications
// or calling the optional remote review when processing saved recordings.
public sealed class ActivityReplay(Preferences prefs, Func<string, ActivityScores>? infer)
{
    private readonly Events events = new(prefs with { Review = false });
    private readonly ActivityContext context = new(prefs);
    public List<Segment> Segments { get; } = [];
    public List<Alert> Alerts { get; } = [];

    public void Append(Segment original)
    {
        var part = original with { Activities = null, ReviewedEvent = null };
        if (infer is not null)
            part = part with { Activities = infer(context.Push(new(part, true))) };
        Segments.Add(part);
        if (events.Keyword(part) is { } keyword) Alerts.Add(keyword);
        foreach (var alert in events.Evaluate(new(part, true)).Alerts) Alerts.Add(alert.ToAlert(part.Time));
    }
}
