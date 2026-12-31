using System.Runtime.Intrinsics;

namespace TingNote.Core;

// Mamba-1 selective state update. Sequences are independent. Keep just
// 16 states per channel instead of materializing a time x channel x state
// tensor for every layer. The backward output is restored to input order.
internal static class ReuseScan
{
    internal static void Run(int length, bool reverse, ReadOnlySpan<float> a, ReadOnlySpan<float> d,
        ReadOnlySpan<float> u, ReadOnlySpan<float> gate, ReadOnlySpan<float> delta,
        ReadOnlySpan<float> bc, Span<float> output)
    {
        Span<float> state = stackalloc float[256 * 16];
        state.Clear();
        for (int t = 0; t < length; t++)
        {
            var b0 = Vector256.Create(bc[(t * 32)..]);
            var b1 = Vector256.Create(bc[(t * 32 + 8)..]);
            var c0 = Vector256.Create(bc[(t * 32 + 16)..]);
            var c1 = Vector256.Create(bc[(t * 32 + 24)..]);
            int dest = (reverse ? length - 1 - t : t) * 256;
            for (int i = 0; i < 256; i++)
            {
                int offset = i * 16, pos = t * 256 + i;
                var dt = Vector256.Create(delta[pos]);
                var du = Vector256.Create(delta[pos] * u[pos]);
                var lo = Vector256.Exp(dt * Vector256.Create(a[offset..]));
                var hi = Vector256.Exp(dt * Vector256.Create(a[(offset + 8)..]));
                lo = Vector256.MultiplyAddEstimate(lo, Vector256.Create((ReadOnlySpan<float>)state[offset..]), du * b0);
                hi = Vector256.MultiplyAddEstimate(hi, Vector256.Create((ReadOnlySpan<float>)state[(offset + 8)..]), du * b1);
                lo.CopyTo(state[offset..]);
                hi.CopyTo(state[(offset + 8)..]);
                float y = Vector256.Sum(Vector256.MultiplyAddEstimate(lo, c0, hi * c1));
                output[dest + i] = (y + d[i] * u[pos]) * gate[pos] / 64f;
            }
        }
    }
}
