using System.Runtime.InteropServices;
using System.Text.Json;
using NAudio.Wave;
using static TingNote.Core.Sherpa;

namespace TingNote.Core;

public sealed record Recognition(Segment Sentence, bool Final);

internal interface ITransducer : IDisposable
{
    long CommittedSamples { get; }
    void Accept(ReadOnlySpan<short> input);
    void Break();
    void Finish();
}

// Native handles belong to a single decoding worker. Never call from the audio callback.
public sealed class StreamingAsr : IDisposable
{
    public const int Rate = 16000;
    public static bool TryRunWorker(string[] args) => DeviceWorker.TryRun(args);
    private readonly Func<Acceleration, long, ITransducer> open;
    private readonly Action<Acceleration>? status;
    private Task<Acceleration>? pending;
    private Acceleration? backup;
    private ITransducer? engine;
    private InferenceDevice device;
    private string failures = "";
    private short[]? replay;
    private long samples, replayStart;
    private bool finished;

    public StreamingAsr(string directory, Action<Recognition> deliver,
        Task<Acceleration>? preparation = null, Action<Acceleration>? status = null)
        : this(Factory(directory, deliver), preparation, status) { }

    internal static Func<Acceleration, long, ITransducer> Factory(string directory, Action<Recognition> deliver)
    {
        ModelStore.Verify(directory);
        return (selected, offset) => new DeviceWorker(directory, selected.Device, deliver, offset);
    }

    internal StreamingAsr(Func<Acceleration, long, ITransducer> open,
        Task<Acceleration>? preparation, Action<Acceleration>? status)
    {
        this.open = open;
        this.status = status;
        try
        {
            if (preparation is { IsCompleted: false })
            {
                pending = preparation;
                SelectBackend(new(InferenceDevice.CPU, "正在准备加速设备，暂用 CPU。"), 0);
            }
            else SelectBackend(preparation is null ? new Acceleration(InferenceDevice.NPU, "NPU 编码，CPU 解码。")
            {
                Backup = new(InferenceDevice.GPU, "GPU 编码，CPU 解码。")
            } : Prepared(preparation), 0);
        }
        catch { Dispose(); throw; }
    }

    private static Acceleration Prepared(Task<Acceleration> task) => task.IsCompletedSuccessfully
        ? task.Result
        : new(InferenceDevice.CPU, "加速设备准备失败，使用 CPU。" + task.Exception?.GetBaseException().Message);

    private void SelectBackend(Acceleration? plan, long offset)
    {
        // Release all requests, tensors and model handles before opening the
        // next backend. Only an unchanged temporary CPU session can be reused.
        if (device != InferenceDevice.CPU || plan?.Device != InferenceDevice.CPU)
        {
            engine?.Dispose();
            engine = null;
        }

        while (plan is { Device: not InferenceDevice.CPU })
        {
            try { engine = open(plan, offset); }
            catch (Exception ex)
            {
                failures += $"{plan.Device} 初始化失败。{ex.Message} ";
                plan = plan.Backup;
                continue;
            }
            device = plan.Device;
            backup = plan.Backup;
            replayStart = offset;
            // Retain just one unfinished utterance (24 s) and encoder lookahead.
            replay ??= new short[25 * Rate];
            status?.Invoke(new(device, plan.Detail + failures));
            return;
        }

        plan ??= new(InferenceDevice.CPU, "使用 CPU 转写。");
        engine ??= open(plan, offset);
        device = InferenceDevice.CPU;
        backup = null;
        replay = null;
        status?.Invoke(new(device, plan.Detail + failures));
    }

    private void UsePreparedDevice(bool paused)
    {
        if (pending is not { IsCompleted: true }) return;
        var plan = Prepared(pending);
        pending = null;
        if (!paused && plan.Device != InferenceDevice.CPU) engine!.Break();
        SelectBackend(plan, samples);
    }

    public void Accept(ReadOnlySpan<byte> pcm)
    {
        ObjectDisposedException.ThrowIf(finished, this);
        var input = MemoryMarshal.Cast<byte, short>(pcm);
        while (!input.IsEmpty)
        {
            var chunk = input[..Math.Min(input.Length, 1280)];
            input = input[chunk.Length..];
            if (device != InferenceDevice.CPU)
                chunk.CopyTo(replay.AsSpan((int)(samples - replayStart)));
            samples += chunk.Length;
            Feed(chunk);
            if (pending is not null && engine!.CommittedSamples == samples) UsePreparedDevice(paused: false);
        }
    }

    private void Feed(ReadOnlySpan<short> chunk)
    {
        while (true)
        {
            try { engine!.Accept(chunk); }
            catch (InferenceException ex) when (device != InferenceDevice.CPU)
            {
                // The backup can itself fail partway through replay.
                chunk = Recover(ex);
                continue;
            }
            if (device != InferenceDevice.CPU) TrimReplay();
            return;
        }
    }

    private void TrimReplay()
    {
        long committed = engine!.CommittedSamples;
        if (committed <= replayStart) return;
        replay.AsSpan((int)(committed - replayStart), (int)(samples - committed)).CopyTo(replay);
        replayStart = committed;
    }

    private ReadOnlySpan<short> Recover(InferenceException error)
    {
        // Even a failing request may have delivered final lines before the fault.
        TrimReplay();
        var tail = replay.AsSpan(0, (int)(samples - replayStart));
        failures += $"{device} 推理中断。{error.Message} ";
        SelectBackend(backup, replayStart);
        return tail;
    }

    public void Break()
    {
        ObjectDisposedException.ThrowIf(finished, this);
        Flush(finish: false);
        replayStart = samples;
        UsePreparedDevice(paused: true);
    }

    public void Finish()
    {
        if (finished) return;
        finished = true;
        try { Flush(finish: true); }
        finally { Dispose(); }
    }

    private void Flush(bool finish)
    {
        while (true)
        {
            try
            {
                if (finish) engine!.Finish();
                else engine!.Break();
                return;
            }
            catch (InferenceException ex) when (device != InferenceDevice.CPU) { Feed(Recover(ex)); }
        }
    }

    public static void Transcribe(string folder, string path, Action<Recognition> deliver, CancellationToken token,
        Task<Acceleration>? preparation = null, Action<Acceleration>? status = null)
    {
        using var reader = new WaveFileReader(path);
        if (reader.WaveFormat is not { SampleRate: Rate, BitsPerSample: 16, Channels: 1, Encoding: WaveFormatEncoding.Pcm })
            throw new InvalidDataException("需要 16 kHz 单声道 16 位 PCM 录音。");
        using var engine = new StreamingAsr(folder, deliver, preparation, status);
        byte[] buffer = new byte[2560];
        int n;
        while ((n = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            engine.Accept(buffer.AsSpan(0, n));
        }
        engine.Finish();
    }

    public void Dispose()
    {
        finished = true;
        engine?.Dispose();
        engine = null;
        pending = null;
        backup = null;
        replay = null;
    }
}

// The final fallback is independent of OpenVINO and its device plugins.
internal sealed class CpuTransducer : ITransducer
{
    private const int Rate = StreamingAsr.Rate;
    public long CommittedSamples { get; private set; }
    private nint recognizer, stream;
    private readonly Action<Recognition> deliver;
    private long samples, streamStart;
    private bool finished;

    public CpuTransducer(string directory, Action<Recognition> deliver, long offset)
    {
        samples = streamStart = CommittedSamples = offset;
        this.deliver = deliver;
        var strings = new List<nint>();
        nint Str(string text)
        {
            var ptr = Marshal.StringToCoTaskMemUTF8(text);
            strings.Add(ptr);
            return ptr;
        }

        try
        {
            var config = new Config
            {
                SampleRate = Rate, Features = 80,
                Encoder = Str(Path.Combine(directory, "encoder.int8.onnx")),
                Decoder = Str(Path.Combine(directory, "decoder.onnx")),
                Joiner = Str(Path.Combine(directory, "joiner.int8.onnx")),
                Tokens = Str(Path.Combine(directory, "tokens.txt")),
                Provider = Str("cpu"), Threads = 1,
                Method = Str("greedy_search"), Endpoint = 1,
                Silence = 2, AfterSpeech = 0.8f, MaxUtterance = 24
            };
            recognizer = SherpaOnnxCreateOnlineRecognizer(in config);
            if (recognizer == 0) throw new InvalidOperationException("X-ASR 初始化失败，请检查模型文件。");
            stream = SherpaOnnxCreateOnlineStream(recognizer);
            if (stream == 0) throw new InvalidOperationException("无法创建转写流。");
        }
        catch { Dispose(); throw; }
        finally { foreach (var ptr in strings) Marshal.FreeCoTaskMem(ptr); }
    }

    public void Accept(ReadOnlySpan<short> input)
    {
        ObjectDisposedException.ThrowIf(stream == 0 || finished, this);
        Span<float> floats = stackalloc float[1280];
        while (!input.IsEmpty)
        {
            int count = Math.Min(floats.Length, input.Length);
            samples += count;
            for (int i = 0; i < count; ++i) floats[i] = input[i] / 32768f;
            Send(floats[..count]);
            Decode();
            input = input[count..];
        }
    }

    // Finalize the sentence without adding silence to the recording or reloading the model.
    public void Break()
    {
        if (samples == streamStart) return;
        Finish();
        SherpaOnnxDestroyOnlineStream(stream);
        stream = SherpaOnnxCreateOnlineStream(recognizer);
        if (stream == 0) throw new InvalidOperationException("无法继续转写。");
        streamStart = CommittedSamples = samples;
        finished = false;
    }

    public void Finish()
    {
        if (stream == 0 || finished) return;
        finished = true;
        Send(new float[Rate]);
        SherpaOnnxOnlineStreamInputFinished(stream);
        Decode();
        var last = Read();
        if (last.Text.Length > 0) deliver(new(last, true));
    }

    private unsafe void Send(ReadOnlySpan<float> data)
    {
        fixed (float* p = data) SherpaOnnxOnlineStreamAcceptWaveform(stream, Rate, p, data.Length);
    }

    private void Decode()
    {
        while (SherpaOnnxIsOnlineStreamReady(recognizer, stream) != 0)
        {
            SherpaOnnxDecodeOnlineStream(recognizer, stream);
            var current = Read();
            bool end = SherpaOnnxOnlineStreamIsEndpoint(recognizer, stream) != 0;
            if (current.Text.Length > 0) deliver(new(current, end));
            if (end)
            {
                CommittedSamples = samples;
                SherpaOnnxOnlineStreamReset(recognizer, stream);
            }
        }
    }

    private Segment Read()
    {
        var ptr = SherpaOnnxGetOnlineStreamResultAsJson(recognizer, stream);
        if (ptr == 0) throw new InvalidDataException("X-ASR 未能返回结果。");
        try
        {
            using var json = JsonDocument.Parse(Marshal.PtrToStringUTF8(ptr)!);
            var root = json.RootElement;
            var text = root.GetProperty("text").GetString()!.Trim();
            var time = root.GetProperty("start_time").GetDouble();
            var timestamps = root.GetProperty("timestamps");
            if (timestamps.GetArrayLength() > 0) time += timestamps[0].GetDouble();
            // greedy_search exports one log-softmax value per emitted token.
            var logp = root.GetProperty("ys_probs");
            double? score = logp.GetArrayLength() == 0 ? null :
                Math.Clamp(Math.Exp(logp.EnumerateArray().Average(x => x.GetDouble())), 0, 1);
            double offset = (double)streamStart / Rate;
            return new(Math.Clamp(time + offset, offset, (double)samples / Rate), text, score);
        }
        finally { SherpaOnnxDestroyOnlineStreamResultJson(ptr); }
    }

    public void Dispose()
    {
        if (stream != 0) SherpaOnnxDestroyOnlineStream(stream);
        if (recognizer != 0) SherpaOnnxDestroyOnlineRecognizer(recognizer);
        stream = recognizer = 0;
    }
}

// Layout follows sherpa-onnx v2.0.4 c-api.h, win-x64. Keep unused slots for ABI alignment.
internal static partial class Sherpa
{
    private const string Lib = "sherpa-onnx-c-api";

    [StructLayout(LayoutKind.Sequential)]
    internal struct Config
    {
        public int SampleRate, Features;
        public nint Encoder, Decoder, Joiner, ParaEncoder, ParaDecoder, ZipCtc, Tokens;
        public int Threads;
        public nint Provider;
        public int Debug;
        public nint Type, Unit, Bpe, TokenBuffer;
        public int TokenLength;
        public nint Nemo, Tone, Kaldi;
        public nint Method;
        public int Paths, Endpoint;
        public float Silence, AfterSpeech, MaxUtterance;
        public nint Hotwords;
        public float Bonus;
        public nint Graph;
        public int Active;
        public nint Rules, Archives;
        public float BlankPenalty;
        public nint HotwordBuffer;
        public int HotwordLength;
        public nint Dictionary, Lexicon, Homophones;
    }

    [LibraryImport(Lib)] internal static partial nint SherpaOnnxCreateOnlineRecognizer(in Config config);
    [LibraryImport(Lib)] internal static partial nint SherpaOnnxCreateOnlineStream(nint recognizer);
    [LibraryImport(Lib)] internal static unsafe partial void SherpaOnnxOnlineStreamAcceptWaveform(nint stream, int rate, float* samples, int count);
    [LibraryImport(Lib)] internal static partial int SherpaOnnxIsOnlineStreamReady(nint recognizer, nint stream);
    [LibraryImport(Lib)] internal static partial void SherpaOnnxDecodeOnlineStream(nint recognizer, nint stream);
    [LibraryImport(Lib)] internal static partial int SherpaOnnxOnlineStreamIsEndpoint(nint recognizer, nint stream);
    [LibraryImport(Lib)] internal static partial void SherpaOnnxOnlineStreamInputFinished(nint stream);
    [LibraryImport(Lib)] internal static partial void SherpaOnnxOnlineStreamReset(nint recognizer, nint stream);
    [LibraryImport(Lib)] internal static partial nint SherpaOnnxGetOnlineStreamResultAsJson(nint recognizer, nint stream);
    [LibraryImport(Lib)] internal static partial void SherpaOnnxDestroyOnlineStreamResultJson(nint ptr);
    [LibraryImport(Lib)] internal static partial void SherpaOnnxDestroyOnlineStream(nint stream);
    [LibraryImport(Lib)] internal static partial void SherpaOnnxDestroyOnlineRecognizer(nint recognizer);
}
