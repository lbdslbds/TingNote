using Microsoft.UI.Xaml;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace TingNote;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (!Core.StreamingAsr.TryRunWorker(args)) XamlGeneratedProgram.XamlGeneratedMain();
    }
}

public partial class App : Application
{
    internal static MainWindow Shell { get; private set; } = null!;
    // A separate local data folder lets UI tests exercise a disposable library.
    internal static string? DataPath { get; } = Environment.GetEnvironmentVariable("TINGNOTE_DATA_DIR") is { Length: > 2 } path &&
        Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\") ? path : null;
    private Mutex? instance;
    private MemoryMappedFile? owner;
    private EventWaitHandle? reopen;
    private RegisteredWaitHandle? reopenListener;

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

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
            var folder = Directory.CreateDirectory(DataPath ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TingNote"));
            File.WriteAllText(Path.Combine(folder.FullName, "last-error.log"),
                $"{DateTimeOffset.Now:u} {error.GetType().Name} 0x{error.HResult:X8}\n{error.StackTrace}");
        }
        catch (Exception) { /* Do not replace the original failure with a logging failure. */ }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var suffix = DataPath is null ? "" : "-" + Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(DataPath).ToUpperInvariant())));
        string name = @"Local\TingNote-5064CB90-C62C-47EE-879B-D455E6CD6A83" + suffix;
        // Create the signal before electing the owner so a second click during startup is retained.
        reopen = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-Reopen");
        owner = MemoryMappedFile.CreateOrOpen(name + "-Owner", sizeof(int));
        using var pid = owner.CreateViewAccessor(0, sizeof(int));
        instance = new Mutex(false, name, out bool first);
        if (!first)
        {
            // The user launched this process. Transfer its foreground permission before waking the original UI.
            int primary = pid.ReadInt32(0);
            if (primary > 0) AllowSetForegroundWindow(primary);
            reopen.Set();
            reopen.Dispose();
            owner.Dispose();
            instance.Dispose();
            Exit();
            return;
        }
        pid.Write(0, Environment.ProcessId);
        try
        {
            Shell = new MainWindow();
            var queue = Shell.DispatcherQueue;
            reopenListener = ThreadPool.RegisterWaitForSingleObject(reopen,
                (_, _) => queue.TryEnqueue(Shell.ShowAlreadyRunning), null, Timeout.Infinite, false);
            Shell.Closed += (_, _) =>
            {
                reopenListener.Unregister(null);
                reopen.Dispose();
                owner.Dispose();
                instance.Dispose();
            };
            Shell.Activate();
        }
        catch (Exception ex) { RecordFailure(ex); throw; }
    }
}
