using System.Runtime.InteropServices;
using System.Text;
using static TingNote.Core.OpenVino;

namespace TingNote.Core;

// One 480 ms X-ASR step consumes 48 log-mel frames with 13 frames of
// right context. The verified encoder returns 12 steps plus 116 state tensors.
internal sealed class AcceleratedTransducer : ITransducer
{
    private const int Features = LogMel.Bins, Window = 61, Advance = 48, Hidden = 512;
    private const int StepSamples = 4 * LogMel.Shift, PauseSteps = 20, MaxSteps = 24 * StreamingAsr.Rate / StepSamples;
    private readonly Session runtime;
    private readonly Action<Recognition> deliver;
    private readonly Request encoder, decoder, joiner;
    private readonly Tensor features, encoded, context, decoded, acoustic, prediction, logits;
    private readonly (Tensor Input, Tensor Output)[] states = new (Tensor, Tensor)[116];
    private readonly string[] tokens;
    private readonly LogMel mel = new();
    private readonly short[] pcm = new short[LogMel.Length];
    private readonly StringBuilder text = new();
    private int filled, frames, blanks, emitted, sinceBoundary;
    private long samples, step, origin;
    public long CommittedSamples { get; private set; }
    private double first, logScore;

    internal AcceleratedTransducer(string directory, InferenceDevice device, Action<Recognition> deliver, long offset = 0)
    {
        this.deliver = deliver;
        runtime = new(directory, device);
        try
        {
            tokens = File.ReadAllLines(Path.Combine(directory, "tokens.txt"));
            for (int i = 0; i < tokens.Length; i++)
                tokens[i] = tokens[i][..tokens[i].LastIndexOf(' ')].Replace('▁', ' ');

            (encoder, decoder, joiner) = (runtime.Encoder, runtime.Decoder, runtime.Joiner);
            context = runtime.Buffer(decoder, 0);
            decoded = runtime.Buffer(decoder, 0, true);
            acoustic = runtime.Buffer(joiner, 0);
            prediction = runtime.Buffer(joiner, 1);
            logits = runtime.Buffer(joiner, 0, true);
            features = runtime.Buffer(encoder, 0);
            encoded = runtime.Buffer(encoder, 0, true);
            for (int i = 0; i < states.Length; i++)
            {
                var input = runtime.Buffer(encoder, i + 1);
                var output = runtime.Buffer(encoder, i + 1, true);
                if (input.Size != output.Size) throw new InvalidDataException("X-ASR 状态维度异常。");
                states[i] = (input, output);
            }
            if (features.Floats.Length != Window * Features || encoded.Floats.Length != 12 * Hidden ||
                context.Size != 16 || decoded.Floats.Length != Hidden || acoustic.Floats.Length != Hidden ||
                prediction.Floats.Length != Hidden || logits.Floats.Length != tokens.Length)
                throw new InvalidDataException("X-ASR 输入输出不匹配。");

            // Check the state advance as well as the numerical output.
            foreach (var state in states) state.Input.Bytes.Clear();
            features.Floats.Fill(-15.942385f);
            encoder.Run();
            if (MemoryMarshal.Read<long>(states[^1].Output.Bytes) != Advance / 2 ||
                encoded.Floats.ContainsAnyExceptInRange(-65504f, 65504f))
                throw new InvalidDataException($"{device} 自检失败。");
            Reset(offset);
        }
        catch { Dispose(); throw; }
    }

    private void Reset(long offset)
    {
        foreach (var state in states) state.Input.Bytes.Clear();
        MemoryMarshal.Cast<byte, long>(context.Bytes)[1] = -1;
        Predict(0);
        filled = LogMel.Padding;
        frames = 0;
        step = 0;
        origin = samples = CommittedSamples = offset;
        EndSentence();
    }

    private void Predict(int token)
    {
        var ids = MemoryMarshal.Cast<byte, long>(context.Bytes);
        ids[0] = ids[1];
        ids[1] = token;
        decoder.Run();
        decoded.Bytes.CopyTo(prediction.Bytes);
    }

    public void Accept(ReadOnlySpan<short> input) => Process(input, padding: false);

    private void Process(ReadOnlySpan<short> input, bool padding)
    {
        while (!input.IsEmpty)
        {
            int take = Math.Min(input.Length, pcm.Length - filled);
            input[..take].CopyTo(pcm.AsSpan(filled));
            filled += take;
            if (!padding) samples += take;
            input = input[take..];
            if (filled != pcm.Length) continue;
            if (frames == 0)
                for (int i = 0; i < LogMel.Padding; ++i) pcm[i] = pcm[2 * LogMel.Padding - 1 - i];
            mel.Compute(pcm, features.Floats.Slice(frames * Features, Features));
            pcm.AsSpan(LogMel.Shift).CopyTo(pcm);
            filled -= LogMel.Shift;
            if (++frames != Window) continue;
            Decode();
            features.Floats[(Advance * Features)..].CopyTo(features.Floats);
            frames -= Advance;
        }
    }

    private void Decode()
    {
        encoder.Run();
        if (encoded.Floats.ContainsAnyExceptInRange(-65504f, 65504f))
            throw new InferenceException("编码器输出异常。");
        foreach (var state in states) state.Output.Bytes.CopyTo(state.Input.Bytes);
        for (int i = 0; i < Advance / 4; i++, step++)
        {
            encoded.Floats.Slice(i * Hidden, Hidden).CopyTo(acoustic.Floats);
            joiner.Run();
            var scores = logits.Floats;
            if (scores.ContainsAnyExceptInRange(float.MinValue, float.MaxValue))
                throw new InferenceException("解码分数异常。");
            int best = 0;
            for (int j = 1; j < scores.Length; j++)
                if (scores[j] > scores[best]) best = j;
            sinceBoundary++;
            if (best == 0 || tokens[best] == "<unk>") { blanks++; continue; }
            // X-ASR often emits the previous sentence's punctuation only when
            // the next word starts. Leave the line in place during this pause.
            var piece = tokens[best].AsSpan();
            bool punctuation = piece.Trim() is [var mark] && "，。！？；：、,!?;:.".Contains(mark);
            bool boundary = blanks >= PauseSteps && emitted > 0;
            if (boundary && !punctuation) Report(true);
            blanks = 0;
            Predict(best);
            if (punctuation && emitted == 0) continue;
            if (emitted++ == 0) first = Math.Min(origin + step * StepSamples, samples) / (double)StreamingAsr.Rate;
            double sum = 0;
            foreach (float score in scores) sum += Math.Exp(score - scores[best]);
            logScore -= Math.Log(sum);
            if (piece[0] == ' ' && (text.Length == 0 || text[^1] > 127 || piece.Length > 1 &&
                (piece[1] > 127 || char.IsPunctuation(piece[1])))) piece = piece[1..];
            text.Append(piece);
            if (boundary && punctuation) Report(true);
        }
        bool end = blanks >= (emitted == 0 ? 50 : 75) || sinceBoundary >= MaxSteps ||
            (blanks >= PauseSteps && text.Length > 0 && "。！？.!?".Contains(text[^1]));
        Report(end);
    }

    private void Report(bool end)
    {
        if (emitted > 0 && text.Length != 0)
            deliver(new(new(first, text.ToString(), Math.Exp(logScore / emitted)), end));
        if (end) EndSentence();
    }

    private void EndSentence()
    {
        CommittedSamples = Math.Min(samples, origin + step * StepSamples);
        text.Clear();
        emitted = blanks = sinceBoundary = 0;
        logScore = 0;
    }

    public void Break()
    {
        Finish();
        Reset(samples);
    }

    public void Finish()
    {
        if (samples == origin) return;
        Span<short> silence = stackalloc short[1600];
        silence.Clear();
        for (int i = 0; i < 10; ++i) Process(silence, padding: true);
        Report(true);
    }

    public void Dispose() => runtime.Dispose();
}
