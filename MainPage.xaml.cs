using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using TingNote.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;

namespace TingNote;

public sealed partial class NoteItem(Note value, bool live)
{
    public Note Value { get; } = value;
    public string Name => Value.Title;
    public string Date => $"{Value.Started:MM/dd HH:mm}  ·  {(Value.Group.Length == 0 ? "未分组" : Value.Group)}";
    public string Length { get; } = live ? "录音中" : Note.Clock(value.Seconds);
}

public sealed partial class LineItem(Segment value, int threshold)
{
    public string Stamp { get; } = Note.Clock(value.Time);
    public string Text { get; } = value.Text;
    public string Score { get; } = value.Confidence is double s && s * 100 < threshold ? $"待核 {s:P0}" : "";
}

public sealed partial class MainPage : Page
{
    private readonly Library library = new();
    private readonly ModelStore models;
    private bool HasModel => ModelStore.Available(models.Resolve(prefs));
    private Preferences prefs = new();
    private List<Note> notes = [];
    private Note? current;
    private bool loaded, changing, updatingSeek;
    private MediaPlayer? player;
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromMilliseconds(120) };

    public MainPage()
    {
        models = new(library.Models);
        InitializeComponent();
        clock.Tick += Tick;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (loaded) return;
        try { prefs = library.LoadPreferences(); }
        catch (Exception ex) { Warn("设置文件无法读取，暂用默认设置。" + ex.Message); }
        try
        {
            notes = library.LoadNotes();
            if (library.Skipped != 0) Warn($"有 {library.Skipped} 个录音信息文件无法读取，已保留原文件。");
        }
        catch (Exception ex) { Warn(ex.Message); }
        loaded = true;
        RefreshGroups();
        clock.Start();
    }

    private static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private void Warn(string text, bool info = false)
    {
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

    private string? Group => Groups.SelectedIndex switch
    {
        < 1 => null, 1 => "", _ => Groups.SelectedItem as string
    };

    private void RefreshGroups(string? select = null, Note? focus = null)
    {
        changing = true;
        Groups.Items.Clear();
        Groups.Items.Add("全部录音");
        Groups.Items.Add("未分组");
        foreach (string g in prefs.Groups.Concat(notes.Select(n => n.Group)).Where(s => s.Length > 0).Distinct())
            Groups.Items.Add(g);
        Groups.SelectedIndex = select switch { null => 0, "" => 1, _ => Math.Max(0, Groups.Items.IndexOf(select)) };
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
            Notes.Items.Add(new NoteItem(note, capture is not null && current == note));
        }
        ListHint.Text = query.Length > 0 ? "未找到匹配的录音" : group is null ? "暂无录音" : "分组中暂无录音";
        ListHint.Visibility = Visible(Notes.Items.Count == 0);
        Notes.SelectedIndex = Notes.Items.Count == 0 ? -1 : selected;
        changing = false;
        ShowNote((Notes.SelectedItem as NoteItem)?.Value);
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) => RefreshList(current);
    private void Groups_Changed(object sender, SelectionChangedEventArgs e) => RefreshList(current);
    private void Notes_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (loaded && !changing && !Busy) ShowNote((Notes.SelectedItem as NoteItem)?.Value);
    }

    private void ShowNote(Note? selected)
    {
        ResetPlayer();
        current = selected;
        bool installed = HasModel;
        ModelState.Text = installed ? "X-ASR 已就绪" : "未安装模型";
        Welcome.Visibility = Visible(selected is null);
        Detail.Visibility = Visible(selected is not null);
        WelcomeTitle.Text = installed ? "准备好录音了" : "让录音同步变成文字";
        WelcomeText.Text = installed ? "使用默认麦克风录制，中英文字幕会在这里实时显示。"
            : "在设置中选择本地 X-ASR 目录或下载模型。\n也可以先录音，稍后再转写。";
        Prepare.Content = installed ? "新建录音" : "设置转写模型";
        Lines.Items.Clear();
        Alerts.Items.Clear();
        Partial.Text = "";
        if (selected is null) return;
        Title.Text = selected.Title;
        Metadata.Text = $"{selected.Started:yyyy年M月d日  HH:mm}   ·   {(selected.Group == "" ? "未分组" : selected.Group)}";
        foreach (var part in selected.Segments) Lines.Items.Add(new LineItem(part, prefs.Threshold));
        foreach (var alert in selected.Alerts) Alerts.Items.Add(FormatAlert(alert));
        Summary.Text = selected.Summary;
        Tabs.SelectedItem = TextTab;
        Total.Text = Note.Clock(selected.Seconds);
        Seek.Maximum = Math.Max(.1, selected.Seconds);
        Play.IsEnabled = File.Exists(library.Audio(selected));
        UpdatePanels();
    }

    private static string FormatAlert(Alert alert) => $"{Note.Clock(alert.Time)}     {alert.Label}" + (alert.Reviewed ? "  ·  DeepSeek 复核" : "");

    private void Tabs_Changed(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (loaded) UpdatePanels();
    }

    private void UpdatePanels()
    {
        bool transcribing = capture is not null;
        bool hasText = Lines.Items.Count != 0;
        bool hasSummary = Summary.Text.Length > 0;
        Live.Visibility = Visible(transcribing);
        Playback.Visibility = Visible(!transcribing);
        TextPanel.Visibility = Visible(Tabs.SelectedItem == TextTab);
        AlertPanel.Visibility = Visible(Tabs.SelectedItem == AlertTab);
        SummaryPanel.Visibility = Visible(Tabs.SelectedItem == SummaryTab);
        EmptyText.Visibility = Visible(!hasText && Partial.Text.Length == 0);
        bool available = HasModel;
        TextHint.Text = transcribing ? available ? "正在聆听，请对着麦克风说话…" : "正在仅录音。结束后可在设置中选择模型并补转写。"
            : available ? "还没有转写文字" : "选择 X-ASR 模型后可以转写这段录音";
        ConvertAudio.Visibility = Visible(!Busy);
        ConvertAudio.Content = available ? "转写此录音" : "设置转写模型";
        AlertTab.Text = Alerts.Items.Count == 0 ? "提醒" : $"提醒 {Alerts.Items.Count}";
        AlertHint.Visibility = Visible(Alerts.Items.Count == 0);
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
        if (Busy) return;
        var dialog = new SettingsDialog(prefs, models, library, () => Notify("测试通知", "听记的 Windows 提醒已就绪。"))
            { XamlRoot = XamlRoot };
        await dialog.ShowAsync();
        prefs = dialog.Value;
        ShowNote(current);
    });

    private void Prepare_Click(object sender, RoutedEventArgs e)
    {
        if (!HasModel) OpenSettings();
        else Start_Click(sender, e);
    }

    private ContentDialog Dialog(string title, object content, string action) => new()
    {
        XamlRoot = XamlRoot, Title = title, Content = content, PrimaryButtonText = action, CloseButtonText = "取消"
    };

    private async void AddGroup_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        var box = new TextBox { Header = "分组名称", MaxLength = 36, PlaceholderText = "例如 线性代数" };
        if (await Dialog("新建分组", box, "创建").ShowAsync() != ContentDialogResult.Primary) return;
        string group = box.Text.Trim();
        if (group.Length == 0 || Groups.Items.OfType<string>().Contains(group, StringComparer.OrdinalIgnoreCase))
        {
            Warn("请输入不重复的分组名称。");
            return;
        }
        var next = prefs with { Groups = [.. prefs.Groups, group] };
        library.Save(next);
        prefs = next;
        Search.Text = "";
        RefreshGroups(group);
    });

    private async void Edit_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (current is not { } note || Busy) return;
        var box = new TextBox { Header = "录音标题", Text = note.Title, MaxLength = 120 };
        var groups = new ComboBox { Header = "移动到分组", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (string group in Groups.Items.OfType<string>().Skip(1)) groups.Items.Add(group);
        groups.SelectedIndex = note.Group.Length == 0 ? 0 : Math.Max(0, groups.Items.IndexOf(note.Group));
        var inputs = new StackPanel { Spacing = 12, Children = { box, groups } };
        if (await Dialog("编辑录音", inputs, "保存").ShowAsync() != ContentDialogResult.Primary) return;
        if (box.Text.Trim().Length == 0) { Warn("录音标题不能为空。"); return; }
        var old = (note.Title, note.Group);
        note.Title = box.Text.Trim();
        note.Group = groups.SelectedIndex == 0 ? "" : (string)groups.SelectedItem;
        try { library.Save(note); }
        catch { (note.Title, note.Group) = old; throw; }
        Search.Text = "";
        RefreshGroups(Group is null ? null : note.Group, note);
    });

    private async void Delete_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (current is not { } note || Busy) return;
        if (await Dialog("删除录音？", $"将永久删除「{note.Title}」的音频、文字、提醒和摘要。", "删除").ShowAsync() != ContentDialogResult.Primary) return;
        ResetPlayer();
        library.Delete(note);
        notes.Remove(note);
        RefreshList();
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
            Meter.Value = Math.Sqrt(capture.Level) * 100;
            if (current is not null) current.Seconds = capture.Seconds;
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
