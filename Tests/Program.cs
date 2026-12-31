using TingNote.Core;
using TingNote;
using NAudio.Wave;

if (StreamingAsr.TryRunWorker(args)) return;

static void Check(bool passed, string name)
{
    if (!passed) throw new InvalidOperationException(name);
    Console.WriteLine("PASS " + name);
}

var root = Path.Combine(Path.GetTempPath(), "TingNoteTests-" + Guid.NewGuid().ToString("N"));
if (args is ["--check-reuse-live", var reuseFolder, var asrFolder, var speech])
{
    var sandbox = new Library(root);
    try { await ReuseChecks.Live(sandbox, reuseFolder, asrFolder, speech, Check); }
    finally
    {
        // OpenVINO marks cached blobs read-only on Windows.
        if (Directory.Exists(sandbox.Reuse.Cache))
            foreach (var blob in Directory.EnumerateFiles(sandbox.Reuse.Cache, "*.blob", SearchOption.AllDirectories))
                File.SetAttributes(blob, FileAttributes.Normal);
        Directory.Delete(root, true);
    }
    return;
}
if (args is ["--check-reuse", var weights, var deviceName, var wavPath])
{
    ReuseChecks.Local(weights, deviceName, wavPath, Check);
    return;
}
if (args is ["--check-horizon", var horizon, ..])
{
    HorizonChecks.Run(Path.GetFullPath(horizon), args[2..], Check);
    return;
}
if (args is ["--check-failover", var failoverFolder, var sampleFile])
{
    await DeviceChecks.WithAudio(Path.GetFullPath(failoverFolder), sampleFile, Check);
    return;
}
if (args is ["--check-npu" or "--check-gpu", var modelDirectory, ..])
{
    var target = args[0] == "--check-npu" ? InferenceDevice.NPU : InferenceDevice.GPU;
    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    List<Recognition> updates = [];
    Acceleration? backend = null;
    var plan = Task.FromResult(new Acceleration(target, $"验证 {target} 编码器。"));
    using var engine = new StreamingAsr(modelDirectory, updates.Add, plan, x => backend = x);
    Check(backend?.Device == target, $"{target} 自检 ({elapsed.Elapsed.TotalSeconds:F1}s) {backend?.Detail}");
    foreach (string path in args.Skip(2))
    {
        using var reader = new WaveFileReader(path);
        var data = new byte[2560];
        int size;
        updates.Clear();
        while ((size = reader.Read(data, 0, data.Length)) > 0)
            engine.Accept(data.AsSpan(0, size));
        engine.Break();
        string text = string.Join(" ", updates.Where(x => x.Final).Select(x => x.Sentence.Text));
        Check(backend?.Device == target && updates.Any(x => !x.Final) && text.Length > 0,
            $"{target} {Path.GetFileName(path)} {text}");
    }
    return;
}
if (args is ["--stress-npu" or "--stress-gpu", var folderPath, var samplePath, var count])
{
    var target = args[0] == "--stress-npu" ? InferenceDevice.NPU : InferenceDevice.GPU;
    using var reader = new WaveFileReader(samplePath);
    var audio = new byte[reader.Length + 32000];
    reader.ReadExactly(audio.AsSpan(0, (int)reader.Length));
    using var process = System.Diagnostics.Process.GetCurrentProcess();
    var measurement = System.Diagnostics.Stopwatch.StartNew();
    int finals = 0, partials = 0, repeats = int.Parse(count);
    double last = 0;
    Acceleration? backend = null;
    var open = StreamingAsr.Factory(folderPath, update =>
    {
        if (!update.Final) { partials++; return; }
        if (last > update.Sentence.Time) throw new InvalidDataException("时间戳发生倒退");
        last = update.Sentence.Time;
        finals++;
    });
    using var workers = new DeviceChecks.WorkerMeasurements();
    using var engine = new StreamingAsr((plan, offset) =>
    {
        var worker = (DeviceWorker)open(plan, offset);
        workers.Track(worker.ProcessId);
        return worker;
    }, Task.FromResult(new Acceleration(target, $"验证 {target} 编码器。")), x => backend = x);
    Check(backend?.Device == target, $"连续 {target} 转写 {backend?.Detail}");
    double seconds = audio.Length / 32000d;
    for (int i = 1; i <= repeats; i++)
    {
        engine.Accept(audio);
        if (i == 1 || i % 10 == 0 || i == repeats)
        {
            process.Refresh();
            workers.Current.Refresh();
            var totalPrivate = process.PrivateMemorySize64 + workers.PrivateBytes;
            var totalWorking = process.WorkingSet64 + workers.Current.WorkingSet64;
            Console.WriteLine($"audio={i * seconds:F1}s wall={measurement.Elapsed.TotalSeconds:F1}s finals={finals} partials={partials} totalPrivate={totalPrivate / 1048576d:F1}MiB totalWorking={totalWorking / 1048576d:F1}MiB");
        }
    }
    engine.Finish();
    process.Refresh();
    Check(workers.Released, "长录音结束后已释放推理进程");
    Console.WriteLine($"end finals={finals} private={process.PrivateMemorySize64 / 1048576d:F1}MiB working={process.WorkingSet64 / 1048576d:F1}MiB");
    Check(backend?.Device == target && last > (repeats - 2) * seconds && finals >= repeats * .9, $"{target} 持续出字且尾句完整");
    return;
}
try
{
    var library = new Library(root);
    DeviceChecks.Offline(Check);
    await ReuseChecks.Offline(library, Check);
    var active = new Note();
    library.Save(active);
    var rows = new List<LineItem>();
    var live = new LiveTranscript(active, 75, rows.Add);
    live.Receive(new(new(0, "第一", null), false));
    var firstRow = rows.Single();
    int changes = 0;
    firstRow.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(LineItem.Text)) changes++; };
    live.Receive(new(new(0, "第一句", null), false));
    live.Receive(new(new(0, "第一句", null), false));
    Check(changes == 1 && active.Segments.Count == 0 && ReferenceEquals(firstRow, rows.Single()),
        "同一句临时更新不重建列表项、不重复改写显示文字、不写入定稿");
    live.Receive(new(new(1, "第一句。", .55), true));
    active.Seconds = 3;
    library.Append(active, active.Segments.Single());
    live.Receive(new(new(3, "第二句", null), false));
    Check(rows.Count == 2 && ReferenceEquals(firstRow, rows[0]) && firstRow.Stamp == "00:01" &&
        firstRow.Text == "第一句。" && firstRow.Score.Contains("待核") && changes == 2 &&
        active.Segments.Count == 1, "新句只追加一次，上一句留在原位并保留校正后的时间、文字和分数");
    live.Receive(new(new(3, "第二句", .94), true));
    library.Append(active, active.Segments[1]);
    var savedRow = new LineItem(active.Segments[1], 75);
    var changedProperties = new List<string?>();
    savedRow.PropertyChanged += (_, e) => changedProperties.Add(e.PropertyName);
    savedRow.UpdateThreshold(95);
    savedRow.UpdateThreshold(99);
    Check(savedRow.Score.Contains("待核") && changedProperties.SequenceEqual([nameof(LineItem.Score)]),
        "提高阈值只更新已完成转写的待核标记，标记不变时不重复通知");
    savedRow.UpdateThreshold(94);
    firstRow.UpdateThreshold(50);
    Check(savedRow.Score == "" && changedProperties.Count == 2 && firstRow.Score == "" &&
        firstRow == rows[0] && changes == 2, "降低阈值后原位清除历史转写和刚定稿字幕的待核标记");
    var before = new FileInfo(Path.ChangeExtension(library.Audio(active), ".json")).Length;
    string journal = Path.ChangeExtension(library.Audio(active), ".jsonl");
    long size = new FileInfo(journal).Length;
    var revision = active.Segments[1] with { ReviewedEvent = new EventScore(Kind.CheckIn, 84),
        Activities = new(.6471, .114, .338, .9842) };
    active.Segments[1] = revision;
    library.Append(active, revision, replaceIndex: 1);
    var alert = revision.ReviewedEvent.ToAlert(3, reviewed: true);
    active.Alerts.Add(alert);
    library.Append(active, alert: alert);
    active.Seconds = 5;
    library.Append(active);
    File.AppendAllText(journal, "{\"Seconds\":");
    var recovered = library.LoadNotes().Single();
    Check(recovered.Seconds == 5 && recovered.Segments.SequenceEqual(active.Segments) &&
        recovered.Alerts.SequenceEqual(active.Alerts) && size < new FileInfo(journal).Length &&
        before == new FileInfo(Path.ChangeExtension(library.Audio(active), ".json")).Length,
        "录音只追加新内容，异常中断时恢复完整句、提醒和暂停时间，忽略残缺尾行");
    Check(recovered.Segments[1] is { Confidence: .94, ReviewedEvent.Percent: 84, Activities.Homework: .9842 } &&
        recovered.Alerts.Single().EventConfidence == 84, "复核修订原句并保留独立的转写分数和提醒分数");
    library.Save(active);
    Check(!File.Exists(journal) && library.LoadNotes().Single().Segments.SequenceEqual(active.Segments),
        "结束时一次合并，不重复恢复旧句");
    library.Delete(active);
    for (int i = 0; i < 10000; i++)
    {
        live.Receive(new(new(i + 5, "同一句", .85), false));
        live.Receive(new(new(i + 5, "同一句", .85), true));
    }
    Check(live.PendingFinal is null, "已经定稿不重复补写");
    Check(rows.Count == 10002 && active.Segments.Count == rows.Count && firstRow == rows[0] && changes == 2,
        "一万句只保留每句一行，重复说相同内容仍分别记录，历史行不再刷新");
    Check(Note.Clock(3.7) == "00:03" && Note.Clock(59.99) == "00:59" && Note.Clock(60) == "01:00"
        && Note.Clock(3603.7) == "01:00:03", "播放进度按整秒显示，跨分钟和小时保留正确时间");
    Check(library.LoadPreferences().Theme == AppTheme.System, "默认主题跟随系统");
    var prefs = new Preferences { Groups = ["课程"], Theme = AppTheme.Dark }.WithKey("offline-test-only");
    library.Save(prefs);
    Check(library.LoadPreferences().Theme == AppTheme.Dark, "深色主题持久化");
    Check(library.LoadPreferences().GetKey() == "offline-test-only" &&
        !File.ReadAllText(Path.Combine(root, "settings.json")).Contains("offline-test-only"), "用户级密钥保护");
    Note note = new() { Group = "课程", Segments = [new(61, "Hello 世界", .7)] };
    library.Save(note);
    File.WriteAllText(Path.Combine(library.Recordings, "broken.json"), "{");
    Check(library.LoadNotes().Single().Transcript() == "[01:01] Hello 世界" && library.Skipped == 1, "分组与转写持久化、损坏文件隔离");
    var grouped = GroupTags.Add(GroupTags.Normalize(prefs, [note]), "会议");
    Check(grouped.GroupColors.Values.Distinct().Count() == 2, "为旧分组和新分组分配不同颜色");
    var oldColor = grouped.GroupColors["课程"];
    GroupTags.Choose(grouped.GroupColors, "课程", grouped.GroupColors["会议"]);
    Check(grouped.GroupColors["会议"] == oldColor && grouped.GroupColors["课程"] != oldColor, "选择已占用的颜色会交换两个分组的标签色");
    GroupTags.Choose(grouped.GroupColors, "课程", 0x008BAE);
    grouped = grouped with { MicrophoneId = "test-endpoint" };
    library.Save(grouped);
    Check(library.LoadPreferences() is { MicrophoneId: "test-endpoint" } saved &&
        saved.GroupColors["课程"] == 0x008BAE, "分组颜色和麦克风选择持久化");
    var wav = library.Audio(note);
    File.WriteAllBytes(wav, [1, 2, 3]);
    library.Edit(note, "  星期一  ", "会议");
    Check(library.LoadNotes().Single() is { Title: "星期一", Group: "会议" }, "录音重命名和移组");
    var kept = GroupTags.Normalize(grouped with { Groups = ["课程"] }, []);
    library.SaveGroups(kept, [note]);
    Check(library.LoadPreferences().GroupColors.Count == 1 &&
        library.LoadNotes().Single() is { Group: "", Segments.Count: 1 } && File.ReadAllBytes(wav).Length == 3,
        "删除分组保留录音与转写");
    library.Delete(note);
    Check(library.LoadNotes().Count == 0 && !File.Exists(wav), "删除录音");

    var first = new TestInput();
    var second = new TestInput();
    var third = new TestInput();
    List<string> issues = [];
    using (var session = new Capture(wav, issues.Add, first))
    {
        session.Start(null, _ => { });
        first.Feed(1);
        session.Pause();
        first.Feed(2);
        first.StopRecording();
        float[] peaks = new float[8];
        Check(session.Waveform.Read(peaks) == .1 && peaks[0] == 257 / 32768f && peaks[1] == peaks[0] &&
            peaks[2] == 0, "波形暂停时保留已录样本，忽略旧麦克风回调");
        Check(first.Disposed && session.Paused && session.Seconds == 0.1 && session.Level == 0 &&
            !session.Completion.IsCompleted, "暂停后释放设备并忽略迟到的音频和停止事件");
        try { session.Resume(new TestInput(true)); } catch (IOException) { }
        Check(session.Paused, "恢复失败保持暂停");
        session.Resume(second);
        second.Feed(3);
        try { session.Switch(new TestInput(true)); } catch (IOException) { }
        second.Feed(4);
        Check(!second.Disposed && session.Seconds == .3, "切换失败原麦克风继续工作");
        session.Switch(third);
        second.Feed(5);
        third.Feed(6);
        session.Pause();
        await session.StopAsync();
        Check(second.Disposed && third.Disposed && session.Completion.IsCompleted &&
            session.Seconds == .4 && issues.Count == 0, "多次换麦后暂停并直接结束");
        Check(session.Waveform.Read(peaks) == .4 &&
            peaks.SequenceEqual(new[] { 6, 6, 6, 4, 3, 3, 1, 0 }.Select(x => x * 257 / 32768f)),
            "波形按样本时间分段，合并跨缓冲区峰值，暂停和换麦不插入空白");
        using var read = new WaveFileReader(wav);
        byte[] pcm = new byte[12800];
        Check(read.Length == pcm.Length && read.Read(pcm, 0, pcm.Length) == pcm.Length &&
            pcm[0] == 1 && pcm[3200] == 3 && pcm[6400] == 4 && pcm[9600] == 6, "WAV 同一文件内无暂停静音和重复音频");
    }

    var signal = new TestInput();
    using (var session = new Capture(wav, issues.Add, signal))
    {
        session.Start(null, _ => { });
        signal.FeedSamples([short.MinValue]);
        float[] peaks = new float[10 * WaveformHistory.BarsPerSecond];
        Check(session.Waveform.Read(peaks) == 1d / 16000 && peaks[0] == 1,
            "波形正确处理负满幅和不足一格的音频");
        signal.FeedSamples(new short[160000]);
        Check(session.Waveform.Read(peaks) == session.Seconds && peaks.All(x => x == 0),
            "滚动窗口覆盖旧峰值，静音时不产生虚假波形");
        await session.StopAsync();
    }

    var settings = prefs with { Review = true, Keywords = "小明,Alex" };
    EventChecks.Run(Check);
    using var http = new HttpClient(new FakeHandler());
    var ai = new DeepSeek(settings, http);
    Check(await ai.AssessAsync(Kind.Roll, "点名的事", default) == new EventScore(Kind.Roll, 81), "模拟复核返回事件分数");
    foreach (var bad in new[] { "-1", "101", "true", "0.75", "\"95\"" })
    {
        using var invalidClient = new HttpClient(new FakeHandler(bad));
        bool rejected = false;
        try { await new DeepSeek(settings, invalidClient).AssessAsync(Kind.CheckIn, "活动签到", default); }
        catch (InvalidDataException) { rejected = true; }
        Check(rejected, "拒绝非法复核分数 " + bad);
    }
    Check(await ai.SummarizeAsync(note.Transcript(), default) == "课程摘要", "模拟摘要协议");
    Check(await ai.SummarizeAsync(new string('语', 25000), default) == "课程摘要", "长录音分块和合并");
    bool refused = false;
    try { DeepSeek.Address("http://example.org/"); }
    catch (ArgumentException) { refused = true; }
    Check(refused, "拒绝向明文远程地址发送密钥");

    var models = new ModelStore(library.Models);
    Check(!models.Installed, "初始环境没有模型");
    var malformed = Path.Combine(root, "partial.tar.bz2");
    File.WriteAllText(malformed, "incomplete download");
    bool invalid = false;
    try { await models.InstallAsync(null, default, malformed); }
    catch (InvalidDataException) { invalid = true; }
    Check(invalid && !models.Installed, "拒绝不完整的本地压缩包");

    if (args.Length > 0)
    {
        if (args.Length < 3 || args[0] != "--local")
            throw new ArgumentException("TingNote.Tests.exe --local <X-ASR folder> <sample.wav> [more.wav ...]");
        var local = prefs with { ModelDirectory = Path.GetFullPath(args[1]) };
        library.Save(local);
        var folder = models.Resolve(library.LoadPreferences());
        ModelStore.Verify(folder);
        Check(ModelStore.Available(folder) && !models.Installed, "直接复用本地 X-ASR，未创建模型副本");
        string sample = args[2];
        string text = "";
        var prepare = models.PrepareAsync(folder);
        Check(ReferenceEquals(prepare, models.PrepareAsync(folder)), "模型准备合并重复请求");
        var prepared = await prepare;
        Console.WriteLine(prepared.Detail);
        foreach (var path in args.Skip(2))
        {
            List<Recognition> events = [];
            StreamingAsr.Transcribe(folder, path, events.Add, default, prepare);
            var final = events.Where(x => x.Final).Select(x => x.Sentence).ToList();
            string transcript = string.Join(" ", final.Select(x => x.Text));
            if (path == sample) text = transcript;
            Console.WriteLine($"{Path.GetFileName(path)}  {transcript}");
            Check(events.Any(x => !x.Final) && final.Count > 0, "流式结果和尾句提交");
            Check(final.All(x => x.Confidence is > 0 and <= 1), "真实解码分数");
        }
        var cold = new TaskCompletionSource<Acceleration>();
        List<Acceleration> switches = [];
        List<Recognition> switched = [];
        using (var fallback = new StreamingAsr(folder, switched.Add, cold.Task, switches.Add))
        {
            using var reader = new WaveFileReader(sample);
            var data = new byte[reader.Length];
            reader.ReadExactly(data);
            fallback.Accept(data);
            cold.SetResult(prepared);
            fallback.Break();
            fallback.Accept(data);
            fallback.Finish();
            Check(switches.First().Device == InferenceDevice.CPU && switches.Last().Device == prepared.Device &&
                switched.Any(x => x.Final && x.Sentence.Time < reader.TotalTime.TotalSeconds) &&
                switched.Any(x => x.Final && x.Sentence.Time >= reader.TotalTime.TotalSeconds),
                "首次编译时 CPU 不间断转写，设备就绪后在分句边界切换且时间连续");
        }
        foreach (var installed in new[] { false, true })
        {
            List<string> warnings = [];
            List<Recognition> streamed = [];
            string audio = library.Audio(new Note());
            using var capture = new Capture(audio, warnings.Add, new SampleInput(sample));
            capture.Start(installed ? folder : null, streamed.Add, prepare);
            await capture.StopAsync();
            using var original = new WaveFileReader(sample);
            using var recorded = new WaveFileReader(audio);
            Check(warnings.Count == 0 && recorded.Length == original.Length && capture.Seconds > 1,
                $"模拟麦克风写入完整 WAV，模型启用={installed}");
            string received = string.Join(" ", streamed.Where(x => x.Final).Select(x => x.Sentence.Text));
            Check(received == (installed ? text : ""), installed ? "实时录音尾句与离线转写一致" : "无模型时仅录音");
        }
        List<Recognition> joined = [];
        using var resumed = new Capture(library.Audio(new Note()), issues.Add, new SampleInput(sample));
        resumed.Start(folder, joined.Add, prepare);
        double boundary = resumed.Seconds;
        resumed.Pause();
        resumed.Resume(new SampleInput(sample));
        await resumed.StopAsync();
        string Join(bool after) => string.Join(" ", joined.Where(x => x.Final && (x.Sentence.Time >= boundary) == after)
            .Select(x => x.Sentence.Text));
        Check(issues.Count == 0 && Join(false) == text && Join(true) == text && resumed.Seconds == 2 * boundary,
            "暂停前后转写完整，第二段时间戳从实际录音位置继续");
    }
}
finally { Directory.Delete(root, true); }

sealed class FakeHandler(string confidence = "81") : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.RequestUri?.AbsoluteUri != "https://api.deepseek.com/chat/completions" ||
            request.Headers.Authorization?.Parameter != "offline-test-only") throw new InvalidOperationException();
        var body = await request.Content!.ReadAsStringAsync(token);
        var result = body.Contains("response_format")
            ? """{"choices":[{"message":{"content":"{\"confidence\":VALUE}"}}]}""".Replace("VALUE", confidence.Replace("\"","\\\""))
            : """{"choices":[{"message":{"content":"课程摘要"}}]}""";
        return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(result) };
    }
}

sealed class TestInput(bool fail = false) : IWaveIn
{
    public WaveFormat WaveFormat { get; set; } = new(16000, 16, 1);
    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;
    public bool Disposed { get; private set; }
    public void StartRecording() { if (fail) throw new IOException("Device unavailable"); }
    public void Feed(byte value) => DataAvailable?.Invoke(this, new WaveInEventArgs(Enumerable.Repeat(value, 3200).ToArray(), 3200));
    public void FeedSamples(short[] samples)
    {
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();
        DataAvailable?.Invoke(this, new WaveInEventArgs(bytes, bytes.Length));
    }
    public void StopRecording() => RecordingStopped?.Invoke(this, new StoppedEventArgs());
    public void Dispose() => Disposed = true;
}

sealed class SampleInput(string sample) : IWaveIn
{
    public WaveFormat WaveFormat { get; set; } = new(16000, 16, 1);
    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    public void StartRecording()
    {
        using var file = new WaveFileReader(sample);
        var data = new byte[2560];
        int n;
        while ((n = file.Read(data, 0, data.Length)) > 0)
            DataAvailable?.Invoke(this, new WaveInEventArgs(data, n));
    }

    public void StopRecording() => RecordingStopped?.Invoke(this, new StoppedEventArgs());
    public void Dispose() { }
}
