using System.Diagnostics;
using System.Text;

namespace TingNote.Core;

public sealed record ActivityScores(double CheckIn, double Roll, double Question, double Homework)
{
    public IEnumerable<(Kind Kind, double Probability)> All()
    {
        yield return (Kind.CheckIn, CheckIn);
        yield return (Kind.Roll, Roll);
        yield return (Kind.Question, Question);
        yield return (Kind.Homework, Homework);
    }
}

internal interface IActivityWorker : IDisposable
{
    ActivityScores Score(string context);
}

// One isolated process per active device, independent of the streaming
// decoder. A native failure retries the same text on the next backend.
public sealed class HorizonModel : IDisposable
{
    private readonly Func<InferenceDevice, IActivityWorker> factory;
    private IActivityWorker? worker;
    private static readonly InferenceDevice[] Order = [InferenceDevice.NPU, InferenceDevice.GPU, InferenceDevice.CPU];
    private int next;
    private readonly List<string> failures = [];
    public InferenceDevice Device { get; private set; }
    public string Detail => string.Join("\n", failures);

    public HorizonModel(HorizonStore store) : this(d => new HorizonWorker(store.Folder, store.Cache, d))
    {
        if (!store.Installed) throw new InvalidDataException("未安装 Horizon，转写和关注词提醒仍可用。");
    }
    internal HorizonModel(Func<InferenceDevice, IActivityWorker> factory) => this.factory = factory;

    public void Open()
    {
        while (worker == null && next < Order.Length)
        {
            Device = Order[next++];
            try { worker = factory(Device); }
            catch (Exception ex) { failures.Add($"{Device} · {ex.Message}"); }
        }
        if (worker == null) throw new InvalidOperationException($"Horizon 课堂提醒不可用。{Detail}");
    }

    public ActivityScores Score(string context)
    {
        while (true)
        {
            Open();
            try { return worker!.Score(context); }
            catch (Exception ex)
            {
                failures.Add($"{Device} · {ex.Message}");
                worker?.Dispose();
                worker = null;
            }
        }
    }

    public void Dispose()
    {
        next = Order.Length;
        worker?.Dispose();
        worker = null;
    }
}

internal sealed class HorizonWorker : IActivityWorker
{
    private const string Mode = "--tingnote-horizon";
    private readonly Process process;
    private readonly BinaryWriter commands;
    private readonly BinaryReader replies;
    private readonly Timer watchdog;

    internal HorizonWorker(string folder, string cache, InferenceDevice device)
    {
        process = Process.Start(DeviceWorker.StartInfo(Mode)) ?? throw new IOException("无法启动 Horizon。");
        watchdog = new Timer(_ => Terminate(), null, 180000, Timeout.Infinite);
        try
        {
            commands = new BinaryWriter(process.StandardInput.BaseStream, Encoding.UTF8);
            replies = new BinaryReader(process.StandardOutput.BaseStream, Encoding.UTF8);
            commands.Write(Path.GetFullPath(folder));
            commands.Write(Path.GetFullPath(cache));
            commands.Write((byte)device);
            ReadStatus();
            watchdog.Change(Timeout.Infinite, Timeout.Infinite);
        }
        catch { Dispose(); throw; }
    }

    private void ReadStatus()
    {
        commands.Flush();
        string error = replies.ReadString();
        if (error.Length != 0) throw new InferenceException(error);
    }

    public ActivityScores Score(string context)
    {
        watchdog.Change(15000, Timeout.Infinite);
        try
        {
            commands.Write(context);
            ReadStatus();
            return new(replies.ReadDouble(), replies.ReadDouble(), replies.ReadDouble(), replies.ReadDouble());
        }
        finally { watchdog.Change(Timeout.Infinite, Timeout.Infinite); }
    }

    private void Terminate()
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
        watchdog.Dispose();
        try { commands?.Dispose(); } catch (IOException) { }
        replies?.Dispose();
        if (!process.WaitForExit(1500)) Terminate();
        process.Dispose();
    }

    internal static bool TryRun(string[] args)
    {
        if (args is not [Mode]) return false;
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return true;
        using var input = new BinaryReader(Console.OpenStandardInput(), Encoding.UTF8);
        using var output = new BinaryWriter(new BufferedStream(Console.OpenStandardOutput()), Encoding.UTF8);
        try
        {
            string folder = input.ReadString(), cache = input.ReadString();
            var device = (InferenceDevice)input.ReadByte();
            HorizonStore.Verify(folder);
            var tokenizer = new HorizonTokenizer(Path.Combine(folder, HorizonStore.Tokenizer));
            using var session = new OpenVino.HorizonSession(Path.Combine(folder, HorizonStore.Graph), cache, device);
            var checkIn = tokenizer.Encode("现在要签到。");
            var roll = tokenizer.Encode("现在要点名。");
            var speak = tokenizer.Encode("请一位同学发言。");
            var question = tokenizer.Encode("哪位同学可以回答这个问题？");
            var homework = tokenizer.Encode("有课后作业。");
            var assignment = tokenizer.Encode("要留作业。");
            var english = new[] { "Please check in now.", "Roll call.", "Someone is asked to answer a question.",
                "Students are being given homework." }.Select(tokenizer.Encode).ToArray();
            output.Write("");
            output.Flush();
            while (true)
            {
                string text = input.ReadString();
                int[] ids = tokenizer.Encode(text);
                double Score(int[] hypothesis) => session.Probability(ids, hypothesis);
                // Select the prompt language, never the event, from the script.
                // Average two paraphrases to reduce rhetorical-question alerts.
                bool en = text.Any(char.IsAsciiLetter) && !text.Any(c => c is >= '\u3400' and <= '\u9fff');
                var scores = en
                    ? new ActivityScores(Score(english[0]), Score(english[1]), Score(english[2]), Score(english[3]))
                    : new ActivityScores(Score(checkIn), Score(roll), (Score(speak) + Score(question)) / 2,
                        Math.Max(Score(homework), Score(assignment)));
                output.Write("");
                output.Write(scores.CheckIn);
                output.Write(scores.Roll);
                output.Write(scores.Question);
                output.Write(scores.Homework);
                output.Flush();
            }
        }
        catch (EndOfStreamException) { }
        catch (Exception ex)
        {
            try { output.Write(ex.Message); output.Flush(); } catch (IOException) { }
        }
        return true;
    }
}
