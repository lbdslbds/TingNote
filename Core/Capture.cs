using System.Runtime.InteropServices;
using System.Threading.Channels;
using NAudio.Wave;

namespace TingNote.Core;

// One file and one decoder per recording. The producing device may change many times.
public sealed class Capture : IDisposable
{
    private IWaveIn? input;
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<byte[]> audio = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(750)
        { SingleReader = true, SingleWriter = true });
    private readonly WaveFileWriter writer;
    private readonly Action<string> warning;
    private readonly object sync = new();
    private Task decoder = Task.CompletedTask;
    private readonly List<Task> releasing = [];
    private long bytes;
    private float level;
    private volatile bool decoding;
    private bool closed;
    private int stopping;

    public double Seconds => Interlocked.Read(ref bytes) / 32000d;
    public float Level => Volatile.Read(ref level);
    public Task Completion => stopped.Task;
    public bool Paused => input is null && !closed;

    public Capture(string path, Action<string> warning, IWaveIn source)
    {
        this.warning = warning;
        input = source;
        try { writer = new WaveFileWriter(path, input.WaveFormat); }
        catch { input.Dispose(); throw; }
    }

    private void Attach(IWaveIn source)
    {
        source.DataAvailable += Write;
        source.RecordingStopped += OnStopped;
        source.StartRecording();
    }

    private void OnStopped(object? sender, StoppedEventArgs e)
    {
        lock (sync)
        {
            if (closed || !ReferenceEquals(sender, input)) return;
            if (e.Exception is not null) warning("麦克风中断，已保留收到的声音。" + e.Exception.Message);
            stopped.TrySetResult();
        }
    }

    public void Start(string? folder, Action<Recognition> emit)
    {
        decoding = folder is not null;
        Attach(input!);
        if (folder is not null)
        {
            decoder = Task.Run(async () =>
            {
                try
                {
                    using var engine = new StreamingAsr(folder, emit);
                    await foreach (var chunk in audio.Reader.ReadAllAsync())
                    {
                        if (chunk.Length == 0) engine.Break();
                        else engine.Accept(chunk);
                    }
                    engine.Finish();
                }
                catch (Exception ex) { warning("实时转写中断，录音继续。可稍后重新转写。" + ex.Message); }
                finally { decoding = false; }
            });
        }
    }

    // Call from the UI thread. Disconnect before stopping so late callbacks cannot finish the session.
    public void Pause()
    {
        IWaveIn? previous;
        lock (sync)
        {
            previous = input;
            if (previous is null || closed || stopping != 0) return;
            input = null;
            Volatile.Write(ref level, 0);
            if (decoding) Enqueue([]);
        }
        releasing.Add(RetireAsync(previous));
        writer.Flush();
    }

    public void Resume(IWaveIn source)
    {
        lock (sync)
        {
            if (!Paused || stopping != 0 || Completion.IsCompleted)
            {
                source.Dispose();
                throw new InvalidOperationException("当前无法继续录音。");
            }
            input = source;
        }
        try { Attach(source); }
        catch
        {
            lock (sync) input = null;
            source.Dispose();
            throw;
        }
    }

    public void Switch(IWaveIn source)
    {
        // Open the new device first. A busy or inaccessible microphone leaves the old one running.
        IWaveIn previous;
        bool ended = false;
        void Ended(object? s, StoppedEventArgs e) { lock (sync) ended = true; }
        source.RecordingStopped += Ended;
        try
        {
            Attach(source);
            lock (sync)
            {
                if (input is null || closed || stopping != 0 || Completion.IsCompleted || ended)
                    throw new InvalidOperationException("麦克风已断开。");
                previous = input;
                input = source;
                Volatile.Write(ref level, 0);
                if (decoding) Enqueue([]);
            }
        }
        catch { source.Dispose(); throw; }
        finally { source.RecordingStopped -= Ended; }
        releasing.Add(RetireAsync(previous));
    }

    private async Task RetireAsync(IWaveIn source)
    {
        source.DataAvailable -= Write;
        source.RecordingStopped -= OnStopped;
        TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        source.RecordingStopped += (_, _) => released.TrySetResult();
        try
        {
            source.StopRecording();
            await released.Task.WaitAsync(TimeSpan.FromSeconds(4));
        }
        catch (Exception ex) { warning("旧麦克风停止失败。" + ex.Message); }
        finally { source.Dispose(); }
    }

    private void Enqueue(byte[] data)
    {
        if (audio.Writer.TryWrite(data)) return;
        decoding = false;
        audio.Writer.TryComplete();
        warning("转写落后超过一分钟，已转为仅录音，结束后可重新转写。");
    }

    private void Write(object? sender, WaveInEventArgs e)
    {
        try
        {
            lock (sync)
            {
                if (closed || !ReferenceEquals(sender, input) || e.BufferSpan.IsEmpty) return;
                var data = e.BufferSpan;
                writer.Write(data);
                long total = Interlocked.Add(ref bytes, data.Length);
                if (total % 64000 < data.Length) writer.Flush();
                int peak = 0;
                foreach (short sample in MemoryMarshal.Cast<byte, short>(data))
                    peak = Math.Max(peak, Math.Abs((int)sample));
                Volatile.Write(ref level, peak / 32768f);
                if (decoding) Enqueue(data.ToArray());
            }
        }
        catch (Exception ex)
        {
            if (stopped.TrySetResult()) warning("录音文件写入失败。" + ex.Message);
        }
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref stopping, 1) == 0)
        {
            try
            {
                if (input is not null)
                {
                    input.StopRecording();
                    await Completion.WaitAsync(TimeSpan.FromSeconds(4));
                }
            }
            catch (TimeoutException) { warning("麦克风停止超时，请检查最后一段录音。"); }
            finally { Dispose(); }
        }
        await decoder;
        await Task.WhenAll(releasing);
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (closed) return;
            closed = true;
        }
        audio.Writer.TryComplete();
        try { input?.Dispose(); }
        finally
        {
            stopped.TrySetResult();
            writer.Dispose();
        }
    }
}
