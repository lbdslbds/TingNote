using System.Runtime.InteropServices;
using System.Text.Json;
using NAudio.Wave;
using static TingNote.Core.Sherpa;

namespace TingNote.Core;

public sealed record Recognition(Segment Sentence, bool Final);

// Native handles belong to a single decoding worker. Never call from the audio callback.
public sealed class StreamingAsr : IDisposable
{
    public const int Rate = 16000;
    private readonly string directory;
    private readonly Action<Recognition> deliver;
    private readonly Action<Acceleration>? status;
    private Task<Acceleration>? pending;
    private CpuTransducer? cpu;
    private NpuTransducer? npu;
    private short[]? replay;
    private long samples, replayStart;
    private bool finished;

    public StreamingAsr(string directory, Action<Recognition> deliver,
        Task<Acceleration>? preparation = null, Action<Acceleration>? status = null)
    {
        ModelStore.Verify(directory);
        this.directory = directory;
        this.deliver = deliver;
        this.status = status;
        pending = preparation;
        if (preparation is { IsCompleted: false })
        {
            StartCpu(0, "正在准备 NPU，暂用 CPU");
            return;
        }
        SelectBackend();
    }

    private void SelectBackend()
    {
        var result = pending?.GetAwaiter().GetResult();
        pending = null;
        if (result is not { Ready: false })
        {
            try
            {
                npu = new NpuTransducer(directory);
                if (samples > 0) npu.Reset(samples);
            }
            catch (Exception ex)
            {
                npu?.Dispose();
                npu = null;
                result = new(false, "NPU 初始化失败，使用 CPU。" + ex.Message);
            }
        }
        if (npu is null)
        {
            StartCpu(samples, result!.Detail);
            return;
        }
        cpu?.Dispose();
        cpu = null;
        replayStart = samples;
        // Only the current utterance (24 s limit) and encoder lookahead are
        // needed to recover from a device loss without duplicating final lines.
        replay = new short[25 * Rate];
        status?.Invoke(new(true, "Intel NPU 编码，CPU 解码"));
    }

    private void StartCpu(long offset, string reason)
    {
        cpu ??= new CpuTransducer(directory, deliver, offset);
        status?.Invoke(new(false, reason));
    }

    public void Accept(ReadOnlySpan<byte> pcm)
    {
        ObjectDisposedException.ThrowIf(finished, this);
        var input = MemoryMarshal.Cast<byte, short>(pcm);
        while (!input.IsEmpty)
        {
            var chunk = input[..Math.Min(input.Length, 1280)];
            input = input[chunk.Length..];
            if (cpu is not null)
            {
                cpu.Accept(chunk);
                samples += chunk.Length;
                if (pending is { IsCompleted: true } && cpu.Boundary)
                {
                    // Flush buffered lookahead before changing devices.
                    if (pending.Result.Ready) cpu.Break();
                    SelectBackend();
                }
                continue;
            }
            chunk.CopyTo(replay.AsSpan((int)(samples - replayStart)));
            samples += chunk.Length;
            try
            {
                npu!.Accept(chunk, deliver);
                long committed = npu.CommittedSamples;
                if (committed > replayStart)
                {
                    replay.AsSpan((int)(committed - replayStart), (int)(samples - committed)).CopyTo(replay);
                    replayStart = committed;
                }
            }
            catch (InferenceException ex) { Recover(ex); }
        }
    }

    private void Recover(InferenceException error)
    {
        long offset = npu!.CommittedSamples;
        npu.Dispose();
        npu = null;
        StartCpu(offset, "NPU 推理中断，已切换至 CPU。" + error.Message);
        cpu!.Accept(replay.AsSpan((int)(offset - replayStart), (int)(samples - offset)));
        replay = null;
    }

    public void Break()
    {
        ObjectDisposedException.ThrowIf(finished, this);
        FlushNpu();
        if (npu is not null)
        {
            try { npu.Reset(samples); replayStart = samples; }
            catch (InferenceException ex) { Recover(ex); }
        }
        else
        {
            cpu!.Break();
            if (pending is { IsCompleted: true }) SelectBackend();
        }
    }

    private void FlushNpu()
    {
        try { npu?.Finish(deliver); }
        catch (InferenceException ex) { Recover(ex); }
    }

    public void Finish()
    {
        if (finished) return;
        finished = true;
        FlushNpu();
        cpu?.Finish();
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
        npu?.Dispose();
        cpu?.Dispose();
        replay = null;
    }
}

// The original sherpa-onnx path is retained for machines without an Intel NPU.
internal sealed class CpuTransducer : IDisposable
{
    private const int Rate = StreamingAsr.Rate;
    public bool Boundary { get; private set; }
    private nint recognizer, stream;
    private readonly Action<Recognition> deliver;
    private long samples, streamStart;
    private bool finished;

    public CpuTransducer(string directory, Action<Recognition> deliver, long offset)
    {
        samples = streamStart = offset;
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
        Boundary = false;
        samples += input.Length;
        Span<float> floats = stackalloc float[1280];
        while (!input.IsEmpty)
        {
            int count = Math.Min(floats.Length, input.Length);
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
        streamStart = samples;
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
            Boundary = end;
            if (end) SherpaOnnxOnlineStreamReset(recognizer, stream);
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
