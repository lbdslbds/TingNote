using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TingNote.Core;
using Windows.Foundation;

namespace TingNote;

public sealed partial class RecordingWaveform : UserControl
{
    private const int WindowSeconds = 10;
    private const int Rate = WaveformHistory.BarsPerSecond;
    private readonly float[] peaks = new float[WindowSeconds * Rate];
    private readonly List<LineGeometry> bars = [];
    private readonly List<(StackPanel Panel, TextBlock Label, Border Tick)> marks = [];
    private readonly DispatcherTimer frames = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private readonly Stopwatch clock = new();
    private Capture? source;
    private double recorded, displayed;

    public RecordingWaveform()
    {
        InitializeComponent();
        frames.Tick += (_, _) => Draw();
        SizeChanged += (_, _) => Draw(true);
        ActualThemeChanged += (_, _) => Draw(true);
    }

    internal void SetSource(Capture? capture)
    {
        bool running = capture is { Paused: false };
        if (source == capture && running == frames.IsEnabled) return;
        frames.Stop();
        clock.Reset();
        source = capture;
        if (capture is null)
        {
            Bars.Children.Clear();
            bars.Clear();
            recorded = displayed = 0;
            return;
        }
        CursorLine.Opacity = running ? 1 : .4;
        Draw(true);
        if (running) frames.Start();
    }

    private void Draw(bool refresh = false)
    {
        if (source is null || Past.ActualWidth <= 0 || Ruler.ActualWidth <= 0) return;
        double scale = Ruler.ActualWidth / WindowSeconds;
        if (refresh || recorded != source.Seconds)
        {
            recorded = source.Waveform.Read(peaks);
            UpdateBars(scale);
        }
        // Scroll at wall-clock speed between microphone buffers, never past the saved samples.
        double advance = clock.Elapsed.TotalSeconds;
        clock.Restart();
        displayed = source.Paused ? recorded : Math.Clamp(displayed + advance, Math.Max(0, recorded - .12), recorded);
        Scroll.X = (Math.Ceiling(recorded * Rate) / Rate - displayed) * scale;
        UpdateRuler(scale);
    }

    private void UpdateBars(double scale)
    {
        double width = Past.ActualWidth, center = Past.ActualHeight / 2;
        double pitch = scale / Rate;
        PastClip.Rect = new Rect(0, 0, width, Past.ActualHeight);
        Trace.StrokeThickness = Math.Min(2.6, pitch * .55);
        // Only draw the visible history plus room for interpolation at the left edge.
        int count = Math.Min(peaks.Length, (int)Math.Ceiling(Math.Min(recorded * Rate, width / pitch + 4)));
        while (bars.Count < count)
        {
            var line = new LineGeometry();
            bars.Add(line);
            Bars.Children.Add(line);
        }
        for (int i = 0; i < bars.Count; i++)
        {
            double x = width - (i + .5) * pitch;
            double radius = Math.Max(.25, Math.Sqrt(peaks[i]) * (center - 2));
            bars[i].StartPoint = new Point(x, center - radius);
            bars[i].EndPoint = new Point(x, center + radius);
        }
    }

    private void UpdateRuler(double scale)
    {
        int span = displayed + WindowSeconds >= 3600 ? 64 : 44;
        int step = 2 * scale >= span + 12 ? 2 : 4;
        double left = displayed - Past.ActualWidth / scale;
        int first = Math.Max(0, (int)Math.Ceiling(left / step) * step);
        int used = 0;
        for (int second = first; second < left + WindowSeconds; second += step)
        {
            double x = (second - left) * scale;
            if (x < span / 2 || x > Ruler.ActualWidth - span / 2) continue;
            if (used == marks.Count)
            {
                var text = new TextBlock
                {
                    FontSize = 11.5, TextAlignment = TextAlignment.Center, IsTextScaleFactorEnabled = false
                };
                var tick = new Border { Width = 1, Height = 5 };
                var panel = new StackPanel { Spacing = 1, Children = { text, tick } };
                marks.Add((panel, text, tick));
                Ruler.Children.Add(panel);
            }
            var (mark, label, line) = marks[used++];
            mark.Visibility = Visibility.Visible;
            mark.Width = span;
            if (label.Tag is not int value || value != second)
            {
                label.Tag = second;
                label.Text = Note.Clock(second);
            }
            line.Background = Trace.Stroke;
            Canvas.SetLeft(mark, x - span / 2);
        }
        for (; used < marks.Count; used++) marks[used].Panel.Visibility = Visibility.Collapsed;
    }
}
