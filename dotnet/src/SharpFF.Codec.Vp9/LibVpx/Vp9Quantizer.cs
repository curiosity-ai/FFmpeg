// Port of libvpx vp9/encoder/vp9_quantize.c and vpx_dsp/quantize.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.LibVpx;

/// <summary>The factors of one quantizer index for luma or chroma; index 0 is for the constant term, 1 for the others.</summary>
internal sealed partial class Vp9Quantizer
{
    public Pair<short> Quant, Shift, Zbin, Round, QuantFp, RoundFp, Dequant;

    /// <summary>One entry of vp9_init_quantizer.</summary>
    public void Set(int q, int dc, int ac, int depth, int sharpness)
    {
        int zbinFactor = q == 0 ? 64 : BaseDc(q, depth) < 148 << (depth - 8) ? 84 : 80, rounding = q == 0 ? 64 : 48;
        int adjustment = 16 * (7 - sharpness) / 7;
        if (sharpness > 0 && q > 0) (zbinFactor, rounding) = (64 + adjustment, 64 - adjustment);
        for (int i = 0; i < 2; i++)
        {
            int roundingFp = q == 0 ? 64 : i == 0 ? 48 : 42, quant = i == 0 ? dc : ac;
            if (sharpness > 0) roundingFp = 64 - adjustment;
            int l = BitOperations.Log2((uint)quant);
            Quant[i] = (short)(1 + (1 << (16 + l)) / quant - (1 << 16));
            Shift[i] = (short)(1 << (16 - l));
            QuantFp[i] = (short)((1 << 16) / quant);
            RoundFp[i] = (short)(roundingFp * quant >> 7);
            Zbin[i] = (short)(zbinFactor * quant + 64 >> 7);
            Round[i] = (short)(rounding * quant >> 7);
            Dequant[i] = (short)quant;
        }
        for (int fp = 0; fp < 2; fp++)
            for (int h = 0; h < 2; h++)
            {
                Factors others = FactorsOf(fp != 0, h, 1), first = FactorsOf(fp != 0, h, 0);
                // the first vector holds the constant term and 15 others
                first.Below = others.Below.WithElement(0, first.Below[0]);
                // first.Group is the same for all 16
                first.Round = others.Round.WithElement(0, first.Round[0]);
                first.Quant = others.Quant.WithElement(0, first.Quant[0]);
                first.Shift = others.Shift.WithElement(0, first.Shift[0]);
                first.Dequant = others.Dequant.WithElement(0, first.Dequant[0]);
                (_factors[4 * fp + 2 * h], _factors[4 * fp + 2 * h + 1]) = (first, others);
            }
    }

    /// <summary>The factors for 16 coefficients.</summary>
    private struct Factors
    {
        public Vector256<short> Below, Group, Round, Quant, Shift, Dequant;
    }

    /// <summary>[fast quantizer][32x32][constant term and 15 others, only others].</summary>
    private readonly Factors[] _factors = new Factors[8];

    /// <summary>vp9_quantize_fp in C's SIMD versions drops 16 coefficients if none is larger than this. The first 16 only go if all are 0, and with 32x32 never.</summary>
    private short GroupLimit(int h, bool first) => (short)(first ? -h : Dequant[1] >> 1 + h);

    private Factors FactorsOf(bool fast, int h, int i)
    {
        // the slow quantizer codes nothing below zbin, the fast one for 32x32 blocks nothing below a quarter of the step
        int least = !fast ? Zbin[i] + h >> h : h == 0 ? 0 : Dequant[i] >> 2;
        return new Factors
        {
            Below = Vector256.Create((short)(least - 1)), Group = Vector256.Create(GroupLimit(h, i == 0)), Round = Vector256.Create((short)((fast ? RoundFp[i] : Round[i]) + h >> h)), Quant = Vector256.Create(fast ? QuantFp[i] : Quant[i]),
            Shift = Vector256.Create(Shift[i]), Dequant = Vector256.Create(Dequant[i]),
        };
    }

    private static int BaseDc(int q, int depth) =>
        depth == 8 ? Vp9EncTables.DcQlookup[q] : depth == 10 ? Vp9EncTables.DcQlookup10[q] : Vp9EncTables.DcQlookup12[q];

    /// <summary>The last coefficient in scan order that is not zero, plus one: the largest inverse scan position.</summary>
    private static int LastNonZero(ReadOnlySpan<int> q, Vp9Scan scan)
    {
        var inverse = scan.Inverse.AsSpan(0, q.Length);
        int eob = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var max = Vector256<short>.Zero;
            for (int i = 0; i < q.Length; i += 16)
            {
                var z = Vector256.Narrow(Vector256.IsZero(Vector256.Create(q.Slice(i, 8))), Vector256.IsZero(Vector256.Create(q.Slice(i + 8, 8))));
                max = Vector256.Max(max, Vector256.AndNot(Vector256.Create((ReadOnlySpan<short>)inverse.Slice(i, 16)) + Vector256<short>.One, z));
            }
            var m = Vector128.Max(max.GetLower(), max.GetUpper());
            for (int i = 0; i < 8; i++) eob = Math.Max(eob, m.GetElement(i));
            return eob;
        }
        for (int i = 0; i < q.Length; i++)
            if (q[i] != 0) eob = Math.Max(eob, inverse[i] + 1);
        return eob;
    }

    /// <summary>
    /// Both quantizers for coefficients that fit into 16 bits, for 16 at a time. The packed vectors have the order 0-3, 8-11, 4-7, 12-15; unpacking
    /// restores the original one.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int Quantize16(ReadOnlySpan<int> coeff, Span<int> qcoeff, Span<int> dqcoeff, Vp9Scan scan, bool is32, bool fast, bool high)
    {
        // The fast quantizer of C has 16 bits for all values: -32768, which 12 bit video can have, stays negative without its sign and gets a level of the other sign.
        bool wrap = fast && !high;
        int k = (fast ? 4 : 0) + (is32 ? 2 : 0);
        ReadOnlySpan<short> inverse = scan.Inverse.AsSpan(0, coeff.Length);
        var last = Vector256<short>.Zero;
        ref var f = ref _factors[k];
        for (int i = 0; i < coeff.Length; i += 16)
        {
            var c = Pack(Vector256.Create(coeff.Slice(i, 8)), Vector256.Create(coeff.Slice(i + 8, 8)));
            var a = Vector256.Abs(c);
            var use = Vector256.GreaterThan(a, wrap ? f.Group : f.Below);
            Span<int> q = qcoeff.Slice(i, 16), dq = dqcoeff.Slice(i, 16);
            if (use == Vector256<short>.Zero)
            {
                Vector256<int>.Zero.CopyTo(q);
                Vector256<int>.Zero.CopyTo(q.Slice(8));
                Vector256<int>.Zero.CopyTo(dq);
                Vector256<int>.Zero.CopyTo(dq.Slice(8));
                f = ref _factors[k + 1];
                continue;
            }
            var t = Simd.AddSaturate(a, f.Round);
            if (wrap) t = MulHigh(t, is32 ? f.Quant + f.Quant : f.Quant);
            else if (fast) t = is32 ? High15(t, f.Quant) : MulHigh(t, f.Quant);
            else
            {
                t += MulHigh(t, f.Quant);
                t = is32 ? High15(t, f.Shift) : MulHigh(t, f.Shift);
            }
            if (!wrap) t &= use;
            Vector256<short> s = c >> 15, v = (t ^ s) - s, sv = v >> 15;
            var (l, h) = Zip16(v, sv);
            l.AsInt32().CopyTo(q);
            h.AsInt32().CopyTo(q.Slice(8));
            if (wrap)
            {
                var d = is32 ? (t * f.Dequant >>> 1 ^ s) - s : v * f.Dequant;
                var (pl, ph) = Zip16(d, d >> 15);
                pl.AsInt32().CopyTo(dq);
                ph.AsInt32().CopyTo(dq.Slice(8));
            }
            else if (is32)
            {
                var (pl, ph) = Zip16(t * f.Dequant, MulHigh(t, f.Dequant));
                var (sl, sh) = Zip16(s, s);
                (((pl.AsInt32() >> 1) ^ sl.AsInt32()) - sl.AsInt32()).CopyTo(dq);
                (((ph.AsInt32() >> 1) ^ sh.AsInt32()) - sh.AsInt32()).CopyTo(dq.Slice(8));
            }
            else
            {
                var (pl, ph) = Zip16(v * f.Dequant, MulHigh(v, f.Dequant));
                pl.AsInt32().CopyTo(dq);
                ph.AsInt32().CopyTo(dq.Slice(8));
            }
            // the largest position in scan order plus one of those that are not zero
            var position = PackOrder(Vector256.Create(inverse.Slice(i, 16))) + Vector256<short>.One;
            last = Vector256.Max(last, Vector256.AndNot(position, Vector256.IsZero(wrap ? Vector256.Max(t, Vector256<short>.Zero) : t)));
            f = ref _factors[k + 1];
        }
        var m = Vector128.Max(last.GetLower(), last.GetUpper());
        m = Vector128.Max(m, Vector128.Shuffle(m.AsInt64(), Vector128.Create(1L, 0)).AsInt16());
        ulong r = m.AsUInt64().ToScalar();
        return Math.Max(Math.Max((int)(r & 0xFFFF), (int)(r >> 16 & 0xFFFF)), Math.Max((int)(r >> 32 & 0xFFFF), (int)(r >> 48)));
    }

    /// <summary>Whether the coefficients of a video with more than 8 bits are so small that the 16 bit quantizer does not limit them, even after the rounding.</summary>
    private static bool Fits(ReadOnlySpan<int> coeff)
    {
        Vector256<int> bits = default;
        for (int i = 0; i < coeff.Length; i += 16) bits |= Vector256.Abs(Vector256.Create(coeff.Slice(i, 8))) | Vector256.Abs(Vector256.Create(coeff.Slice(i + 8, 8)));
        return (bits & Vector256.Create(~0x3FFF)) == Vector256<int>.Zero;
    }

    /// <summary>(a * b) >> 15.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> High15(Vector256<short> a, Vector256<short> b) => (MulHigh(a, b) << 1) | (a * b >>> 15);

    /// <summary>vpackssdw.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Pack(Vector256<int> a, Vector256<int> b) => Avx2.IsSupported ? Avx2.PackSignedSaturate(a, b)
        : Vector256.Create(Simd.PackSs(a.GetLower(), b.GetLower()), Simd.PackSs(a.GetUpper(), b.GetUpper()));

    /// <summary>16 values in the order of <see cref="Pack"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> PackOrder(Vector256<short> v) =>
        Avx2.IsSupported ? Avx2.Permute4x64(v.AsInt64(), 0b11_01_10_00).AsInt16() : Vector256.Shuffle(v.AsInt64(), Vector256.Create(0L, 2, 1, 3)).AsInt16();

    /// <summary>
    /// vpx_quantize_b: rounds to the nearest level outside of the dead zone (zbin). C skips the coefficients inside of it at the end of the scan first, which only
    /// saves time. Returns the end of block position.
    /// </summary>
    public int QuantizeB(ReadOnlySpan<int> coeff, Span<int> qcoeff, Span<int> dqcoeff, Vp9Scan scan, bool is32, bool high)
    {
        qcoeff = qcoeff[..coeff.Length];
        dqcoeff = dqcoeff[..coeff.Length];
        int h = is32 ? 1 : 0;
        int zdc = Zbin[0] + h >> h, zac = Zbin[1] + h >> h, rdc = Round[0] + h >> h, rac = Round[1] + h >> h;
        if (Vector256.IsHardwareAccelerated && (!high || Fits(coeff))) return Quantize16(coeff, qcoeff, dqcoeff, scan, is32, false, high);
        bool found = false;
        for (int i = 0; i < coeff.Length; i++)
        {
            int c = coeff[i], a = Math.Abs(c), k = i == 0 ? 0 : 1;
            qcoeff[i] = dqcoeff[i] = 0;
            if (a < (k == 0 ? zdc : zac)) continue;
            long t = a + (k == 0 ? rdc : rac);
            if (!high) t = Math.Min(t, short.MaxValue);
            int v = (int)((((t * Quant[k]) >> 16) + t) * Shift[k] >> (16 - h));
            if (v == 0) continue;
            found = true;
            qcoeff[i] = c < 0 ? -v : v;
            dqcoeff[i] = qcoeff[i] * Dequant[k] / (1 << h);
        }
        return found ? LastNonZero(qcoeff, scan) : 0;
    }

    /// <summary>vp9_quantize_fp: the fast quantizer, without a dead zone.</summary>
    public int QuantizeFp(ReadOnlySpan<int> coeff, Span<int> qcoeff, Span<int> dqcoeff, Vp9Scan scan, bool is32, bool high)
    {
        qcoeff = qcoeff[..coeff.Length];
        dqcoeff = dqcoeff[..coeff.Length];
        int h = is32 ? 1 : 0, rdc = RoundFp[0] + h >> h, rac = RoundFp[1] + h >> h;
        int tdc = is32 ? Dequant[0] >> 2 : 0, tac = is32 ? Dequant[1] >> 2 : 0;
        if (Vector256.IsHardwareAccelerated && (!high || Fits(coeff))) return Quantize16(coeff, qcoeff, dqcoeff, scan, is32, true, high);
        if (!high) return QuantizeFp16(coeff, qcoeff, dqcoeff, scan, h);
        bool found = false;
        for (int i = 0; i < coeff.Length; i++)
        {
            int c = coeff[i], a = Math.Abs(c), k = i == 0 ? 0 : 1;
            qcoeff[i] = dqcoeff[i] = 0;
            if (a < (k == 0 ? tdc : tac)) continue;
            long t = a + (k == 0 ? rdc : rac);
            int v = (int)(t * QuantFp[k] >> (16 - h));
            if (v == 0) continue;
            found = true;
            qcoeff[i] = c < 0 ? -v : v;
            dqcoeff[i] = qcoeff[i] * Dequant[k] / (1 << h);
        }
        return found ? LastNonZero(qcoeff, scan) : 0;
    }

    /// <summary>The fast quantizer as <see cref="Quantize16"/> does it, without SIMD.</summary>
    private int QuantizeFp16(ReadOnlySpan<int> coeff, Span<int> qcoeff, Span<int> dqcoeff, Vp9Scan scan, int h)
    {
        int eob = 0;
        for (int first = 0; first < coeff.Length; first += 16)
        {
            int limit = GroupLimit(h, first == 0);
            bool use = false;
            foreach (int c in coeff.Slice(first, 16)) use |= (short)Math.Abs(c) > limit;
            for (int i = first; i < first + 16; i++)
            {
                qcoeff[i] = dqcoeff[i] = 0;
                if (!use) continue;
                int k = i == 0 ? 0 : 1, c = coeff[i], t = Math.Min((short)Math.Abs(c) + (RoundFp[k] + h >> h), short.MaxValue) * (short)(QuantFp[k] << h) >> 16;
                qcoeff[i] = (short)(c < 0 ? -t : t);
                int d = h == 0 ? t * Dequant[k] : (ushort)(t * Dequant[k]) >> 1;
                dqcoeff[i] = (short)(c < 0 ? -d : d);
                if (t > 0) eob = Math.Max(eob, scan.Inverse[i] + 1);
            }
        }
        return eob;
    }

    /// <summary>vpx_quantize_dc: a block of which only the constant term is coded. It uses the rounding of the slow and the factor of the fast quantizer.</summary>
    public int QuantizeDc(int dc, Span<int> qcoeff, Span<int> dqcoeff, bool is32, bool high)
    {
        qcoeff.Clear();
        dqcoeff.Clear();
        int h = is32 ? 1 : 0;
        long t = Math.Abs(dc) + (Round[0] + h >> h);
        if (!high) t = Math.Min(t, short.MaxValue);
        int v = (int)(t * QuantFp[0] >> (16 - h));
        qcoeff[0] = dc < 0 ? -v : v;
        dqcoeff[0] = qcoeff[0] * Dequant[0] / (1 << h);
        return v != 0 ? 1 : 0;
    }
}
