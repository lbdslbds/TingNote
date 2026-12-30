using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TingNote.Core;

namespace TingNote;

public sealed partial class MainPage
{
    private HorizonModel? horizon;
    private ActivityContext? context;
    private Task inference = Task.CompletedTask;
    private string eventDevice = "";
    private string LiveDevices => liveDevice + eventDevice;

    private void StartActivities()
    {
        var store = library.Horizon;
        if (!store.Installed)
        {
            Warn("尚未安装 Horizon，暂时只匹配姓名和关注词。可在设置的「课堂提醒」中安装。");
            return;
        }
        horizon = new HorizonModel(store);
        context = new(prefs);
        SetActivityDevice("准备中");
        inference = OpenActivitiesAsync(horizon);
    }

    private async Task OpenActivitiesAsync(HorizonModel model)
    {
        try
        {
            await Task.Run(model.Open);
            SetActivityDevice(model.Device.ToString());
        }
        catch (Exception ex) { await DisableActivitiesAsync(ex); }
    }

    private void SetActivityDevice(string name)
    {
        eventDevice = $"  ·  提醒 {name}";
        if (capture is { Paused: false } && !stopping) LiveState.Text = LiveDevices;
    }

    private async Task DisableActivitiesAsync(Exception ex)
    {
        var model = horizon;
        horizon = null;
        SetActivityDevice("不可用");
        Warn($"课堂模型不可用，录音、转写和关注词匹配继续。{ex.Message}");
        if (model != null) await Task.Run(model.Dispose);
    }

    private async Task FinishActivitiesAsync()
    {
        await inference;
        inference = Task.CompletedTask;
        var model = horizon;
        horizon = null;
        context = null;
        eventDevice = "";
        if (model != null) await Task.Run(model.Dispose);
    }

    private void QueueActivity(Note note, Recognition update, int index)
    {
        if (horizon is null || context is null) return;
        // Coalesce drafts while the worker is busy. Every final still passes
        // through the same FIFO and is saved before StopRecording completes.
        if (!update.Final && !inference.IsCompleted) return;
        string text = context.Push(update);
        inference = ScoreAsync(inference, note, update, index, text);
    }

    private async Task ScoreAsync(Task previous, Note note, Recognition update, int index, string text)
    {
        await previous;
        if (horizon is not { } model || detector is null || current != note) return;
        try
        {
            var scores = await Task.Run(() => model.Score(text));
            if (current != note || capture is null || !update.Final && index < note.Segments.Count) return;
            SetActivityDevice(model.Device.ToString());
            var part = update.Sentence with { Activities = scores };
            var evaluation = detector.Evaluate(new(part, update.Final));
            if (update.Final)
            {
                note.Segments[index] = part;
                UpdateEventLine(index, part);
                SaveProgress(note, part, replaceIndex: index);
            }
            foreach (var score in evaluation.Alerts) AddAlert(note, score.ToAlert(part.Time));
            if (evaluation.Review is Kind kind && !stopping && DateTimeOffset.UtcNow >= nextReview)
            {
                nextReview = DateTimeOffset.UtcNow.AddSeconds(6);
                _ = ReviewAsync(note, index, kind, cancellation!.Token);
            }
        }
        catch (Exception ex) { await DisableActivitiesAsync(ex); }
    }

    private void UpdateEventLine(int index, Segment part) =>
        ((LineItem)Lines.Items[index]).Update(part, prefs.TranscriptThreshold, true, Events.VisibleScores(part, prefs.EventThreshold));

    private async void AnalyzeEvents_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (Busy || current is not { Segments.Count: > 0 } note) return;
        var store = library.Horizon;
        if (!store.Installed) { OpenSettings(); return; }
        if (await Dialog("重新识别课堂提醒？",
            $"用现有转写和 {prefs.ContextWindow} 秒上下文重新计算，替换原有提醒和复核分数。录音、转写文字和摘要会保留，不补发系统通知。", "重新识别")
            .ShowAsync() != ContentDialogResult.Primary) return;
        Begin("正在加载 Horizon…");
        var token = cancellation!.Token;
        var queue = DispatcherQueue;
        try
        {
            var replay = await Task.Run(() =>
            {
                using var model = new HorizonModel(store);
                var analysis = new ActivityReplay(prefs, model.Score);
                foreach (var part in note.Segments)
                {
                    token.ThrowIfCancellationRequested();
                    analysis.Append(part);
                    int count = analysis.Segments.Count;
                    if (count % 10 == 1 || count == note.Segments.Count)
                    {
                        string status = $"识别提醒 · {model.Device} · {count} / {note.Segments.Count}";
                        queue.TryEnqueue(() => { if (!token.IsCancellationRequested) WorkLabel.Text = status; });
                    }
                }
                return analysis;
            }, token);
            token.ThrowIfCancellationRequested();
            SaveAnalysis(note, replay, note.Summary);
            for (int i = 0; i < note.Segments.Count; i++) UpdateEventLine(i, note.Segments[i]);
            Alerts.Items.Clear();
            foreach (var alert in note.Alerts) Alerts.Items.Add(FormatAlert(alert));
            Warn($"本地识别完成，共 {note.Alerts.Count} 条提醒。", true);
        }
        finally { End(); }
    });

    private void SaveAnalysis(Note note, ActivityReplay replay, string summary)
    {
        var previous = (note.Segments, note.Alerts, note.Summary);
        (note.Segments, note.Alerts, note.Summary) = (replay.Segments, replay.Alerts, summary);
        try { library.Save(note); }
        catch { (note.Segments, note.Alerts, note.Summary) = previous; throw; }
    }
}
