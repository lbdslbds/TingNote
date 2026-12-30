using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.Wave;
using TingNote.Core;
using static TingNote.Core.InferenceDevice;

internal static class DeviceChecks
{
    internal static void Offline(Action<bool, string> check)
    {
        foreach (var (npu, gpu, preferred) in new[] { (true, true, NPU), (false, true, GPU),
                     (true, false, NPU), (false, false, CPU) })
        {
            List<InferenceDevice> probes = [];
            var plan = ModelStore.PrepareDevices(_ => false, _ => throw new InvalidOperationException(), device =>
            {
                probes.Add(device);
                if (!(device == NPU ? npu : gpu)) throw new InferenceException("设备自检失败");
            });
            var backup = plan.Backup;
            check(probes.SequenceEqual([NPU, GPU]) && plan.Device == preferred &&
                (npu ? backup?.Device == (gpu ? GPU : CPU) : backup is null),
                $"预编译和自检 NPU={npu} GPU={gpu}，首选 {preferred}");
        }

        List<InferenceDevice> queries = [], builds = [];
        var cached = ModelStore.PrepareDevices(_ => true, queries.Add, builds.Add);
        check(cached.Device == NPU && cached.Backup?.Device == GPU && queries.SequenceEqual([NPU]) && builds.Count == 0,
            "已缓存时只查询首选设备，不加载或预编译任何模型");
        var missing = ModelStore.PrepareDevices(d => d == NPU, queries.Add, builds.Add);
        check(missing.Device == NPU && builds.SequenceEqual([GPU]), "只为缺少缓存的设备编译");

        List<InferenceDevice> attempts = [];
        using (var init = new StreamingAsr((selected, offset) =>
        {
            attempts.Add(selected.Device);
            if (selected.Device != CPU) throw new InferenceException("初始化失败");
            return new TestBackend(offset);
        }, null, null))
            check(attempts.SequenceEqual([NPU, GPU, CPU]), "两个加速设备初始化失败后选择 CPU");

        List<Acceleration> switches = [];
        var primary = new TestBackend(0);
        var secondary = new TestBackend(3);
        var last = new TestBackend(5);
        primary.OnAccept = () =>
        {
            if (primary.Input.Count < 6) return;
            primary.CommittedSamples = 3;
            throw new InferenceException("第一次中断");
        };
        secondary.OnAccept = () =>
        {
            secondary.CommittedSamples = 5;
            throw new InferenceException("重放时中断");
        };
        List<long> offsets = [];
        bool overlapped = false;
        using (var engine = new StreamingAsr((selected, offset) =>
        {
            if (selected.Device == GPU && !primary.Disposed || selected.Device == CPU && !secondary.Disposed)
                overlapped = true;
            offsets.Add(offset);
            return selected.Device switch { NPU => primary, GPU => secondary, _ => last };
        }, Task.FromResult(cached), switches.Add))
        {
            check(offsets.Count == 1 && switches.Single().Device == NPU, "转写开始只加载 NPU");
            engine.Accept(Pcm(1, 2, 3, 4));
            engine.Accept(Pcm(5, 6, 7, 8));
            engine.Accept(Pcm(9, 10));
            engine.Finish();
            check(!overlapped && last.Disposed, "加载新模型前先释放上一设备，转写结束立即释放最后一个模型");
            check(switches.Select(s => s.Device).SequenceEqual([NPU, GPU, CPU]) &&
                offsets.SequenceEqual([0L, 3L, 5L]) && primary.Disposed && secondary.Disposed &&
                secondary.Input.SequenceEqual(new short[] { 4, 5, 6, 7, 8 }) &&
                last.Input.SequenceEqual(new short[] { 6, 7, 8, 9, 10 }) && last.Finished &&
                switches[^1].Detail.Contains("第一次中断") && switches[^1].Detail.Contains("重放时中断"),
                "推理和重放连续失败时仅重放未提交的样本，保留两次故障原因");
        }

        foreach (bool pause in new[] { true, false })
        {
            var cpu = new TestBackend(0);
            switches.Clear();
            using var engine = new StreamingAsr((selected, offset) => selected.Device == CPU ? cpu :
                new TestBackend(offset) { FailFlush = true }, null, switches.Add);
            engine.Accept(Pcm(1, 2, 3));
            if (pause) { engine.Break(); engine.Accept(Pcm(4)); }
            engine.Finish();
            check(switches.Select(s => s.Device).SequenceEqual([NPU, GPU, CPU]) &&
                cpu.Input.SequenceEqual(pause ? new short[] { 1, 2, 3, 4 } : new short[] { 1, 2, 3 }) &&
                cpu.Finished && cpu.Broken == pause, $"{(pause ? "暂停" : "结束")}时设备异常仍提交尾句");
        }

        var warming = new TaskCompletionSource<Acceleration>();
        var temporary = new TestBackend(0);
        switches.Clear();
        using (var engine = new StreamingAsr((selected, offset) =>
        {
            if (selected.Device == CPU) return temporary;
            overlapped = !temporary.Disposed;
            return new TestBackend(offset);
        }, warming.Task, switches.Add))
        {
            engine.Accept(Pcm(1, 2));
            warming.SetResult(new(GPU, ""));
            engine.Accept(Pcm(3));
            engine.Break();
            check(switches.Select(s => s.Device).SequenceEqual([CPU, GPU]) && !overlapped && temporary.Disposed &&
                temporary.Input.SequenceEqual(new short[] { 1, 2, 3 }), "临时 CPU 在暂停时先释放，随后才加载 GPU");
        }
    }

    private static byte[] Pcm(params short[] input) => MemoryMarshal.AsBytes(input.AsSpan()).ToArray();

    private sealed class TestBackend(long offset) : ITransducer
    {
        public long CommittedSamples { get; set; } = offset;
        public List<short> Input { get; } = [];
        public Action? OnAccept { get; set; }
        public bool FailFlush { get; init; }
        public bool Broken, Finished, Disposed;
        public void Accept(ReadOnlySpan<short> input) { Input.AddRange(input); OnAccept?.Invoke(); }
        public void Break() { if (FailFlush) throw new InferenceException("暂停失败"); Broken = true; }
        public void Finish() { if (FailFlush) throw new InferenceException("结束失败"); Finished = true; }
        public void Dispose() => Disposed = true;
    }

    // Optional hardware test. Interrupt the second utterance on each accelerator,
    // leaving its actual decoder and the next backend to process real audio.
    internal static async Task WithAudio(string directory, string path, Action<bool, string> check)
    {
        using var process = Process.GetCurrentProcess();
        void Memory(string stage)
        {
            process.Refresh();
            Console.WriteLine($"{stage} private={process.PrivateMemorySize64 / 1048576d:F1}MiB working={process.WorkingSet64 / 1048576d:F1}MiB managed={GC.GetTotalMemory(false)/1048576d:F1}MiB");
        }
        var store = new ModelStore(Path.GetDirectoryName(directory)!);
        Memory("start");
        var preparation = store.PrepareAsync(directory);
        var primary = await preparation;
        Memory("idle");
        check(primary.Device == NPU && primary.Backup?.Device == GPU && OpenVino.HasDiskCache(NPU) && OpenVino.HasDiskCache(GPU),
            $"NPU 和 GPU 均有磁盘缓存。{primary.Detail}{primary.Backup?.Detail}");
        using var reader = new WaveFileReader(path);
        var audio = new byte[reader.Length];
        reader.ReadExactly(audio);
        List<Recognition> results = [];
        List<InferenceDevice> devices = [];
        var open = StreamingAsr.Factory(directory, results.Add);
        using var workers = new WorkerMeasurements();
        using var engine = new StreamingAsr((plan, offset) =>
        {
            Memory($"before {plan.Device}");
            check(workers.Released, $"加载 {plan.Device} 前已释放上一进程");
            var watch = Stopwatch.StartNew();
            var actual = (DeviceWorker)open(plan, offset);
            workers.Track(actual.ProcessId);
            process.Refresh();
            Console.WriteLine($"{plan.Device} offset={offset} init={watch.ElapsedMilliseconds}ms totalPrivate={(process.PrivateMemorySize64 + workers.PrivateBytes) / 1048576d:F1}MiB");
            return plan.Device == CPU ? actual : new DisconnectAfterPause(actual, workers.Current);
        }, preparation, status => devices.Add(status.Device));
        for (int i = 0; i < 3; i++)
        {
            results.Clear();
            engine.Accept(audio);
            if (i < 2) engine.Break();
            else engine.Finish();
            var lines = results.Where(r => r.Final).Select(r => r.Sentence).ToList();
            var duration = reader.TotalTime.TotalSeconds;
            check(lines.Count == 1 && lines[0].Time >= i * duration && lines[0].Time < (i + 1) * duration &&
                lines[0].Text.Length > 0, $"{devices[^1]} 第 {i + 1} 句 {string.Join(" ", lines.Select(s => s.Text))}");
        }
        Memory("finished");
        check(workers.Released, "结束时已释放最后一个设备进程");
        check(devices.SequenceEqual([NPU, GPU, CPU]), "实机 NPU → GPU → CPU，时间连续，定稿无重复");
    }

    internal sealed class WorkerMeasurements : IDisposable
    {
        private Process? previous;
        public Process Current => previous ?? throw new InvalidOperationException("没有推理进程。");
        public bool Released => previous is null || previous.HasExited;
        public long PrivateBytes => previous?.PrivateMemorySize64 ?? 0;
        public void Track(int id)
        {
            previous?.Dispose();
            previous = Process.GetProcessById(id);
        }
        public void Dispose() => previous?.Dispose();
    }

    private sealed class DisconnectAfterPause(ITransducer inner, Process worker) : ITransducer
    {
        private int? remaining;
        public long CommittedSamples => inner.CommittedSamples;
        public void Accept(ReadOnlySpan<short> input)
        {
            if ((remaining -= input.Length) <= 0)
            {
                // Terminate only the worker created by this test. Exercise
                // the real broken-pipe path rather than throwing in the parent.
                worker.Kill();
                worker.WaitForExit();
                remaining = null;
            }
            inner.Accept(input);
        }
        public void Break() { inner.Break(); remaining = StreamingAsr.Rate; }
        public void Finish() => inner.Finish();
        public void Dispose() => inner.Dispose();
    }
}
