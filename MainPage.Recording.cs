using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using TingNote.Core;

namespace TingNote;

public sealed partial class MainPage
{
    private Capture? capture;
    private LiveTranscript? transcript;
    private CancellationTokenSource? cancellation;
    private TaskCompletionSource? operation;
    private bool stopping, registered;
    private bool updatingNoise;
    private string liveDevice = "";
    private Events? detector;
    private DateTimeOffset nextReview;
    public bool Busy => operation is not null;

    private void ResetNoiseSwitch()
    {
        bool installed = library.Reuse.Installed;
        NoiseSwitch.IsEnabled = installed && !Busy;
        ShowNoise(new(installed && prefs.NoiseReduction,
            installed ? "RE-USE" : "请在设置中安装", ""));
    }

    private void ShowNoise(NoiseStatus state)
    {
        updatingNoise = true;
        NoiseSwitch.IsOn = state.Enabled;
        updatingNoise = false;
        NoiseState.Text = state.Label;
        ToolTipService.SetToolTip(NoisePanel,
            "NVIDIA NemotronLabs RE-USE · 开启后保存和转写降噪后的声音。" +
            (state.Detail.Length == 0 ? "" : "\n" + state.Detail));
    }

    private void Noise_Toggled(object sender, RoutedEventArgs e)
    {
        if (!loaded || updatingNoise || stopping) return;
        bool enabled = NoiseSwitch.IsOn;
        capture?.SetNoiseReduction(enabled);
        prefs = prefs with { NoiseReduction = enabled };
        try { library.Save(prefs); }
        catch (Exception ex) { Warn("无法记住降噪设置。" + ex.Message); }
    }

    private void Begin(string? task = null)
    {
        operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        cancellation = new();
        NewRecording.IsEnabled = Settings.IsEnabled = Groups.IsEnabled = Search.IsEnabled =
            Notes.IsEnabled = AddGroup.IsEnabled = ManageGroups.IsEnabled = More.IsEnabled = Edit.IsEnabled = false;
        MicrophoneButton.IsEnabled = capture is not null;
        NoiseSwitch.IsEnabled = capture is not null && library.Reuse.Installed;
        Banner.IsOpen = false;
        Work.Visibility = Visible(task is not null);
        WorkLabel.Text = task ?? "";
        ToolTipService.SetToolTip(WorkLabel, null);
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
        ResetNoiseSwitch();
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
            var reuse = library.Reuse;
            var session = capture = new Capture(path, message => queue.TryEnqueue(() => Warn(message)),
                Microphones.Open(prefs.MicrophoneId), reuse.Installed ? reuse : null,
                state => queue.TryEnqueue(() =>
                {
                    if (capture != null && current == note && !stopping) ShowNoise(state);
                }));
            if (reuse.Installed && prefs.NoiseReduction) session.SetNoiseReduction(true);
            ToolTipService.SetToolTip(LiveState, null);
            detector = new Events(prefs);
            transcript = new LiveTranscript(note, prefs.TranscriptThreshold, AppendLine);
            nextReview = DateTimeOffset.MinValue;
            bool withModel = HasModel;
            string? directory = withModel ? models.Resolve(prefs) : null;
            liveDevice = withModel ? "正在初始化…" : "仅录音";
            session.Start(directory, result => queue.TryEnqueue(() =>
            {
                if (capture == session) Receive(note, result);
            }), directory is null ? null : models.PrepareAsync(directory), device => queue.TryEnqueue(() =>
            {
                if (capture != session || stopping || !session.Decoding) return;
                liveDevice = $"实时转写 · {device.Label}";
                ToolTipService.SetToolTip(LiveState, device.Detail);
                if (!session.Paused) LiveState.Text = LiveDevices;
            }));
            changing = true;
            Search.Text = "";
            changing = false;
            notes.Insert(0, note);
            current = note;
            Begin();
            RefreshList(note);
            if (withModel) StartActivities();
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
            transcript = null;
            await FinishActivitiesAsync();
            if (Busy) End();
            if (File.Exists(path) && new FileInfo(path).Length < 128)
            {
                try { library.Delete(note); notes.Remove(note); } catch (IOException) { }
            }
            RefreshList();
            Warn("无法继续录音，请检查所选麦克风、Windows 麦克风权限和存储空间。" + ex.Message);
        }
    }

    private void AppendLine(LineItem item)
    {
        // Keep a reader's position if they have scrolled back into history.
        bool follow = Lines.ItemsPanelRoot is not ItemsStackPanel panel ||
            panel.LastVisibleIndex >= Lines.Items.Count - 1;
        Lines.Items.Add(item);
        if (Lines.Items.Count == 1) EmptyText.Visibility = Visibility.Collapsed;
        if (follow && Tabs.SelectedItem == TextTab) Lines.ScrollIntoView(item);
    }

    private void Receive(Note note, Recognition result)
    {
        var part = result.Sentence;
        double time = capture!.Seconds;
        int index = note.Segments.Count;
        transcript!.Receive(result);
        if (result.Final)
        {
            note.Seconds = time;
            SaveProgress(note, part);
            if (note.Segments.Count == 1) UpdatePanels();
        }
        if (detector!.Keyword(part, result.Final) is { } keyword) AddAlert(note, keyword);
        QueueActivity(note, result, index);
    }

    private async Task ReviewAsync(Note note, int index, Kind kind, CancellationToken token)
    {
        var part = note.Segments[index];
        EventScore score;
        try
        {
            score = await new DeepSeek(prefs).AssessAsync(kind, part.Text, token);
        }
        catch (Exception)
        {
            if (!token.IsCancellationRequested && note == current)
                Warn("DeepSeek 复核未完成，已保留本地评分。请检查设置和网络。");
            return;
        }
        if (token.IsCancellationRequested || note != current || capture is null || detector is null) return;
        var revised = note.Segments[index] = part with { ReviewedEvent = score };
        UpdateEventLine(index, revised);
        SaveProgress(note, revised, replaceIndex: index);
        if (detector.TryAcceptReview(score, part.Time)) AddAlert(note, score.ToAlert(part.Time, reviewed: true));
    }

    private void SaveRecording(Note note)
    {
        try { library.Save(note); }
        catch (Exception ex) { Warn("录音信息保存失败。" + ex.Message); }
    }

    private void SaveProgress(Note note, Segment? part = null, Alert? alert = null, int? replaceIndex = null)
    {
        try { library.Append(note, part, alert, replaceIndex); }
        catch (Exception ex) { Warn("转写进度保存失败，结束录音时会重新保存。" + ex.Message); }
    }

    private void AddAlert(Note note, Alert alert)
    {
        note.Alerts.Add(alert);
        Alerts.Items.Add(FormatAlert(alert));
        SaveProgress(note, alert: alert);
        UpdatePanels();
        string detail = alert.EventConfidence is int score
            ? $"{(alert.Reviewed ? "DeepSeek 复核" : "Horizon")} {score}%  ·  请留意课堂。"
            : "请留意正在进行的课堂。";
        if (prefs.Notify && Notify(alert.Label, detail) is string error)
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
        LiveState.Text = paused ? "已暂停" : LiveDevices;
        RecordingDot.Opacity = paused ? .35 : 1;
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
                SaveProgress(note);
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
        Stop.IsEnabled = Pause.IsEnabled = MicrophoneButton.IsEnabled = NoiseSwitch.IsEnabled = false;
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
            if (transcript?.PendingFinal is { } final) Receive(note, final);
            await FinishActivitiesAsync();
            transcript = null;
            SaveRecording(note);
            capture = null;
            detector = null;
            stopping = false;
            End();
            if (Notes.SelectedItem is NoteItem row) row.SetStatus(Note.Clock(note.Seconds));
            Total.Text = Note.Clock(note.Seconds);
            Seek.Maximum = Math.Max(.1, note.Seconds);
            Play.IsEnabled = File.Exists(library.Audio(note));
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
            var store = library.Horizon;
            var queue = DispatcherQueue;
            string directory = models.Resolve(prefs);
            var preparation = models.PrepareAsync(directory);
            string progress = "正在本机转写";
            var replay = await Task.Run(() =>
            {
                using var model = store.Installed ? new HorizonModel(store) : null;
                var analysis = new ActivityReplay(prefs, model is null ? null : model.Score);
                StreamingAsr.Transcribe(directory, library.Audio(note), result =>
                {
                    if (!result.Final) return;
                    var part = result.Sentence;
                    analysis.Append(part);
                    string deviceLabel = model == null ? "" : $" · 提醒 {model.Device}";
                    queue.TryEnqueue(() =>
                    {
                        if (!token.IsCancellationRequested) WorkLabel.Text = $"{progress}{deviceLabel}  ·  {Note.Clock(part.Time)} / {Note.Clock(note.Seconds)}";
                    });
                }, token, preparation, device => queue.TryEnqueue(() =>
                {
                    if (token.IsCancellationRequested) return;
                    progress = $"正在转写 · {device.Label}";
                    WorkLabel.Text = progress;
                    ToolTipService.SetToolTip(WorkLabel, device.Detail);
                }));
                return analysis;
            }, token);
            token.ThrowIfCancellationRequested();
            if (replay.Segments.Count == 0) { Warn("没有识别到语音，已保留原内容。"); return; }
            SaveAnalysis(note, replay, "");
            ShowNote(note);
            if (!store.Installed) Warn("未安装 Horizon，本次仅按关注词生成提醒。可在设置中安装后重新识别提醒。");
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
        Waveform.SetSource(null);
        if (shares is not null) shares.DataRequested -= ProvideAudio;
        player?.Dispose();
        capture?.Dispose();
        if (registered) try { AppNotificationManager.Default.Unregister(); } catch (Exception) { }
    }
}
