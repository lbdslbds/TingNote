namespace TingNote.Core;

// Fixed-duration bins keep the waveform aligned with the WAV, regardless of input buffer size.
public sealed class WaveformHistory
{
    public const int BarsPerSecond = 16;
    private const int SamplesPerBar = StreamingAsr.Rate / BarsPerSecond;
    private readonly int[] peaks = new int[10 * BarsPerSecond];
    private long samplesWritten;

    internal float Append(ReadOnlySpan<short> samples)
    {
        int bufferPeak = 0;
        lock (peaks)
        {
            while (!samples.IsEmpty)
            {
                int slot = (int)(samplesWritten / SamplesPerBar % peaks.Length);
                int offset = (int)(samplesWritten % SamplesPerBar);
                int take = Math.Min(samples.Length, SamplesPerBar - offset);
                int peak = 0;
                foreach (short sample in samples[..take])
                    peak = Math.Max(peak, Math.Abs((int)sample));
                peaks[slot] = offset == 0 ? peak : Math.Max(peaks[slot], peak);
                bufferPeak = Math.Max(bufferPeak, peak);
                samplesWritten += take;
                samples = samples[take..];
            }
        }
        return bufferPeak / 32768f;
    }

    // Include the current partial bin. Return the matching recorded time in seconds.
    public double Read(Span<float> newestFirst)
    {
        lock (peaks)
        {
            long count = (samplesWritten + SamplesPerBar - 1) / SamplesPerBar;
            int length = (int)Math.Min(count, Math.Min(peaks.Length, newestFirst.Length));
            for (int i = 0; i < length; i++)
                newestFirst[i] = peaks[(count - i - 1) % peaks.Length] / 32768f;
            newestFirst[length..].Clear();
            return samplesWritten / (double)StreamingAsr.Rate;
        }
    }
}
