// Port of the loop filters of libavcodec/vp9dsp_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Vpx;

/// <summary>
/// Filters up to 16 samples along an edge, in 16 bit lanes for all depths. The two halves of the edge (8 samples each) have their own
/// filter width and strength.
/// </summary>
internal sealed partial class Vp9LoopFilter
{
    /// <summary>Filter kinds: no filtering, or a filter that reads 4, 4 or 8 samples on each side.</summary>
    public const int None = 0, Wide4 = 1, Wide8 = 2, Wide16 = 3;

    /// <summary>p7 ... p0, q0 ... q7.</summary>
    private readonly Vector256<short>[] _e = new Vector256<short>[16];
    private readonly Vector256<short>[] _t = new Vector256<short>[16];

    private readonly byte[] _lim = new byte[64], _mblim = new byte[64];

    /// <summary>Fills the limit tables for a new sharpness.</summary>
    public void SetSharpness(int sharp)
    {
        for (int i = 1; i <= 63; i++)
        {
            int limit = i;
            if (sharp > 0)
            {
                limit >>= (sharp + 3) >> 2;
                limit = Math.Min(limit, 9 - sharp);
            }
            limit = Math.Max(limit, 1);
            _lim[i] = (byte)limit;
            _mblim[i] = (byte)(2 * (i + 2) + limit);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Halves(int a, int b) => Vector256.Create(Vector128.Create((short)a), Vector128.Create((short)b));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> LoadRow<P>(byte[] a, int i, bool both) where P : struct, IPixel
    {
        if (P.Size == 1) return Simd.Widen16(both ? Simd.Load16(a, i) : Simd.Load8(a, i));
        return both ? Vector256.Create(new ReadOnlySpan<byte>(a, i, 32)).AsInt16() : Simd.Load16(a, i).ToVector256().AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRow<P>(byte[] a, int i, Vector256<short> v, bool both) where P : struct, IPixel
    {
        if (P.Size == 1)
        {
            var b = Simd.PackUs(v);
            if (both) Simd.Store16(a, i, b); else Simd.Store8(a, i, b);
        }
        else if (both) v.AsByte().CopyTo(new Span<byte>(a, i, 32));
        else Simd.Store16(a, i, v.GetLower().AsByte());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Load8<P>(byte[] a, int i) where P : struct, IPixel =>
        P.Size == 1 ? Simd.Widen8(Simd.Load8(a, i)) : Simd.Load16(a, i).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store8<P>(byte[] a, int i, Vector128<short> v) where P : struct, IPixel
    {
        if (P.Size == 1) Simd.Store8(a, i, Simd.PackUs(v, v)); else Simd.Store16(a, i, v.AsByte());
    }

    /// <summary>Loads eight columns of 8 or 16 rows as eight vectors.</summary>
    private static void LoadColumns<P>(Span<Vector256<short>> e, byte[] a, int i, int stride, bool both) where P : struct, IPixel
    {
        e = e[..8];
        if (both)
            for (int k = 0; k < e.Length; k++) e[k] = Vector256.Create(Load8<P>(a, i + k * stride), Load8<P>(a, i + (k + 8) * stride));
        else
            for (int k = 0; k < e.Length; k++) e[k] = Load8<P>(a, i + k * stride).ToVector256();
        Vp9Itxfm.Transpose8x2(e);
    }

    private void StoreColumns<P>(Span<Vector256<short>> e, byte[] a, int i, int stride, bool both) where P : struct, IPixel
    {
        var t = _t.AsSpan(0, 8);
        e.CopyTo(t);
        Vp9Itxfm.Transpose8x2(t);
        for (int k = 0; k < t.Length; k++) Store8<P>(a, i + k * stride, t[k].GetLower());
        if (both)
            for (int k = 0; k < t.Length; k++) Store8<P>(a, i + (k + 8) * stride, t[k].GetUpper());
    }

    /// <summary>Filters the edge between two rows, above the samples at <paramref name="i"/>.</summary>
    /// <param name="kindA">Filter for the first eight samples.</param>
    /// <param name="levelB">Level of samples 8 to 15.</param>
    public void Rows<P>(byte[] a, int i, int stride, int kindA, int levelA, int kindB, int levelB) where P : struct, IPixel
    {
        if (P.Size == 1)
        {
            Filter8<RowEdge>(a, i, stride, kindA, levelA, kindB, levelB);
            return;
        }
        if (kindA == None)
        {
            i += 8 * P.Size;
            (kindA, levelA, kindB) = (kindB, levelB, None);
        }
        bool both = kindB != None;
        var e = _e.AsSpan(0, 16);
        bool wide = kindA == Wide16 || kindB == Wide16;
        for (int k = wide ? 0 : 4, end = 16 - k; k < end; k++) e[k] = LoadRow<P>(a, i + (k - 8) * stride, both);
        int reach = Filter<P>(e, kindA, levelA, kindB, levelB);
        for (int k = 8 - reach; k < 8 + reach; k++) StoreRow<P>(a, i + (k - 8) * stride, e[k], both);
    }

    /// <summary>Filters the edge between two columns, left of the samples at <paramref name="i"/>.</summary>
    public void Columns<P>(byte[] a, int i, int stride, int kindA, int levelA, int kindB, int levelB) where P : struct, IPixel
    {
        if (kindA == None)
        {
            i += 8 * stride;
            (kindA, levelA, kindB) = (kindB, levelB, None);
        }
        if (P.Size == 1)
        {
            Filter8<ColumnEdge>(a, i, stride, kindA, levelA, kindB, levelB);
            return;
        }
        bool both = kindB != None;
        var e = _e.AsSpan(0, 16);
        if (kindA == Wide16 || kindB == Wide16)
        {
            LoadColumns<P>(e[..8], a, i - 8 * P.Size, stride, both);
            LoadColumns<P>(e[8..], a, i, stride, both);
        }
        else LoadColumns<P>(e.Slice(4, 8), a, i - 4 * P.Size, stride, both);
        int reach = Filter<P>(e, kindA, levelA, kindB, levelB);
        if (reach == 0) return;
        if (reach <= 4) StoreColumns<P>(e.Slice(4, 8), a, i - 4 * P.Size, stride, both);
        else
        {
            StoreColumns<P>(e[..8], a, i - 8 * P.Size, stride, both);
            StoreColumns<P>(e[8..], a, i, stride, both);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> AbsDiff(Vector256<short> a, Vector256<short> b) => Vector256.Abs(a - b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Pick(Vector256<short> mask, Vector256<short> a, Vector256<short> b) => Vector256.ConditionalSelect(mask, a, b);

    /// <summary>Returns how many samples on each side may have changed.</summary>
    private int Filter<P>(Span<Vector256<short>> e, int kindA, int levelA, int kindB, int levelB) where P : struct, IPixel
    {
        e = e[..16];
        int shift = P.Depth - 8;
        Vector256<short> p3 = e[4], p2 = e[5], p1 = e[6], p0 = e[7], q0 = e[8], q1 = e[9], q2 = e[10], q3 = e[11];
        bool both = kindB != None;
        var limE = Halves(_mblim[levelA & 63] << shift, both ? _mblim[levelB & 63] << shift : -1);
        var limI = Halves(_lim[levelA & 63] << shift, both ? _lim[levelB & 63] << shift : -1);
        Vector256<short> dp = AbsDiff(p1, p0), dq = AbsDiff(q1, q0);
        var inner = Vector256.Max(dp, dq);
        var steps = Vector256.Max(Vector256.Max(Vector256.Max(AbsDiff(p3, p2), AbsDiff(p2, p1)), Vector256.Max(AbsDiff(q2, q1), AbsDiff(q3, q2))), inner);
        var skip = Vector256.GreaterThan(steps, limI) | Vector256.GreaterThan((AbsDiff(p0, q0) << 1) + (AbsDiff(p1, q1) >>> 1), limE);
        if (skip == Vector256<short>.AllBitsSet) return 0;

        var flat8 = Vector256<short>.Zero;
        var f = Vector256.Create((short)(1 << shift));
        if (kindA >= Wide8 || kindB >= Wide8)
        {
            var wide = Vector256.Max(inner, Vector256.Max(Vector256.Max(AbsDiff(p3, p0), AbsDiff(p2, p0)), Vector256.Max(AbsDiff(q2, q0), AbsDiff(q3, q0))));
            flat8 = Vector256.AndNot(Vector256.LessThanOrEqual(wide, f), skip) & Halves(kindA >= Wide8 ? -1 : 0, kindB >= Wide8 ? -1 : 0);
        }
        int reach = 2;
        var narrow = ~(skip | flat8);
        if (narrow != Vector256<short>.Zero)
        {
            Vector256<short> max = Vector256.Create((short)((128 << shift) - 1)), min = Vector256.Create((short)(-128 << shift)), top = Vector256.Create((short)((1 << P.Depth) - 1));
            var hev = Vector256.GreaterThan(inner, Halves((levelA >> 4) << shift, (levelB >> 4) << shift));
            var w = Vector256.Clamp(p1 - q1, min, max) & hev;
            var d = q0 - p0;
            w = Vector256.Clamp(d + d + d + w, min, max);
            Vector256<short> f1 = Vector256.Min(w + Vector256.Create((short)4), max) >> 3, f2 = Vector256.Min(w + Vector256.Create((short)3), max) >> 3;
            e[7] = Pick(narrow, Vector256.Clamp(p0 + f2, Vector256<short>.Zero, top), p0);
            e[8] = Pick(narrow, Vector256.Clamp(q0 - f1, Vector256<short>.Zero, top), q0);
            f1 = (f1 + Vector256<short>.One) >> 1;
            var outer = Vector256.AndNot(narrow, hev);
            e[6] = Pick(outer, Vector256.Clamp(p1 + f1, Vector256<short>.Zero, top), p1);
            e[9] = Pick(outer, Vector256.Clamp(q1 - f1, Vector256<short>.Zero, top), q1);
        }
        if (flat8 == Vector256<short>.Zero) return reach;

        reach = 3;
        var sum = p3 + p3 + p3 + p2 + p2 + p1 + p0 + q0 + Vector256.Create((short)4);
        e[5] = Pick(flat8, sum >>> 3, p2);
        sum += p1 + q1 - p3 - p2;
        e[6] = Pick(flat8, sum >>> 3, e[6]);
        sum += p0 + q2 - p3 - p1;
        e[7] = Pick(flat8, sum >>> 3, e[7]);
        sum += q0 + q3 - p3 - p0;
        e[8] = Pick(flat8, sum >>> 3, e[8]);
        sum += q1 + q3 - p2 - q0;
        e[9] = Pick(flat8, sum >>> 3, e[9]);
        sum += q2 + q3 - p1 - q1;
        e[10] = Pick(flat8, sum >>> 3, q2);
        if (kindA != Wide16 && kindB != Wide16) return reach;

        Vector256<short> p7 = e[0], p6 = e[1], p5 = e[2], p4 = e[3], q4 = e[12], q5 = e[13], q6 = e[14], q7 = e[15];
        var far = Vector256.Max(
            Vector256.Max(Vector256.Max(AbsDiff(p7, p0), AbsDiff(p6, p0)), Vector256.Max(AbsDiff(p5, p0), AbsDiff(p4, p0))),
            Vector256.Max(Vector256.Max(AbsDiff(q4, q0), AbsDiff(q5, q0)), Vector256.Max(AbsDiff(q6, q0), AbsDiff(q7, q0))));
        var flat16 = Vector256.LessThanOrEqual(far, f) & flat8 & Halves(kindA == Wide16 ? -1 : 0, kindB == Wide16 ? -1 : 0);
        if (flat16 == Vector256<short>.Zero) return reach;

        sum = (p7 << 3) - p7 + p6 + p6 + p5 + p4 + p3 + p2 + p1 + p0 + q0 + Vector256.Create((short)8);
        e[1] = Pick(flat16, sum >>> 4, p6);
        sum += p5 + q1 - p7 - p6;
        e[2] = Pick(flat16, sum >>> 4, p5);
        sum += p4 + q2 - p7 - p5;
        e[3] = Pick(flat16, sum >>> 4, p4);
        sum += p3 + q3 - p7 - p4;
        e[4] = Pick(flat16, sum >>> 4, p3);
        sum += p2 + q4 - p7 - p3;
        e[5] = Pick(flat16, sum >>> 4, e[5]);
        sum += p1 + q5 - p7 - p2;
        e[6] = Pick(flat16, sum >>> 4, e[6]);
        sum += p0 + q6 - p7 - p1;
        e[7] = Pick(flat16, sum >>> 4, e[7]);
        sum += q0 + q7 - p7 - p0;
        e[8] = Pick(flat16, sum >>> 4, e[8]);
        sum += q1 + q7 - p6 - q0;
        e[9] = Pick(flat16, sum >>> 4, e[9]);
        sum += q2 + q7 - p5 - q1;
        e[10] = Pick(flat16, sum >>> 4, e[10]);
        sum += q3 + q7 - p4 - q2;
        e[11] = Pick(flat16, sum >>> 4, q3);
        sum += q4 + q7 - p3 - q3;
        e[12] = Pick(flat16, sum >>> 4, q4);
        sum += q5 + q7 - p2 - q4;
        e[13] = Pick(flat16, sum >>> 4, q5);
        sum += q6 + q7 - p1 - q5;
        e[14] = Pick(flat16, sum >>> 4, q6);
        return 7;
    }
}
