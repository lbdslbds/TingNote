using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using TingNote.Core;

namespace TingNote;

public sealed partial class MainPage
{
    private Capture? capture;
    private CancellationTokenSource? cancellation;
    private TaskCompletionSource? operation;
    private bool stopping, registered;
    private Events? detector;
    private DateTimeOffset nextReview;
    public bool Busy => operation is not null;

    private void Begin(string? task = null)
    {
        operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        cancellation = new();
        NewRecording.IsEnabled = Settings.IsEnabled = Groups.IsEnabled = Search.IsEnabled =
            Notes.IsEnabled = AddGroup.IsEnabled = ManageGroups.IsEnabled = More.IsEnabled = Edit.IsEnabled = false;
        MicrophoneButton.IsEnabled = capture is not null;
        Banner.IsOpen = false;
        Work.Visibility = Visible(task is not null);
        WorkLabel.Text = task ?? "";
        UpdatePanels();
    }

    private void End()
    {
        cancellation?.Cancel();
        cancellation?.Dispose();
        cancellation = null;
        operation?.TrySetResult();
        operation = null;
        NewRecording.IsEnabled = Settings.IsEnabled = Groups.IsEnabled = Search.IsEnabled =
            Notes.IsEnabled = AddGroup.IsEnabled = ManageGroups.IsEnabled = More.IsEnabled = Edit.IsEnabled = true;
        MicrophoneButton.IsEnabled = true;
        Work.Visibility = Visibility.Collapsed;
        UpdatePanels();
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (Busy) return;
        ResetPlayer();
        var note = new Note { Group = Group ?? "" };
        string path = library.Audio(note);
        var queue = DispatcherQueue;
        try
        {
            var session = capture = new Capture(path, message => queue.TryEnqueue(() => Warn(message)),
                Microphones.Open(prefs.MicrophoneId));
            detector = new Events(prefs);
            nextReview = DateTimeOffset.MinValue;
            bool withModel = HasModel;
            session.Start(withModel ? models.Resolve(prefs) : null, result => queue.TryEnqueue(() =>
            {
                if (capture == session) Receive(note, result);
            }));
            changing = true;
            Search.Text = "";
            changing = false;
            notes.Insert(0, note);
            current = note;
            Begin();
            RefreshList(note);
            UpdateRecordingControls();
            Elapsed.Text = "00:00";
            Stop.IsEnabled = true;
            SaveRecording(note);
            await session.Completion;
            if (!stopping && capture == session) await StopRecording();
        }
        catch (Exception ex)
        {
            capture?.Dispose();
            capture = null;
            if (Busy) End();
            if (File.Exists(path) && new FileInfo(path).Length < 128)
            {
                try { library.Delete(note); notes.Remove(note); } catch (IOException) { }
            }
            RefreshList();
            Warn("无法继续录音，请检查所选麦克风、Windows 麦克风权限和存储空间。" + ex.Message);
        }
    }

    private void Receive(Note note, Recognition result)
    {
        var part = result.Sentence;
        Partial.Text = result.Final ? "" : part.Text;
        if (result.Final)
        {
            note.Segments.Add(part);
            var item = new LineItem(part, prefs.Threshold);
            Lines.Items.Add(item);
            Lines.ScrollIntoView(item);
            SaveRecording(note);
        }
        UpdatePanels();
        double time = capture!.Seconds;
        foreach (var d in detector!.Evaluate(result, time))
        {
            if (d.Review && !stopping && DateTimeOffset.UtcNow >= nextReview)
            {
                nextReview = DateTimeOffset.UtcNow.AddSeconds(6);
                _ = ReviewAsync(note, part, d, cancellation!.Token);
            }
            else if (d.Strong) AddAlert(note, part.Time, d.Kind, false);
        }
    }

    private async Task ReviewAsync(Note note, Segment part, Decision decision, CancellationToken token)
    {
        try
        {
            bool accepted = await new DeepSeek(prefs).ConfirmAsync(decision.Kind, part.Text, token);
            if (accepted && !token.IsCancellationRequested && note == current) AddAlert(note, part.Time, decision.Kind, true);
        }
        catch (Exception)
        {
            if (token.IsCancellationRequested || note != current) return;
            Warn("DeepSeek 复核未完成，已采用本地判断。请检查设置和网络。");
            if (decision.Strong) AddAlert(note, part.Time, decision.Kind, false);
        }
    }

    private void SaveRecording(Note note)
    {
        try { library.Save(note); }
        catch (Exception ex) { Warn("录音信息保存失败。" + ex.Message); }
    }

    private void AddAlert(Note note, double time, Kind kind, bool reviewed)
    {
        var alert = new Alert(time, Events.Title(kind), reviewed);
        note.Alerts.Add(alert);
        Alerts.Items.Add(FormatAlert(alert));
        SaveRecording(note);
        UpdatePanels();
        if (prefs.Notify && Notify(alert.Label, reviewed ? "DeepSeek 复核通过，请留意课堂。" : "请留意正在进行的课堂。") is string error)
            Warn(error);
    }

    private string? Notify(string title, string detail)
    {
        try
        {
            if (!AppNotificationManager.IsSupported()) return "系统通知当前不可用，请查看录音中的提醒。";
            var manager = AppNotificationManager.Default;
            if (!registered)
            {
                var queue = DispatcherQueue;
                manager.NotificationInvoked += (_, _) => queue.TryEnqueue(() => App.Shell.Activate());
                manager.Register();
                registered = true;
            }
            if (manager.Setting != AppNotificationSetting.Enabled) return "Windows 通知已被禁用，请在系统通知设置中允许听记发送通知。";
            manager.Show(new AppNotificationBuilder().AddText(title).AddText(detail).BuildNotification());
            return null;
        }
        catch (Exception ex) { return "无法发送 Windows 通知。" + ex.Message; }
    }

    private void UpdateRecordingControls()
    {
        bool paused = capture?.Paused == true;
        Pause.IsEnabled = !stopping;
        PauseIcon.Glyph = paused ? "\uE768" : "\uE769";
        PauseLabel.Text = paused ? "继续" : "暂停";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Pause, PauseLabel.Text + "录音");
        LiveState.Text = paused ? "已暂停" : HasModel ? "实时转写" : "仅录音";
        RecordingDot.Opacity = paused ? .35 : 1;
        Meter.Value = 0;
        UpdatePanels();
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (stopping || capture is not { } session) return;
        try
        {
            if (session.Paused) session.Resume(Microphones.Open(prefs.MicrophoneId));
            else session.Pause();
            if (current is { } note)
            {
                note.Seconds = session.Seconds;
                SaveRecording(note);
            }
        }
        catch (Exception ex) { Warn("未能更改录音状态。" + ex.Message); }
        UpdateRecordingControls();
        RefreshLiveLabel();
    }

    private async void Stop_Click(object sender, RoutedEventArgs e) => await StopRecording();

    private async Task StopRecording()
    {
        if (stopping || capture is not { } session || current is not { } note) return;
        stopping = true;
        Stop.IsEnabled = Pause.IsEnabled = MicrophoneButton.IsEnabled = false;
        LiveState.Text = "保存中…";
        cancellation?.Cancel();
        try
        {
            await session.StopAsync();
            // Drain the final callbacks queued by the decode worker before persisting the note.
            TaskCompletionSource drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (DispatcherQueue.TryEnqueue(() => drain.TrySetResult())) await drain.Task;
        }
        catch (Exception ex) { Warn("录音结束时出错。" + ex.Message); }
        finally
        {
            note.Seconds = session.Seconds;
            SaveRecording(note);
            capture = null;
            detector = null;
            stopping = false;
            End();
            RefreshList(note);
        }
    }

    private async void Transcribe_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (Busy || current is not { } note) return;
        if (!HasModel) { OpenSettings(); return; }
        if (note.Segments.Count > 0 && await Dialog("重新转写？",
            "成功后将替换原来的文字和提醒，并清空旧摘要。此操作只在本机运行。", "重新转写").ShowAsync() != ContentDialogResult.Primary) return;
        Begin("正在本机转写…");
        var token = cancellation!.Token;
        try
        {
            List<Segment> segments = [];
            List<Alert> alerts = [];
            var events = new Events(prefs with { Review = false });
            var queue = DispatcherQueue;
            await Task.Run(() => StreamingAsr.Transcribe(models.Resolve(prefs), library.Audio(note), result =>
            {
                if (!result.Final) return;
                var part = result.Sentence;
                segments.Add(part);
                foreach (var d in events.Evaluate(result, part.Time))
                    alerts.Add(new Alert(part.Time, Events.Title(d.Kind), false));
                queue.TryEnqueue(() =>
                {
                    if (!token.IsCancellationRequested) WorkLabel.Text = $"正在本机转写  ·  {Note.Clock(part.Time)} / {Note.Clock(note.Seconds)}";
                });
            }, token), token);
            token.ThrowIfCancellationRequested();
            if (segments.Count == 0) { Warn("没有识别到语音，已保留原内容。"); return; }
            var prior = (note.Segments, note.Alerts, note.Summary);
            (note.Segments, note.Alerts, note.Summary) = (segments, alerts, "");
            try { library.Save(note); }
            catch { (note.Segments, note.Alerts, note.Summary) = prior; throw; }
            ShowNote(note);
        }
        finally { End(); }
    });

    private async void Generate_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (Busy || current is not { } note || note.Segments.Count == 0) return;
        if (prefs.GetKey().Length == 0) { OpenSettings(); return; }
        var uri = DeepSeek.Address(prefs.Endpoint);
        if (await Dialog("生成摘要？", $"将把「{note.Title}」的转写全文发送至 {uri.Host}，可能产生 API 费用。不会上传音频。", "发送并生成")
            .ShowAsync() != ContentDialogResult.Primary) return;
        Begin("正在生成摘要…");
        try
        {
            string text = await new DeepSeek(prefs).SummarizeAsync(note.Transcript(), cancellation!.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            string old = note.Summary;
            note.Summary = text;
            try { library.Save(note); }
            catch { note.Summary = old; throw; }
            Summary.Text = text;
        }
        finally { End(); }
    });

    private void Cancel_Click(object sender, RoutedEventArgs e) => cancellation?.Cancel();

    public async Task ShutdownAsync()
    {
        var done = operation?.Task;
        cancellation?.Cancel();
        if (capture is not null) await StopRecording();
        if (done is not null) await done;
    }

    public void Release()
    {
        clock.Stop();
        if (shares is not null) shares.DataRequested -= ProvideAudio;
        player?.Dispose();
        capture?.Dispose();
        if (registered) try { AppNotificationManager.Default.Unregister(); } catch (Exception) { }
    }
}
