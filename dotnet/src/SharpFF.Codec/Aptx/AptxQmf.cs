// Port of libavcodec/aptx.h, aptxenc.c, aptxdec.c: the quadrature mirror filters (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.Aptx;

/// <summary>
/// One half-band filter pair, which splits a signal into two bands or joins them. Neither direction depends on the quantizer, so whole
/// blocks go through at once and several outputs are computed side by side.
/// </summary>
internal sealed class AptxQmf(bool outer)
{
    /// <summary>Largest number of output samples per band and call.</summary>
    public const int MaxBlock = 256;
    private const int Taps = 16;

    private static readonly int[] s_outer = [730, -413, -9611, 43626, -121026, 269973, -585547, 2801966, 697128, -160481, 27611, 8478, -10043, 3511, 688, -897];
    private static readonly int[] s_inner = [1033, -584, -13592, 61697, -171156, 381799, -828088, 3962579, 985888, -226954, 39048, 11990, -14203, 4966, 973, -1268];
    private static readonly int[] s_outerMirrored = [.. s_outer.Reverse()], s_innerMirrored = [.. s_inner.Reverse()];

    private readonly int _synthesisShift = outer ? 21 : 22;
    private readonly int[] _first = outer ? s_outer : s_inner, _second = outer ? s_outerMirrored : s_innerMirrored;
    // The samples are in the low halves of 64-bit lanes, as the multiplication wants them; the high halves hold anything.
    private readonly long[] _x0 = new long[Taps - 1 + MaxBlock], _x1 = new long[Taps - 1 + MaxBlock];
    private readonly long[] _y0 = new long[MaxBlock], _y1 = new long[MaxBlock];

    /// <summary>Signed 32 x 32 bit product of the low halves.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<long> Mul(Vector256<long> a, Vector256<long> b) =>
        Avx2.IsSupported ? Avx2.Multiply(a.AsInt32(), b.AsInt32()) : ((a << 32) >> 32) * ((b << 32) >> 32);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<long> Mul(Vector512<long> a, Vector512<long> b) => Avx512F.Multiply(a.AsInt32(), b.AsInt32());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Clip24(Vector256<int> v) => Vector256.Clamp(v, Vector256.Create(-(1 << 23)), Vector256.Create((1 << 23) - 1));

    /// <summary>
    /// dst[n] = clip24(rshift64(sum of c[k] * x[n + k], shift)). Only the low 32 bits of the shifted value count, so the shift may be a logical one.
    /// </summary>
    private static void Convolve(ReadOnlySpan<long> x, Span<long> dst, ReadOnlySpan<int> c, int shift, int count)
    {
        int n = 0;
        c = c[..Taps];
        if (Vector512.IsHardwareAccelerated && Avx512F.IsSupported)
        {
            var round = Vector512.Create(1L << (shift - 1));
            var mask = Vector512.Create((1L << (shift + 1)) - 1);
            for (; n < count; n += 16)
            {
                var from = x.Slice(n, Taps - 1 + 16);
                Vector512<long> a = Vector512<long>.Zero, b = a;
                for (int k = 0; k < Taps; k++)
                {
                    var f = Vector512.Create((long)c[k]);
                    a += Mul(Vector512.Create(from.Slice(k, 8)), f);
                    b += Mul(Vector512.Create(from.Slice(k + 8, 8)), f);
                }
                a = ((a + round) >>> shift) + Vector512.Equals(a & mask, round);
                b = ((b + round) >>> shift) + Vector512.Equals(b & mask, round);
                var lo = Vector512.Create(-(1 << 23));
                var hi = Vector512.Create((1 << 23) - 1);
                Vector512.Clamp(a.AsInt32(), lo, hi).AsInt64().CopyTo(dst.Slice(n, 8));
                Vector512.Clamp(b.AsInt32(), lo, hi).AsInt64().CopyTo(dst.Slice(n + 8, 8));
            }
            return;
        }
        var round4 = Vector256.Create(1L << (shift - 1));
        var mask4 = Vector256.Create((1L << (shift + 1)) - 1);
        for (; n < count; n += 8)
        {
            var from = x.Slice(n, Taps - 1 + 8);
            Vector256<long> a = Vector256<long>.Zero, b = a;
            for (int k = 0; k < Taps; k++)
            {
                var f = Vector256.Create((long)c[k]);
                a += Mul(Vector256.Create(from.Slice(k, 4)), f);
                b += Mul(Vector256.Create(from.Slice(k + 4, 4)), f);
            }
            a = ((a + round4) >>> shift) + Vector256.Equals(a & mask4, round4);
            b = ((b + round4) >>> shift) + Vector256.Equals(b & mask4, round4);
            Clip24(a.AsInt32()).AsInt64().CopyTo(dst.Slice(n, 4));
            Clip24(b.AsInt32()).AsInt64().CopyTo(dst.Slice(n + 4, 4));
        }
    }

    /// <summary>Filters the new samples behind the 15 old ones and keeps the last 15.</summary>
    private static void Run(long[] x, long[] y, int[] c, int shift, int count)
    {
        Convolve(x, y, c, shift, count);
        x.AsSpan(count, Taps - 1).CopyTo(x);
    }

    /// <summary>aptx_qmf_polyphase_analysis for count pairs. Input and output may have room for up to 7 more pairs, which are overwritten.</summary>
    public void Analyze(ReadOnlySpan<int> samples, Span<int> low, Span<int> high, int count)
    {
        Span<long> x0 = _x0.AsSpan(Taps - 1), x1 = _x1.AsSpan(Taps - 1);
        for (int n = 0; n < count; n += 4)
        {
            var pairs = Vector256.Create(samples.Slice(2 * n, 8)).AsInt64();
            (pairs >>> 32).CopyTo(x0.Slice(n, 4));
            pairs.CopyTo(x1.Slice(n, 4));
        }
        Run(_x0, _y0, _first, 23, count);
        Run(_x1, _y1, _second, 23, count);
        for (int n = 0; n < count; n += 8)
        {
            Vector256<int> a = Narrow(_y0, n), b = Narrow(_y1, n);
            Clip24(a + b).CopyTo(low.Slice(n, 8));
            Clip24(a - b).CopyTo(high.Slice(n, 8));
        }
    }

    /// <summary>aptx_qmf_polyphase_synthesis for count samples of each band.</summary>
    public void Synthesize(ReadOnlySpan<int> low, ReadOnlySpan<int> high, Span<int> samples, int count)
    {
        Span<long> x0 = _x0.AsSpan(Taps - 1), x1 = _x1.AsSpan(Taps - 1);
        for (int n = 0; n < count; n += 4)
        {
            Vector128<int> a = Vector128.Create(low.Slice(n, 4)), b = Vector128.Create(high.Slice(n, 4));
            Vector256.WidenLower((a - b).ToVector256()).CopyTo(x0.Slice(n, 4));
            Vector256.WidenLower((a + b).ToVector256()).CopyTo(x1.Slice(n, 4));
        }
        Run(_x0, _y0, _first, _synthesisShift, count);
        Run(_x1, _y1, _second, _synthesisShift, count);
        for (int n = 0; n < count; n += 4)
        {
            Vector256<long> a = Vector256.Create(_y0.AsSpan(n, 4)), b = Vector256.Create(_y1.AsSpan(n, 4));
            (a & Vector256.Create(0xFFFFFFFFL) | b << 32).AsInt32().CopyTo(samples.Slice(2 * n, 8));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Narrow(long[] y, int n) => Vector256.Narrow(Vector256.Create(y.AsSpan(n, 4)), Vector256.Create(y.AsSpan(n + 4, 4)));
}

/// <summary>The filter tree: four samples of the signal are one sample in each of the four subbands.</summary>
internal sealed class AptxQmfTree
{
    /// <summary>Largest number of groups of four samples per call: a multiple of 16.</summary>
    public const int MaxGroups = AptxQmf.MaxBlock / 2;

    private readonly AptxQmf _outer = new(true), _innerLow = new(false), _innerHigh = new(false);
    private readonly int[] _low = new int[2 * MaxGroups], _high = new int[2 * MaxGroups];
    /// <summary>The samples of the subbands.</summary>
    public readonly int[][] Bands = [new int[MaxGroups], new int[MaxGroups], new int[MaxGroups], new int[MaxGroups]];

    public void Analyze(ReadOnlySpan<int> samples, int groups)
    {
        _outer.Analyze(samples, _low, _high, 2 * groups);
        _innerLow.Analyze(_low, Bands[0], Bands[1], groups);
        _innerHigh.Analyze(_high, Bands[2], Bands[3], groups);
    }

    public void Synthesize(Span<int> samples, int groups)
    {
        _innerLow.Synthesize(Bands[0], Bands[1], _low, groups);
        _innerHigh.Synthesize(Bands[2], Bands[3], _high, groups);
        _outer.Synthesize(_low, _high, samples, 2 * groups);
    }
}
