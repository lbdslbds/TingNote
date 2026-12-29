using System.Text;
using System.Text.RegularExpressions;

namespace TingNote.Core;

public enum Kind { None, CheckIn, Roll, Question, Homework, Keyword }

public sealed record Decision(Kind Kind, bool Review, bool Strong);

public sealed partial class Events(Preferences prefs)
{
    private readonly Dictionary<Kind, double> last = [];
    private readonly string[] keywords = prefs.Keywords.Split([',', '，', ';', '；', '、', '\n'],
        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private HashSet<Kind> previous = [];
    private readonly HashSet<Kind> sent = [];

    public static string Title(Kind kind) => kind switch
    {
        Kind.CheckIn => "签到提醒", Kind.Roll => "开始点名", Kind.Question => "课堂提问",
        Kind.Homework => "布置作业", Kind.Keyword => "提到关注词", _ => ""
    };

    [GeneratedRegex(@"不用|不必|无需|不需要|不要|今天不|不会|取消|不再|没有(?:作业|签到|点名)|不(?:布置|点名|签到|留作业)|上次|举例|签到系统|点名系统|已经|昨天|\b(?:no|not|don't|won't|already|yesterday)\b")]
    private static partial Regex Negative();
    [GeneratedRegex(@"(?:请|开始|大家|现在|尽快|抓紧|同学们|先|扫码).{0,8}(?:签到|签个到|打卡|签一下到)|签到(?:码|开始|马上|还剩)|^(签到|打卡)$|(?:please|everyone|now).{0,12}(?:sign|check) in|(?:sign|check) in now")]
    private static partial Regex CheckIn();
    [GeneratedRegex(@"(?:开始|现在|我来|下面|准备|随机|先|接下来).{0,6}(?:点名|点个名|查出勤|点一下名|检查出勤)|(?:听到|念到|叫到).{0,6}(?:姓名|名字|学号)|^点名$|(?:take|taking|call) (?:the )?(?:roll|attendance)")]
    private static partial Regex Roll();
    [GeneratedRegex(@"(?:请|哪位|这位|那位|找一位|有没|谁|你来|你能|同学来).{0,12}(?:回答|解释|讲讲|说说|说一下|上台|试试|解答)|(?:现在|开始|随机).{0,5}(?:提问|抽问)|(?:who (?:can|wants to|would like to)|(?:can|could) (?:someone|you|anyone)) (?:answer|explain|solve|read|try)")]
    private static partial Regex Question();
    [GeneratedRegex(@"(?:布置|留|安排).{0,6}(?:作业|课后练习|课后任务)|(?:今天|本周|这次|课后|这周)(?:的)?作业(?:是|有|为|要|请|要求)|(?:课后|回家|下次课前|下周前).{0,10}(?:完成|提交|写完|做完|交作业)|(?:作业|报告).{0,10}(?:截止|之前交|前提交)|for homework|(?:your|today.s) (?:homework|assignment) (?:is|will|must)|(?:submit|hand in|turn in) your (?:assignment|homework)")]
    private static partial Regex Homework();
    [GeneratedRegex(@"(?<=[\u3400-\u9fff])\s+|\s+(?=[\u3400-\u9fff])")]
    private static partial Regex Spaces();

    public IReadOnlyList<Decision> Evaluate(Recognition update, double now)
    {
        string text = Spaces().Replace(update.Sentence.Text.Normalize(NormalizationForm.FormKC).ToLowerInvariant(), "");
        bool personal = keywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));
        Dictionary<Kind, bool> candidates = [];
        if (personal) candidates[Kind.Keyword] = true;
        foreach (string part in text.Split(['。','？','！','；',';','?','!','.', '\n'], StringSplitOptions.TrimEntries))
        {
            if (part.Length == 0 || Negative().IsMatch(part)) continue;
            void Consider(Kind kind, Regex rule, params ReadOnlySpan<string> hints)
            {
                if (rule.IsMatch(part)) candidates[kind] = true;
                else if (update.Final && prefs.Review)
                    foreach (string hint in hints)
                        if (part.Contains(hint, StringComparison.Ordinal)) { candidates.TryAdd(kind, false); break; }
            }
            Consider(Kind.CheckIn, CheckIn(), "签到", "打卡", "考勤码", "sign in", "check in");
            Consider(Kind.Roll, Roll(), "点名", "点个名", "出勤", "attendance", "roll call");
            Consider(Kind.Question, Question(), "回答", "谁来", "哪位", "谁能", "提问", "who can", "volunteer");
            Consider(Kind.Homework, Homework(), "作业", "课后", "提交", "homework", "assignment");
        }

        List<Decision> output = [];
        foreach (var (kind, strong) in candidates)
        {
            if (sent.Contains(kind) || (!update.Final && !previous.Contains(kind))) continue;
            double cooldown = kind switch { Kind.Keyword => 5, Kind.Question => 12, Kind.CheckIn => 40, _ => 30 };
            if (last.TryGetValue(kind, out double prior) && now - prior < cooldown) continue;
            bool low = !strong || update.Sentence.Confidence is not double score || score * 100 < prefs.Threshold;
            bool review = prefs.Review && kind != Kind.Keyword && !personal && low;
            if ((review && !update.Final) || (!strong && !review)) continue;
            output.Add(new(kind, review, strong));
            sent.Add(kind);
            last[kind] = now;
        }
        previous = update.Final ? [] : [.. candidates.Keys];
        if (update.Final) sent.Clear();
        return output;
    }
}
