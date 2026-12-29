using TingNote.Core;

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
    library.Delete(note);
    Check(library.LoadNotes().Count == 0, "删除录音");

    if (args.Contains("--asr"))
    {
        var models = new ModelStore(library.Models);
        Check(!models.Installed, "初始环境没有模型");
        await models.InstallAsync(null, CancellationToken.None);
        Check(models.Installed, "下载并校验 X-ASR");
        List<Recognition> events = [];
        StreamingAsr.Transcribe(models.Folder, Path.Combine(models.Folder, "test_wavs", "0.wav"), events.Add, default);
        var final = events.Where(x => x.Final).Select(x => x.Sentence).ToList();
        string text = string.Join(" ", final.Select(x => x.Text));
        Console.WriteLine(text);
        Check(events.Any(x => !x.Final) && final.Count > 0, "流式结果和尾句提交");
        Check(text.Contains("Monday", StringComparison.OrdinalIgnoreCase) && text.Contains("星期"), "中英文混合录音识别");
        Check(final.All(x => x.Confidence is > 0 and <= 1), "真实解码分数");
    }
}
finally { Directory.Delete(root, true); }
