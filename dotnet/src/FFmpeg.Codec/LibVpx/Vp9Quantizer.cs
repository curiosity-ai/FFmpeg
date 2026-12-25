// Port of libvpx vp9/encoder/vp9_quantize.c and vpx_dsp/quantize.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.LibVpx;

/// <summary>The factors of one quantizer index for luma or chroma; index 0 is for the constant term, 1 for the others.</summary>
internal sealed class Vp9Quantizer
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
    /// vpx_quantize_b: rounds to the nearest level outside of the dead zone (zbin). C skips the coefficients inside of it at the end of the scan first, which only
    /// saves time. Returns the end of block position.
    /// </summary>
    public int QuantizeB(ReadOnlySpan<int> coeff, Span<int> qcoeff, Span<int> dqcoeff, Vp9Scan scan, bool is32, bool high)
    {
        qcoeff = qcoeff[..coeff.Length];
        dqcoeff = dqcoeff[..coeff.Length];
        int h = is32 ? 1 : 0;
        int zdc = Zbin[0] + h >> h, zac = Zbin[1] + h >> h, rdc = Round[0] + h >> h, rac = Round[1] + h >> h;
        if (Vector256.IsHardwareAccelerated && !high)
        {
            // all values fit into 16 bits, the products into 32
            Vector256<int> zbin = Vector256.Create(zac).WithElement(0, zdc), round = Vector256.Create(rac).WithElement(0, rdc);
            Vector256<int> quant = Vector256.Create((int)Quant[1]).WithElement(0, Quant[0]), shift = Vector256.Create((int)Shift[1]).WithElement(0, Shift[0]);
            Vector256<int> dequant = Vector256.Create((int)Dequant[1]).WithElement(0, Dequant[0]), max = Vector256.Create((int)short.MaxValue);
            var any = Vector256<int>.Zero;
            for (int i = 0; i < coeff.Length; i += 8)
            {
                var c = Vector256.Create(coeff.Slice(i, 8));
                var a = Vector256.Abs(c);
                var use = Vector256.GreaterThanOrEqual(a, zbin);
                if (use == Vector256<int>.Zero)
                {
                    Vector256<int>.Zero.CopyTo(qcoeff.Slice(i, 8));
                    Vector256<int>.Zero.CopyTo(dqcoeff.Slice(i, 8));
                }
                else
                {
                    var t = Vector256.Min(a + round, max);
                    t = ((((t * quant) >> 16) + t) * shift) >> (16 - h);
                    t &= use;
                    any |= t;
                    var s = c >> 31;
                    ((t ^ s) - s).CopyTo(qcoeff.Slice(i, 8));
                    (((is32 ? (t * dequant) >> 1 : t * dequant) ^ s) - s).CopyTo(dqcoeff.Slice(i, 8));
                }
                if (i == 0)
                {
                    zbin = Vector256.Create(zac);
                    round = Vector256.Create(rac);
                    quant = Vector256.Create((int)Quant[1]);
                    shift = Vector256.Create((int)Shift[1]);
                    dequant = Vector256.Create((int)Dequant[1]);
                }
            }
            return any == Vector256<int>.Zero ? 0 : LastNonZero(qcoeff, scan);
        }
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
        if (Vector256.IsHardwareAccelerated && !high)
        {
            Vector256<int> round = Vector256.Create(rac).WithElement(0, rdc), quant = Vector256.Create((int)QuantFp[1]).WithElement(0, QuantFp[0]);
            Vector256<int> threshold = Vector256.Create(tac).WithElement(0, tdc), dequant = Vector256.Create((int)Dequant[1]).WithElement(0, Dequant[0]);
            Vector256<int> max = Vector256.Create((int)short.MaxValue), any = Vector256<int>.Zero;
            for (int i = 0; i < coeff.Length; i += 8)
            {
                var c = Vector256.Create(coeff.Slice(i, 8));
                var a = Vector256.Abs(c);
                var t = (Vector256.Min(a + round, max) * quant) >> (16 - h);
                if (is32) t &= Vector256.GreaterThanOrEqual(a, threshold);
                any |= t;
                var s = c >> 31;
                ((t ^ s) - s).CopyTo(qcoeff.Slice(i, 8));
                (((is32 ? (t * dequant) >> 1 : t * dequant) ^ s) - s).CopyTo(dqcoeff.Slice(i, 8));
                if (i == 0)
                {
                    round = Vector256.Create(rac);
                    quant = Vector256.Create((int)QuantFp[1]);
                    threshold = Vector256.Create(tac);
                    dequant = Vector256.Create((int)Dequant[1]);
                }
            }
            return any == Vector256<int>.Zero ? 0 : LastNonZero(qcoeff, scan);
        }
        bool found = false;
        for (int i = 0; i < coeff.Length; i++)
        {
            int c = coeff[i], a = Math.Abs(c), k = i == 0 ? 0 : 1;
            qcoeff[i] = dqcoeff[i] = 0;
            if (a < (k == 0 ? tdc : tac)) continue;
            long t = a + (k == 0 ? rdc : rac);
            if (!high) t = Math.Min(t, short.MaxValue);
            int v = (int)(t * QuantFp[k] >> (16 - h));
            if (v == 0) continue;
            found = true;
            qcoeff[i] = c < 0 ? -v : v;
            dqcoeff[i] = qcoeff[i] * Dequant[k] / (1 << h);
        }
        return found ? LastNonZero(qcoeff, scan) : 0;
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
