using TingNote;
using TingNote.Core;

internal static class EventChecks
{
    public static void Run(Action<bool, string> check)
    {
        static Recognition Line(string text, double? asr = .95, bool final = true, double time = 0) =>
            new(new(time, text, asr), final);
        var prefs = new Preferences();
        var settings = prefs with { Review = true, Keywords = "小明,Alex" };
        var detector = new Events(settings);
        foreach (string text in new[] { "今天不用签到", "昨天的作业", "签到已经结束了", "比如请大家签到", "签到系统",
            "是", "我现在", "减去两个没有", "然后是下一个，下一个", "二维码，" })
        {
            var quiet = new Events(settings).Evaluate(Line(text, .47), 0);
            check(quiet is { Scores.Count: 0, Alerts.Count: 0, Review: null } &&
                new LineItem(new(0, text, .47), prefs.TranscriptThreshold).Score == "", "无关、否定或过往内容不打扰 · " + text);
        }
        check(detector.Evaluate(Line("请大家签到", final: false), 1).Alerts.Count == 0, "首次临时结果不提醒");
        check(detector.Evaluate(Line("请大家签到", final: false), 2).Alerts.Single() is { Kind: Kind.CheckIn, Percent: 95 },
            "稳定结果及时提醒");
        check(detector.Evaluate(Line("请大家签到"), 3).Alerts.Count == 0, "同一句不重复提醒");
        check(detector.Evaluate(Line("请大家签到"), 5).Alerts.Count == 0, "冷却期内不重复");
        check(detector.Evaluate(Line("现在开始点名", .4), 20) is { Review: null, Alerts: [{ Kind: Kind.Roll, Percent: 95 }] },
            "明确点名的事件分数独立于转写分数");
        check(detector.Evaluate(Line("Who can explain this?"), 21).Alerts.Single().Kind == Kind.Question, "英文提问");
        check(detector.Evaluate(Line("小明同学", .3), 29) is { Alerts: [{ Kind: Kind.Keyword }], Review: null }, "关注词留在本地");
        check(detector.Evaluate(Line("今天的作业是第三题"), 30).Alerts.Single().Kind == Kind.Homework, "中文作业");
        check(new Events(settings).Evaluate(Line("ALEX提到了签到"), 0) is { Review: null, Alerts: [{ Kind: Kind.Keyword }] },
            "含关注词的模糊事件也不上传");
        var first = Line("添加活动签到", .8718, time: 110);
        var second = Line("二维码，", .7547, time: 113.52);
        var third = Line("指定地点，", .6985, time: 115.68);
        var local = new Events(prefs);
        var opening = local.Evaluate(first, 113.92);
        var detail = local.Evaluate(second, 115.84);
        var ending = local.Evaluate(third, 118.72);
        check(opening is { Alerts.Count: 0, Review: null } && opening.Scores[Kind.CheckIn] == 65 &&
            detail.Alerts is [{ Kind: Kind.CheckIn, Percent: 90 }] && ending.Alerts.Count == 0,
            "活动签到接二维码只提醒一次，不需要云端复核");
        check(Events.Estimate(second.Sentence, first.Sentence)[Kind.CheckIn] == 90 &&
            Events.Estimate(new(119, "二维码", 1), first.Sentence).Count == 0 &&
            Events.Estimate(second.Sentence, new(110, "今天不用签到", 1)).Count == 0, "上下文受时间和否定语句限制");
        check(new Events(prefs with { EventThreshold = 65 }).Evaluate(first, 0).Alerts.Single().Percent == 65 &&
            new Events(prefs with { EventThreshold = 66 }).Evaluate(first, 0).Alerts.Count == 0, "达到事件阈值才提醒，包含边界");
        check(new Events(prefs).Evaluate(Line("请同学们签到", null), 0).Scores[Kind.CheckIn] ==
            new Events(prefs).Evaluate(Line("请同学们签到", .23), 0).Scores[Kind.CheckIn], "转写分数缺失或偏低不改变事件语义");
        var strict = new Events(prefs with { EventThreshold = 91, Threshold = 1 });
        strict.Evaluate(first, 110);
        check(strict.Evaluate(second, 113.52).Alerts.Count == 0 &&
            strict.Evaluate(Line("现在签到", .2, time: 116), 116).Alerts.Count == 1, "低于阈值的候选不占用冷却时间");
        var pending = new Events(settings);
        check(pending.Evaluate(first, 110).Review == Kind.CheckIn &&
            pending.Evaluate(second, 113.52).Alerts.Count == 1 && !pending.TryAcceptReview(new(Kind.CheckIn, 96), 114),
            "待复核事件不阻塞本地提醒，晚到的复核不重复提醒");
        var review = new Events(settings);
        check(!review.TryAcceptReview(new(Kind.CheckIn, 74), 1) && review.TryAcceptReview(new(Kind.CheckIn, 75), 2),
            "复核也使用相同事件阈值");
        var note = new Note();
        List<LineItem> lines = [];
        var live = new LiveTranscript(note, prefs.TranscriptThreshold, lines.Add);
        live.Receive(first with { Final = false });
        live.Receive(first, opening.Scores);
        live.Receive(second, detail.Scores);
        live.Receive(third, ending.Scores);
        check(lines.Select(x => x.EventLabel).SequenceEqual(["签到 65%", "签到 90%", ""]) &&
            lines.All(x => x.Score == "") && note.Segments[0].Confidence == .8718, "实时字幕只展示事件分数，原始转写分数保留");
        var historical = new LineItem(second.Sentence, prefs.TranscriptThreshold,
            scores: Events.Estimate(second.Sentence, first.Sentence));
        check(historical.EventLabel == lines[1].EventLabel &&
            new LineItem(first.Sentence with { ReviewedEvent = new(Kind.CheckIn, 86) }, 0).EventLabel == "签到 86% · AI",
            "历史字幕使用同一上下文，复核分数标明来源");
    }
}
