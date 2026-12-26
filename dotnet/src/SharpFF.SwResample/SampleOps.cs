// Port of libswresample/resample_template.c, rematrix_template.c, dither_template.c and their x86 assembly (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;
using static SharpFF.SwResample.SampleConvert;

namespace SharpFF.SwResample;

/// <summary>Everything that depends on the internal sample type.</summary>
internal interface ISampleOps<T> where T : unmanaged
{
    /// <summary>Contiguous conversion of byte samples (packed format id) to T.</summary>
    static abstract void Read(SampleFormat packed, ReadOnlySpan<byte> src, Span<T> dst, bool asm);
    static abstract void Write(SampleFormat packed, ReadOnlySpan<T> src, Span<byte> dst, bool asm);
    static abstract T Coefficient(double v, double norm);
    static abstract int ResampleCommon<TOps>(FilterBank<T, TOps> c, Span<T> dst, ReadOnlySpan<T> src, bool update) where TOps : ISampleOps<T>;
    static abstract int ResampleLinear<TOps>(FilterBank<T, TOps> c, Span<T> dst, ReadOnlySpan<T> src, bool update) where TOps : ISampleOps<T>;
    static abstract void Mix1(Span<T> o, ReadOnlySpan<T> a, Rematrix m, int ia);
    static abstract void Mix2(Span<T> o, ReadOnlySpan<T> a, ReadOnlySpan<T> b, Rematrix m, int ia, int ib);
    /// <summary>Weighted sum of three or more inputs; <paramref name="outCh"/> lists (channel, coefficient index).</summary>
    static abstract void MixN(Span<T> o, Channel<T>[] inputs, Rematrix m, int outCh);
    /// <summary>The 5.1/7.1 to stereo special cases; same result as MixN except for the order of float additions.</summary>
    static abstract void MixToStereo(Span<T> l, Span<T> r, Channel<T>[] inputs, Rematrix m);
    static abstract T FromDouble(double v);
    static abstract double ToDouble(T v);
    static abstract void AddNoise(Span<T> samples, ReadOnlySpan<T> noise);
}

/// <summary>Walks the filter bank position: shared by all resample loops.</summary>
internal ref struct PhaseWalker<T> where T : unmanaged
{
    private readonly ReadOnlySpan<T> _bank;
    private readonly int _phaseCount, _alloc, _div, _mod, _srcIncr;
    public int Index, Frac, Sample;

    public static PhaseWalker<T> Create<TOps>(FilterBank<T, TOps> c) where TOps : ISampleOps<T> => new(c.Filter, c.PhaseCount, c.FilterAlloc, c.DstIncrDiv, c.DstIncrMod, c.SrcIncr, c.Index, c.Frac);

    private PhaseWalker(T[] bank, int phaseCount, int alloc, int div, int mod, int srcIncr, int index, int frac)
    {
        _bank = bank;
        (_phaseCount, _alloc, _div, _mod, _srcIncr, Index, Frac) = (phaseCount, alloc, div, mod, srcIncr, index, frac);
        Wrap();
    }

    public readonly ReadOnlySpan<T> Taps { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _bank.Slice(_alloc * Index, _alloc); }
    public readonly ReadOnlySpan<T> NextTaps { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _bank.Slice(_alloc * (Index + 1), _alloc); }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Wrap() { while (Index >= _phaseCount) { Sample++; Index -= _phaseCount; } }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Next()
    {
        Frac += _mod;
        Index += _div;
        if (Frac >= _srcIncr) { Frac -= _srcIncr; Index++; }
        Wrap();
    }

    public readonly int Finish<TOps>(FilterBank<T, TOps> c, bool update) where TOps : ISampleOps<T>
    {
        if (update) (c.Frac, c.Index) = (Frac, Index);
        return Sample;
    }
}

internal readonly struct FloatOps : ISampleOps<float>
{
    public static void Read(SampleFormat f, ReadOnlySpan<byte> s, Span<float> d, bool asm)
    {
        switch (f)
        {
            case SampleFormat.U8: FromBytes<byte, float>(s, d, asm, Conv); break;
            case SampleFormat.S16: FromBytes<short, float>(s, d, asm, Conv); break;
            case SampleFormat.S32: FromBytes<int, float>(s, d, asm, Conv); break;
            case SampleFormat.S64: FromBytes<long, float>(s, d, asm, Conv); break;
            case SampleFormat.Flt: Load(s, d); break;
            default: FromBytes<double, float>(s, d, asm, Conv); break;
        }
    }

    public static void Write(SampleFormat f, ReadOnlySpan<float> s, Span<byte> d, bool asm)
    {
        switch (f)
        {
            case SampleFormat.U8: ToBytes<float, byte>(s, d, asm, Conv); break;
            case SampleFormat.S16: ToBytes<float, short>(s, d, asm, Conv); break;
            case SampleFormat.S32: ToBytes<float, int>(s, d, asm, Conv); break;
            case SampleFormat.S64: ToBytes<float, long>(s, d, asm, Conv); break;
            case SampleFormat.Flt: Store(s, d); break;
            default: ToBytes<float, double>(s, d, asm, Conv); break;
        }
    }

    public static float Coefficient(double v, double norm) => (float)(v * 1 / norm);
    public static float FromDouble(double v) => (float)v;
    public static double ToDouble(float v) => v;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> MulAdd(Vector256<float> a, Vector256<float> b, Vector256<float> c) => Fma.IsSupported ? Fma.MultiplyAdd(a, b, c) : a * b + c;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Sum(Vector128<float> v)
    {
        v += Vector128.Shuffle(v, Vector128.Create(2, 3, 2, 3));
        return v[0] + v[1];
    }

    public static int ResampleCommon<TOps>(FilterBank<float, TOps> c, Span<float> dst, ReadOnlySpan<float> src, bool update) where TOps : ISampleOps<float>
    {
        var w = PhaseWalker<float>.Create(c);
        for (int n = 0; n < dst.Length; n++)
        {
            var taps = w.Taps;
            var s = src.Slice(w.Sample, taps.Length);
            var m = Vector256<float>.Zero;
            while (taps.Length >= 16 && s.Length >= 16)
            {
                m = MulAdd(Vector256.Create(s), Vector256.Create(taps), m);
                m = MulAdd(Vector256.Create(s[8..]), Vector256.Create(taps[8..]), m);
                s = s[16..];
                taps = taps[16..];
            }
            if (taps.Length >= 8)
            {
                m = MulAdd(Vector256.Create(s), Vector256.Create(taps), m);
                s = s[8..];
                taps = taps[8..];
            }
            dst[n] = Sum(m.GetLower() + m.GetUpper());
            w.Next();
        }
        return w.Finish(c, update);
    }

    public static int ResampleLinear<TOps>(FilterBank<float, TOps> c, Span<float> dst, ReadOnlySpan<float> src, bool update) where TOps : ISampleOps<float>
    {
        var w = PhaseWalker<float>.Create(c);
        float inv = 1f / c.SrcIncr;
        for (int n = 0; n < dst.Length; n++)
        {
            var taps = w.Taps;
            var taps2 = w.NextTaps;
            var s = src.Slice(w.Sample, taps.Length);
            Vector256<float> m0 = default, m2 = default;
            while (taps.Length >= 8)
            {
                var x = Vector256.Create(s);
                m2 = MulAdd(x, Vector256.Create(taps2), m2);
                m0 = MulAdd(x, Vector256.Create(taps), m0);
                s = s[8..];
                taps = taps[8..];
                taps2 = taps2[8..];
            }
            var v = m0.GetLower() + m0.GetUpper();
            var d = m2.GetLower() + m2.GetUpper() - v;
            var f = Vector128.Create(w.Frac * inv);
            dst[n] = Sum(Fma.IsSupported ? Fma.MultiplyAdd(d, f, v) : v + d * f);
            w.Next();
        }
        return w.Finish(c, update);
    }

    public static void Mix1(Span<float> o, ReadOnlySpan<float> a, Rematrix m, int ia)
    {
        float k = m.Flt[ia];
        o = o[..a.Length];
        while (a.Length >= 8) { (Vector256.Create(a) * k).CopyTo(o); a = a[8..]; o = o[8..]; }
        for (int i = 0; i < a.Length; i++) o[i] = k * a[i];
    }

    public static void Mix2(Span<float> o, ReadOnlySpan<float> a, ReadOnlySpan<float> b, Rematrix m, int ia, int ib)
    {
        float ka = m.Flt[ia], kb = m.Flt[ib];
        o = o[..a.Length];
        b = b[..a.Length];
        while (a.Length >= 8)
        {
            (Vector256.Create(a) * ka + Vector256.Create(b) * kb).CopyTo(o);
            a = a[8..];
            b = b[8..];
            o = o[8..];
        }
        b = b[..a.Length];
        o = o[..a.Length];
        for (int i = 0; i < a.Length; i++) o[i] = ka * a[i] + kb * b[i];
    }

    private static void Accumulate(Span<float> o, ReadOnlySpan<float> a, float k)
    {
        a = a[..o.Length];
        while (a.Length >= 8) { (Vector256.Create((ReadOnlySpan<float>)o) + Vector256.Create(a) * k).CopyTo(o); a = a[8..]; o = o[8..]; }
        for (int i = 0; i < a.Length; i++) o[i] += a[i] * k;
    }

    public static void MixN(Span<float> o, Channel<float>[] inputs, Rematrix m, int outCh)
    {
        o.Clear();
        foreach (int j in m.Sources[outCh]) Accumulate(o, inputs[j].Span(o.Length), m.Flt[outCh * m.In + j]);
    }

    public static void MixToStereo(Span<float> l, Span<float> r, Channel<float>[] c, Rematrix m)
    {
        int n = m.In;
        Mix2(l, c[2].Span(l.Length), c[3].Span(l.Length), m, 2, 3);
        l.CopyTo(r);
        for (int j = 0; j < n; j += j == 0 ? 4 : 2)
        {
            Accumulate(l, c[j].Span(l.Length), m.Flt[j]);
            Accumulate(r, c[j + 1].Span(r.Length), m.Flt[n + j + 1]);
        }
    }

    public static void AddNoise(Span<float> s, ReadOnlySpan<float> noise) { noise = noise[..s.Length]; for (int i = 0; i < s.Length; i++) s[i] += noise[i]; }
}

internal readonly struct DoubleOps : ISampleOps<double>
{
    public static void Read(SampleFormat f, ReadOnlySpan<byte> s, Span<double> d, bool asm)
    {
        switch (f)
        {
            case SampleFormat.U8: FromBytes<byte, double>(s, d, asm, Conv); break;
            case SampleFormat.S16: FromBytes<short, double>(s, d, asm, Conv); break;
            case SampleFormat.S32: FromBytes<int, double>(s, d, asm, Conv); break;
            case SampleFormat.S64: FromBytes<long, double>(s, d, asm, Conv); break;
            case SampleFormat.Flt: FromBytes<float, double>(s, d, asm, Conv); break;
            default: Load(s, d); break;
        }
    }

    public static void Write(SampleFormat f, ReadOnlySpan<double> s, Span<byte> d, bool asm)
    {
        switch (f)
        {
            case SampleFormat.U8: ToBytes<double, byte>(s, d, asm, Conv); break;
            case SampleFormat.S16: ToBytes<double, short>(s, d, asm, Conv); break;
            case SampleFormat.S32: ToBytes<double, int>(s, d, asm, Conv); break;
            case SampleFormat.S64: ToBytes<double, long>(s, d, asm, Conv); break;
            case SampleFormat.Flt: ToBytes<double, float>(s, d, asm, Conv); break;
            default: Store(s, d); break;
        }
    }

    public static double Coefficient(double v, double norm) => v * 1 / norm;
    public static double FromDouble(double v) => v;
    public static double ToDouble(double v) => v;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> MulAdd(Vector256<double> a, Vector256<double> b, Vector256<double> c) => Fma.IsSupported ? Fma.MultiplyAdd(a, b, c) : a * b + c;

    public static int ResampleCommon<TOps>(FilterBank<double, TOps> c, Span<double> dst, ReadOnlySpan<double> src, bool update) where TOps : ISampleOps<double>
    {
        var w = PhaseWalker<double>.Create(c);
        int len = MathUtil.Align(c.FilterLength, 4);
        for (int n = 0; n < dst.Length; n++)
        {
            var taps = w.Taps[..len];
            var s = src.Slice(w.Sample, len);
            var m = Vector256<double>.Zero;
            while (taps.Length >= 8 && s.Length >= 8)
            {
                m = MulAdd(Vector256.Create(s), Vector256.Create(taps), m);
                m = MulAdd(Vector256.Create(s[4..]), Vector256.Create(taps[4..]), m);
                s = s[8..];
                taps = taps[8..];
            }
            if (taps.Length >= 4)
            {
                m = MulAdd(Vector256.Create(s), Vector256.Create(taps), m);
                s = s[4..];
                taps = taps[4..];
            }
            var v = m.GetLower() + m.GetUpper();
            dst[n] = v[0] + v[1];
            w.Next();
        }
        return w.Finish(c, update);
    }

    public static int ResampleLinear<TOps>(FilterBank<double, TOps> c, Span<double> dst, ReadOnlySpan<double> src, bool update) where TOps : ISampleOps<double>
    {
        var w = PhaseWalker<double>.Create(c);
        int len = MathUtil.Align(c.FilterLength, 4);
        double inv = 1.0 / c.SrcIncr;
        for (int n = 0; n < dst.Length; n++)
        {
            var taps = w.Taps[..len];
            var taps2 = w.NextTaps[..len];
            var s = src.Slice(w.Sample, len);
            Vector256<double> m0 = default, m2 = default;
            while (taps.Length >= 4)
            {
                var x = Vector256.Create(s);
                m2 = MulAdd(x, Vector256.Create(taps2), m2);
                m0 = MulAdd(x, Vector256.Create(taps), m0);
                s = s[4..];
                taps = taps[4..];
                taps2 = taps2[4..];
            }
            var v = m0.GetLower() + m0.GetUpper();
            var d = m2.GetLower() + m2.GetUpper() - v;
            var f = Vector128.Create(w.Frac * inv);
            v = Fma.IsSupported ? Fma.MultiplyAdd(d, f, v) : v + d * f;
            dst[n] = v[0] + v[1];
            w.Next();
        }
        return w.Finish(c, update);
    }

    public static void Mix1(Span<double> o, ReadOnlySpan<double> a, Rematrix m, int ia)
    {
        double k = m.Dbl[ia];
        o = o[..a.Length];
        for (int i = 0; i < a.Length; i++) o[i] = k * a[i];
    }

    public static void Mix2(Span<double> o, ReadOnlySpan<double> a, ReadOnlySpan<double> b, Rematrix m, int ia, int ib)
    {
        double ka = m.Dbl[ia], kb = m.Dbl[ib];
        o = o[..a.Length];
        b = b[..a.Length];
        while (a.Length >= 4)
        {
            (Vector256.Create(a) * ka + Vector256.Create(b) * kb).CopyTo(o);
            a = a[4..];
            b = b[4..];
            o = o[4..];
        }
        b = b[..a.Length];
        o = o[..a.Length];
        for (int i = 0; i < a.Length; i++) o[i] = ka * a[i] + kb * b[i];
    }

    private static void Accumulate(Span<double> o, ReadOnlySpan<double> a, double k)
    {
        a = a[..o.Length];
        while (a.Length >= 4) { (Vector256.Create((ReadOnlySpan<double>)o) + Vector256.Create(a) * k).CopyTo(o); a = a[4..]; o = o[4..]; }
        for (int i = 0; i < a.Length; i++) o[i] += a[i] * k;
    }

    public static void MixN(Span<double> o, Channel<double>[] inputs, Rematrix m, int outCh)
    {
        o.Clear();
        foreach (int j in m.Sources[outCh]) Accumulate(o, inputs[j].Span(o.Length), m.Dbl[outCh * m.In + j]);
    }

    public static void MixToStereo(Span<double> l, Span<double> r, Channel<double>[] c, Rematrix m)
    {
        int n = m.In;
        Mix2(l, c[2].Span(l.Length), c[3].Span(l.Length), m, 2, 3);
        l.CopyTo(r);
        for (int j = 0; j < n; j += j == 0 ? 4 : 2)
        {
            Accumulate(l, c[j].Span(l.Length), m.Dbl[j]);
            Accumulate(r, c[j + 1].Span(r.Length), m.Dbl[n + j + 1]);
        }
    }

    public static void AddNoise(Span<double> s, ReadOnlySpan<double> noise) { noise = noise[..s.Length]; for (int i = 0; i < s.Length; i++) s[i] += noise[i]; }
}

internal readonly struct Int16Ops : ISampleOps<short>
{
    public static void Read(SampleFormat f, ReadOnlySpan<byte> s, Span<short> d, bool asm)
    {
        switch (f)
        {
            case SampleFormat.U8: FromBytes<byte, short>(s, d, asm, Conv); break;
            case SampleFormat.S16: Load(s, d); break;
            case SampleFormat.S32: FromBytes<int, short>(s, d, asm, Conv); break;
            case SampleFormat.S64: FromBytes<long, short>(s, d, asm, Conv); break;
            case SampleFormat.Flt: FromBytes<float, short>(s, d, asm, Conv); break;
            default: FromBytes<double, short>(s, d, asm, Conv); break;
        }
    }

    public static void Write(SampleFormat f, ReadOnlySpan<short> s, Span<byte> d, bool asm)
    {
        switch (f)
        {
            case SampleFormat.U8: ToBytes<short, byte>(s, d, asm, Conv); break;
            case SampleFormat.S16: Store(s, d); break;
            case SampleFormat.S32: ToBytes<short, int>(s, d, asm, Conv); break;
            case SampleFormat.S64: ToBytes<short, long>(s, d, asm, Conv); break;
            case SampleFormat.Flt: ToBytes<short, float>(s, d, asm, Conv); break;
            default: ToBytes<short, double>(s, d, asm, Conv); break;
        }
    }

    public static short Coefficient(double v, double norm) => MathUtil.ClipInt16((int)Lrintf((float)(v * (1 << 15) / norm)));
    public static short FromDouble(double v) => (short)v;
    public static double ToDouble(short v) => v;

    // sse2: pmaddwd sums with 32-bit wrap around, then psrad 15 and packssdw
    public static int ResampleCommon<TOps>(FilterBank<short, TOps> c, Span<short> dst, ReadOnlySpan<short> src, bool update) where TOps : ISampleOps<short>
    {
        var w = PhaseWalker<short>.Create(c);
        for (int n = 0; n < dst.Length; n++)
        {
            var taps = w.Taps;
            dst[n] = MathUtil.ClipInt16((0x4000 + Dot(src.Slice(w.Sample, taps.Length), taps)) >> 15);
            w.Next();
        }
        return w.Finish(c, update);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Dot(ReadOnlySpan<short> s, ReadOnlySpan<short> t)
    {
        if (Sse2.IsSupported)
        {
            var m = Vector128<int>.Zero;
            if (Avx2.IsSupported)
            {
                var w = Vector256<int>.Zero;
                while (t.Length >= 32 && s.Length >= 32)
                {
                    w += Avx2.MultiplyAddAdjacent(Vector256.Create(s), Vector256.Create(t)) + Avx2.MultiplyAddAdjacent(Vector256.Create(s[16..]), Vector256.Create(t[16..]));
                    s = s[32..];
                    t = t[32..];
                }
                while (t.Length >= 16 && s.Length >= 16)
                {
                    w += Avx2.MultiplyAddAdjacent(Vector256.Create(s), Vector256.Create(t));
                    s = s[16..];
                    t = t[16..];
                }
                m = w.GetLower() + w.GetUpper();
            }
            while (t.Length >= 8)
            {
                m += Sse2.MultiplyAddAdjacent(Vector128.Create(s), Vector128.Create(t));
                s = s[8..];
                t = t[8..];
            }
            return Vector128.Sum(m);
        }
        int sum = 0;
        s = s[..t.Length];
        for (int i = 0; i < t.Length; i++) sum += s[i] * t[i];
        return sum;
    }

    public static int ResampleLinear<TOps>(FilterBank<short, TOps> c, Span<short> dst, ReadOnlySpan<short> src, bool update) where TOps : ISampleOps<short>
    {
        var w = PhaseWalker<short>.Create(c);
        int srcIncr = c.SrcIncr;
        for (int n = 0; n < dst.Length; n++)
        {
            var taps = w.Taps;
            var s = src.Slice(w.Sample, taps.Length);
            int val = 0x4000 + Dot(s, taps), v2 = 0x4000 + Dot(s, w.NextTaps);
            val += (int)((v2 - val) * (long)w.Frac / srcIncr);
            dst[n] = MathUtil.ClipInt16(val >> 15);
            w.Next();
        }
        return w.Finish(c, update);
    }

    /// <summary>Quantised coefficient and shift used by the sse2 mixers.</summary>
    private static (int Coef, int Shift) Simd(Rematrix m, int i) => (m.SimdCoef[i], m.SimdShift[i]);

    public static void Mix1(Span<short> o, ReadOnlySpan<short> a, Rematrix m, int ia)
    {
        int len = a.Length & ~15;
        var (k, sh) = Simd(m, ia);
        int r = 1 << sh >> 1;
        for (int i = 0; i < len; i++) o[i] = MathUtil.ClipInt16((k * a[i] + r) >> sh);
        k = m.Int[ia];
        for (int i = len; i < a.Length; i++) { int v = (k * a[i] + 16384) >> 15; o[i] = m.Clip ? MathUtil.ClipInt16(v) : (short)v; }
    }

    public static void Mix2(Span<short> o, ReadOnlySpan<short> a, ReadOnlySpan<short> b, Rematrix m, int ia, int ib)
    {
        int len = a.Length & ~15;
        var (ka, sh) = Simd(m, ia);
        int kb = Simd(m, ib).Coef, r = 1 << sh >> 1;
        b = b[..a.Length];
        o = o[..a.Length];
        if (Sse2.IsSupported)
        {
            var k = Vector128.Create(ka & 0xFFFF | kb << 16).AsInt16();
            var vr = Vector128.Create(r);
            for (int i = 0; i < len; i += 8)
            {
                Vector128<short> x = Vector128.Create(a[i..]), y = Vector128.Create(b[i..]);
                Sse2.PackSignedSaturate((Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(x, y), k) + vr) >> sh, (Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(x, y), k) + vr) >> sh).CopyTo(o[i..]);
            }
        }
        else for (int i = 0; i < len; i++) o[i] = MathUtil.ClipInt16((ka * a[i] + kb * b[i] + r) >> sh);
        (ka, kb) = (m.Int[ia], m.Int[ib]);
        for (int i = len; i < a.Length; i++) { int v = (ka * a[i] + kb * b[i] + 16384) >> 15; o[i] = m.Clip ? MathUtil.ClipInt16(v) : (short)v; }
    }

    public static void MixN(Span<short> o, Channel<short>[] inputs, Rematrix m, int outCh)
    {
        Span<int> acc = stackalloc int[Math.Min(o.Length, Chunk)];
        for (int pos = 0; pos < o.Length; pos += Chunk)
        {
            int n = Math.Min(Chunk, o.Length - pos);
            acc[..n].Fill(16384);
            foreach (int j in m.Sources[outCh]) Accumulate(acc[..n], inputs[j].Span(o.Length).Slice(pos, n), m.IntPlain[outCh * m.In + j]);
            for (int i = 0; i < n; i++) o[pos + i] = (short)(acc[i] >> 15);
        }
    }

    private static void Accumulate(Span<int> acc, ReadOnlySpan<short> a, int k)
    {
        a = a[..acc.Length];
        while (a.Length >= 16)
        {
            var (lo, hi) = Vector256.Widen(Vector256.Create(a));
            (Vector256.Create((ReadOnlySpan<int>)acc) + lo * k).CopyTo(acc);
            (Vector256.Create((ReadOnlySpan<int>)acc[8..]) + hi * k).CopyTo(acc[8..]);
            a = a[16..];
            acc = acc[16..];
        }
        for (int i = 0; i < a.Length; i++) acc[i] += a[i] * k;
    }

    public static void MixToStereo(Span<short> l, Span<short> r, Channel<short>[] c, Rematrix m)
    {
        Side(l, 0);
        Side(r, 1);
        void Side(Span<short> o, int side)
        {
            Span<int> acc = stackalloc int[Math.Min(o.Length, Chunk)];
            for (int pos = 0; pos < o.Length; pos += Chunk)
            {
                int n = Math.Min(Chunk, o.Length - pos), len = o.Length;
                acc[..n].Fill(16384);
                Accumulate(acc[..n], c[2].Span(len).Slice(pos, n), m.Int[2]);
                Accumulate(acc[..n], c[3].Span(len).Slice(pos, n), m.Int[3]);
                for (int j = 0; j < m.In; j += j == 0 ? 4 : 2) Accumulate(acc[..n], c[j + side].Span(len).Slice(pos, n), m.Int[side * m.In + j + side]);
                for (int i = 0; i < n; i++) { int v = acc[i] >> 15; o[pos + i] = m.Clip ? MathUtil.ClipInt16(v) : (short)v; }
            }
        }
    }

    // mix_2_1 with native_one coefficients (16384, shift 14 / 32768, shift 15)
    public static void AddNoise(Span<short> s, ReadOnlySpan<short> noise)
    {
        noise = noise[..s.Length];
        int len = s.Length & ~15;
        for (int i = 0; i < len; i++) s[i] = MathUtil.ClipInt16(s[i] + noise[i]);
        for (int i = len; i < s.Length; i++) s[i] = (short)(s[i] + noise[i]);
    }
}

internal readonly struct Int32Ops : ISampleOps<int>
{
    public static void Read(SampleFormat f, ReadOnlySpan<byte> s, Span<int> d, bool asm)
    {
        switch (f)
        {
            case SampleFormat.U8: FromBytes<byte, int>(s, d, asm, Conv); break;
            case SampleFormat.S16: FromBytes<short, int>(s, d, asm, Conv); break;
            case SampleFormat.S32: Load(s, d); break;
            case SampleFormat.S64: FromBytes<long, int>(s, d, asm, Conv); break;
            case SampleFormat.Flt: FromBytes<float, int>(s, d, asm, Conv); break;
            default: FromBytes<double, int>(s, d, asm, Conv); break;
        }
    }

    public static void Write(SampleFormat f, ReadOnlySpan<int> s, Span<byte> d, bool asm)
    {
        switch (f)
        {
            case SampleFormat.U8: ToBytes<int, byte>(s, d, asm, Conv); break;
            case SampleFormat.S16: ToBytes<int, short>(s, d, asm, Conv); break;
            case SampleFormat.S32: Store(s, d); break;
            case SampleFormat.S64: ToBytes<int, long>(s, d, asm, Conv); break;
            case SampleFormat.Flt: ToBytes<int, float>(s, d, asm, Conv); break;
            default: ToBytes<int, double>(s, d, asm, Conv); break;
        }
    }

    public static int Coefficient(double v, double norm) => MathUtil.ClipInt32(Lrint(v * (1 << 30) / norm));
    public static int FromDouble(double v) => (int)v;
    public static double ToDouble(int v) => v;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Dot(ReadOnlySpan<int> s, ReadOnlySpan<int> t)
    {
        long sum = 0;
        if (Avx2.IsSupported)
        {
            var m = Vector256<long>.Zero;
            while (t.Length >= 8)
            {
                Vector256<int> x = Vector256.Create(s), y = Vector256.Create(t);
                m += Avx2.Multiply(x, y) + Avx2.Multiply((x.AsInt64() >>> 32).AsInt32(), (y.AsInt64() >>> 32).AsInt32());
                s = s[8..];
                t = t[8..];
            }
            return Vector256.Sum(m);
        }
        s = s[..t.Length];
        for (int i = 0; i < t.Length; i++) sum += (long)s[i] * t[i];
        return sum;
    }

    public static int ResampleCommon<TOps>(FilterBank<int, TOps> c, Span<int> dst, ReadOnlySpan<int> src, bool update) where TOps : ISampleOps<int>
    {
        var w = PhaseWalker<int>.Create(c);
        for (int n = 0; n < dst.Length; n++)
        {
            var taps = w.Taps;
            dst[n] = MathUtil.ClipInt32(((1 << 29) + Dot(src.Slice(w.Sample, taps.Length), taps)) >> 30);
            w.Next();
        }
        return w.Finish(c, update);
    }

    public static int ResampleLinear<TOps>(FilterBank<int, TOps> c, Span<int> dst, ReadOnlySpan<int> src, bool update) where TOps : ISampleOps<int>
    {
        var w = PhaseWalker<int>.Create(c);
        for (int n = 0; n < dst.Length; n++)
        {
            var taps = w.Taps;
            var s = src.Slice(w.Sample, taps.Length);
            long val = (1 << 29) + Dot(s, taps), v2 = (1 << 29) + Dot(s, w.NextTaps);
            val += (v2 - val) / c.SrcIncr * w.Frac;
            dst[n] = MathUtil.ClipInt32(val >> 30);
            w.Next();
        }
        return w.Finish(c, update);
    }

    public static void Mix1(Span<int> o, ReadOnlySpan<int> a, Rematrix m, int ia)
    {
        long k = m.Int[ia];
        o = o[..a.Length];
        for (int i = 0; i < a.Length; i++) o[i] = (int)((k * a[i] + 16384) >> 15);
    }

    public static void Mix2(Span<int> o, ReadOnlySpan<int> a, ReadOnlySpan<int> b, Rematrix m, int ia, int ib)
    {
        long ka = m.Int[ia], kb = m.Int[ib];
        o = o[..a.Length];
        b = b[..a.Length];
        for (int i = 0; i < a.Length; i++) o[i] = (int)((ka * a[i] + kb * b[i] + 16384) >> 15);
    }

    // The C code has no s32 path for three or more inputs (it treats the buffers as int16); mixing in 64 bits is the evident intent.
    public static void MixN(Span<int> o, Channel<int>[] inputs, Rematrix m, int outCh)
    {
        for (int i = 0; i < o.Length; i++)
        {
            long v = 16384;
            foreach (int j in m.Sources[outCh]) v += inputs[j].Array[inputs[j].Offset + i] * (long)m.Int[outCh * m.In + j];
            o[i] = (int)(v >> 15);
        }
    }

    public static void MixToStereo(Span<int> l, Span<int> r, Channel<int>[] c, Rematrix m)
    {
        MixN(l, c, m, 0);
        MixN(r, c, m, 1);
    }

    public static void AddNoise(Span<int> s, ReadOnlySpan<int> noise) { noise = noise[..s.Length]; for (int i = 0; i < s.Length; i++) s[i] = (int)((32768L * s[i] + 32768L * noise[i] + 16384) >> 15); }
}
