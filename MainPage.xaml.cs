using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using TingNote.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;

namespace TingNote;

public sealed partial class PlaybackTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) => Note.Clock((double)value);
    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}

public sealed partial class MainPage : Page
{
    private readonly Library library = new(App.DataPath);
    private readonly ModelStore models;
    private bool HasModel => ModelStore.Available(models.Resolve(prefs));
    private Preferences prefs = new();
    internal AppTheme Theme => prefs.Theme;
    private List<Note> notes = [];
    private Note? current;
    private bool loaded, changing, updatingSeek, settingsOpen;
    private MediaPlayer? player;
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromMilliseconds(120) };

    public MainPage()
    {
        models = new(library.Models);
        InitializeComponent();
        try { prefs = library.LoadPreferences(); }
        catch (Exception ex) { Warn("设置文件无法读取，暂用默认设置。" + ex.Message); }
        clock.Tick += Tick;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (loaded) return;
        try
        {
            notes = library.LoadNotes();
            if (library.Skipped != 0) Warn($"有 {library.Skipped} 个录音信息文件无法读取，已保留原文件。");
        }
        catch (Exception ex) { Warn(ex.Message); }
        prefs = GroupTags.Normalize(prefs, notes);
        loaded = true;
        _ = Guard(() => LoadMicrophones(false));
        RefreshGroups();
        PrepareModel();
        ResetNoiseSwitch();
        clock.Start();
    }

    private async void PrepareModel()
    {
        var directory = models.Resolve(prefs);
        ToolTipService.SetToolTip(ModelState, null);
        if (!ModelStore.Available(directory)) { ModelState.Text = "未安装模型"; return; }
        ModelState.Text = "准备推理设备…";
        var device = await models.PrepareAsync(directory);
        if (models.Resolve(prefs) != directory) return;
        ModelState.Text = device.ModelValid ? $"首选 {device.Device}" : "模型校验失败";
        ToolTipService.SetToolTip(ModelState, device.Detail);
    }

    private static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private void Warn(string text, bool info = false)
    {
        Banner.ActionButton = null;
        Banner.Message = text;
        Banner.Severity = info ? InfoBarSeverity.Informational : InfoBarSeverity.Warning;
        Banner.IsOpen = true;
    }

    private async Task Guard(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { Warn("操作已取消或请求超时。", true); }
        catch (Exception ex) { Warn(ex.Message); }
    }

    private string? Group => (Groups.SelectedItem as GroupItem)?.Value;

    private void RefreshGroups(string? select = null, Note? focus = null)
    {
        changing = true;
        Groups.Items.Clear();
        Groups.Items.Add(new GroupItem(null, prefs));
        Groups.Items.Add(new GroupItem("", prefs));
        foreach (string group in prefs.Groups) Groups.Items.Add(new GroupItem(group, prefs));
        Groups.SelectedIndex = select switch { null => 0, "" => 1, _ => prefs.Groups.IndexOf(select) + 2 };
        changing = false;
        RefreshList(focus);
    }

    private void RefreshList(Note? focus = null)
    {
        if (!loaded || changing) return;
        changing = true;
        var query = Search.Text.Trim();
        var group = Group;
        Notes.Items.Clear();
        int selected = 0;
        foreach (var note in notes)
        {
            if (group is not null && note.Group != group) continue;
            if (query.Length > 0 && !note.Title.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !note.Segments.Any(s => s.Text.Contains(query, StringComparison.OrdinalIgnoreCase))) continue;
            if (note == focus) selected = Notes.Items.Count;
            Notes.Items.Add(new NoteItem(note, prefs,
                capture is not null && current == note ? "录音中" : Note.Clock(note.Seconds), item => Actions(item, false)));
        }
        ListHint.Text = query.Length > 0 ? "未找到匹配的录音" : group is null ? "暂无录音" : "分组中暂无录音";
        ListHint.Visibility = Visible(Notes.Items.Count == 0);
        Notes.SelectedIndex = Notes.Items.Count == 0 ? -1 : selected;
        changing = false;
        ShowNote((Notes.SelectedItem as NoteItem)?.Value);
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if (!Busy) RefreshList(current);
    }
    private void Groups_Changed(object sender, SelectionChangedEventArgs e) => RefreshList(current);
    private void Notes_Changed(object sender, SelectionChangedEventArgs e)
    {
        foreach (var row in e.RemovedItems.OfType<NoteItem>()) row.Mark(false);
        foreach (var row in e.AddedItems.OfType<NoteItem>()) row.Mark(true);
        if (loaded && !changing && !Busy) ShowNote((Notes.SelectedItem as NoteItem)?.Value);
    }

    private void ShowNote(Note? selected)
    {
        if (Banner.ActionButton is not null && selected != current)
        {
            Banner.ActionButton = null;
            Banner.IsOpen = false;
        }
        ResetPlayer();
        current = selected;
        Welcome.Visibility = Visible(selected is null);
        Detail.Visibility = Visible(selected is not null);
        Lines.Items.Clear();
        Alerts.Items.Clear();
        if (selected is null) { UpdateWelcome(); return; }
        Title.Text = selected.Title;
        Metadata.Text = $"{selected.Started:yyyy年M月d日  HH:mm}   ·   {(selected.Group == "" ? "未分组" : selected.Group)}";
        foreach (var part in selected.Segments)
            Lines.Items.Add(new LineItem(part, prefs.TranscriptThreshold, scores: Events.VisibleScores(part, prefs.EventThreshold)));
        foreach (var alert in selected.Alerts) Alerts.Items.Add(FormatAlert(alert));
        Summary.Text = selected.Summary;
        Tabs.SelectedItem = TextTab;
        Total.Text = Note.Clock(selected.Seconds);
        Seek.Maximum = Math.Max(.1, selected.Seconds);
        Play.IsEnabled = File.Exists(library.Audio(selected));
        UpdatePanels();
    }

    private void UpdateWelcome()
    {
        bool installed = HasModel;
        WelcomeTitle.Text = installed ? "准备好录音了" : "让录音同步变成文字";
        WelcomeText.Text = installed ? "从左下角选择麦克风，开始录音后这里会显示中英文字幕。"
            : "在设置中选择本地 X-ASR 目录或下载模型。\n也可以先录音，稍后再转写。";
        Prepare.Content = installed ? "新建录音" : "设置转写模型";
    }

    private static string FormatAlert(Alert alert) => $"{Note.Clock(alert.Time)}     {alert.Label}" +
        (alert.EventConfidence is int score ? $"  {score}%" : "") + (alert.Reviewed ? "  ·  DeepSeek 复核" : "");

    private void Tabs_Changed(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (loaded) UpdatePanels();
    }

    private void UpdatePanels()
    {
        bool transcribing = capture is not null;
        bool hasText = current?.Segments.Count > 0;
        bool hasSummary = Summary.Text.Length > 0;
        Live.Visibility = Visible(transcribing);
        Waveform.SetSource(capture);
        Playback.Visibility = Visible(!transcribing);
        TextPanel.Visibility = Visible(Tabs.SelectedItem == TextTab);
        AlertPanel.Visibility = Visible(Tabs.SelectedItem == AlertTab);
        SummaryPanel.Visibility = Visible(Tabs.SelectedItem == SummaryTab);
        EmptyText.Visibility = Visible(Lines.Items.Count == 0);
        bool available = HasModel;
        TextHint.Text = capture?.Paused == true ? "录音已暂停，点击下方的“继续”恢复录音。" :
            transcribing ? available ? "正在聆听，请对着麦克风说话…" : "正在仅录音。结束后可在设置中选择模型并补转写。"
            : available ? "还没有转写文字" : "选择 X-ASR 模型后可以转写这段录音";
        ConvertAudio.Visibility = Visible(!Busy);
        ConvertAudio.Content = available ? "转写此录音" : "设置转写模型";
        AlertTab.Text = Alerts.Items.Count == 0 ? "提醒" : $"提醒 {Alerts.Items.Count}";
        AlertHint.Visibility = Visible(Alerts.Items.Count == 0);
        AnalyzeEvents.Visibility = Visible(!Busy && hasText);
        SummaryPrompt.Visibility = Visible(!hasSummary);
        SummaryHint.Text = transcribing ? "结束录音后可以生成摘要。" :
            !hasText ? "请先完成转写。" : "使用 DeepSeek 整理要点、决定和待办事项。";
        Generate.Content = hasSummary ? "重新生成摘要" : "用 DeepSeek 生成摘要";
        Generate.Visibility = Visible(hasText && !Busy);
        Copy.IsEnabled = Tabs.SelectedItem == TextTab ? hasText : Tabs.SelectedItem == AlertTab ? Alerts.Items.Count > 0 : hasSummary;
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings();
    private async void OpenSettings() => await Guard(async () =>
    {
        if (Busy || settingsOpen) return;
        int previousThreshold = prefs.TranscriptThreshold;
        int previousEventThreshold = prefs.EventThreshold;
        var dialog = new SettingsDialog(prefs, models, library, () => Notify("测试通知", "听记的 Windows 提醒已就绪。"))
            { XamlRoot = XamlRoot, RequestedTheme = ActualTheme };
        settingsOpen = true;
        try
        {
            await dialog.ShowAsync();
            prefs = dialog.Value;
        }
        finally
        {
            settingsOpen = false;
            App.Shell.ApplyTheme(prefs.Theme);
        }
        // Keep the current tab, scroll position and player intact when returning from settings.
        if (prefs.TranscriptThreshold != previousThreshold)
            foreach (LineItem line in Lines.Items) line.UpdateThreshold(prefs.TranscriptThreshold);
        if (prefs.EventThreshold != previousEventThreshold && current is not null)
            for (int i = 0; i < current.Segments.Count; i++) UpdateEventLine(i, current.Segments[i]);
        if (current is null) UpdateWelcome();
        else if (current.Segments.Count == 0) UpdatePanels();
        PrepareModel();
        ResetNoiseSwitch();
    });

    private void Prepare_Click(object sender, RoutedEventArgs e)
    {
        if (!HasModel) OpenSettings();
        else Start_Click(sender, e);
    }

    private ContentDialog Dialog(string title, object content, string action) => new()
    {
        XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = title, Content = content,
        PrimaryButtonText = action, CloseButtonText = "取消"
    };

    private async void AddGroup_Click(object sender, RoutedEventArgs e) => await Guard(() => CreateGroupAsync(null));

    private async Task CreateGroupAsync(Note? move)
    {
        if (Busy) return;
        var box = new TextBox { Header = "分组名称", MaxLength = 36, PlaceholderText = "例如 线性代数" };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(box, "NewGroupName");
        if (await Dialog("新建分组", box, "创建").ShowAsync() != ContentDialogResult.Primary) return;
        var next = GroupTags.Add(prefs, box.Text);
        library.Save(next);
        prefs = next;
        if (move is not null) library.Edit(move, move.Title, next.Groups[^1]);
        changing = true;
        Search.Text = "";
        RefreshGroups(next.Groups[^1], move);
    }

    private async void Edit_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (current is not { } note || Busy) return;
        var box = new TextBox { Header = "录音标题", Text = note.Title, MaxLength = 120 };
        var groups = new ComboBox { Header = "移动到分组", HorizontalAlignment = HorizontalAlignment.Stretch };
        groups.Items.Add("未分组");
        foreach (string group in prefs.Groups) groups.Items.Add(group);
        groups.SelectedIndex = note.Group.Length == 0 ? 0 : Math.Max(0, groups.Items.IndexOf(note.Group));
        var inputs = new StackPanel { Spacing = 12, Children = { box, groups } };
        if (await Dialog("编辑录音", inputs, "保存").ShowAsync() != ContentDialogResult.Primary) return;
        EditNote(note, box.Text, groups.SelectedIndex == 0 ? "" : (string)groups.SelectedItem);
    });

    private async void OpenFolder_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (!await Windows.System.Launcher.LaunchFolderAsync(await StorageFolder.GetFolderFromPathAsync(library.Recordings)))
            Warn("无法打开录音文件夹。");
    });

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (current is null) return;
        try
        {
            var data = new DataPackage();
            data.SetText(Tabs.SelectedItem == SummaryTab ? current.Summary : Tabs.SelectedItem == AlertTab
                ? string.Join(Environment.NewLine, current.Alerts.Select(FormatAlert)) : current.Transcript());
            Clipboard.SetContent(data);
            Warn("已复制到剪贴板。", true);
        }
        catch (Exception ex) { Warn(ex.Message); }
    }

    private void ResetPlayer()
    {
        player?.Dispose();
        player = null;
        PlayIcon.Glyph = "\uE768";
        Position.Text = "00:00";
        Seek.Value = 0;
    }

    private async void Play_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (current is not { } note || capture is not null) return;
        if (player is null)
        {
            var file = await StorageFile.GetFileFromPathAsync(library.Audio(note));
            if (current != note || player is not null) return;
            var p = player = new MediaPlayer { AutoPlay = false };
            p.MediaEnded += (_, _) => DispatcherQueue.TryEnqueue(() => { if (p == player) ResetPlayer(); });
            p.MediaFailed += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (p != player) return;
                ResetPlayer();
                Warn("无法播放这段音频，请检查文件。");
            });
            p.Source = MediaSource.CreateFromStorageFile(file);
            p.PlaybackSession.Position = TimeSpan.FromSeconds(Seek.Value);
        }
        if (player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing) player.Pause();
        else player.Play();
    });

    private void Seek_Changed(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!loaded || updatingSeek) return;
        Position.Text = Note.Clock(e.NewValue);
        if (player is not null) player.PlaybackSession.Position = TimeSpan.FromSeconds(e.NewValue);
    }

    private void Tick(object? sender, object e)
    {
        if (capture is not null)
        {
            Elapsed.Text = Note.Clock(capture.Seconds);
            if (current is not null) current.Seconds = capture.Seconds;
            if (!stopping && !capture.Decoding && liveDevice != "仅录音")
            {
                liveDevice = "仅录音";
                if (!capture.Paused) LiveState.Text = liveDevice;
                ToolTipService.SetToolTip(LiveState, null);
            }
        }
        if (player is null) return;
        var session = player.PlaybackSession;
        PlayIcon.Glyph = session.PlaybackState == MediaPlaybackState.Playing ? "\uE769" : "\uE768";
        updatingSeek = true;
        Seek.Value = session.Position.TotalSeconds;
        Position.Text = Note.Clock(Seek.Value);
        updatingSeek = false;
    }
}
