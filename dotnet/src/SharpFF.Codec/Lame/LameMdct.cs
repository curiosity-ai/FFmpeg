// Port of LAME libmp3lame/newmdct.c (LGPL-2.0-or-later; Copyright (c) 1999-2000 Takehiro Tominaga).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.Lame;

/// <summary>
/// Polyphase filter bank and MDCT of one channel. Eight time slots go through the filter bank side by side and eight bands through
/// the MDCT; the operations on each are those of the C code, so the results are the same to the last bit.
/// </summary>
internal sealed class LameMdct
{
    private const int Lanes = 8, Slots = 18, Bands = 32;
    /// <summary>Where the C code starts to count in the window of a slot.</summary>
    private const int Center = 286;

    /// <summary>Order in which the transform leaves the bands.</summary>
    private static ReadOnlySpan<byte> Order =>
    [
        0, 1, 16, 17, 8, 9, 24, 25, 4, 5, 20, 21, 12, 13, 28, 29,
        2, 3, 18, 19, 10, 11, 26, 27, 6, 7, 22, 23, 14, 15, 30, 31,
    ];

    /// <summary>The 18 coefficients of each of 15 rows, those with the same place together (16 floats each).</summary>
    private static readonly float[] s_window = TransposeWindow();

    private static float[] TransposeWindow()
    {
        var w = new float[18 * 16];
        for (int row = 0; row < 15; row++)
            for (int k = 0; k < 18; k++) w[k * 16 + row] = LameTables.AnalysisWindow[row * 18 + k];
        return w;
    }

    private readonly float[] _gain;
    private readonly int _groups;
    /// <summary>Subband samples of the granule before and up to two new ones: [granule * 576 + slot * 32 + band].</summary>
    private readonly float[] _subbands = new float[3 * Slots * Bands];
    private readonly float[] _slots = new float[2 * Slots * Bands];
    private readonly float[] _work = new float[4 * Lanes * Lanes];

    public LameMdct(ReadOnlySpan<float> polyphaseGain)
    {
        _gain = new float[Bands];
        int used = 0;
        for (int i = 0; i < Bands; i++)
        {
            _gain[i] = polyphaseGain[i] < 1e-12 ? 0 : polyphaseGain[i];
            if (_gain[i] != 0) used = i + 1;
        }
        _groups = (used + Lanes - 1) / Lanes;
    }

    /// <summary>Filters the granules of a frame; <paramref name="x"/> starts at the first sample of the frame's buffer.</summary>
    public void Filter(ReadOnlySpan<float> x, int granules)
    {
        // the last granule becomes the one before; granule 0 of the C code is always the previous one
        _subbands.AsSpan(granules * Slots * Bands, Slots * Bands).CopyTo(_subbands);
        int slots = granules * Slots;
        for (int s = 0; s < slots; s++) Window(x.Slice(s * Bands, 512), _slots.AsSpan(s * Bands, Bands));
        Span<float> samples = _subbands.AsSpan(Slots * Bands);
        for (int s = 0; s < slots; s += Lanes)
        {
            // the number of slots is no multiple of 8: the last batch does some twice
            int first = Math.Min(s, slots - Lanes);
            Transform(_slots.AsSpan(first * Bands, Lanes * Bands), samples.Slice(first * Bands, Lanes * Bands));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Load(ReadOnlySpan<float> s, int i) => Vector256.Create(s.Slice(i, Lanes));

    /// <summary>
    /// The window and the first butterflies of one slot, from the 511 samples around its centre. Out: 16 values of even index and
    /// 16 of odd index of the C array.
    /// </summary>
    private static void Window(ReadOnlySpan<float> x, Span<float> a)
    {
        const int c1 = Center, c2 = Center - 62;
        ReadOnlySpan<float> window = s_window;
        var reverse = Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0);
        for (int part = 0; part < 2; part++)
        {
            // row i reads at c1 - i and c2 + i
            int down = c1 - 8 * part - 7, up = c2 + 8 * part;
            Vector256<float> s = Vector256<float>.Zero, t = s;
            for (int k = 0; k < 8; k++)
            {
                var w = Load(window, k * 16 + 8 * part);
                var ps = Load(x, up - 224 + 64 * k) * w;
                var pt = Vector256.Shuffle(Load(x, down + 224 - 64 * k), reverse) * w;
                (s, t) = k == 0 ? (ps, pt) : (s + ps, t + pt);
            }
            for (int k = 0; k < 8; k++)
            {
                var w = Load(window, (8 + k) * 16 + 8 * part);
                s += Vector256.Shuffle(Load(x, down - 256 + 64 * k), reverse) * w;
                t -= Load(x, up + 256 - 64 * k) * w;
            }
            s *= Load(window, 16 * 16 + 8 * part);
            (t + s).CopyTo(a[(8 * part)..]);
            (Load(window, 17 * 16 + 8 * part) * (t - s)).CopyTo(a[(16 + 8 * part)..]);
        }

        // the middle row
        {
            ReadOnlySpan<float> w = LameTables.AnalysisWindow.Slice(270, 15);
            const int m = c1 - 15;
            float t = x[m - 16] * w[0], s = x[m - 32] * w[8];
            t += (x[m - 48] - x[m + 16]) * w[1];
            s += x[m - 96] * w[9];
            t += (x[m - 80] + x[m + 48]) * w[2];
            s += x[m - 160] * w[10];
            t += (x[m - 112] - x[m + 80]) * w[3];
            s += x[m - 224] * w[11];
            t += (x[m - 144] + x[m + 112]) * w[4];
            s -= x[m + 32] * w[12];
            t += (x[m - 176] - x[m + 144]) * w[5];
            s -= x[m + 96] * w[13];
            t += (x[m - 208] + x[m + 176]) * w[6];
            s -= x[m + 160] * w[14];
            t += (x[m - 240] - x[m + 208]) * w[7];
            s -= x[m + 224];
            float u = s - t, v = s + t;
            t = a[7];
            s = a[16 + 7] - t;
            a[16 + 15] = v + t;
            a[15] = u + s;
            a[16 + 7] = u - s;
            a[7] = v - t;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> TimesSqrt2(Vector256<float> v)
    {
        // the C constant is a double: exact product, then one rounding to float
        var (lo, hi) = Vector256.Widen(v);
        var c = Vector256.Create(LameMath.Sqrt2);
        return Vector256.Narrow(lo * c, hi * c);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> TimesSqrt2Minus(Vector256<float> v, Vector256<float> sub)
    {
        var (lo, hi) = Vector256.Widen(v);
        var (slo, shi) = Vector256.Widen(sub);
        var c = Vector256.Create(LameMath.Sqrt2);
        return Vector256.Narrow(lo * c - slo, hi * c - shi);
    }

    /// <summary>Eight slots from the time to the frequency domain. Out: [slot * 32 + band].</summary>
    private void Transform(ReadOnlySpan<float> slots, Span<float> samples)
    {
        Span<float> r = _work;
        FloatTranspose.Block8x8<float>(slots, Bands, r, Lanes);
        FloatTranspose.Block8x8<float>(slots[8..], Bands, r[64..], Lanes);
        FloatTranspose.Block8x8<float>(slots[16..], Bands, r[128..], Lanes);
        FloatTranspose.Block8x8<float>(slots[24..], Bands, r[192..], Lanes);
        Dct32(r);
        Span<float> block = stackalloc float[Lanes * Lanes];
        // every second band of every second slot is inverted
        var invert = Vector256.Create(1f, -1f, 1f, -1f, 1f, -1f, 1f, -1f);
        for (int g = 0; g < _groups; g++)
        {
            for (int b = 0; b < Lanes; b++)
            {
                int from = Order[g * Lanes + b];
                var v = Load(r, (from / 2 + (from & 1) * 16) * Lanes);
                if ((from & 1) != 0) v *= invert;
                (v * Vector256.Create(_gain[g * Lanes + b])).CopyTo(block[(b * Lanes)..]);
            }
            FloatTranspose.Block8x8<float>(block, Lanes, samples[(g * Lanes)..], Bands);
        }
    }

    private static void Dct32(Span<float> r)
    {
        ReadOnlySpan<float> w = LameTables.AnalysisWindow;
        Vector256<float> c2 = Vector256.Create(w[287 - 2 * 18]), c4 = Vector256.Create(w[287 - 4 * 18]), c6 = Vector256.Create(w[287 - 6 * 18]);
        Vector256<float> c10 = Vector256.Create(w[287 - 10 * 18]), c12 = Vector256.Create(w[287 - 12 * 18]), c14 = Vector256.Create(w[287 - 14 * 18]);
        Vector256<float> xr;
        Vector256<float> a0 = Load(r, 0), a1 = Load(r, 128), a2 = Load(r, 8), a3 = Load(r, 136);
        Vector256<float> a4 = Load(r, 16), a5 = Load(r, 144), a6 = Load(r, 24), a7 = Load(r, 152);
        Vector256<float> a8 = Load(r, 32), a9 = Load(r, 160), a10 = Load(r, 40), a11 = Load(r, 168);
        Vector256<float> a12 = Load(r, 48), a13 = Load(r, 176), a14 = Load(r, 56), a15 = Load(r, 184);
        Vector256<float> a16 = Load(r, 64), a17 = Load(r, 192), a18 = Load(r, 72), a19 = Load(r, 200);
        Vector256<float> a20 = Load(r, 80), a21 = Load(r, 208), a22 = Load(r, 88), a23 = Load(r, 216);
        Vector256<float> a24 = Load(r, 96), a25 = Load(r, 224), a26 = Load(r, 104), a27 = Load(r, 232);
        Vector256<float> a28 = Load(r, 112), a29 = Load(r, 240), a30 = Load(r, 120), a31 = Load(r, 248);
        xr = a28 - a0; a0 += a28; a28 = xr * c2; xr = a29 - a1; a1 += a29; a29 = xr * c2;
        xr = a26 - a2; a2 += a26; a26 = xr * c4; xr = a27 - a3; a3 += a27; a27 = xr * c4;
        xr = a24 - a4; a4 += a24; a24 = xr * c6; xr = a25 - a5; a5 += a25; a25 = xr * c6;
        xr = a22 - a6; a6 += a22; a22 = TimesSqrt2(xr);
        xr = a23 - a7; a7 += a23; a23 = TimesSqrt2Minus(xr, a7); a7 -= a6; a22 -= a7; a23 -= a22;
        xr = a6; a6 = a31 - xr; a31 += xr; xr = a7; a7 = a30 - xr; a30 += xr; xr = a22; a22 = a15 - xr; a15 += xr;
        xr = a23; a23 = a14 - xr; a14 += xr; xr = a20 - a8; a8 += a20; a20 = xr * c10;
        xr = a21 - a9; a9 += a21; a21 = xr * c10; xr = a18 - a10; a10 += a18; a18 = xr * c12;
        xr = a19 - a11; a11 += a19; a19 = xr * c12; xr = a16 - a12; a12 += a16; a16 = xr * c14;
        xr = a17 - a13; a13 += a17; a17 = xr * c14; xr = a24 - a20; a20 += a24; a24 = xr * c12;
        xr = a25 - a21; a21 += a25; a25 = xr * c12; xr = a4 - a8; a4 += a8; a8 = xr * c12;
        xr = a5 - a9; a5 += a9; a9 = xr * c12; xr = a0 - a12; a0 += a12; a12 = xr * c4;
        xr = a1 - a13; a1 += a13; a13 = xr * c4; xr = a16 - a28; a16 += a28; a28 = xr * c4;
        xr = a29 - a17; a17 += a29; a29 = xr * c4; xr = TimesSqrt2(a2 - a10); a2 += a10; a10 = xr;
        xr = TimesSqrt2(a3 - a11); a3 += a11; a11 = xr; xr = TimesSqrt2(a26 - a18); a18 += a26; a26 = xr - a18;
        xr = TimesSqrt2(a27 - a19); a19 += a27; a27 = xr - a19; xr = a2; a19 -= a3; a3 -= xr; a2 = a31 - xr; a31 += xr;
        xr = a3; a11 -= a19; a18 -= xr; a3 = a30 - xr; a30 += xr;
        xr = a18; a27 -= a11; a19 -= xr; a18 = a15 - xr; a15 += xr; xr = a19; a10 -= xr; a19 = a14 - xr; a14 += xr;
        xr = a10; a11 -= xr; a10 = a23 - xr; a23 += xr; xr = a11; a26 -= xr; a11 = a22 - xr; a22 += xr;
        xr = a26; a27 -= xr; a26 = a7 - xr; a7 += xr; xr = a27; a27 = a6 - xr; a6 += xr;
        xr = TimesSqrt2(a0 - a4); a0 += a4; a4 = xr; xr = TimesSqrt2(a1 - a5); a1 += a5; a5 = xr;
        xr = TimesSqrt2(a16 - a20); a16 += a20; a20 = xr; xr = TimesSqrt2(a17 - a21); a17 += a21; a21 = xr;
        xr = -TimesSqrt2(a8 - a12); a8 += a12; a12 = xr - a8; xr = -TimesSqrt2(a9 - a13); a9 += a13; a13 = xr - a9;
        xr = -TimesSqrt2(a25 - a29); a25 += a29; a29 = xr - a25; xr = -TimesSqrt2(a24 + a28); a24 -= a28; a28 = xr - a24;
        xr = a24 - a16; a24 = xr; xr = a20 - xr; a20 = xr; xr = a28 - xr; a28 = xr; xr = a25 - a17; a25 = xr;
        xr = a21 - xr; a21 = xr; xr = a29 - xr; a29 = xr; xr = a17 - a1; a17 = xr; xr = a9 - xr; a9 = xr;
        xr = a25 - xr; a25 = xr; xr = a5 - xr; a5 = xr; xr = a21 - xr; a21 = xr; xr = a13 - xr; a13 = xr;
        xr = a29 - xr; a29 = xr; xr = a1 - a0; a1 = xr; xr = a16 - xr; a16 = xr; xr = a17 - xr; a17 = xr;
        xr = a8 - xr; a8 = xr; xr = a9 - xr; a9 = xr; xr = a24 - xr; a24 = xr; xr = a25 - xr; a25 = xr;
        xr = a4 - xr; a4 = xr; xr = a5 - xr; a5 = xr; xr = a20 - xr; a20 = xr; xr = a21 - xr; a21 = xr;
        xr = a12 - xr; a12 = xr; xr = a13 - xr; a13 = xr; xr = a28 - xr; a28 = xr; xr = a29 - xr; a29 = xr;
        xr = a0; a0 += a31; a31 -= xr; xr = a1; a1 += a30; a30 -= xr; xr = a16; a16 += a15; a15 -= xr;
        xr = a17; a17 += a14; a14 -= xr; xr = a8; a8 += a23; a23 -= xr; xr = a9; a9 += a22; a22 -= xr;
        xr = a24; a24 += a7; a7 -= xr; xr = a25; a25 += a6; a6 -= xr; xr = a4; a4 += a27; a27 -= xr;
        xr = a5; a5 += a26; a26 -= xr; xr = a20; a20 += a11; a11 -= xr; xr = a21; a21 += a10; a10 -= xr;
        xr = a12; a12 += a19; a19 -= xr; xr = a13; a13 += a18; a18 -= xr; xr = a28; a28 += a3; a3 -= xr;
        xr = a29; a29 += a2; a2 -= xr;
        a0.CopyTo(r[0..]); a1.CopyTo(r[128..]); a2.CopyTo(r[8..]); a3.CopyTo(r[136..]);
        a4.CopyTo(r[16..]); a5.CopyTo(r[144..]); a6.CopyTo(r[24..]); a7.CopyTo(r[152..]);
        a8.CopyTo(r[32..]); a9.CopyTo(r[160..]); a10.CopyTo(r[40..]); a11.CopyTo(r[168..]);
        a12.CopyTo(r[48..]); a13.CopyTo(r[176..]); a14.CopyTo(r[56..]); a15.CopyTo(r[184..]);
        a16.CopyTo(r[64..]); a17.CopyTo(r[192..]); a18.CopyTo(r[72..]); a19.CopyTo(r[200..]);
        a20.CopyTo(r[80..]); a21.CopyTo(r[208..]); a22.CopyTo(r[88..]); a23.CopyTo(r[216..]);
        a24.CopyTo(r[96..]); a25.CopyTo(r[224..]); a26.CopyTo(r[104..]); a27.CopyTo(r[232..]);
        a28.CopyTo(r[112..]); a29.CopyTo(r[240..]); a30.CopyTo(r[120..]); a31.CopyTo(r[248..]);
    }

    /// <summary>MDCT of a granule of the frame last filtered. <paramref name="xr"/> gets 576 lines.</summary>
    public void Transform(int granule, LameBlockType type, Span<float> xr)
    {
        ReadOnlySpan<float> previous = _subbands.AsSpan(granule * Slots * Bands, Slots * Bands);
        ReadOnlySpan<float> current = _subbands.AsSpan((granule + 1) * Slots * Bands, Slots * Bands);
        Span<Vector256<float>> v = stackalloc Vector256<float>[Slots];
        Span<float> tail = stackalloc float[2 * Lanes], columns = stackalloc float[2 * Lanes * Lanes];
        for (int g = 0; g < _groups; g++)
        {
            if (type == LameBlockType.Short) Short(previous[(g * Lanes)..], current[(g * Lanes)..], v);
            else Long(previous[(g * Lanes)..], current[(g * Lanes)..], type, v);
            for (int k = 0; k < 16; k++) v[k].CopyTo(columns[(k * Lanes)..]);
            v[16].CopyTo(tail);
            v[17].CopyTo(tail[Lanes..]);
            Span<float> d = xr.Slice(g * Lanes * Slots, Lanes * Slots);
            FloatTranspose.Block8x8<float>(columns, Lanes, d, Slots);
            FloatTranspose.Block8x8<float>(columns[64..], Lanes, d[8..], Slots);
            for (int b = 0; b < Lanes; b++)
            {
                d[b * Slots + 16] = tail[b];
                d[b * Slots + 17] = tail[Lanes + b];
            }
        }
        xr[(_groups * Lanes * Slots)..576].Clear();
        if (type != LameBlockType.Short) ReduceAliases(xr);
    }

    private void ReduceAliases(Span<float> xr)
    {
        var reverse = Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0);
        Vector256<float> ca = Vector256.Create(LameTables.AliasCa), cs = Vector256.Create(LameTables.AliasCs);
        for (int band = 1; band < Math.Min(Bands, _groups * Lanes + 1); band++)
        {
            Span<float> d = xr.Slice(band * Slots - Lanes, 2 * Lanes);
            Vector256<float> down = Vector256.Shuffle(Load(d, 0), reverse), up = Load(d, Lanes);
            Vector256.Shuffle(up * ca + down * cs, reverse).CopyTo(d);
            (up * cs - down * ca).CopyTo(d[Lanes..]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Slot(ReadOnlySpan<float> s, int slot) => Load(s, slot * Bands);

    private static void Long(ReadOnlySpan<float> previous, ReadOnlySpan<float> current, LameBlockType type, Span<Vector256<float>> o)
    {
        ReadOnlySpan<float> window = LameTables.LongWindows.Slice(type switch { LameBlockType.Normal => 0, LameBlockType.Start => 36, _ => 72 }, 36);
        ReadOnlySpan<float> tan = LameTables.TanLong;
        Span<Vector256<float>> x = stackalloc Vector256<float>[Slots];
        for (int k = 0; k < 9; k++)
        {
            var a = Vector256.Create(window[k + 18]) * Slot(current, k) + Vector256.Create(window[k + 27]) * Slot(current, 17 - k);
            var b = Vector256.Create(window[k]) * Slot(previous, k) - Vector256.Create(window[k + 9]) * Slot(previous, 17 - k);
            x[k] = a - b * Vector256.Create(tan[k]);
            x[k + 9] = a * Vector256.Create(tan[k]) + b;
        }

        ReadOnlySpan<float> cos = LameTables.CosLong;
        Vector256<float> c0 = Vector256.Create(cos[0]), c1 = Vector256.Create(cos[1]), c2 = Vector256.Create(cos[2]), c3 = Vector256.Create(cos[3]);
        Vector256<float> c4 = Vector256.Create(cos[4]), c5 = Vector256.Create(cos[5]), c6 = Vector256.Create(cos[6]), c7 = Vector256.Create(cos[7]);
        {
            Vector256<float> tc1 = x[17] - x[9], tc3 = x[15] - x[11], tc4 = x[14] - x[12];
            Vector256<float> ts5 = x[0] + x[8], ts6 = x[1] + x[7], ts7 = x[2] + x[6], ts8 = x[3] + x[5], x4 = x[4];
            o[17] = (ts5 + ts7 - ts8) - (ts6 - x4);
            var st = (ts5 + ts7 - ts8) * c7 + (ts6 - x4);
            var ct = (tc1 - tc3 - tc4) * c6;
            o[5] = ct + st;
            o[6] = ct - st;
            var tc2 = (x[16] - x[10]) * c6;
            ts6 = ts6 * c7 + x4;
            ct = tc1 * c0 + tc2 + tc3 * c1 + tc4 * c2;
            st = -ts5 * c4 + ts6 - ts7 * c5 + ts8 * c3;
            o[1] = ct + st;
            o[2] = ct - st;
            ct = tc1 * c1 - tc2 - tc3 * c2 + tc4 * c0;
            st = -ts5 * c5 + ts6 - ts7 * c3 + ts8 * c4;
            o[9] = ct + st;
            o[10] = ct - st;
            ct = tc1 * c2 - tc2 + tc3 * c0 - tc4 * c1;
            st = ts5 * c3 - ts6 + ts7 * c4 - ts8 * c5;
            o[13] = ct + st;
            o[14] = ct - st;
        }
        {
            Vector256<float> ts1 = x[8] - x[0], ts3 = x[6] - x[2], ts4 = x[5] - x[3];
            Vector256<float> tc5 = x[17] + x[9], tc6 = x[16] + x[10], tc7 = x[15] + x[11], tc8 = x[14] + x[12], x13 = x[13];
            o[0] = (tc5 + tc7 + tc8) + (tc6 + x13);
            var ct = (tc5 + tc7 + tc8) * c7 - (tc6 + x13);
            var st = (ts1 - ts3 + ts4) * c6;
            o[11] = ct + st;
            o[12] = ct - st;
            var ts2 = (x[7] - x[1]) * c6;
            tc6 = x13 - tc6 * c7;
            ct = tc5 * c3 - tc6 + tc7 * c4 + tc8 * c5;
            st = ts1 * c2 + ts2 + ts3 * c0 + ts4 * c1;
            o[3] = ct + st;
            o[4] = ct - st;
            ct = -tc5 * c5 + tc6 - tc7 * c3 - tc8 * c4;
            st = ts1 * c1 + ts2 - ts3 * c2 - ts4 * c0;
            o[7] = ct + st;
            o[8] = ct - st;
            ct = -tc5 * c4 + tc6 - tc7 * c5 - tc8 * c3;
            st = ts1 * c0 - ts2 + ts3 * c1 - ts4 * c2;
            o[15] = ct + st;
            o[16] = ct - st;
        }
    }

    private static void Short(ReadOnlySpan<float> previous, ReadOnlySpan<float> current, Span<Vector256<float>> o)
    {
        ReadOnlySpan<float> window = LameTables.ShortWindow;
        Span<Vector256<float>> x = stackalloc Vector256<float>[Slots];
        Vector256<float> w0 = Vector256.Create(window[0]), w1 = Vector256.Create(window[1]), w2 = Vector256.Create(window[2]);
        for (int i = 0; i < 3; i++)
        {
            var w = i == 0 ? w0 : i == 1 ? w1 : w2;
            x[i * 3] = Slot(previous, 6 + i) * w - Slot(previous, 11 - i);
            x[i * 3 + 9] = Slot(previous, 17 - i) * w + Slot(previous, 12 + i);
            x[i * 3 + 1] = Slot(previous, 12 + i) * w - Slot(previous, 17 - i);
            x[i * 3 + 10] = Slot(current, 5 - i) * w + Slot(current, i);
            x[i * 3 + 2] = Slot(current, i) * w - Slot(current, 5 - i);
            x[i * 3 + 11] = Slot(current, 11 - i) * w + Slot(current, 6 + i);
        }
        for (int l = 0; l < 3; l++)
        {
            Vector256<float> x0 = x[l], x1 = x[l + 3], x2 = x[l + 6], x3 = x[l + 9], x4 = x[l + 12], x5 = x[l + 15];
            Vector256<float> s = x2 * w0 - x5, c = x0 * w2 - x3;
            Vector256<float> tc1 = s + c, tc2 = s - c;
            s = x5 * w0 + x2;
            c = x3 * w2 + x0;
            Vector256<float> ts1 = s + c, ts2 = c - s;
            c = Scale(x1 * w1 - x4, 2.069978111953089e-11);
            s = Scale(x4 * w1 + x1, 2.069978111953089e-11);

            o[l] = ScaleAdd(tc1, 1.907525191737280e-11, c);
            o[l + 15] = ScaleAdd(-ts1, 1.907525191737280e-11, s);
            tc2 = Scale(tc2, 0.86602540378443870761, 1.907525191737281e-11);
            ts1 = HalfScaleAdd(ts1, 1.907525191737281e-11, s);
            o[l + 3] = tc2 - ts1;
            o[l + 6] = tc2 + ts1;
            tc1 = HalfScaleAdd(tc1, 1.907525191737281e-11, -c);
            ts2 = Scale(ts2, 0.86602540378443870761, 1.907525191737281e-11);
            o[l + 9] = tc1 + ts2;
            o[l + 12] = tc1 - ts2;
        }
    }

    // the constants of the short transform are doubles in C, so a sum of a product and a float is rounded only once
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Scale(Vector256<float> v, double f)
    {
        var (lo, hi) = Vector256.Widen(v);
        var c = Vector256.Create(f);
        return Vector256.Narrow(lo * c, hi * c);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Scale(Vector256<float> v, double f, double g)
    {
        var (lo, hi) = Vector256.Widen(v);
        Vector256<double> c = Vector256.Create(f), d = Vector256.Create(g);
        return Vector256.Narrow(lo * c * d, hi * c * d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> ScaleAdd(Vector256<float> v, double f, Vector256<float> add)
    {
        var (lo, hi) = Vector256.Widen(v);
        var (alo, ahi) = Vector256.Widen(add);
        var c = Vector256.Create(f);
        return Vector256.Narrow(lo * c + alo, hi * c + ahi);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> HalfScaleAdd(Vector256<float> v, double f, Vector256<float> add) => ScaleAdd(v, 0.5 * f, add);
}
