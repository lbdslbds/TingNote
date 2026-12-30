using System.Text.Json;
using TingNote.Core;

internal static class HorizonChecks
{
    public static void Run(string directory, string[] samples, Action<bool, string> check)
    {
        HorizonStore.Verify(directory);
        var bpe = new HorizonTokenizer(Path.Combine(directory, "tokenizer.json"));
        check(bpe.Encode("添加活动签到\n二维码，").SequenceEqual([66984,23515,206909,108,20787,236967,236505,235365]) &&
              bpe.Encode("现在要签到。").SequenceEqual([235248,12439,235556,206909,235362]) &&
              bpe.Encode("User A 你好").SequenceEqual([4926,586,30485,235607]), "官方分词器对照 · 换行、中文、英文与空格");
        string cache = new Library().Horizon.Cache;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        using var model = new HorizonModel(d => new HorizonWorker(directory, cache, d));
        model.Open();
        Console.WriteLine($"Horizon {model.Device} {timer.Elapsed.TotalSeconds:F2}s {model.Detail}");
        var prefs = new Preferences();
        void Expect(string text, params Kind[] expected)
        {
            var segment = new Segment(0, text, null) { Activities = model.Score(text) };
            var result = new Events(prefs).Evaluate(new(segment, true));
            check(result.Alerts.Select(x => x.Kind).SequenceEqual(expected), $"本地事件 {text} {segment.Activities}");
        }
        Expect("现在开始签到，请大家打开学习通。", Kind.CheckIn);
        Expect("下面我来点名。", Kind.Roll);
        Expect("我请一位同学来回答这个问题。", Kind.Question);
        Expect("今天的作业是课本第三十页。", Kind.Homework);
        Expect("给大家留个作业，下周五之前把实验报告交上来。", Kind.Homework);
        Expect("今天的作业是课本第三十页，现在开始签到。", Kind.CheckIn, Kind.Homework);
        foreach (var line in new[] { "今天不用签到。", "今天不留作业。", "上节课有个同学回答得很好。", "是", "我现在" })
            Expect(line);
        if (samples is ["--devices"])
        {
            model.Dispose();
            foreach (var device in new[] { InferenceDevice.GPU, InferenceDevice.CPU })
            {
                using var forced = new HorizonModel(d => d == device
                    ? new HorizonWorker(directory, cache, d)
                    : throw new IOException("模拟上一级设备不可用"));
                var positive = forced.Score("现在开始签到，请大家打开学习通。");
                var negative = forced.Score("今天不用签到。");
                check(forced.Device == device && positive.CheckIn >= .75 && negative.CheckIn < .75,
                    $"课堂提醒回退到 {device}，肯定 {positive.CheckIn:P1}，否定 {negative.CheckIn:P1}");
            }
        }
        else if (samples is [var noteFile])
        {
            var note = JsonSerializer.Deserialize(File.ReadAllBytes(noteFile), StorageJson.Default.Note)!;
            var times = new List<double>();
            var replay = new ActivityReplay(prefs, model.Score);
            foreach (var part in note.Segments)
            {
                timer.Restart();
                replay.Append(part);
                times.Add(timer.Elapsed.TotalMilliseconds);
            }
            foreach (var alert in replay.Alerts) Console.WriteLine($"{alert.Time:F2} {alert.Label} {alert.EventConfidence}%");
            times.Sort();
            check(replay.Segments.Count > 0 && replay.Segments.All(x => x.Activities != null), "完整回放已有转写");
            Console.WriteLine($"count={times.Count} median={times[times.Count/2]:F2}ms device={model.Device} {model.Detail}");
        }
        else if (samples is [var asr, var wave])
        {
            var context = new ActivityContext(prefs);
            var events = new Events(prefs);
            int drafts = 0, finals = 0;
            timer.Restart();
            StreamingAsr.Transcribe(Path.GetFullPath(asr), wave, update =>
            {
                var part = update.Sentence with { Activities = model.Score(context.Push(update)) };
                if (update.Final) finals++; else drafts++;
                foreach (var score in events.Evaluate(new(part, update.Final)).Alerts)
                    Console.WriteLine($"{part.Time:F2} {score.Kind} {score.Percent}% final={update.Final} worker={model.Device}");
            }, default, status: d => Console.WriteLine($"ASR {d.Label}"));
            check(drafts != 0 && finals != 0, $"音频回放 drafts={drafts} finals={finals} elapsed={timer.Elapsed.TotalSeconds:F2}s device={model.Device}");
        }
        else if (samples.Length != 0) throw new ArgumentException("--check-horizon <model> [<note.json> | <asr-folder> <file.wav> | --devices]");
    }
}
