// Port of the quantisation cost functions of libavcodec/aaccoder.c, aacenc_quantization.h and aacencdsp.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using static SharpFF.Codec.Aac.EncMath;

namespace SharpFF.Codec.Aac;

/// <summary>
/// Quantisation, distortion and bit counting of one band. Everything that is computed per line is vectorised with the scalar
/// code's operations; the sums run in the order of the C code, so the results are bit-identical to it.
/// </summary>
internal sealed class EncQuant
{
    private const int MaxBand = 96;
    /// <summary>c * cbrtf(c), the reconstruction of every escape magnitude c.</summary>
    private static readonly float[] s_esc = MakeEsc();
    /// <summary>Per codebook: code length plus sign bits by index.</summary>
    private static readonly byte[][] s_bits = MakeBits();
    private static readonly Vector256<float> s_powLo = Vector256.Create(AacTables.CodebookVals[10].AsSpan(0, 8)), s_powHi = Vector256.Create(AacTables.CodebookVals[10].AsSpan(8, 8));

    private readonly int[] _q = new int[MaxBand];
    /// <summary>Weighted distortion of the group that starts at the index.</summary>
    private readonly float[] _rd = new float[MaxBand], _rec = new float[MaxBand];

    private struct Cached
    {
        public float Rd, Energy;
        public int Bits, Generation;
        public byte Cb;
    }
    private readonly Cached[] _cache = new Cached[256 * 128];
    private int _generation;

    private static float[] MakeEsc()
    {
        var t = new float[1 << 13];
        for (int c = 0; c < t.Length; c++) t[c] = c * MathF.Cbrt(c);
        return t;
    }

    private static bool IsUnsigned(int cb) => cb is 3 or 4 or >= 7;

    private static byte[][] MakeBits()
    {
        var all = new byte[12][];
        all[0] = [];
        for (int cb = 1; cb < 12; cb++)
        {
            int range = AacEncTables.CbRange[cb];
            var t = all[cb] = (byte[])AacTables.SpectralBits[cb - 1].Clone();
            if (IsUnsigned(cb))
                for (int i = 0; i < t.Length; i++)
                    for (int x = i; x != 0; x /= range)
                        if (x % range != 0) t[i]++;
        }
        return all;
    }

    /// <summary>abs_pow34</summary>
    public static void AbsPow34(Span<float> dst, ReadOnlySpan<float> src)
    {
        dst = dst[..src.Length];
        int i = 0;
        for (; i + 8 <= src.Length; i += 8)
        {
            var a = Vector256.Abs(Vector256.Create(src.Slice(i, 8)));
            Vector256.Sqrt(a * Vector256.Sqrt(a)).CopyTo(dst.Slice(i, 8));
        }
        for (; i < src.Length; i++) dst[i] = PosPow34(MathF.Abs(src[i]));
    }

    /// <summary>find_max_val</summary>
    public static float MaxVal(int groupLen, int size, ReadOnlySpan<float> scaled)
    {
        var m = Vector128<float>.Zero;
        for (int w = 0; w < groupLen; w++)
            for (var s = scaled.Slice(w * 128, size); s.Length >= 4; s = s[4..]) m = Vector128.MaxNative(m, Vector128.Create(s));
        return Max(Max(m[0], m[1]), Max(m[2], m[3]));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Load(ReadOnlySpan<float> s, int i) =>
        i + 8 <= s.Length ? Vector256.Create(s.Slice(i, 8)) : Vector256.Create(Vector128.Create(s.Slice(i, 4)), Vector128<float>.Zero);

    /// <summary>quantize_bands: fills _q for the codebook (with signs and offset for the signed ones).</summary>
    private void Quantize(ReadOnlySpan<float> x, ReadOnlySpan<float> scaled, float q34, int cb, float rounding)
    {
        Span<int> q = _q;
        int max = AacEncTables.CbMaxval[cb];
        Vector256<float> vq = Vector256.Create(q34), vr = Vector256.Create(rounding), vm = Vector256.Create((float)max);
        if (IsUnsigned(cb))
            for (int i = 0; i < x.Length; i += 8)
                Vector256.ConvertToInt32Native(Vector256.MinNative(Load(scaled, i) * vq + vr, vm)).CopyTo(q.Slice(i, 8));
        else
            for (int i = 0; i < x.Length; i += 8)
            {
                var v = Vector256.ConvertToInt32Native(Vector256.MinNative(Load(scaled, i) * vq + vr, vm));
                var neg = Vector256.LessThan(Load(x, i), Vector256<float>.Zero).AsInt32();
                (((v ^ neg) - neg) + Vector256.Create(max)).CopyTo(q.Slice(i, 8));
            }
    }

    private interface IFlag { static abstract bool On { get; } }
    private readonly struct Yes : IFlag { public static bool On => true; }
    private readonly struct No : IFlag { public static bool On => false; }

    /// <summary>quantize_band_cost: the weighted distortion plus the bits of the band.</summary>
    public float Cost(ReadOnlySpan<float> x, ReadOnlySpan<float> scaled, int sf, int cb, float lambda, out int bits) =>
        cb < 5 ? CostCore<No, No>(x, scaled, sf, cb, lambda, out bits, out _) : CostCore<Yes, No>(x, scaled, sf, cb, lambda, out bits, out _);

    /// <summary>quantize_band_cost with the energy of the quantised band.</summary>
    public float Cost(ReadOnlySpan<float> x, ReadOnlySpan<float> scaled, int sf, int cb, float lambda, out int bits, out float energy) =>
        cb < 5 ? CostCore<No, Yes>(x, scaled, sf, cb, lambda, out bits, out energy) : CostCore<Yes, Yes>(x, scaled, sf, cb, lambda, out bits, out energy);

    private float CostCore<TPair, TEnergy>(ReadOnlySpan<float> x, ReadOnlySpan<float> scaled, int sf, int cb, float lambda, out int bits, out float energy)
        where TPair : struct, IFlag where TEnergy : struct, IFlag
    {
        energy = 0;
        bits = 0;
        float cost = 0;
        if (cb == 0 || cb > 11)
        {
            foreach (float c in x) cost += c * c;
            return cost * lambda;
        }
        scaled = scaled[..x.Length];
        int qi = PowSf2Zero - sf + ScaleOnePos - ScaleDiv512;
        float q34 = Pow34Sf[qi], iq = Pow2Sf[PowSf2Zero + sf - ScaleOnePos + ScaleDiv512];
        Span<float> rd = _rd, rec = _rec;
        Span<int> q = _q;
        {
            int max = AacEncTables.CbMaxval[cb], off = IsUnsigned(cb) ? 0 : max;
            Vector256<float> vq = Vector256.Create(q34), vr = Vector256.Create(RoundStandard), vm = Vector256.Create((float)max);
            Vector256<float> lo = s_powLo, hi = s_powHi, viq = Vector256.Create(iq), vl = Vector256.Create(lambda);
            var voff = Vector256.Create(off);
            bool wide = max > 7;
            for (int i = 0; i < x.Length; i += 8)
            {
                Vector256<float> v = Load(x, i), t = Vector256.Abs(v);
                var n = Vector256.ConvertToInt32Native(Vector256.MinNative(Load(scaled, i) * vq + vr, vm));
                var r = Vector256.ShuffleNative(lo, n & Vector256.Create(7));
                if (wide)
                    r = Vector256.ConditionalSelect(Vector256.GreaterThan(n, Vector256.Create(7)).AsSingle(), Vector256.ShuffleNative(hi, n & Vector256.Create(7)), r);
                r *= viq;
                if (off != 0)
                {
                    var neg = Vector256.LessThan(v, Vector256<float>.Zero).AsInt32();
                    n = ((n ^ neg) - neg) + voff;
                }
                n.CopyTo(q.Slice(i, 8));
                if (TEnergy.On) (r * r).CopyTo(rec.Slice(i, 8));
                var d = t - r;
                d *= d;
                Vector256<float> sum;
                if (TPair.On) sum = d + Vector256.ShuffleNative(d, Vector256.Create(1, 1, 3, 3, 5, 5, 7, 7));
                else
                {
                    sum = d + Vector256.ShuffleNative(d, Vector256.Create(1, 1, 1, 1, 5, 5, 5, 5));
                    sum += Vector256.ShuffleNative(d, Vector256.Create(2, 2, 2, 2, 6, 6, 6, 6));
                    sum += Vector256.ShuffleNative(d, Vector256.Create(3, 3, 3, 3, 7, 7, 7, 7));
                }
                (sum * vl).CopyTo(rd.Slice(i, 8));
            }
        }
        q = q[..x.Length];
        rd = rd[..q.Length];
        ReadOnlySpan<byte> table = s_bits[cb];
        int total = 0;
        if (!TPair.On)
        {
            for (int i = 0; i + 3 < q.Length; i += 4)
            {
                int b = table[((q[i] * 3 + q[i + 1]) * 3 + q[i + 2]) * 3 + q[i + 3]];
                cost += rd[i] + b;
                total += b;
            }
        }
        else if (cb != 11)
        {
            int range = AacEncTables.CbRange[cb];
            for (int i = 0; i + 1 < q.Length; i += 2)
            {
                int b = table[q[i] * range + q[i + 1]];
                cost += rd[i] + b;
                total += b;
            }
        }
        else
        {
            for (int i = 0; i + 1 < q.Length; i += 2)
            {
                int q0 = q[i], q1 = q[i + 1], b = table[q0 * 17 + q1];
                float r = rd[i];
                if (((q0 | q1) & 16) != 0) r = Escape<TEnergy>(x, i, q0, q1, Pow2Sf[qi], iq, ref b) * lambda;
                cost += r + b;
                total += b;
            }
        }
        if (TEnergy.On)
        {
            float e = 0;
            foreach (float r in rec[..x.Length]) e += r;
            energy = e;
        }
        bits = total;
        return cost;
    }

    /// <summary>The distortion of a pair with at least one escape; adds the escape bits.</summary>
    private float Escape<TEnergy>(ReadOnlySpan<float> x, int i, int q0, int q1, float q, float iq, ref int bits) where TEnergy : struct, IFlag
    {
        float r0 = Reconstruct(MathF.Abs(x[i]), q0, q, iq, ref bits), r1 = Reconstruct(MathF.Abs(x[i + 1]), q1, q, iq, ref bits);
        if (TEnergy.On) (_rec[i], _rec[i + 1]) = (r0 * r0, r1 * r1);
        r0 = MathF.Abs(x[i]) - r0;
        r1 = MathF.Abs(x[i + 1]) - r1;
        return r0 * r0 + r1 * r1;
    }

    private static float Reconstruct(float t, int n, float q, float iq, ref int bits)
    {
        if (n != 16) return AacTables.CodebookVals[10][n] * iq;
        float clipped = 165140.0f * iq;
        if (t >= clipped)
        {
            bits += 21;
            return clipped;
        }
        int c = EscapeValue(t, q, RoundStandard, 0);
        bits += BitOperations.Log2((uint)c | 1) * 2 - 3;
        return s_esc[c] * iq;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EscapeValue(float t, float q, float rounding, int min) => Math.Clamp((int)Min(PosPow34(t * q) + rounding, 8191), min, 8191);

    /// <summary>quantize_band_cost_bits</summary>
    public int Bits(ReadOnlySpan<float> x, ReadOnlySpan<float> scaled, int sf, int cb)
    {
        if (cb is 0 or > 11) return 0;
        int qi = PowSf2Zero - sf + ScaleOnePos - ScaleDiv512;
        scaled = scaled[..x.Length];
        Quantize(x, scaled, Pow34Sf[qi], cb, RoundStandard);
        Span<int> q = _q.AsSpan(0, x.Length);
        ReadOnlySpan<byte> table = s_bits[cb];
        int total = 0;
        if (cb < 5)
        {
            for (int i = 0; i + 3 < q.Length; i += 4) total += table[((q[i] * 3 + q[i + 1]) * 3 + q[i + 2]) * 3 + q[i + 3]];
            return total;
        }
        int range = AacEncTables.CbRange[cb];
        for (int i = 0; i + 1 < q.Length; i += 2) total += table[q[i] * range + q[i + 1]];
        if (cb == 11)
        {
            float quant = Pow2Sf[qi], iq = Pow2Sf[PowSf2Zero + sf - ScaleOnePos + ScaleDiv512];
            for (int i = 0; i < q.Length; i++)
                if (q[i] == 16) Reconstruct(MathF.Abs(x[i]), 16, quant, iq, ref total);
        }
        return total;
    }

    /// <summary>quantize_and_encode_band</summary>
    public void Encode(ref BitWriter pb, ReadOnlySpan<float> x, Span<float> scaled, int sf, int cb, bool roundToZero)
    {
        if (cb is 0 or > 11) return;
        int qi = PowSf2Zero - sf + ScaleOnePos - ScaleDiv512;
        scaled = scaled[..x.Length];
        AbsPow34(scaled, x);
        float rounding = cb == 11 && roundToZero ? RoundToZero : RoundStandard;
        Quantize(x, scaled, Pow34Sf[qi], cb, rounding);
        ReadOnlySpan<int> q = _q.AsSpan(0, x.Length);
        ReadOnlySpan<byte> bits = AacTables.SpectralBits[cb - 1];
        ReadOnlySpan<ushort> codes = AacTables.SpectralCodes[cb - 1];
        int range = AacEncTables.CbRange[cb], dim = cb < 5 ? 4 : 2;
        bool signs = IsUnsigned(cb);
        for (int i = 0; i < q.Length; i += dim)
        {
            int idx = 0, n = 0;
            uint sign = 0;
            for (int j = i; j < i + dim; j++)
            {
                idx = idx * range + q[j];
                if (!signs || q[j] == 0) continue;
                sign = sign << 1 | (x[j] < 0 ? 1u : 0);
                n++;
            }
            pb.Write(bits[idx] + n, (uint)codes[idx] << n | sign);
            if (cb != 11) continue;
            for (int j = i; j < i + 2; j++)
            {
                if (q[j] != 16) continue;
                int coef = EscapeValue(MathF.Abs(x[j]), Pow2Sf[qi], rounding, 16), len = BitOperations.Log2((uint)coef);
                pb.Write(len - 3, (1u << (len - 3)) - 2);
                pb.Write(len, (uint)coef & ((1u << len) - 1));
            }
        }
    }

    /// <summary>ff_quantize_band_cost_cache_init</summary>
    public void ResetCache()
    {
        if (++_generation != 0) return;
        Array.Clear(_cache);
        _generation = 1;
    }

    /// <summary>quantize_band_cost_cached with lambda 1; band is w * 16 + g.</summary>
    public float CostCached(int band, ReadOnlySpan<float> x, ReadOnlySpan<float> scaled, int sf, int cb, out int bits, out float energy)
    {
        ref Cached e = ref _cache[sf << 7 | band];
        if (e.Generation != _generation || e.Cb != cb)
        {
            e.Rd = Cost(x, scaled, sf, cb, 1.0f, out e.Bits, out e.Energy);
            e.Cb = (byte)cb;
            e.Generation = _generation;
        }
        (bits, energy) = (e.Bits, e.Energy);
        return e.Rd;
    }
}
