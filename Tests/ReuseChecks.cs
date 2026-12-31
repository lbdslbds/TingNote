using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.Wave;
using TingNote.Core;
using static TingNote.Core.ReuseSpectrum;

internal static class ReuseChecks
{
    private sealed class Filter(string device, bool fail = false) : IReuseWorker
    {
        public string Device => device;
        public void Dispose() { }
        public void Enhance(short[] input, short[] output)
        {
            if (fail) { output[0] = -123; throw new IOException("模拟推理中断"); }
            for (int i = 0; i < input.Length; i++) output[i] = (short)(input[i] / 2);
        }
    }

    private sealed class SlowFilter(ManualResetEventSlim resume) : IReuseWorker
    {
        public string Device => "NPU";
        public void Dispose() { }
        public void Enhance(short[] input, short[] output)
        {
            resume.Wait(TimeSpan.FromSeconds(4));
            Array.Fill(output, (short)107);
        }
    }

    private static void Spectrum(Action<bool, string> check)
    {
        var spectrum = new ReuseSpectrum();
        var pcm = new short[Samples];
        var random = new Random(42);
        for (int i = 0; i < Samples; i++) pcm[i] = (short)random.Next(-10000, 10000);
        float[] stft = new float[Height * Width * 2];
        spectrum.Analyze(pcm, stft);
        var mag = new float[Rows * 4 * Columns * 2];
        var x = new float[mag.Length];
        var y = new float[mag.Length];
        for (int t = 0; t < Height - 2; t++)
            for (int f = 0; f < Width - 2; f++)
            {
                int src = t * Width + f, dest = t * Columns * 2 + f;
                mag[dest] = stft[src];
                (y[dest], x[dest]) = MathF.SinCos(stft[src + Width * Height]);
            }
        var restored = new short[Samples];
        spectrum.Synthesize(mag, x, y, restored);
        check(pcm.Zip(restored).All(pair => Math.Abs(pair.First - pair.Second) <= 1),
            "RE-USE 16 kHz 频谱正逆变换、对称填充和首尾幅度");
        mag[5] = float.NaN;
        try { spectrum.Synthesize(mag, x, y, restored); throw new Exception("未拒绝异常频谱"); }
        catch (InferenceException) { check(true, "拒绝异常频谱"); }
    }

    private static short[] Read(string path)
    {
        using var file = new WaveFileReader(path);
        short[] data = new short[file.Length / 2];
        file.ReadExactly(MemoryMarshal.AsBytes(data.AsSpan()));
        return data;
    }

    internal static async Task Offline(Library library, Action<bool, string> check)
    {
        Spectrum(check);
        var store = library.Reuse;
        check(!store.Installed && !new Preferences().NoiseReduction, "降噪默认关闭，不自动下载");
        var source = Directory.CreateDirectory(Path.Combine(library.Root, "invalid")).FullName;
        using (var file = File.Create(Path.Combine(source, ReuseStore.Weights))) file.SetLength(38592940);
        try { await store.InstallAsync(source, null, default); throw new Exception("接受了错误权重"); }
        catch (InvalidDataException) { check(!store.Installed, "拒绝大小正确但校验值错误的 RE-USE 权重"); }
        string path = library.Audio(new Note());
        List<string> warnings = [];
        List<InferenceDevice> order = [];
        var first = new TestInput();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var session = new Capture(path, warnings.Add, first, (d, token) =>
        {
            order.Add(d);
            if (d == InferenceDevice.NPU) throw new IOException("不可用");
            return new Filter(d.ToString(), d == InferenceDevice.GPU);
        }, s => { if (s.Label == "GPU") ready.TrySetResult(); }))
        {
            session.Start(null, _ => { });
            first.FeedSamples([777]);
            session.SetNoiseReduction(true);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            first.FeedSamples(Enumerable.Repeat((short)800, Samples + Stride + 37).ToArray());
            session.SetNoiseReduction(false);
            first.FeedSamples([901, 902]);
            session.Pause();
            session.SetNoiseReduction(true);
            var second = new TestInput();
            session.Resume(second);
            second.FeedSamples([300, -300]);
            var third = new TestInput();
            session.Switch(third);
            third.FeedSamples(Enumerable.Repeat((short)-600, Samples).ToArray());
            session.Pause();
            await session.StopAsync();
            check(order.SequenceEqual([InferenceDevice.NPU, InferenceDevice.GPU, InferenceDevice.CPU]) &&
                warnings.Count == 0, "降噪 NPU 初始化失败、GPU 推理中断，CPU 重试同一窗口");
            var result = Read(path);
            check(result.SequenceEqual(new short[] { 777 }.Concat(Enumerable.Repeat((short)400, Samples + Stride + 37))
                .Concat(new short[] { 901, 902, 150, -150 }).Concat(Enumerable.Repeat((short)-300, Samples))) &&
                session.Seconds == result.Length / 16000d,
                "热切换、重叠段、换麦、暂停结束与短尾段均无漏样、重复或越界降噪");
        }

        var disabled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var input = new TestInput();
        using (var capture = new Capture(path, warnings.Add, input,
            (device, _) => new Filter(device.ToString(), true), s =>
            {
                if (s.Label == "NPU") ready.TrySetResult();
                if (!s.Enabled) disabled.TrySetResult();
            }))
        {
            ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            capture.Start(null, _ => { });
            capture.SetNoiseReduction(true);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            input.FeedSamples(Enumerable.Repeat((short)888, Samples + 236).ToArray());
            await disabled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            input.FeedSamples([-3000]);
            await capture.StopAsync();
            check(warnings.Count == 1 && Read(path).SequenceEqual(Enumerable.Repeat((short)888, Samples + 236).Append((short)-3000)),
                "降噪设备全部失败时保留原声和未提交尾段，录音继续");
        }

        var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        input = new TestInput();
        using (var capture = new Capture(path, warnings.Add, input, (device, token) =>
        {
            loading.TrySetResult();
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
            token.ThrowIfCancellationRequested();
            return new Filter(device.ToString());
        }, null))
        {
            capture.Start(null, _ => { });
            capture.SetNoiseReduction(true);
            await loading.Task.WaitAsync(TimeSpan.FromSeconds(5));
            input.FeedSamples([400, -800]);
            capture.SetNoiseReduction(false);
            input.FeedSamples([711]);
            await capture.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
            check(Read(path).SequenceEqual(new short[] { 400, -800, 711 }), "编译期间保留原声，随时关闭并结束录音");
        }
        using var warm = new ManualResetEventSlim();
        input = new TestInput();
        using (var capture = new Capture(path, warnings.Add, input, (_, token) =>
        {
            warm.Wait(TimeSpan.FromSeconds(4), token);
            return new Filter("NPU");
        }, null))
        {
            capture.SetNoiseReduction(true);
            capture.Start(null, _ => { });
            input.FeedSamples(Enumerable.Repeat((short)714, Samples + 100).ToArray());
            warm.Set();
            await capture.StopAsync();
            check(Read(path).SequenceEqual(Enumerable.Repeat((short)357, Samples + 100)),
                "短暂加载期间缓存起始语音，首次推理涵盖首尾");
        }
        using var resume = new ManualResetEventSlim();
        ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        input = new TestInput();
        warnings.Clear();
        using (var capture = new Capture(path, warnings.Add, input, (_, _) => new SlowFilter(resume),
            s => { if (s.Label == "NPU") ready.TrySetResult(); }))
        {
            capture.Start(null, _ => { });
            capture.SetNoiseReduction(true);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var backlog = Enumerable.Repeat((short)666, Samples + 10 * Stride).ToArray();
            input.FeedSamples(backlog);
            capture.SetNoiseReduction(false);
            input.FeedSamples([1000, -900]);
            resume.Set();
            await capture.StopAsync();
            check(warnings.Count == 1 && Read(path).SequenceEqual(backlog.Concat(new short[] { 1000, -900 })),
                "降噪积压时按顺序保留原声，晚到的输出不会重复写入");
        }
        File.Delete(path);
    }

    internal static async Task Live(Library library, string directory, string asr, string wav, Action<bool, string> check)
    {
        var store = library.Reuse;
        await store.InstallAsync(directory, null, default);
        check(store.Installed, "RE-USE 正式权重本地导入与校验");
        var plan = Task.FromResult(new Acceleration(InferenceDevice.NPU, "本机联测")
            { Backup = new(InferenceDevice.GPU, "GPU") });
        var input = new TestInput();
        var signal = Read(wav);
        var lead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var warnings = new List<string>();
        var live = new List<Recognition>();
        string path = library.Audio(new Note());
        using var capture = new Capture(path, message => { warnings.Add(message); Console.WriteLine(message); }, input,
            store, state =>
            {
                Console.WriteLine($"RE-USE {state.Label} {state.Detail}");
                if (state.Enabled && state.Label.Contains("PU")) lead.TrySetResult();
            });
        capture.Start(asr, live.Add, plan, device => Console.WriteLine($"ASR {device.Label}"));
        capture.SetNoiseReduction(true);
        await lead.Task.WaitAsync(TimeSpan.FromSeconds(120));
        const int interval = 1280;
        int off = signal.Length / 3 / interval * interval;
        int on = 2 * off;
        for (int pos = 0; pos < signal.Length; pos += interval)
        {
            if (pos == off) capture.SetNoiseReduction(false);
            if (pos == on) capture.SetNoiseReduction(true);
            input.FeedSamples(signal.AsSpan(pos, Math.Min(interval, signal.Length - pos)).ToArray());
            await Task.Delay(80);
        }
        await capture.StopAsync();
        var saved = Read(path);
        check(warnings.Count == 0 && saved.Length == signal.Length &&
            !saved.AsSpan(0, off).SequenceEqual(signal.AsSpan(0, off)) &&
            saved.AsSpan(off, on - off).SequenceEqual(signal.AsSpan(off, on - off)) &&
            !saved.AsSpan(on).SequenceEqual(signal.AsSpan(on)), "真实 RE-USE 录音中途关闭再开启，关闭段逐样本一致");
        List<Recognition> replay = [];
        StreamingAsr.Transcribe(asr, path, replay.Add, default, plan);
        static string Text(List<Recognition> events) => string.Concat(events.Where(x => x.Final).Select(x => x.Sentence.Text));
        check(Text(live).Length > 0 && Text(live) == Text(replay), "实时转写与保存后的 WAV 回放转写一致 " + Text(live));
    }

    internal static void Local(string directory, string deviceName, string wav, Action<bool, string> check)
    {
        var target = Enum.Parse<InferenceDevice>(deviceName);
        string cache = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(directory))!, "ReuseCache");
        var watch = Stopwatch.StartNew();
        using var session = new ReuseWorker(directory, cache, target, default);
        Console.WriteLine($"{session.Device} ready {watch.Elapsed.TotalSeconds:F2}s");
        using var reader = new WaveFileReader(wav);
        if (reader.WaveFormat is not { Channels: 1, SampleRate: 16000, BitsPerSample: 16 } || reader.Length < 2 * Samples)
            throw new ArgumentException("需要至少 460 ms 的单声道 16 kHz PCM16 语音");
        var input = new short[Samples];
        var output = new short[Samples];
        var random = new Random(100);
        double signal = 0, before = 0, after = 0, energy = 0;
        List<double> latency = [];
        while (reader.Position + Samples * 2 <= reader.Length)
        {
            reader.ReadExactly(MemoryMarshal.AsBytes(input.AsSpan()));
            var noisy = input.Select(x => (short)Math.Clamp(x + random.Next(-1000, 1001), -32768, 32767)).ToArray();
            watch.Restart();
            session.Enhance(noisy, output);
            latency.Add(watch.Elapsed.TotalMilliseconds);
            for (int i = 0; i < Samples; i++)
            {
                signal += (double)input[i] * input[i];
                energy += (double)output[i] * output[i];
                before += Math.Pow(input[i] - noisy[i], 2);
                after += Math.Pow(input[i] - output[i], 2);
            }
        }
        Console.WriteLine($"windows={latency.Count} mean={latency.Average():F0}ms max={latency.Max():F0}ms " +
            $"input SNR={10 * Math.Log10(signal / before):F2}dB enhanced SNR={10 * Math.Log10(signal / after):F2}dB");
        check(energy > 0 && energy < signal * 4 && after != before, $"RE-USE {session.Device} 输出非静音、非直通");
    }
}
