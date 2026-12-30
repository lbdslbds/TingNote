using TingNote;
using TingNote.Core;

internal static class EventChecks
{
    private sealed class Stub(Func<string, ActivityScores> score) : IActivityWorker
    {
        public ActivityScores Score(string text) => score(text);
        public void Dispose() { }
    }

    public static void Run(Action<bool, string> check)
    {
        var prefs = new Preferences();
        var settings = prefs with { Review = true, Keywords = "小明,Alex" };
        static Recognition Line(string text, double time = 0, double checkIn = .03, bool final = true) =>
            new(new(time, text, .47) { Activities = new(checkIn, .02, .03, .04) }, final);

        var context = new ActivityContext(prefs);
        context.Push(Line("较早", 40));
        context.Push(Line("添加活动签到", 110));
        context.Push(Line("二", 113, final: false));
        check(context.Push(Line("二维码，", 113.52)) == "添加活动签到\n二维码，" &&
            context.Push(Line("指定地点，", 150)) == "添加活动签到\n二维码，\n指定地点，" &&
            context.Push(Line("新句", 150.01)) == "二维码，\n指定地点，\n新句", "40 秒窗口含边界，移除过期句，不重复临时转写");
        var single = new ActivityContext(prefs with { ContextSeconds = 0 });
        single.Push(Line("第一句"));
        check(single.Push(Line("下一句")) == "下一句", "0 秒只看当前句");
        var shortWindow = new ActivityContext(prefs with { ContextSeconds = 4 });
        shortWindow.Push(Line("第一句"));
        check(shortWindow.Push(Line("下一句", 5)) == "下一句", "按配置调整上下文");

        var detector = new Events(settings);
        var missing = new Segment(0, "请大家现在签到并交作业", .99);
        check(detector.Evaluate(new(missing, true)) is { Alerts.Count: 0, Review: null } &&
            new LineItem(missing, 0).EventLabel == "", "无模型结果时绝不使用句式或转写置信度补分");
        check(detector.Evaluate(Line("普通内容", 1, .83, false)).Alerts.Count == 0 &&
            detector.Evaluate(Line("普通内容更新", 1, .86, false)).Alerts is [{ Kind: Kind.CheckIn, Percent: 86 }] &&
            detector.Evaluate(Line("普通内容更新", 1, .84)).Alerts.Count == 0, "稳定的临时结果只提醒一次");
        check(detector.Evaluate(Line("仍在同一段", 25, .88)).Alerts.Count == 0 &&
            detector.Evaluate(Line("仍在同一段", 42, .9)).Alerts.Count == 0 &&
            detector.Evaluate(Line("新事件", 92, .91)).Alerts.Count == 1, "持续阳性不重复，经过长停顿可再次提醒");
        check(new Events(prefs).Evaluate(Line("签到", 0, .7499)).Alerts.Count == 0 &&
            new Events(prefs).Evaluate(Line("新活动", 0, .75)).Alerts.Count == 1, "按未取整的模型分数判断阈值，含边界");
        var multi = new Segment(10, "多活动", .2) { Activities = new(.84, .88, .91, .78) };
        var assignment = new Events(prefs);
        var draft = new Recognition(multi with { Activities = new(.02, .01, .03, .82) }, false);
        check(assignment.Evaluate(draft).Alerts.Count == 0 && assignment.Evaluate(draft).Alerts.Count == 0 &&
            assignment.Evaluate(draft with { Final = true }).Alerts is [{ Kind: Kind.Homework }],
            "作业等待整句定稿，避免讲到一半误报");
        check(new Events(prefs).Evaluate(new(multi, true)).Alerts.Select(x => x.Kind)
            .SequenceEqual([Kind.CheckIn, Kind.Roll, Kind.Question, Kind.Homework]), "四个活动分别判断，同一句可同时触发");

        var review = new Events(settings);
        var named = new Events(settings);
        check(named.Keyword(new(0, "小明", null), false) == null &&
            named.Keyword(new(0, "小明同学", null), false) is { EventConfidence: null } &&
            named.Keyword(new(0, "小明同学", .9)) == null, "模型载入中也能按名字及时提醒一次");
        check(review.Evaluate(Line("普通内容", 0)).Review == null &&
            review.Evaluate(Line("小 明，", 1, .64)).Review == null &&
            review.Keyword(new(1,"小 明，",0)) is { EventConfidence: null } &&
            review.Keyword(new(2,"ALEX",0)) == null && review.Keyword(new(9,"Alex",0)) != null,
            "低分普通句和姓名不复核，姓名关键词独立匹配和冷却");
        check(review.Evaluate(Line("候选", 12, .68)).Review == Kind.CheckIn &&
            review.Evaluate(Line("明确", 13, .9)).Alerts.Count == 1 &&
            !review.TryAcceptReview(new(Kind.CheckIn, 96), 12), "复核不阻塞本地提醒，迟到的复核不重复");
        var other = new Events(settings);
        check(!other.TryAcceptReview(new(Kind.Roll, 74), 1) && other.TryAcceptReview(new(Kind.Roll, 75), 2), "复核使用事件阈值");

        var stored = new LineItem(Line("内容", 0, .8329).Sentence, 0);
        check(stored.EventLabel == "签到 83%" && stored.Score == "" &&
            new LineItem(missing with { ReviewedEvent = new(Kind.CheckIn,86) }, 0).EventLabel == "签到 86% · AI",
            "历史字幕只读取已存的模型分数和复核结果");
        var inputs = new List<string>();
        var analysis = new ActivityReplay(settings, text =>
        {
            inputs.Add(text);
            return new(.1, .02, .03, .85);
        });
        analysis.Append(new(0, "Alex", .1) { ReviewedEvent = new(Kind.Roll, 93) });
        analysis.Append(new(2, "第二句", .6));
        check(analysis.Segments[0] is { Confidence: .1, Activities.Homework: .85, ReviewedEvent: null } &&
            inputs.SequenceEqual(["Alex", "Alex\n第二句"]) && analysis.Alerts.Count == 2, "复算保留转写，清除旧复核并按类别去重");

        var order = new List<InferenceDevice>();
        using var model = new HorizonModel(device =>
        {
            order.Add(device);
            return device switch
            {
                InferenceDevice.NPU => throw new IOException("模拟编译失败"),
                InferenceDevice.GPU => new Stub(_ => throw new IOException("模拟进程退出")),
                _ => new Stub(text => text == "原文" ? new(.82, .21, .02, .01) : throw new InvalidDataException())
            };
        });
        check(model.Score("原文").CheckIn == .82 && order.SequenceEqual([InferenceDevice.NPU,InferenceDevice.GPU,InferenceDevice.CPU]),
            "Horizon 编译和推理失败，原文依次重试 NPU、GPU、CPU");
    }
}
