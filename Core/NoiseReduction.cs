using System.Runtime.InteropServices;
using static TingNote.Core.ReuseSpectrum;

namespace TingNote.Core;

public sealed record NoiseStatus(bool Enabled, string Label, string Detail);

// One ordered queue for wet windows, dry PCM and ASR boundaries. A callback
// only copies samples. All native work and process startup are off-thread.
// A window stays at the head until a complete reply is available so even
// a stalled worker can be bypassed without losing or duplicating samples.
internal sealed class NoiseReduction(
    Func<InferenceDevice, CancellationToken, IReuseWorker> open,
    Action<ReadOnlySpan<byte>> commit, Action<string> warning, Action<NoiseStatus>? status) : IDisposable
{
    private sealed record Packet(short[] Data, int Count, bool Enhance, bool Final);
    private static readonly InferenceDevice[] Order = [InferenceDevice.NPU, InferenceDevice.GPU, InferenceDevice.CPU];
    private readonly object gate = new();
    private readonly Queue<Packet> queue = new();
    private readonly CancellationTokenSource cancel = new();
    private readonly List<string> failures = [];
    private IReuseWorker? worker;
    private Task loading = Task.CompletedTask, processing = Task.CompletedTask;
    private int next, filled, queued;
    private short[] window = new short[Samples];
    private short[]? previous;
    private bool enabled, closing, disposed, ready, opening, bypass, warned;

    internal void SetEnabled(bool value)
    {
        lock (gate)
        {
            if (closing || enabled == value) return;
            enabled = value;
            if (!enabled)
            {
                if (ready) FlushWindow();
                else DrainRaw();
            }
            else if (!ready && !opening)
            {
                opening = true;
                bypass = false;
                next = 0;
                failures.Clear();
                loading = Task.Run(() => SelectWorker(null));
            }
            Report();
        }
    }

    private void Report()
    {
        if (closing) return;
        string label = !enabled ? "已关闭" : !ready ? (bypass ? "加载中 · 原声" : "正在加载")
            : opening ? "切换设备中" : worker!.Device;
        status?.Invoke(new(enabled, label, string.Join("\n", failures)));
    }

    private void SelectWorker(Exception? error)
    {
        if (error != null)
        {
            lock (gate)
            {
                opening = true;
                failures.Add($"{worker!.Device} · {error.Message}");
                Report();
            }
            worker.Dispose();
            worker = null;
        }
        while (!cancel.IsCancellationRequested && next < Order.Length)
        {
            var device = Order[next++];
            try
            {
                var candidate = open(device, cancel.Token);
                lock (gate)
                {
                    worker = candidate;
                    ready = true;
                    opening = false;
                    bypass = false;
                    if (queue.Count > 0 && processing.IsCompleted) processing = Task.Run(Process);
                    Report();
                }
                return;
            }
            catch (Exception ex)
            {
                lock (gate) failures.Add($"{device} · {ex.Message}");
            }
        }
        lock (gate)
        {
            opening = false;
            ready = enabled = false;
            if (!cancel.IsCancellationRequested)
            {
                warning("RE-USE 降噪不可用，已保留原声。" + string.Join(" ", failures));
                Report();
            }
            DrainRaw();
        }
    }

    internal void Write(ReadOnlySpan<byte> pcm)
    {
        lock (gate)
        {
            var data = MemoryMarshal.Cast<byte, short>(pcm);
            // A warm cache usually opens within a second. Retain the first
            // words in that case, but never block capture on cold compilation.
            if (!ready && enabled && !bypass && queued + filled + data.Length > StreamingAsr.Rate * 2)
            {
                bypass = true;
                DrainRaw();
                Report();
            }
            if (!enabled || bypass)
            {
                FlushWindow();
                if (queue.Count == 0) commit(pcm);
                else Enqueue(new(data.ToArray(), data.Length, false, true));
                return;
            }
            while (!data.IsEmpty)
            {
                int n = Math.Min(Samples - filled, data.Length);
                data[..n].CopyTo(window.AsSpan(filled));
                filled += n;
                data = data[n..];
                if (filled < Samples) return;
                var full = window;
                window = new short[Samples];
                full.AsSpan(Stride).CopyTo(window);
                filled = Overlap;
                Enqueue(new(full, Stride, true, false));
            }
        }
    }

    // An empty packet cuts the recognizer only for pause/microphone changes.
    // An ordinary on/off transition must not prematurely finalize a sentence.
    internal void Break()
    {
        lock (gate)
        {
            FlushWindow();
            if (queue.Count == 0) commit([]);
            else Enqueue(new([], 0, false, true));
        }
    }

    private void FlushWindow()
    {
        if (filled == 0) return;
        var tail = new Packet(window, filled, true, true);
        window = new short[Samples];
        filled = 0;
        Enqueue(tail);
    }

    private void Enqueue(Packet packet)
    {
        queue.Enqueue(packet);
        queued += packet.Count;
        if (queued > StreamingAsr.Rate * 4 || queue.Count > 64)
        {
            // Invalidate the in-flight reply before writing any later audio.
            DrainRaw();
            if (!warned) warning("降噪处理落后，积压的音频已保留原声。可关闭降噪以降低设备负载。");
            warned = true;
        }
        else if (ready && queue.Count == 1 && processing.IsCompleted) processing = Task.Run(Process);
    }

    private void Process()
    {
        while (true)
        {
            Packet packet;
            short[]? overlap;
            lock (gate)
            {
                if (!ready || queue.Count == 0) { processing = Task.CompletedTask; return; }
                packet = queue.Peek();
                overlap = previous;
            }
            var output = packet.Data;
            if (packet.Enhance)
            {
                if (packet.Final && packet.Count == Overlap && overlap != null)
                    output = overlap;
                else
                {
                    output = new short[Samples];
                    try { worker!.Enhance(packet.Data, output); }
                    catch (Exception ex)
                    {
                        // The head remains queued for retry on the next
                        // device unless the recorder already bypassed it.
                        SelectWorker(ex);
                        continue;
                    }
                    if (overlap != null)
                        for (int i = 0; i < Overlap; i++)
                        {
                            double weight = .5 - .5 * Math.Cos(Math.PI * i / (Overlap - 1));
                            output[i] = (short)Math.Round(overlap[i] + weight * (output[i] - overlap[i]));
                        }
                }
            }
            lock (gate)
            {
                if (!queue.TryPeek(out var current) || !ReferenceEquals(packet, current)) continue;
                queue.Dequeue();
                queued -= packet.Count;
                previous = packet.Final ? null : output[Stride..];
                commit(MemoryMarshal.AsBytes(output.AsSpan(0, packet.Count)));
            }
        }
    }

    private void DrainRaw()
    {
        while (queue.TryDequeue(out var pending))
            commit(MemoryMarshal.AsBytes(pending.Data.AsSpan(0, pending.Count)));
        if (filled > 0) commit(MemoryMarshal.AsBytes(window.AsSpan(0, filled)));
        previous = null;
        queued = filled = 0;
        Array.Clear(window);
    }

    internal async Task FinishAsync()
    {
        bool waitForStartup;
        lock (gate)
        {
            closing = true;
            FlushWindow();
            waitForStartup = !ready && queue.Count > 0;
            if (!ready && queue.Count == 0) cancel.Cancel();
        }
        if (waitForStartup)
        {
            try { await loading.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                warning("降噪尚未就绪，已保留原声。");
                cancel.Cancel();
            }
        }
        Task done;
        lock (gate) done = Task.WhenAll(loading, processing);
        try { await done.WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            warning("等待降噪超时，最后未处理的音频已保留原声。");
            cancel.Cancel();
            await done.ConfigureAwait(false);
        }
        if (worker != null)
        {
            await Task.Run(worker.Dispose).ConfigureAwait(false);
            worker = null;
        }
    }

    public void Dispose()
    {
        Task done;
        lock (gate)
        {
            if (disposed) return;
            disposed = closing = true;
            DrainRaw();
            done = Task.WhenAll(loading, processing);
        }
        if (!done.IsCompleted) cancel.Cancel();
        _ = done.ContinueWith(_ =>
        {
            worker?.Dispose();
            cancel.Dispose();
        }, TaskScheduler.Default);
    }
}
