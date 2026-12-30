using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using System.Runtime.InteropServices;
using TingNote.Core;
using Windows.Graphics;

namespace TingNote;

public sealed partial class MainWindow : Window
{
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    private readonly DispatcherTimer noticeTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool closing;

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(Bar);
        if (AppWindowTitleBar.IsCustomizationSupported())
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        ApplyTheme(Page.Theme);
        noticeTimer.Tick += (_, _) => RunningNotice.IsOpen = false;
        RunningNotice.Closed += (_, _) => noticeTimer.Stop();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        double scale = GetDpiForWindow(Win32Interop.GetWindowFromWindowId(AppWindow.Id)) / 96d;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        int w = Math.Min(area.Width, (int)(1120 * scale)), h = Math.Min(area.Height, (int)(742 * scale));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = Math.Min(w, (int)(770 * scale));
            presenter.PreferredMinimumHeight = Math.Min(h, (int)(530 * scale));
        }
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
        AppWindow.Closing += async (_, e) =>
        {
            if (!Page.Busy) return;
            if (closing) { e.Cancel = true; return; }
            e.Cancel = true;
            closing = true;
            await Page.ShutdownAsync();
            Close();
        };
        Closed += (_, _) =>
        {
            closing = true;
            noticeTimer.Stop();
            Page.Release();
        };
    }

    internal ElementTheme ApplyTheme(AppTheme theme)
    {
        Root.RequestedTheme = theme switch
        {
            AppTheme.Dark => ElementTheme.Dark,
            AppTheme.Light => ElementTheme.Light,
            _ => ElementTheme.Default
        };
        if (AppWindowTitleBar.IsCustomizationSupported())
            AppWindow.TitleBar.PreferredTheme = theme switch
            {
                AppTheme.Dark => TitleBarTheme.Dark,
                AppTheme.Light => TitleBarTheme.Light,
                _ => TitleBarTheme.UseDefaultAppMode
            };
        return Root.RequestedTheme;
    }

    internal void ShowAlreadyRunning()
    {
        if (closing) return;
        nint hwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        if (IsIconic(hwnd)) ShowWindow(hwnd, 9); // SW_RESTORE
        if (!SetForegroundWindow(hwnd)) AppWindow.MoveInZOrderAtTop();
        Activate();
        noticeTimer.Stop();
        RunningNotice.IsOpen = true;
        noticeTimer.Start();
    }
}
