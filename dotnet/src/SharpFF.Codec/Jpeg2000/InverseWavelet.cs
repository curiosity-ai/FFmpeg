// Port of the inverse transforms of libavcodec/jpeg2000dwt.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.Jpeg2000;

/// <summary>
/// A wavelet as a series of lifting steps: each adds something to every second sample that depends on the two samples beside it.
/// Steps 0 and 2 change the low band, which holds the even samples, steps 1 and 3 the high band.
/// </summary>
internal interface IWavelet<T> where T : unmanaged
{
    static abstract int Steps { get; }
    static abstract T Lift(int step, T x, T a, T b);
    static abstract Vector256<T> Lift(int step, Vector256<T> x, Vector256<T> a, Vector256<T> b);
    static abstract Vector512<T> Lift(int step, Vector512<T> x, Vector512<T> a, Vector512<T> b);
    /// <summary>A signal of a single sample.</summary>
    static abstract T Single(T x, bool high);
}

/// <summary>The irreversible 9/7 transform. No fused operations: the rounding is that of the C code.</summary>
internal readonly struct Wavelet97 : IWavelet<float>
{
    private const float Alpha = 1.586134342059924f, Beta = 0.052980118572961f, Gamma = 0.882911075530934f, Delta = 0.443506852043971f;
    private const float K = 1.230174104914001f, X = 0.812893066115961f;

    public static int Steps => 4;
    public static float Single(float x, bool high) => x * (high ? K / 2 : X);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Lift(int step, float x, float a, float b) => step switch
    {
        0 => x - Delta * (a + b), 1 => x - Gamma * (a + b), 2 => x + Beta * (a + b), _ => x + Alpha * (a + b),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> Lift(int step, Vector256<float> x, Vector256<float> a, Vector256<float> b) => step switch
    {
        0 => x - Vector256.Create(Delta) * (a + b), 1 => x - Vector256.Create(Gamma) * (a + b),
        2 => x + Vector256.Create(Beta) * (a + b), _ => x + Vector256.Create(Alpha) * (a + b),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<float> Lift(int step, Vector512<float> x, Vector512<float> a, Vector512<float> b) => step switch
    {
        0 => x - Vector512.Create(Delta) * (a + b), 1 => x - Vector512.Create(Gamma) * (a + b),
        2 => x + Vector512.Create(Beta) * (a + b), _ => x + Vector512.Create(Alpha) * (a + b),
    };
}

/// <summary>The reversible 5/3 transform.</summary>
internal readonly struct Wavelet53 : IWavelet<int>
{
    public static int Steps => 2;
    public static int Single(int x, bool high) => high ? x >> 1 : x;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Lift(int step, int x, int a, int b) => step == 0 ? x - (a + b + 2 >> 2) : x + (a + b >> 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> Lift(int step, Vector256<int> x, Vector256<int> a, Vector256<int> b) =>
        step == 0 ? x - (a + b + Vector256.Create(2) >> 2) : x + (a + b >> 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<int> Lift(int step, Vector512<int> x, Vector512<int> a, Vector512<int> b) =>
        step == 0 ? x - (a + b + Vector512.Create(2) >> 2) : x + (a + b >> 1);
}

/// <summary>The 9/7 transform with integers, for bit-exact decoding.</summary>
internal readonly struct Wavelet97Integer : IWavelet<int>
{
    private const int AlphaLess1 = 38413, Beta = 3472, Gamma = 57862, Delta = 29066, K = 80621, X = 53274;

    public static int Steps => 4;
    public static int Single(int x, bool high) => (int)(high ? (long)x * K + (1 << 16) >> 17 : (long)x * X + (1 << 15) >> 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Lift(int step, int x, int a, int b)
    {
        long sum = (long)a + b;
        return step switch
        {
            0 => x - Scale(sum, Delta), 1 => x - Scale(sum, Gamma), 2 => x + Scale(sum, Beta), _ => x + (int)sum + Scale(sum, AlphaLess1),
        };
        static int Scale(long v, int factor) => (int)(v * factor + (1 << 15) >> 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> Lift(int step, Vector256<int> x, Vector256<int> a, Vector256<int> b) => step switch
    {
        0 => x - Scale(a, b, Delta), 1 => x - Scale(a, b, Gamma), 2 => x + Scale(a, b, Beta), _ => x + (a + b) + Scale(a, b, AlphaLess1),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<int> Lift(int step, Vector512<int> x, Vector512<int> a, Vector512<int> b) => step switch
    {
        0 => x - Scale(a, b, Delta), 1 => x - Scale(a, b, Gamma), 2 => x + Scale(a, b, Beta), _ => x + (a + b) + Scale(a, b, AlphaLess1),
    };

    /// <summary>The low half of (a + b) * factor + 0.5 in 16.16 fixed point; the sum has 33 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Scale(Vector256<int> a, Vector256<int> b, int factor)
    {
        var half = Vector256.Create(1L << 15);
        Vector256<long> even, odd;
        if (Avx2.IsSupported)
        {
            var f = Vector256.Create(factor);
            even = Avx2.Multiply(a, f) + Avx2.Multiply(b, f);
            odd = Avx2.Multiply((a.AsUInt64() >> 32).AsInt32(), f) + Avx2.Multiply((b.AsUInt64() >> 32).AsInt32(), f);
        }
        else
        {
            var f = Vector256.Create((long)factor);
            even = ((a.AsInt64() << 32 >> 32) + (b.AsInt64() << 32 >> 32)) * f;
            odd = ((a.AsInt64() >> 32) + (b.AsInt64() >> 32)) * f;
        }
        return Vector256.ConditionalSelect(Vector256.Create(0xffffffffL), even + half >> 16, odd + half << 16).AsInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<int> Scale(Vector512<int> a, Vector512<int> b, int factor)
    {
        if (!Avx512F.IsSupported) return Vector512.Create(Scale(a.GetLower(), b.GetLower(), factor), Scale(a.GetUpper(), b.GetUpper(), factor));
        var half = Vector512.Create(1L << 15);
        var f = Vector512.Create(factor);
        var even = Avx512F.Multiply(a, f) + Avx512F.Multiply(b, f);
        var odd = Avx512F.Multiply((a.AsUInt64() >> 32).AsInt32(), f) + Avx512F.Multiply((b.AsUInt64() >> 32).AsInt32(), f);
        return Vector512.ConditionalSelect(Vector512.Create(0xffffffffL), even + half >> 16, odd + half << 16).AsInt32();
    }
}

/// <summary>The size of a picture of one decomposition level, and whether its first column and line belong to the high band.</summary>
internal readonly record struct WaveletLevel(int Width, int Height, bool HighFirstX, bool HighFirstY);

/// <summary>ff_dwt_decode: puts the subbands of a tile component together.</summary>
internal sealed class InverseWavelet<T, TWavelet> where T : unmanaged where TWavelet : struct, IWavelet<T>
{
    /// <summary>The columns that are transformed together: some cache lines, so that the lines of a high picture stay in the L2 cache.</summary>
    private const int Block = 32;

    private T[] _low = [], _high = [], _lines = [];

    /// <param name="data">Low band first, then high band, in both directions; becomes the picture.</param>
    /// <param name="levels">From the smallest picture to the whole one.</param>
    public void Transform(Span<T> data, int stride, ReadOnlySpan<WaveletLevel> levels)
    {
        if (levels.IsEmpty) return;
        var size = levels[^1];
        int half = size.Width / 2 + 2 + Vector512<T>.Count; // vectors may go beyond the end
        if (_low.Length < half) (_low, _high) = (new T[half], new T[half]);
        if (_lines.Length < size.Height * Block) _lines = new T[size.Height * Block];
        foreach (var l in levels)
        {
            if (l.Width <= 0 || l.Height <= 0) continue;
            for (int y = 0; y < l.Height; y++) TransformLine(data.Slice(y * stride, l.Width), l.HighFirstX);
            for (int x = 0; x < l.Width; x += Block) TransformColumns(data[x..], stride, Math.Min(Block, l.Width - x), l.Height, l.HighFirstY);
        }
    }

    private void TransformLine(Span<T> line, bool highFirst)
    {
        if (line.Length == 1)
        {
            line[0] = TWavelet.Single(line[0], highFirst);
            return;
        }
        // The bands begin at 1, so that there is room for the sample that mirrors the first one.
        int lows = line.Length + (highFirst ? 0 : 1) >> 1, highs = line.Length - lows, first = highFirst ? 1 : 0;
        Span<T> low = _low, high = _high;
        line[..lows].CopyTo(low[1..]);
        line[lows..].CopyTo(high[1..]);
        for (int step = 0; step < TWavelet.Steps; step += 2)
        {
            (high[0], high[highs + 1]) = (high[1], high[highs]);
            var beside = high.Slice(first, lows + 1);
            if (step == 0) Lift<Step0>(low.Slice(1, lows), beside, beside[1..]);
            else Lift<Step2>(low.Slice(1, lows), beside, beside[1..]);

            (low[0], low[lows + 1]) = (low[1], low[lows]);
            beside = low.Slice(1 - first, highs + 1);
            if (step == 0) Lift<Step1>(high.Slice(1, highs), beside, beside[1..]);
            else Lift<Step3>(high.Slice(1, highs), beside, beside[1..]);
        }
        if (highFirst) Interleave(line, high[1..], low[1..]);
        else Interleave(line, low[1..], high[1..]);
    }

    /// <summary>All steps go down the lines together, each two lines behind the one before it.</summary>
    private void TransformColumns(Span<T> data, int stride, int width, int height, bool highFirst)
    {
        int parity = highFirst ? 1 : 0;
        if (height == 1)
        {
            foreach (ref var v in data[..width]) v = TWavelet.Single(v, highFirst);
            return;
        }
        Span<T> lines = _lines;
        int lows = height + 1 - parity >> 1;
        for (int y = 0; y < height; y++)
        {
            int source = (y >> 1) + ((y & 1) == parity ? 0 : lows);
            data.Slice(source * stride, width).CopyTo(lines[(y * Block)..]);
        }
        for (int y = parity; y < height + TWavelet.Steps; y += 2)
        {
            LiftLine<Step0>(lines, y, width, height);
            LiftLine<Step1>(lines, y - 1, width, height);
            if (TWavelet.Steps < 4) continue;
            LiftLine<Step2>(lines, y - 2, width, height);
            LiftLine<Step3>(lines, y - 3, width, height);
        }
        for (int y = 0; y < height; y++) lines.Slice(y * Block, width).CopyTo(data[(y * stride)..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LiftLine<TStep>(Span<T> lines, int y, int width, int height) where TStep : struct, IStep
    {
        if ((uint)y >= (uint)height) return;
        int before = y == 0 ? 1 : y - 1, after = y == height - 1 ? height - 2 : y + 1;
        Lift<TStep>(lines.Slice(y * Block, width), lines.Slice(before * Block, width), lines.Slice(after * Block, width));
    }

    private interface IStep { static abstract int Number { get; } }
    private readonly struct Step0 : IStep { public static int Number => 0; }
    private readonly struct Step1 : IStep { public static int Number => 1; }
    private readonly struct Step2 : IStep { public static int Number => 2; }
    private readonly struct Step3 : IStep { public static int Number => 3; }

    private static void Lift<TStep>(Span<T> x, ReadOnlySpan<T> a, ReadOnlySpan<T> b) where TStep : struct, IStep
    {
        int n = x.Length;
        a = a[..n];
        b = b[..n];
        int i = 0;
        if (Vector512.IsHardwareAccelerated)
        {
            for (; i <= n - Vector512<T>.Count; i += Vector512<T>.Count)
                TWavelet.Lift(TStep.Number, Vector512.Create<T>(x[i..]), Vector512.Create(a[i..]), Vector512.Create(b[i..])).CopyTo(x[i..]);
        }
        for (; i <= n - Vector256<T>.Count; i += Vector256<T>.Count)
            TWavelet.Lift(TStep.Number, Vector256.Create<T>(x[i..]), Vector256.Create(a[i..]), Vector256.Create(b[i..])).CopyTo(x[i..]);
        for (; i < x.Length; i++) x[i] = TWavelet.Lift(TStep.Number, x[i], a[i], b[i]);
    }

    /// <summary>Takes samples from a and b in turn.</summary>
    private static void Interleave(Span<T> line, ReadOnlySpan<T> a, ReadOnlySpan<T> b)
    {
        int i = 0, n = line.Length;
        if (Avx2.IsSupported)
        {
            for (; 2 * i <= n - 16; i += 8)
            {
                Vector256<int> u = Vector256.Create(a[i..]).AsInt32(), v = Vector256.Create(b[i..]).AsInt32();
                Vector256<int> low = Avx2.UnpackLow(u, v), high = Avx2.UnpackHigh(u, v);
                Avx2.Permute2x128(low, high, 0x20).As<int, T>().CopyTo(line[(2 * i)..]);
                Avx2.Permute2x128(low, high, 0x31).As<int, T>().CopyTo(line[(2 * i + 8)..]);
            }
        }
        for (; 2 * i + 1 < n; i++) (line[2 * i], line[2 * i + 1]) = (a[i], b[i]);
        if (2 * i < n) line[2 * i] = a[i];
    }
}
