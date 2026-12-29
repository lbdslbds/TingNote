using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using TingNote.Core;
using Windows.Devices.Enumeration;
using Windows.Media.Devices;

namespace TingNote;

public sealed partial class MainPage
{
    private bool listingDevices;

    private async void Microphone_Click(object sender, RoutedEventArgs e) =>
        await Guard(() => LoadMicrophones(true));

    private async Task LoadMicrophones(bool show)
    {
        if (listingDevices || stopping) return;
        listingDevices = true;
        try
        {
            var devices = Microphones.List();
            string defaultId = "";
            try
            {
                // WinMM's product name has a 31-character limit. Resolve the full Windows display name.
                defaultId = MediaDevice.GetDefaultAudioCaptureId(AudioDeviceRole.Default) ?? "";
                var endpoints = await DeviceInformation.FindAllAsync(DeviceClass.AudioCapture);
                for (int i = 0; i < devices.Count; i++)
                {
                    var device = devices[i];
                    var endpoint = endpoints.FirstOrDefault(d => d.Id.Contains(device.Id, StringComparison.OrdinalIgnoreCase));
                    if (endpoint is not null) devices[i] = device with { Name = endpoint.Name };
                }
            }
            catch (Exception) { /* Older drivers still expose their WinMM names and indices. */ }

            bool IsDefault(Microphone d) => defaultId.Contains(d.Id, StringComparison.OrdinalIgnoreCase);
            var system = devices.FirstOrDefault(IsDefault);
            string Label(string id) => id == "" ? system?.Name ?? "系统默认麦克风"
                : devices.FirstOrDefault(d => d.Id == id)?.Name ?? "麦克风已断开";
            void Display()
            {
                string name = Label(prefs.MicrophoneId);
                MicrophoneName.Text = name;
                ToolTipService.SetToolTip(MicrophoneButton, prefs.MicrophoneId == "" ? name + "（系统默认）" : name);
            }
            Display();
            if (!show || !MicrophoneButton.IsEnabled || !IsLoaded) return;

            var menu = new MenuFlyout { Placement = FlyoutPlacementMode.TopEdgeAlignedLeft };
            void Choice(string id, string label)
            {
                var item = new RadioMenuFlyoutItem
                {
                    Text = label, GroupName = "Microphones", IsChecked = prefs.MicrophoneId == id
                };
                ToolTipService.SetToolTip(item, label);
                item.Click += (_, _) =>
                {
                    if (stopping || (Busy && capture is null) || prefs.MicrophoneId == id) return;
                    try
                    {
                        if (capture is { Paused: false } session) session.Switch(Microphones.Open(id));
                        prefs = prefs with { MicrophoneId = id };
                        Display();
                    }
                    catch (Exception ex) { Warn("切换麦克风失败，仍使用原设备。" + ex.Message); return; }
                    try { library.Save(prefs); }
                    catch (Exception ex) { Warn("已切换麦克风，但无法记住选择。" + ex.Message); }
                };
                menu.Items.Add(item);
            }
            Choice("", "跟随系统默认麦克风");
            foreach (var device in devices)
                Choice(device.Id, device.Name + (IsDefault(device) ? "（默认）" : ""));
            if (devices.Count == 0) menu.Items.Add(new MenuFlyoutItem { Text = "未检测到输入设备", IsEnabled = false });
            menu.Items.Add(new MenuFlyoutSeparator());
            var settings = new MenuFlyoutItem { Text = "在“设置”中更改默认值", Icon = new SymbolIcon(Symbol.Setting) };
            settings.Click += async (_, _) => await Guard(async () =>
            {
                if (!await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:sound")))
                    Warn("无法打开 Windows 声音设置。");
            });
            menu.Items.Add(settings);
            menu.ShowAt(MicrophoneButton);
        }
        finally { listingDevices = false; }
    }
}
