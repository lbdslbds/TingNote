using NAudio.Dsp;

namespace TingNote.Core;

// Kaldi-style log filter banks for the pinned 16 kHz X-ASR model.
internal sealed class LogMel
{
    internal const int Bins = 80, Shift = 160, Length = 400, Padding = (Length - Shift) / 2;
    private const int Size = 512;
    private readonly Complex[] fft = new Complex[Size];
    private readonly float[] window = new float[Length];
    private readonly (int Bin, float Fraction)[] filters = new (int, float)[Size / 2];

    public LogMel()
    {
        for (int i = 0; i < Length; i++)
            window[i] = (float)Math.Pow(.5 - .5 * Math.Cos(2 * Math.PI * i / (Length - 1)), .85);
        static double Mel(double frequency) => Math.Log(1 + frequency / 700);
        double step = (Mel(7600) - Mel(20)) / (Bins + 1);
        for (int i = 0; i < filters.Length; i++)
        {
            double index = (Mel((double)i * StreamingAsr.Rate / Size) - Mel(20)) / step - 1;
            int bin = (int)Math.Floor(index);
            filters[i] = (bin, (float)(index - bin));
        }
    }

    public void Compute(ReadOnlySpan<short> samples, Span<float> mel)
    {
        int sum = 0;
        foreach (short sample in samples) sum += sample;
        float mean = (float)sum / Length;
        float previous = samples[0] - mean;
        for (int i = 0; i < Length; i++)
        {
            float value = samples[i] - mean;
            fft[i] = new Complex { X = (value - .97f * previous) * window[i] / 32768f };
            previous = value;
        }
        fft.AsSpan(Length).Clear();
        // NAudio scales the forward transform by 1/N. For a real signal
        // the unscaled inverse transform has the same power spectrum.
        FastFourierTransform.FFT(false, 9, fft);
        mel.Clear();
        for (int i = 0; i < filters.Length; i++)
        {
            var (bin, fraction) = filters[i];
            var c = fft[i];
            float power = c.X * c.X + c.Y * c.Y;
            if ((uint)bin < Bins) mel[bin] += power * (1 - fraction);
            if ((uint)(bin + 1) < Bins) mel[bin + 1] += power * fraction;
        }
        for (int i = 0; i < Bins; i++) mel[i] = MathF.Log(MathF.Max(1.1920929e-7f, mel[i]));
    }
}
