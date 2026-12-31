using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace TingNote.Core;

internal interface IReuseWorker : IDisposable
{
    string Device { get; }
    void Enhance(short[] input, short[] output);
}

// A driver crash, hung compile or partially written reply must never
// terminate microphone capture or commit a partial window.
internal sealed class ReuseWorker : IReuseWorker
{
    private const string Mode = "--tingnote-reuse";
    private readonly Process process;
    private readonly BinaryWriter commands;
    private readonly BinaryReader replies;
    private readonly Timer watchdog;
    private readonly CancellationTokenRegistration registration;
    public string Device { get; }

    internal ReuseWorker(string directory, string cache, InferenceDevice device, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        process = Process.Start(DeviceWorker.StartInfo(Mode)) ?? throw new IOException("无法启动 RE-USE。");
        watchdog = new Timer(_ => Terminate(), null, 120000, Timeout.Infinite);
        registration = token.Register(Terminate);
        try
        {
            commands = new BinaryWriter(process.StandardInput.BaseStream, Encoding.UTF8);
            replies = new BinaryReader(process.StandardOutput.BaseStream, Encoding.UTF8);
            commands.Write(Path.GetFullPath(directory));
            commands.Write(Path.GetFullPath(cache));
            commands.Write((byte)device);
            ReadStatus();
            Device = replies.ReadString();
            watchdog.Change(Timeout.Infinite, Timeout.Infinite);
        }
        catch { Dispose(); throw; }
    }

    private void ReadStatus()
    {
        commands.Flush();
        string error = replies.ReadString();
        if (error.Length != 0) throw new InferenceException(error);
    }

    public void Enhance(short[] input, short[] output)
    {
        if (input.Length != ReuseSpectrum.Samples || output.Length != input.Length)
            throw new ArgumentException("RE-USE 音频窗口长度错误。");
        watchdog.Change(8000, Timeout.Infinite);
        try
        {
            commands.Write(MemoryMarshal.AsBytes(input.AsSpan()));
            ReadStatus();
            replies.BaseStream.ReadExactly(MemoryMarshal.AsBytes(output.AsSpan()));
        }
        finally { watchdog.Change(Timeout.Infinite, Timeout.Infinite); }
    }

    private void Terminate()
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
        registration.Dispose();
        watchdog.Dispose();
        try { commands?.Dispose(); } catch (IOException) { }
        replies?.Dispose();
        if (!process.WaitForExit(1200)) Terminate();
        process.Dispose();
    }

    internal static bool TryRun(string[] args)
    {
        if (args is not [Mode]) return false;
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return true;
        using var input = new BinaryReader(Console.OpenStandardInput(), Encoding.UTF8);
        using var output = new BinaryWriter(new BufferedStream(Console.OpenStandardOutput()), Encoding.UTF8);
        try
        {
            string directory = input.ReadString(), cache = input.ReadString();
            var device = (InferenceDevice)input.ReadByte();
            using var session = new OpenVino.ReuseSession(directory, cache, device);
            output.Write("");
            output.Write(session.Device);
            output.Flush();
            short[] raw = new short[ReuseSpectrum.Samples], enhanced = new short[raw.Length];
            while (true)
            {
                input.BaseStream.ReadExactly(MemoryMarshal.AsBytes(raw.AsSpan()));
                session.Enhance(raw, enhanced);
                output.Write("");
                output.Write(MemoryMarshal.AsBytes(enhanced.AsSpan()));
                output.Flush();
            }
        }
        catch (EndOfStreamException) { }
        catch (Exception ex)
        {
            try { output.Write(ex.Message); output.Flush(); } catch (IOException) { }
        }
        return true;
    }
}
