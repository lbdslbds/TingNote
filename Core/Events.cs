using System.Text;
using System.Text.RegularExpressions;

namespace TingNote.Core;

public enum Kind { None, CheckIn, Roll, Question, Homework, Keyword }

public sealed record EventScore(Kind Kind, int Percent)
{
    public Alert ToAlert(double time, bool reviewed = false) =>
        new(time, Events.Title(Kind), reviewed, Kind == Kind.Keyword ? null : Percent);
}

public sealed record EventResult(IReadOnlyDictionary<Kind, int> Scores, IReadOnlyList<EventScore> Alerts, Kind? Review);

public sealed partial class Events(Preferences prefs)
{
    private readonly Dictionary<Kind, double> last = [];
    private readonly string[] keywords = prefs.Keywords.Split([',', '，', ';', '；', '、', '\n'],
        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Normalize).ToArray();
    private Segment? priorSentence;
    private readonly HashSet<Kind> stable = [];
    private readonly HashSet<Kind> sent = [];

    // Ordered evidence levels for the need to act now. These are not ASR
    // probabilities or calibrated frequencies. Keep the levels documented.
    private const int Mention = 40, Activity = 65, ShortCall = 80, WithDetails = 90, Instruction = 95;

    public static string Title(Kind kind) => kind switch
    {
        Kind.CheckIn => "签到提醒", Kind.Roll => "开始点名", Kind.Question => "课堂提问",
        Kind.Homework => "布置作业", Kind.Keyword => "提到关注词", _ => ""
    };

    public static string Name(Kind kind) => kind switch
    {
        Kind.CheckIn => "签到", Kind.Roll => "点名", Kind.Question => "提问",
        Kind.Homework => "作业", Kind.Keyword => "关注词", _ => ""
    };

    [GeneratedRegex(@"不用|不必|无需|不需要|不要|今天不|不会|取消|不再|没有(?:作业|签到|点名)|不(?:布置|点名|签到|留作业)|上次|举例|比如|例如|假如|假设|签到系统|点名系统|已经(?!开始)|昨天|上节课|\b(?:no|not|don't|won't|already|yesterday|for example)\b")]
    private static partial Regex Negative();
    [GeneratedRegex(@"(?:请|开始|大家|现在|尽快|抓紧|同学们|先|扫码|记得|赶紧|马上).{0,8}(?:签到|签个到|打卡|签一下到)|签到(?:码|开始|马上|还剩)|(?:please|everyone|now).{0,12}(?:sign|check) in|(?:sign|check) in now")]
    private static partial Regex CheckIn();
    [GeneratedRegex(@"签到|签个到|签一下到|打卡|考勤码|\b(?:sign|check) in\b")]
    private static partial Regex CheckInHint();
    [GeneratedRegex(@"(?:签到|打卡).{0,4}(?:结束|截止了|过了|完成了|取消)|签过到|已签到|签到完了|(?:如何|怎么|演示|教程|明天|下次|如果).{0,12}(?:签到|打卡)")]
    private static partial Regex InactiveCheckIn();
    [GeneratedRegex(@"二维码|扫码|扫一扫|考勤码|指定地点|位置签到|手势签到|限时\d+|qr code")]
    private static partial Regex CheckInDetail();
    [GeneratedRegex(@"(?:开始|现在|我来|下面|准备|随机|先|接下来).{0,6}(?:点名|点个名|查出勤|点一下名|检查出勤)|(?:听到|念到|叫到).{0,6}(?:姓名|名字|学号)|^点名$|(?:take|taking|call) (?:the )?(?:roll|attendance)")]
    private static partial Regex Roll();
    [GeneratedRegex(@"(?:请|哪位|这位|那位|找一位|有没|谁|你来|你能|同学来).{0,12}(?:回答|解释|讲讲|说说|说一下|上台|试试|解答)|(?:现在|开始|随机).{0,5}(?:提问|抽问)|(?:who (?:can|wants to|would like to)|(?:can|could) (?:someone|you|anyone)) (?:answer|explain|solve|read|try)")]
    private static partial Regex Question();
    [GeneratedRegex(@"(?:布置|留|安排).{0,6}(?:作业|课后练习|课后任务)|(?:今天|本周|这次|课后|这周)(?:的)?作业(?:是|有|为|要|请|要求)|(?:课后|回家|下次课前|下周前).{0,10}(?:完成|提交|写完|做完|交作业)|(?:作业|报告).{0,10}(?:截止|之前交|前提交)|for homework|(?:your|today.s) (?:homework|assignment) (?:is|will|must)|(?:submit|hand in|turn in) your (?:assignment|homework)")]
    private static partial Regex Homework();
    [GeneratedRegex(@"(?<=[\u3400-\u9fff])\s+|\s+(?=[\u3400-\u9fff])")]
    private static partial Regex Spaces();

    private static string Normalize(string text) =>
        Spaces().Replace(text.Normalize(NormalizationForm.FormKC).ToLowerInvariant(), "");

    // The same estimates drive live alerts, retranscription and historical
    // captions. Only the immediately preceding short utterance can add context.
    public static Dictionary<Kind, int> Estimate(Segment sentence, Segment? prior = null)
    {
        var text = Normalize(sentence.Text);
        Dictionary<Kind, int> scores = [];
        void Rate(Kind kind, int value) => scores[kind] = Math.Max(value, scores.GetValueOrDefault(kind));
        foreach (string part in text.Split(['。','？','！','；',';','?','!','.', '\n'], StringSplitOptions.TrimEntries))
        {
            if (part.Length == 0 || Negative().IsMatch(part)) continue;
            if (!InactiveCheckIn().IsMatch(part))
            {
                bool hint = CheckInHint().IsMatch(part), details = CheckInDetail().IsMatch(part);
                if (CheckIn().IsMatch(part)) Rate(Kind.CheckIn, Instruction);
                else if (hint && details) Rate(Kind.CheckIn, WithDetails);
                else if (part.TrimEnd(',', '，') is "签到" or "打卡" or "签个到" or "签一下到")
                    Rate(Kind.CheckIn, ShortCall);
                else if (hint) Rate(Kind.CheckIn, part.Contains("活动") ? Activity : Mention);

                if ((hint || details) && part.Length <= 24 && prior is { Text.Length: <= 24 } &&
                    sentence.Time - prior.Time is > 0 and <= 8)
                {
                    var before = Normalize(prior.Text);
                    if (!Negative().IsMatch(before) && !InactiveCheckIn().IsMatch(before) &&
                        ((details && CheckInHint().IsMatch(before)) || (hint && CheckInDetail().IsMatch(before))))
                        Rate(Kind.CheckIn, WithDetails);
                }
            }
            void Consider(Kind kind, Regex rule, params ReadOnlySpan<string> hints)
            {
                if (rule.IsMatch(part)) Rate(kind, Instruction);
                else
                    foreach (string hint in hints)
                        if (part.Contains(hint, StringComparison.Ordinal)) { Rate(kind, Mention); break; }
            }
            Consider(Kind.Roll, Roll(), "点名", "点个名", "出勤", "attendance", "roll call");
            Consider(Kind.Question, Question(), "回答", "谁来", "哪位", "谁能", "提问", "who can", "volunteer");
            Consider(Kind.Homework, Homework(), "作业", "课后", "提交", "homework", "assignment");
        }
        if (sentence.ReviewedEvent is { } review) scores[review.Kind] = review.Percent;
        return scores;
    }

    private bool CoolingDown(Kind kind, double now)
    {
        double seconds = kind switch { Kind.Keyword => 5, Kind.Question => 12, Kind.CheckIn => 40, _ => 30 };
        return last.TryGetValue(kind, out double prior) && now - prior < seconds;
    }

    // A pending, declined or rate-limited review must not silence a later instruction.
    public bool TryAcceptReview(EventScore score, double now)
    {
        if (!prefs.Review || score.Kind is Kind.None or Kind.Keyword ||
            score.Percent < prefs.EventThreshold || CoolingDown(score.Kind, now)) return false;
        last[score.Kind] = now;
        return true;
    }

    public EventResult Evaluate(Recognition update, double now)
    {
        var sentence = update.Sentence;
        var scores = Estimate(sentence, priorSentence);
        var normalized = keywords.Length == 0 ? "" : Normalize(sentence.Text);
        bool personal = keywords.Any(k => normalized.Contains(k, StringComparison.Ordinal));
        if (personal) scores[Kind.Keyword] = 100; // Exact user-specified text match, not an inferred event.
        List<EventScore> alerts = [];
        Kind? review = null;
        foreach (var (kind, percent) in scores)
        {
            if (sent.Contains(kind) || CoolingDown(kind, now)) continue;
            if (percent < prefs.EventThreshold)
            {
                if (prefs.Review && update.Final && !personal && percent < WithDetails &&
                    (review is null || percent > scores[review.Value])) review = kind;
                continue;
            }
            if (!update.Final && (percent < Instruction || !stable.Contains(kind))) continue;
            alerts.Add(new(kind, percent));
            sent.Add(kind);
            last[kind] = now;
        }
        stable.Clear();
        if (update.Final)
        {
            priorSentence = sentence;
            sent.Clear();
        }
        else
        {
            // Ambiguous mentions can acquire a negation as the sentence grows.
            foreach (var (kind, percent) in scores)
                if (percent >= Instruction && percent >= prefs.EventThreshold) stable.Add(kind);
        }
        scores.Remove(Kind.Keyword);
        return new(scores, alerts, review);
    }
}
