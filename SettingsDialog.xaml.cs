using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TingNote.Core;

namespace TingNote;

public sealed partial class SettingsDialog : ContentDialog
{
    private readonly ModelStore store;
    private readonly Library library;
    private readonly Func<string?> test;
    private CancellationTokenSource? installation;
    public Preferences Value { get; private set; }

    public SettingsDialog(Preferences current, ModelStore store, Library library, Func<string?> test)
    {
        InitializeComponent();
        this.store = store;
        this.library = library;
        this.test = test;
        Value = current;
        ThemeChoice.SelectedIndex = Enum.IsDefined(current.Theme) ? (int)current.Theme : 0;
        ThemeChoice.SelectionChanged += (_, _) =>
        {
            if (ThemeChoice.SelectedIndex >= 0)
                RequestedTheme = App.Shell.ApplyTheme((AppTheme)ThemeChoice.SelectedIndex);
        };
        Address.Text = current.Endpoint;
        ModelName.Text = current.Model;
        bool hasKey = current.GetKey().Length > 0;
        ApiKey.PlaceholderText = hasKey ? "已有密钥，留空保留" : "请输入密钥";
        Forget.Visibility = hasKey ? Visibility.Visible : Visibility.Collapsed;
        Cloud.IsOn = current.Review;
        Notifications.IsOn = current.Notify;
        Words.Text = current.Keywords;
        EventThreshold.Value = current.EventThreshold;
        ContextSeconds.Value = current.ContextWindow;
        OptionalModelInfo();
        Threshold.Value = current.Threshold;
        ShowTranscriptScores.IsOn = current.ShowTranscriptScores;
        Threshold.Visibility = current.ShowTranscriptScores ? Visibility.Visible : Visibility.Collapsed;
        ModelInfo();
    }

    private void TranscriptScores_Toggled(object sender, RoutedEventArgs e) =>
        Threshold.Visibility = ShowTranscriptScores.IsOn ? Visibility.Visible : Visibility.Collapsed;

    private void OptionalModelInfo()
    {
        bool reuse = library.Reuse.Installed;
        ReuseHint.Text = reuse ? "已安装  ·  自动选择 NPU → GPU → CPU"
            : "未安装。下载约 39 MB，或导入含 model.safetensors 的官方模型目录。";
        ReuseDownload.Content = reuse ? "重新下载" : "下载降噪模型";
        ReuseDownload.IsEnabled = ReuseImport.IsEnabled = true;
        ReuseProgress.Visibility = Visibility.Collapsed;
        bool installed = library.Horizon.Installed;
        HorizonHint.Text = installed
            ? "已安装  ·  141M  ·  自动选择 NPU → GPU → CPU"
            : "未安装。下载约 598 MB 后可离线使用。未安装时仅匹配姓名和关注词。";
        HorizonDownload.Content = installed ? "重新下载" : "下载课堂模型";
        HorizonImport.IsEnabled = HorizonDownload.IsEnabled = true;
        HorizonProgress.Visibility = Visibility.Collapsed;
    }

    private async void HorizonDownload_Click(object sender, RoutedEventArgs e)
    {
        if (installation is not null) { installation.Cancel(); return; }
        await InstallOptionalAsync(null, false);
    }

    private async void HorizonImport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(App.Shell.AppWindow.Id)
                { Title = "选择包含 onnx/model.onnx 和 tokenizer.json 的 Horizon Small v1.3 目录" };
            if (await picker.PickSingleFolderAsync() is { } result) await InstallOptionalAsync(result.Path, false);
        }
        catch (Exception ex) { Message(ex.Message); }
    }

    private async void ReuseDownload_Click(object sender, RoutedEventArgs e)
    {
        if (installation is not null) { installation.Cancel(); return; }
        await InstallOptionalAsync(null, true);
    }

    private async void ReuseImport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(App.Shell.AppWindow.Id)
                { Title = "选择包含 model.safetensors 的 NVIDIA NemotronLabs RE-USE 目录" };
            if (await picker.PickSingleFolderAsync() is { } result) await InstallOptionalAsync(result.Path, true);
        }
        catch (Exception ex) { Message(ex.Message); }
    }

    private async Task InstallOptionalAsync(string? folder, bool reuse)
    {
        if (installation is not null) return;
        using var cancel = new CancellationTokenSource();
        installation = cancel;
        IsPrimaryButtonEnabled = Download.IsEnabled = Import.IsEnabled = LocalFolder.IsEnabled =
            UseDefault.IsEnabled = HorizonImport.IsEnabled = ReuseImport.IsEnabled = false;
        HorizonDownload.IsEnabled = !reuse;
        ReuseDownload.IsEnabled = reuse;
        (reuse ? ReuseDownload : HorizonDownload).Content = "取消安装";
        Notice.IsOpen = false;
        var bar = reuse ? ReuseProgress : HorizonProgress;
        bar.Value = 0;
        bar.Visibility = Visibility.Visible;
        (reuse ? ReuseHint : HorizonHint).Text = reuse ? "正在安装并校验 RE-USE…" : "正在安装并校验 Horizon…";
        var progress = new Progress<int>(value => { if (installation == cancel) bar.Value = value; });
        try
        {
            await Task.Run(() => reuse
                ? library.Reuse.InstallAsync(folder, progress, cancel.Token)
                : library.Horizon.InstallAsync(folder, progress, cancel.Token));
            Message(reuse ? "降噪模型已安装。关闭设置后可在麦克风下方开启。"
                : "课堂模型已安装，首次使用时会编译并保存设备缓存。", true);
        }
        catch (OperationCanceledException) { Message(cancel.IsCancellationRequested ? "已取消安装。" : "下载超时，请重试。"); }
        catch (Exception ex) { Message((reuse ? "降噪" : "课堂") + "模型安装失败。" + ex.Message); }
        finally { installation = null; OptionalModelInfo(); Download.IsEnabled = true; ModelInfo(); }
    }

    private async void ModelInfo()
    {
        var path = store.Resolve(Value);
        bool external = Value.ModelDirectory.Length > 0;
        ModelHint.Text = ModelStore.Available(path)
            ? "已就绪  ·  480 ms 流式识别  ·  INT8 标点版"
            : external ? "所选目录不可用，请重新选择。" : "直接使用本地 480 ms INT8 标点版，或从 GitHub 下载约 134 MB。";
        FolderLabel.Text = path;
        FolderLabel.Visibility = external || store.Installed ? Visibility.Visible : Visibility.Collapsed;
        UseDefault.Visibility = external ? Visibility.Visible : Visibility.Collapsed;
        LocalFolder.IsEnabled = UseDefault.IsEnabled = true;
        Download.Content = store.Installed ? "重新下载" : "下载模型";
        Progress.Visibility = Visibility.Collapsed;
        Import.IsEnabled = IsPrimaryButtonEnabled = true;
        bool available = ModelStore.Available(path);
        DeviceHint.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        if (!available) return;
        var preparation = store.PrepareAsync(path);
        ToolTipService.SetToolTip(DeviceHint, null);
        DeviceHint.Text = "正在检查设备和磁盘缓存。首次编译会依次处理各设备，可能需要几分钟。";
        var acceleration = await preparation;
        if (store.Resolve(Value) != path || installation is not null) return;
        if (!acceleration.ModelValid)
        {
            ModelHint.Text = "模型校验失败";
            DeviceHint.Text = acceleration.Detail;
            return;
        }
        DeviceHint.Text = "自动选择 · NPU → GPU → CPU\n" + (acceleration.Device switch
        {
            InferenceDevice.NPU when acceleration.Backup?.Device == InferenceDevice.GPU =>
                "首选 NPU。备用 GPU 模型已缓存到磁盘，切换时加载。",
            InferenceDevice.NPU => "首选 NPU。GPU 不可用，出现异常时切换到 CPU。",
            InferenceDevice.GPU => "首选 GPU。出现异常时加载 CPU 模型。",
            _ => "未检测到可用的加速设备，转写时加载 CPU 模型。"
        });
        ToolTipService.SetToolTip(DeviceHint, acceleration.Detail +
            (acceleration.Backup is { } next ? "\n备用 " + next.Detail : ""));
    }

    private async void LocalFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(App.Shell.AppWindow.Id)
                { Title = "选择包含 X-ASR 编码器、解码器、连接器和词表的文件夹" };
            var result = await picker.PickSingleFolderAsync();
            if (result is null) return;
            string path = result.Path;
            if (!ModelStore.Available(path))
                throw new InvalidDataException("请选择包含 encoder.int8.onnx、decoder.onnx、joiner.int8.onnx 和 tokens.txt 的 X-ASR 480 ms 标点版目录。");
            ReuseDownload.IsEnabled = ReuseImport.IsEnabled =
                HorizonDownload.IsEnabled = HorizonImport.IsEnabled = IsPrimaryButtonEnabled = Download.IsEnabled =
                Import.IsEnabled = LocalFolder.IsEnabled = UseDefault.IsEnabled = false;
            await Task.Run(() => ModelStore.Verify(path));
            SelectDirectory(path);
        }
        catch (Exception ex) { Message(ex.Message); }
        finally { Download.IsEnabled = true; OptionalModelInfo(); ModelInfo(); }
    }

    private void SelectDirectory(string path)
    {
        var next = Value with { ModelDirectory = path };
        library.Save(next);
        Value = next;
        if (ModelStore.Available(store.Resolve(Value))) _ = store.PrepareAsync(store.Resolve(Value), retry: true);
        ModelInfo();
        Message(path.Length == 0 ? "已切换到默认模型目录。" : "已直接使用本地模型，原文件保持不变。", true);
    }

    private void UseDefault_Click(object sender, RoutedEventArgs e)
    {
        try { SelectDirectory(""); }
        catch (Exception ex) { Message(ex.Message); }
    }

    private void Message(string text, bool success = false)
    {
        Notice.Severity = success ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
        Notice.Message = text;
        Notice.IsOpen = true;
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (installation is not null) { installation.Cancel(); return; }
        await Install(null);
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(App.Shell.AppWindow.Id);
            picker.FileTypeFilter.Add(".bz2");
            var file = await picker.PickSingleFileAsync();
            if (file is not null) await Install(file.Path);
        }
        catch (Exception ex) { Message(ex.Message); }
    }

    private async Task Install(string? archive)
    {
        Notice.IsOpen = false;
        ReuseDownload.IsEnabled = ReuseImport.IsEnabled = HorizonDownload.IsEnabled = HorizonImport.IsEnabled = false;
        IsPrimaryButtonEnabled = Import.IsEnabled = LocalFolder.IsEnabled = UseDefault.IsEnabled = false;
        Download.Content = "取消安装";
        Progress.Value = 0;
        DeviceHint.Visibility = Visibility.Collapsed;
        Progress.Visibility = Visibility.Visible;
        ModelHint.Text = "正在校验模型来源…";
        using var cancel = new CancellationTokenSource();
        installation = cancel;
        var progress = new Progress<int>(p =>
        {
            if (installation != cancel) return;
            Progress.Value = p;
            ModelHint.Text = p >= 95 ? "正在校验并解压…" : $"下载中  ·  {p * 100 / 95}%";
        });
        try
        {
            await store.InstallAsync(progress, cancel.Token, archive);
            if (Value.ModelDirectory.Length > 0) SelectDirectory("");
            Message("模型已安装，关闭设置后即可实时转写。", true);
        }
        catch (OperationCanceledException) { Message(cancel.IsCancellationRequested ? "已取消安装。" : "下载超时，可重试或导入压缩包。"); }
        catch (Exception ex) { Message("安装失败，可重试或导入官方压缩包。" + ex.Message); }
        finally { installation = null; OptionalModelInfo(); ModelInfo(); }
    }

    private void Dialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (installation is not null)
        {
            args.Cancel = true;
            installation.Cancel();
        }
    }

    private void Test_Click(object sender, RoutedEventArgs e)
    {
        string? error = test();
        Message(error ?? "已发送测试通知，请查看 Windows 通知中心。", error is null);
    }

    private void Save_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        try
        {
            string address = Address.Text.Trim();
            if (address.Length == 0) address = "https://api.deepseek.com";
            var endpoint = DeepSeek.Address(address);
            string entered = ApiKey.Password.Trim();
            if (entered.Length == 0 && Forget.IsChecked != true && Value.ProtectedKey.Length > 0 &&
                endpoint != DeepSeek.Address(Value.Endpoint))
                throw new InvalidOperationException("更改接口地址时需重新输入密钥，或勾选清除旧密钥。");
            string key = entered.Length > 0 ? entered : Forget.IsChecked == true ? "" : Value.GetKey();
            if (Cloud.IsOn && key.Length == 0) throw new InvalidOperationException("启用复核前请填写 API 密钥。");
            if (string.IsNullOrWhiteSpace(ModelName.Text)) throw new InvalidOperationException("请填写模型名称。");
            var next = (Value with
            {
                Theme = (AppTheme)ThemeChoice.SelectedIndex,
                Keywords = Words.Text.Trim(), Notify = Notifications.IsOn, Review = Cloud.IsOn,
                EventThreshold = double.IsNaN(EventThreshold.Value) ? 75 : (int)Math.Clamp(Math.Round(EventThreshold.Value), 1, 100),
                ContextSeconds = double.IsNaN(ContextSeconds.Value) ? 40 : (int)Math.Clamp(Math.Round(ContextSeconds.Value), 0, 120),
                ShowTranscriptScores = ShowTranscriptScores.IsOn,
                Threshold = double.IsNaN(Threshold.Value) ? 75 : (int)Math.Clamp(Threshold.Value, 1, 99),
                Model = ModelName.Text.Trim(), Endpoint = address
            }).WithKey(key);
            library.Save(next);
            Value = next;
        }
        catch (Exception ex)
        {
            args.Cancel = true;
            Message(ex.Message);
        }
    }
}
