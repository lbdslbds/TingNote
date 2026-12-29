using System.Runtime.InteropServices;
using System.Threading.Channels;
using NAudio.Wave;

namespace TingNote.Core;

// File writes are independent of the decoder. A slow model cannot stall the microphone.
public sealed class Capture : IDisposable
{
    private readonly IWaveIn input;
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<byte[]> audio = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(750)
        { SingleReader = true, SingleWriter = true });
    private readonly WaveFileWriter writer;
    private readonly Action<string> warning;
    private readonly object sync = new();
    private Task decoder = Task.CompletedTask;
    private long bytes;
    private float level;
    private volatile bool decoding;
    private bool closed;
    private int stopping;

    public double Seconds => Interlocked.Read(ref bytes) / 32000d;
    public float Level => Volatile.Read(ref level);
    public Task Completion => stopped.Task;

    public Capture(string path, Action<string> warning, IWaveIn? source = null)
    {
        this.warning = warning;
        input = source ?? new WaveIn
        {
            DeviceNumber = -1, WaveFormat = new WaveFormat(StreamingAsr.Rate, 16, 1),
            NumberOfBuffers = 5, BufferMilliseconds = 80
        };
        try { writer = new WaveFileWriter(path, input.WaveFormat); }
        catch { input.Dispose(); throw; }
        input.DataAvailable += Write;
        input.RecordingStopped += (_, e) =>
        {
            if (e.Exception is not null) warning("麦克风中断，已保留收到的声音。" + e.Exception.Message);
            stopped.TrySetResult();
        };
    }

    public void Start(string? folder, Action<Recognition> emit)
    {
        decoding = folder is not null;
        input.StartRecording();
        if (folder is not null)
        {
            decoder = Task.Run(async () =>
            {
                try
                {
                    using var engine = new StreamingAsr(folder, emit);
                    await foreach (var chunk in audio.Reader.ReadAllAsync()) engine.Accept(chunk);
                    engine.Finish();
                }
                catch (Exception ex) { warning("实时转写中断，录音继续。可稍后重新转写。" + ex.Message); }
                finally { decoding = false; }
            });
        }
    }

    private void Write(object? sender, WaveInEventArgs e)
    {
        try
        {
            lock (sync)
            {
                if (closed) return;
                var data = e.BufferSpan;
                writer.Write(data);
                long total = Interlocked.Add(ref bytes, data.Length);
                if (total % 64000 < data.Length) writer.Flush();
                int peak = 0;
                foreach (short sample in MemoryMarshal.Cast<byte, short>(data))
                    peak = Math.Max(peak, Math.Abs((int)sample));
                Volatile.Write(ref level, peak / 32768f);
                if (decoding && !audio.Writer.TryWrite(data.ToArray()))
                {
                    decoding = false;
                    audio.Writer.TryComplete();
                    warning("转写落后超过一分钟，已转为仅录音，结束后可重新转写。");
                }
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
                input.StopRecording();
                await Completion.WaitAsync(TimeSpan.FromSeconds(4));
            }
            catch (TimeoutException) { warning("麦克风停止超时，请检查最后一段录音。"); }
            finally { Dispose(); }
        }
        await decoder;
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (closed) return;
            closed = true;
        }
        audio.Writer.TryComplete();
        try { input.Dispose(); }
        finally
        {
            stopped.TrySetResult();
            writer.Dispose();
        }
    }
}
