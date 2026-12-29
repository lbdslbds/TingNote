using TingNote.Core;
using NAudio.Wave;

static void Check(bool passed, string name)
{
    if (!passed) throw new InvalidOperationException(name);
    Console.WriteLine("PASS " + name);
}

var root = Path.Combine(Path.GetTempPath(), "TingNoteTests-" + Guid.NewGuid().ToString("N"));
try
{
    var library = new Library(root);
    var prefs = new Preferences { Groups = ["课程"] }.WithKey("offline-test-only");
    library.Save(prefs);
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
        using var read = new WaveFileReader(wav);
        byte[] pcm = new byte[12800];
        Check(read.Length == pcm.Length && read.Read(pcm, 0, pcm.Length) == pcm.Length &&
            pcm[0] == 1 && pcm[3200] == 3 && pcm[6400] == 4 && pcm[9600] == 6, "WAV 同一文件内无暂停静音和重复音频");
    }

    var settings = prefs with { Review = true, Keywords = "小明,Alex" };
    var detector = new Events(settings);
    Recognition Line(string phrase, double score = .95, bool final = true) => new(new(0, phrase, score), final);
    Check(!detector.Evaluate(Line("今天不用签到"), 0).Any(), "排除否定语句");
    Check(!detector.Evaluate(Line("请大家签到", final: false), 1).Any(), "首次临时结果不提醒");
    Check(detector.Evaluate(Line("请大家签到", final: false), 2).Single() is { Kind: Kind.CheckIn, Review: false }, "稳定结果及时提醒");
    Check(!detector.Evaluate(Line("请大家签到"), 3).Any(), "同一句不重复提醒");
    Check(!detector.Evaluate(Line("请大家签到"), 5).Any(), "冷却期内不重复");
    Check(detector.Evaluate(Line("现在开始点名", .4), 20).Single() is { Kind: Kind.Roll, Review: true }, "低分交给 DeepSeek");
    Check(detector.Evaluate(Line("Who can explain this?"), 21).Single().Kind == Kind.Question, "英文提问");
    Check(detector.Evaluate(Line("小明同学", .3), 29).Single() is { Kind: Kind.Keyword, Review: false }, "关注词留在本地");
    Check(detector.Evaluate(Line("今天的作业是第三题"), 30).Single().Kind == Kind.Homework, "中文作业");
    Check(!new Events(prefs).Evaluate(Line("昨天的作业"), 0).Any(), "默认不调用外部服务");
    using var http = new HttpClient(new FakeHandler());
    var ai = new DeepSeek(settings, http);
    Check(await ai.ConfirmAsync(Kind.Roll, "现在开始点名", default), "模拟复核协议");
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
        foreach (var path in args.Skip(2))
        {
            List<Recognition> events = [];
            StreamingAsr.Transcribe(folder, path, events.Add, default);
            var final = events.Where(x => x.Final).Select(x => x.Sentence).ToList();
            string transcript = string.Join(" ", final.Select(x => x.Text));
            if (path == sample) text = transcript;
            Console.WriteLine($"{Path.GetFileName(path)}  {transcript}");
            Check(events.Any(x => !x.Final) && final.Count > 0, "流式结果和尾句提交");
            Check(final.All(x => x.Confidence is > 0 and <= 1), "真实解码分数");
        }
        foreach (var installed in new[] { false, true })
        {
            List<string> warnings = [];
            List<Recognition> streamed = [];
            string audio = library.Audio(new Note());
            using var capture = new Capture(audio, warnings.Add, new SampleInput(sample));
            capture.Start(installed ? folder : null, streamed.Add);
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
        resumed.Start(folder, joined.Add);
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

sealed class FakeHandler : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.RequestUri?.AbsoluteUri != "https://api.deepseek.com/chat/completions" ||
            request.Headers.Authorization?.Parameter != "offline-test-only") throw new InvalidOperationException();
        var body = await request.Content!.ReadAsStringAsync(token);
        var result = body.Contains("response_format")
            ? """{"choices":[{"message":{"content":"{\"trigger\":true}"}}]}"""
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
