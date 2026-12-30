using System.ComponentModel;
using TingNote.Core;

namespace TingNote;

public sealed partial class LineItem : INotifyPropertyChanged
{
    public string Stamp { get; private set; }
    public string Text { get; private set; }
    public string Score { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;
    public override string ToString() => $"{Stamp} {Text}";

    public LineItem(Segment value, int threshold, bool final = true)
    {
        Stamp = Note.Clock(value.Time);
        Text = value.Text;
        Score = Label(value, threshold, final);
    }

    private static string Label(Segment part, int threshold, bool final) =>
        !final ? "识别中" : part.Confidence is double s && s * 100 < threshold ? $"待核 {s:P0}" : "";

    internal void Update(Segment value, int threshold, bool final)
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
        Score = Label(value, threshold, true);
        PropertyChanged?.Invoke(this, new(nameof(Score)));
    }
}

// The unfinished line already occupies its final position in the list.
internal sealed class LiveTranscript(Note note, int threshold, Action<LineItem> append)
{
    private LineItem? draft;
    private Segment? pending;

    public void Receive(Recognition result)
    {
        var part = result.Sentence;
        if (draft is null)
        {
            draft = new LineItem(part, threshold, result.Final);
            append(draft);
        }
        else draft.Update(part, threshold, result.Final);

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
