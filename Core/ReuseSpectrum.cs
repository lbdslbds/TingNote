using NAudio.Dsp;

namespace TingNote.Core;

// RE-USE's sample-rate independent front end at 16 kHz. The two extra
// frames and bins of zero padding are part of the trained encoder input.
internal sealed class ReuseSpectrum
{
    internal const int Samples = 7360, Overlap = 960, Stride = Samples - Overlap;
    private const int Size = 640, Hop = 80, Bins = Size / 2 + 1, Frames = Samples / Hop + 1;
    internal const int Height = Frames + 2, Width = Bins + 2;
    internal const int Rows = (Height + 3) / 4, Columns = (Width - 1) / 2;

    private readonly float[] window = new float[Size];
    private readonly float[] scale = new float[Samples];
    private readonly float[] sum = new float[Samples];
    private readonly Complex[] block = new Complex[Size], twiddle = new Complex[Size];
    private readonly Complex[] part = new Complex[128];

    internal ReuseSpectrum()
    {
        for (int i = 0; i < Size; i++)
        {
            double angle = i * 2 * Math.PI / Size;
            window[i] = (float)(.5 - .5 * Math.Cos(angle));
            twiddle[i] = new() { X = (float)Math.Cos(angle), Y = (float)Math.Sin(angle) };
        }
        for (int f = 0; f < Frames; f++)
            for (int i = 0; i < Size; i++)
            {
                int s = f * Hop - Size / 2 + i;
                if ((uint)s < Samples) scale[s] += window[i] * window[i];
            }
    }

    // Mixed radix 5 x 128. NAudio's unscaled transform has a positive
    // exponent. Conjugate its output for the forward transform of real PCM.
    private void Transform(bool inverse)
    {
        Span<Complex> output = stackalloc Complex[Size];
        output.Clear();
        for (int r = 0; r < 5; r++)
        {
            for (int i = 0; i < 128; i++) part[i] = block[i * 5 + r];
            FastFourierTransform.FFT(false, 7, part);
            for (int k = 0; k < (inverse ? Size : Bins); k++)
            {
                var p = part[k % 128];
                var w = twiddle[k * r % Size];
                output[k].X += p.X * w.X - p.Y * w.Y;
                output[k].Y += p.X * w.Y + p.Y * w.X;
            }
        }
        output.CopyTo(block);
    }

    public void Analyze(ReadOnlySpan<short> pcm, Span<float> input)
    {
        input.Clear();
        for (int f = 0; f < Frames; f++)
        {
            for (int i = 0; i < Size; i++)
            {
                int s = Math.Abs(f * Hop - Size / 2 + i);
                if (s >= Samples) s = 2 * (Samples - 1) - s;
                block[i] = new() { X = pcm[s] / 32768f * window[i] };
            }
            Transform(false);
            for (int k = 0; k < Bins; k++)
            {
                float x = block[k].X, y = k == 0 || k == Bins - 1 ? 0 : -block[k].Y;
                int pos = f * Width + k;
                input[pos] = MathF.Log(1 + MathF.Sqrt(x * x + y * y));
                input[Height * Width + pos] = x == 0 && y == 0 ? 0 : MathF.Atan2(y, x);
            }
        }
    }

    public void Synthesize(ReadOnlySpan<float> magnitude, ReadOnlySpan<float> real,
        ReadOnlySpan<float> imaginary, Span<short> pcm)
    {
        Array.Clear(sum);
        for (int f = 0; f < Frames; f++)
        {
            int zeros = 0;
            for (int k = 0; k < Bins; k++)
            {
                int pos = f * Columns * 2 + k;
                float m = magnitude[pos], x = real[pos], y = imaginary[pos];
                if (!float.IsFinite(m) || !float.IsFinite(x) || !float.IsFinite(y) || m > 12)
                    throw new InferenceException("RE-USE 返回无效的频谱。");
                float gain = MathF.Exp(Math.Max(m, 0)) - 1;
                if (gain == 0) zeros++;
                float norm = MathF.Sqrt(x * x + y * y);
                if (norm == 0) { x = 1; norm = 1; }
                x *= gain / norm;
                y *= gain / norm;
                block[k] = new() { X = x, Y = y };
                if (k > 0 && k < Bins - 1) block[Size - k] = new() { X = x, Y = -y };
            }
            // NVIDIA's sweep artifact suppression, before ISTFT.
            if (zeros > Bins / 2) continue;
            Transform(true);
            for (int i = 0; i < Size; i++)
            {
                int s = f * Hop - Size / 2 + i;
                if ((uint)s < Samples) sum[s] += block[i].X * window[i];
            }
        }
        for (int i = 0; i < Samples; i++)
        {
            float sample = sum[i] * (32768f / Size) / scale[i];
            if (!float.IsFinite(sample)) throw new InferenceException("RE-USE 输出异常。");
            pcm[i] = (short)Math.Clamp(MathF.Round(sample), short.MinValue, short.MaxValue);
        }
    }
}
