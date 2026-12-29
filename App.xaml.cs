using Microsoft.UI.Xaml;

namespace TingNote;

public partial class App : Application
{
    internal static MainWindow Shell { get; private set; } = null!;
    private Mutex? instance;

    public App()
    {
        UnhandledException += (_, e) => RecordFailure(e.Exception);
        try { InitializeComponent(); }
        catch (Exception ex) { RecordFailure(ex); throw; }
    }

    private static void RecordFailure(Exception error)
    {
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TingNote"));
            File.WriteAllText(Path.Combine(folder.FullName, "last-error.log"),
                $"{DateTimeOffset.Now:u} {error.GetType().Name} 0x{error.HResult:X8}\n{error.StackTrace}");
        }
        catch (Exception) { /* Do not replace the original failure with a logging failure. */ }
    }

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
        try
        {
            Shell = new MainWindow();
            Shell.Activate();
        }
        catch (Exception ex) { RecordFailure(ex); throw; }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
}
