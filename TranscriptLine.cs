using System.ComponentModel;
using TingNote.Core;

namespace TingNote;

public sealed partial class LineItem : INotifyPropertyChanged
{
    private Segment? finalSegment;
    public string EventLabel { get; private set; } = "";
    public string Stamp { get; private set; }
    public string Text { get; private set; }
    public string Score { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;
    public override string ToString() => $"{Stamp} {Text}";

    public LineItem(Segment value, int threshold, bool final = true, IReadOnlyDictionary<Kind, int>? scores = null)
    {
        Stamp = Note.Clock(value.Time);
        Text = value.Text;
        finalSegment = final ? value : null;
        if (final) EventLabel = Describe(value, scores);
        Score = Label(threshold);
    }

    private static string Describe(Segment value, IReadOnlyDictionary<Kind, int>? scores) =>
        string.Join("\n", (scores ?? Events.Estimate(value)).Select(pair =>
            $"{Events.Name(pair.Key)} {pair.Value}%" + (value.ReviewedEvent?.Kind == pair.Key ? " · AI" : "")));

    private string Label(int threshold)
    {
        if (finalSegment is null) return "识别中";
        if (finalSegment.Confidence is not double s || s * 100 >= threshold) return "";
        return (EventLabel.Length > 0 ? "\n" : "") + $"转写待核 {s:P0}";
    }

    internal void UpdateThreshold(int threshold)
    {
        var score = Label(threshold);
        if (Score == score) return;
        Score = score;
        PropertyChanged?.Invoke(this, new(nameof(Score)));
    }

    internal void Update(Segment value, int threshold, bool final, IReadOnlyDictionary<Kind, int>? scores = null)
    {
        if (Text != value.Text)
        {
            Text = value.Text;
            PropertyChanged?.Invoke(this, new(nameof(Text)));
        }
        if (!final) return;
        var stamp = Note.Clock(value.Time);
        if (Stamp != stamp)
        {
            Stamp = stamp;
            PropertyChanged?.Invoke(this, new(nameof(Stamp)));
        }
        finalSegment = value;
        var label = Describe(value, scores);
        if (EventLabel != label)
        {
            EventLabel = label;
            PropertyChanged?.Invoke(this, new(nameof(EventLabel)));
        }
        UpdateThreshold(threshold);
    }
}

// The unfinished line already occupies its final position in the list.
internal sealed class LiveTranscript(Note note, int threshold, Action<LineItem> append)
{
    private LineItem? draft;
    private Segment? pending;

    public void Receive(Recognition result, IReadOnlyDictionary<Kind, int>? scores = null)
    {
        var part = result.Sentence;
        if (result.Final) scores ??= Events.Estimate(part, note.Segments.LastOrDefault());
        if (draft is null)
        {
            draft = new LineItem(part, threshold, result.Final, scores);
            append(draft);
        }
        else draft.Update(part, threshold, result.Final, scores);

        pending = result.Final ? null : part;
        if (!result.Final) return;
        note.Segments.Add(part);
        draft = null;
    }

    public void Complete()
    {
        // Only needed when a device failure prevented the usual final callback.
        if (pending is not null) Receive(new(pending with { Confidence = 0 }, true));
    }
}
