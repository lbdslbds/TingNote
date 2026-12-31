using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace TingNote.Core;

// The GPU driver and native allocators can retain hundreds of MiB even after
// all model handles are freed. Give each device its own process lifetime.
internal sealed class DeviceWorker : ITransducer
{
    private const string Mode = "--tingnote-inference";
    private const int Pause = 0, End = -1, Block = 1280;
    private static readonly SemaphoreSlim slot = new(1, 1);
    private readonly Process process;
    private readonly BinaryWriter commands;
    private readonly BinaryReader replies;
    private readonly Action<Recognition> deliver;
    private readonly List<Recognition> batch = [];
    private bool disposed;
    public long CommittedSamples { get; private set; }
    internal int ProcessId => process.Id;

    internal static ProcessStartInfo StartInfo(string mode)
    {
        var exe = Environment.ProcessPath ?? throw new IOException("无法定位推理程序。");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory,
                System.Reflection.Assembly.GetEntryAssembly()!.GetName().Name + ".dll"));
        start.ArgumentList.Add(mode);
        return start;
    }

    internal DeviceWorker(string directory, InferenceDevice device, Action<Recognition> deliver, long offset)
    {
        this.deliver = deliver;
        CommittedSamples = offset;
        var start = StartInfo(Mode);
        // Cache generation and decoding share the slot, including recordings
        // that start during installation. Never hold two loaded models.
        slot.Wait();
        try
        {
            process = Process.Start(start) ?? throw new IOException("无法启动推理程序。");
            commands = new BinaryWriter(new BufferedStream(process.StandardInput.BaseStream), Encoding.UTF8);
            replies = new BinaryReader(new BufferedStream(process.StandardOutput.BaseStream), Encoding.UTF8);
            commands.Write(Path.GetFullPath(directory));
            commands.Write((byte)device);
            commands.Write(offset);
            Receive();
        }
        catch { Dispose(); throw; }
    }

    public void Accept(ReadOnlySpan<short> input)
    {
        while (!input.IsEmpty)
        {
            int count = Math.Min(input.Length, Block);
            Send(count, input[..count]);
            input = input[count..];
        }
    }

    public void Break() => Send(Pause, []);
    public void Finish() => Send(End, []);

    private void Send(int command, ReadOnlySpan<short> samples)
    {
        try
        {
            commands.Write(command);
            commands.Write(MemoryMarshal.AsBytes(samples));
        }
        catch (IOException ex) { throw new InferenceException(ex.Message); }
        Receive();
    }

    // Commit only a complete reply. If the process exits halfway through a
    // response the parent can replay from the last acknowledged boundary.
    private void Receive()
    {
        string error;
        try
        {
            commands.Flush();
            long committed = replies.ReadInt64();
            error = replies.ReadString();
            int count = replies.ReadInt32();
            batch.Clear();
            for (int i = 0; i < count; i++)
            {
                double time = replies.ReadDouble();
                string text = replies.ReadString();
                double score = replies.ReadDouble();
                batch.Add(new(new(time, text, double.IsNaN(score) ? null : score), replies.ReadBoolean()));
            }
            CommittedSamples = committed;
        }
        catch (IOException ex) { throw new InferenceException("推理进程中断。" + ex.Message); }
        foreach (var item in batch) deliver(item);
        if (error.Length > 0) throw new InferenceException(error);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            try { commands?.Dispose(); } catch (IOException) { }
            replies?.Dispose();
            if (process is not null && !process.WaitForExit(3000))
            {
                process.Kill();
                process.WaitForExit();
            }
        }
        finally
        {
            process?.Dispose();
            slot.Release();
        }
    }

    // Invoked before WinUI startup. Only the parent has access to the two
    // anonymous pipes. Audio never needs to be staged in another file.
    internal static bool TryRun(string[] args)
    {
        if (args is not [Mode]) return HorizonWorker.TryRun(args) || ReuseWorker.TryRun(args);
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return true;
        using var input = new BinaryReader(Console.OpenStandardInput(), Encoding.UTF8);
        using var output = new BinaryWriter(new BufferedStream(Console.OpenStandardOutput()), Encoding.UTF8);
        List<Recognition> results = [];
        ITransducer? engine = null;
        long offset = 0;
        void Reply(string error)
        {
            output.Write(engine?.CommittedSamples ?? offset);
            output.Write(error);
            output.Write(results.Count);
            foreach (var item in results)
            {
                output.Write(item.Sentence.Time);
                output.Write(item.Sentence.Text);
                output.Write(item.Sentence.Confidence ?? double.NaN);
                output.Write(item.Final);
            }
            output.Flush();
            results.Clear();
        }

        try
        {
            string directory = input.ReadString();
            var device = (InferenceDevice)input.ReadByte();
            offset = input.ReadInt64();
            ModelStore.Verify(directory);
            engine = device == InferenceDevice.CPU
                ? new CpuTransducer(directory, results.Add, offset)
                : new AcceleratedTransducer(directory, device, results.Add, offset);
            Reply("");
            short[] pcm = new short[Block];
            while (true)
            {
                int command;
                try { command = input.ReadInt32(); }
                catch (EndOfStreamException) { break; }
                if (command == End) engine.Finish();
                else if (command == Pause) engine.Break();
                else
                {
                    var samples = pcm.AsSpan(0, command);
                    input.BaseStream.ReadExactly(MemoryMarshal.AsBytes(samples));
                    engine.Accept(samples);
                }
                Reply("");
                if (command == End) break;
            }
        }
        catch (Exception ex)
        {
            try { Reply(ex.Message); } catch (IOException) { }
        }
        finally { engine?.Dispose(); }
        return true;
    }
}
