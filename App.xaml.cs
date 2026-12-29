using Microsoft.UI.Xaml;

namespace TingNote;

public partial class App : Application
{
    internal static MainWindow Shell { get; private set; } = null!;
    private Mutex? instance;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        instance = new Mutex(true, @"Local\TingNote-5064CB90-C62C-47EE-879B-D455E6CD6A83", out bool first);
        if (!first)
        {
            foreach (var item in System.Diagnostics.Process.GetProcessesByName("TingNote"))
                using (item)
                    if (item.Id != Environment.ProcessId && item.MainWindowHandle != 0)
                    {
                        if (IsIconic(item.MainWindowHandle)) ShowWindow(item.MainWindowHandle, 9);
                        SetForegroundWindow(item.MainWindowHandle);
                        break;
                    }
            Exit();
            return;
        }
        Shell = new MainWindow();
        Shell.Activate();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
}
