// Port of libavcodec/mpegaudiodec_template.c, fixed-point build: the part of layer III behind the entropy decoder (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.MpegAudio;

internal sealed partial class MpaDecoder
{
    private const int FracBits = 23;

    /// <summary>The tables of layer III as integers.</summary>
    private static class FixedTables
    {
        public static readonly int[] ExpVal = new int[512 * 16], Exp = new int[512];
        /// <summary>[2][2][32].</summary>
        public static readonly int[] IsTableLsf = new int[128];
        /// <summary>[type * 36 + i], and with inverted frequency for odd subbands from type 4.</summary>
        public static readonly int[] Win = new int[8 * 36];
        /// <summary>Win for eight adjacent subbands: [type * 288 + i * 8 + lane]; types 4..7: the first two lanes use type 0.</summary>
        public static readonly int[] Win8 = new int[8 * 288];
        /// <summary>[(subband &amp; 1) * 12 + i].</summary>
        public static readonly int[] Win12 = new int[24];

        static FixedTables()
        {
            ReadOnlySpan<double> exp2 = [1.0, 1.18920711500272106672, 1.41421356237309504880, 1.68179283050742908606];
            double exp2Base = 2.11758236813575084767080625169910490512847900390625e-22; // 2^(-72)
            for (int exponent = 0; exponent < 512; exponent++)
            {
                if (exponent != 0 && (exponent & 3) == 0) exp2Base *= 2;
                double exp2Val = exp2Base * exp2[exponent & 3] / 1.759;
                for (int value = 0; value < 16; value++)
                {
                    double f = value * Math.Cbrt(value) * exp2Val;
                    ExpVal[exponent * 16 + value] = (int)(f < uint.MaxValue ? (uint)(long)Math.Round(f, MidpointRounding.ToEven) : uint.MaxValue);
                }
                Exp[exponent] = ExpVal[exponent * 16 + 1];
            }
            for (int i = 0; i < 32; i++)
                for (int j = 0; j < 2; j++)
                {
                    int k = i & 1;
                    IsTableLsf[j * 64 + (k ^ 1) * 32 + i] = Fix(Math.Pow(2, -(j + 1) * ((i + 1) >> 1) / 4.0));
                    IsTableLsf[j * 64 + k * 32 + i] = Fix(1);
                }
            for (int i = 0; i < 36; i++)
                for (int j = 0; j < 4; j++)
                {
                    if (j == 2 && i % 3 != 1) continue;
                    double d = Math.Sin(Math.PI * (i + 0.5) / 36.0);
                    if (j == 1)
                    {
                        if (i >= 30) d = 0;
                        else if (i >= 24) d = Math.Sin(Math.PI * (i - 18 + 0.5) / 12.0);
                        else if (i >= 18) d = 1;
                    }
                    else if (j == 3)
                    {
                        if (i < 6) d = 0;
                        else if (i < 12) d = Math.Sin(Math.PI * (i - 6 + 0.5) / 12.0);
                        else if (i < 18) d = 1;
                    }
                    d *= 0.5 * 1.759 / Math.Cos(Math.PI * (2 * i + 19) / 72);
                    int v = (int)(d / 32 * (1L << 32) + 0.5);
                    if (j == 2)
                    {
                        Win12[i / 3] = v;
                        Win12[12 + i / 3] = (i / 3 & 1) != 0 ? -v : v;
                        continue;
                    }
                    for (int l = 0; l < 8; l++) Win8[(j * 36 + i) * 8 + l] = (i & l & 1) != 0 ? -v : v;
                }
            Win8.AsSpan(0, 4 * 288).CopyTo(Win8.AsSpan(4 * 288));
            for (int j = 1; j < 4; j++)
                for (int i = 0; i < 36; i++) Win8.AsSpan(i * 8, 2).CopyTo(Win8.AsSpan(((4 + j) * 36 + i) * 8));
        }
    }

    /// <summary>FIXR.</summary>
    private static int Fix(double v) => (int)(v * (1 << FracBits) + 0.5);
    /// <summary>FIXHR.</summary>
    private static int FixH(double v) => (int)(v * (1L << 32) + 0.5);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MulL(int a, int b) => (int)((long)a * b >> FracBits);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MulH(int a, int b) => (int)((long)a * b >> 32);

    /// <summary>is_table.</summary>
    private static ReadOnlySpan<int> IsTableFixed =>
    [
        0x000000, 0x1B0CB1, 0x2ED9EC, 0x400000, 0x512614, 0x64F34F, 0x800000, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0x800000, 0x64F34F, 0x512614, 0x400000, 0x2ED9EC, 0x1B0CB1, 0x000000, 0, 0, 0, 0, 0, 0, 0, 0, 0,
    ];

    private void FinishGranuleFixed(int gr, int channels)
    {
        if (Hdr.Mode == MpaHeader.JointStereo) StereoFixed(_granules[gr], _granules[2 + gr]);
        for (int ch = 0; ch < channels; ch++)
        {
            var g = _granules[ch * 2 + gr];
            ReorderBlock<int>(g, g.HybridInt);
            int last = g.HybridInt.AsSpan(0, 576).LastIndexOfAnyExcept(0);
            AntialiasFixed(g, last < 0 ? 0 : Math.Min(31, last / 18 + 1));
            ComputeImdctFixed(g, _sbInt[ch].AsSpan(576 * gr), _overlapInt![ch]);
        }
    }

    private static void IntensityFixed(Span<int> a, Span<int> b, int v1, int v2)
    {
        for (int j = 0; j < a.Length; j++)
        {
            int t = a[j];
            a[j] = MulL(t, v1);
            b[j] = MulL(t, v2);
        }
    }

    private static void MidSideFixed(Span<int> a, Span<int> b)
    {
        const int S = (int)(0.70710678118654752440 * (1 << FracBits) + 0.5);
        for (int j = 0; j < a.Length; j++)
        {
            int t0 = a[j], t1 = b[j];
            a[j] = MulL(t0 + t1, S);
            b[j] = MulL(t0 - t1, S);
        }
    }

    /// <summary>compute_stereo; see <see cref="Stereo"/>.</summary>
    private void StereoFixed(Granule g0, Granule g1)
    {
        bool ms = (Hdr.ModeExt & MpaHeader.ModeExtMs) != 0;
        if ((Hdr.ModeExt & MpaHeader.ModeExtI) == 0)
        {
            if (!ms) return;
            Span<int> x = g0.HybridInt.AsSpan(0, 576), y = g1.HybridInt.AsSpan(0, 576);
            for (int i = 0; i < x.Length; i += 8)
            {
                var t0 = Vector256.Create<int>(x.Slice(i, 8));
                var t1 = Vector256.Create<int>(y.Slice(i, 8));
                (t0 + t1).CopyTo(x.Slice(i, 8));
                (t0 - t1).CopyTo(y.Slice(i, 8));
            }
            return;
        }
        ReadOnlySpan<int> is0, is1;
        ulong illegal = 0;
        int sfMax, sri = Hdr.SampleRateIndex;
        if (!Hdr.Lsf)
        {
            is0 = IsTableFixed[..16];
            is1 = IsTableFixed.Slice(16, 16);
            sfMax = 7;
        }
        else
        {
            int t = (g1.ScalefacCompress & 1) * 64;
            is0 = FixedTables.IsTableLsf.AsSpan(t, 32);
            is1 = FixedTables.IsTableLsf.AsSpan(t + 32, 32);
            illegal = g1.IsIllegal;
            sfMax = 32;
        }
        int at = 576, found = 0, k = (13 - g1.ShortStart) * 3 + g1.LongEnd - 3;
        for (int i = 12; i >= g1.ShortStart; i--)
        {
            if (i != 11) k -= 3; // for the last band, use the previous scale factor
            int len = MpaTables.BandSizeShort[sri * 13 + i];
            for (int l = 2; l >= 0; l--)
            {
                at -= len;
                Span<int> a = g0.HybridInt.AsSpan(at, len), b = g1.HybridInt.AsSpan(at, len);
                if ((found >> l & 1) == 0)
                {
                    if (b.ContainsAnyExcept(0)) found |= 1 << l;
                    else
                    {
                        int sf = g1.ScaleFactors[k + l];
                        if (sf < sfMax && (illegal >> (k + l) & 1) == 0)
                        {
                            IntensityFixed(a, b, is0[sf], is1[sf]);
                            continue;
                        }
                    }
                }
                if (ms) MidSideFixed(a, b);
            }
        }
        bool any = found != 0;
        for (int i = g1.LongEnd - 1; i >= 0; i--)
        {
            int len = MpaTables.BandSizeLong[sri * 22 + i];
            at -= len;
            Span<int> a = g0.HybridInt.AsSpan(at, len), b = g1.HybridInt.AsSpan(at, len);
            if (!any)
            {
                if (b.ContainsAnyExcept(0)) any = true;
                else
                {
                    int kk = i == 21 ? 20 : i, sf = g1.ScaleFactors[kk];
                    if (sf < sfMax && (illegal >> kk & 1) == 0)
                    {
                        IntensityFixed(a, b, is0[sf], is1[sf]);
                        continue;
                    }
                }
            }
            if (ms) MidSideFixed(a, b);
        }
    }

    /// <summary>csa_table, by column.</summary>
    private static readonly Vector256<int>
        s_csa0 = Vector256.Create(0x36E129F8, 0x386E75F2, 0x3CC6B73A, 0x3EEEA054, 0x3FB6905C, 0x3FF23F20, 0x3FFE5932, 0x3FFFE34A),
        s_csa2 = Vector256.Create(0x15F3AA4E, 0x1A3D9A97, 0x28B856E0, 0x334A2910, 0x39A90F74, 0x3D531104, 0x3F15B816, 0x3FC34479),
        s_csa3 = Vector256.Create(0xA831565E, 0xA960AEB3, 0xAF2AE86C, 0xB56CE868, 0xBA3BEEBC, 0xBD6E92C4, 0xBF1905B2, 0xBFC37DE5).AsInt32();

    private static void AntialiasFixed(Granule g, int bands)
    {
        if (g.BlockType == 2)
        {
            if (!g.SwitchPoint) return;
            bands = 1;
        }
        var h = g.HybridInt.AsSpan();
        Vector256<int> c0 = s_csa0, c2 = s_csa2, c3 = s_csa3;
        var rev = Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0);
        for (int i = 1; i <= bands; i++)
        {
            var lo = h.Slice(i * 18 - 8, 8);
            var hi = h.Slice(i * 18, 8);
            var t0 = Vector256.Shuffle(Vector256.Create<int>(lo), rev);
            var t1 = Vector256.Create<int>(hi);
            var t2 = MpaDspFixed.MulHigh(t0 + t1, c0);
            Vector256.Shuffle((t2 - MpaDspFixed.MulHigh(t1, c2)) << 2, rev).CopyTo(lo);
            ((t2 + MpaDspFixed.MulHigh(t0, c3)) << 2).CopyTo(hi);
        }
    }

    /// <summary>compute_imdct; samples and overlap are time-major as in <see cref="ComputeImdct"/>.</summary>
    private static void ComputeImdctFixed(Granule g, Span<int> sb, Span<int> overlap)
    {
        ReadOnlySpan<int> h = g.HybridInt;
        int sblimit = Math.Max(2, h[..576].LastIndexOfAnyExcept(0) / 18 + 1), done;
        if (g.BlockType == 2)
        {
            int j = 0;
            if (g.SwitchPoint)
            {   // two long subbands: transform eight and keep two
                Span<int> x = stackalloc int[144 + 8], d = stackalloc int[18 * 32], o = stackalloc int[18 * 32];
                h[..36].CopyTo(x);
                x[36..].Clear();
                for (int i = 0; i < 18; i++) overlap.Slice(i * 32, 8).CopyTo(o[(i * 32)..]);
                Imdct36x8(x, d, o, 0);
                for (int i = 0; i < 18; i++)
                {
                    d.Slice(i * 32, 2).CopyTo(sb[(i * 32)..]);
                    o.Slice(i * 32, 2).CopyTo(overlap[(i * 32)..]);
                }
                j = 2;
            }
            for (; j < sblimit; j++) Imdct12x3(h[(j * 18)..], sb[j..], overlap[j..], j);
            done = sblimit;
        }
        else
        {
            done = (sblimit + 7) & ~7;
            int window = g.BlockType + (g.SwitchPoint ? 4 : 0);
            for (int j = 0; j < done; j += 8) Imdct36x8(h[(j * 18)..], sb[j..], overlap[j..], j == 0 ? window : g.BlockType);
        }
        if (done == 32) return;
        for (int i = 0; i < 18; i++)
        {
            var o = overlap[(i * 32 + done)..(i * 32 + 32)];
            o.CopyTo(sb[(i * 32 + done)..]);
            o.Clear();
        }
    }

    private static readonly int s_c1 = FixH(0.98480775301220805936 / 2), s_c2 = FixH(0.93969262078590838405 / 2), s_c3 = FixH(0.86602540378443864676 / 2),
        s_c4 = FixH(0.76604444311897803520 / 2), s_c5 = FixH(0.64278760968653932632 / 2), s_c7 = FixH(0.34202014332566873304 / 2), s_c8 = FixH(0.17364817766693034885 / 2),
        s_k4 = FixH(0.70710678118654752439 / 2), s_k5 = FixH(0.51763809020504152469 / 2), s_k6 = FixH(1.93185165257813657349 / 4);
    private static readonly int[] s_icos36 =
    [
        Fix(0.50190991877167369479), Fix(0.51763809020504152469), Fix(0.55168895948124587824), Fix(0.61038729438072803416), Fix(0.70710678118654752439),
        Fix(0.87172339781054900991), Fix(1.18310079157624925896), Fix(1.93185165257813657349), Fix(5.73685662283492756461),
    ];
    private static readonly int[] s_icos36h =
        [FixH(0.50190991877167369479 / 2), FixH(0.51763809020504152469 / 2), FixH(0.55168895948124587824 / 2), FixH(0.61038729438072803416 / 2), FixH(0.70710678118654752439 / 2)];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> L(ReadOnlySpan<int> s, int i) => Vector256.Create(s.Slice(i, 8));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> MulH(Vector256<int> a, int c) => MpaDspFixed.MulHigh(a, Vector256.Create(c));

    /// <summary>imdct36 for eight adjacent subbands; see <see cref="MpaDsp.Imdct36x8"/>.</summary>
    private static void Imdct36x8(ReadOnlySpan<int> hybrid, Span<int> dst, Span<int> overlap, int window)
    {
        Span<int> x = stackalloc int[18 * 8];
        FloatTranspose.Block8x8(hybrid, 18, x, 8);
        FloatTranspose.Block8x8(hybrid[8..], 18, x[64..], 8);
        FloatTranspose.Block8x8(hybrid[10..], 18, x[80..], 8);
        var prev = L(x, 0);
        var prevOdd = Vector256<int>.Zero;
        for (int i = 1; i < 18; i++)
        {
            var cur = L(x, i * 8);
            var v = cur + prev;
            prev = cur;
            if ((i & 1) != 0)
            {
                var o = v;
                v += prevOdd;
                prevOdd = o;
            }
            v.CopyTo(x.Slice(i * 8, 8));
        }
        Span<int> tmp = stackalloc int[18 * 8];
        Dct9(x, tmp, 0);
        Dct9(x, tmp, 1);

        ReadOnlySpan<int> win = FixedTables.Win8.AsSpan(window * 288, 288);
        for (int j = 0; j < 4; j++)
        {
            int i = 4 * j;
            Vector256<int> t0 = L(tmp, i * 8), t1 = L(tmp, (i + 2) * 8), t2 = L(tmp, (i + 1) * 8), t3 = L(tmp, (i + 3) * 8);
            Vector256<int> s0 = t1 + t0, s2 = t1 - t0, s1 = MulH((t3 + t2) << 1, s_icos36h[j]), s3 = MpaDspFixed.MulShift23(t3 - t2, Vector256.Create(s_icos36[8 - j]));
            Out(s0 + s1, s0 - s1, dst, overlap, win, 9 + j, 8 - j);
            Out(s2 + s3, s2 - s3, dst, overlap, win, 17 - j, j);
        }
        {
            Vector256<int> s0 = L(tmp, 16 * 8), s1 = MulH(L(tmp, 17 * 8) << 1, s_icos36h[4]);
            Out(s0 + s1, s0 - s1, dst, overlap, win, 13, 4);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Out(Vector256<int> t0, Vector256<int> t1, Span<int> dst, Span<int> ov, ReadOnlySpan<int> win, int a, int b)
    {
        (MpaDspFixed.MulHigh(t1, L(win, a * 8)) + L(ov, a * 32)).CopyTo(dst.Slice(a * 32, 8));
        (MpaDspFixed.MulHigh(t1, L(win, b * 8)) + L(ov, b * 32)).CopyTo(dst.Slice(b * 32, 8));
        MpaDspFixed.MulHigh(t0, L(win, (18 + a) * 8)).CopyTo(ov.Slice(a * 32, 8));
        MpaDspFixed.MulHigh(t0, L(win, (18 + b) * 8)).CopyTo(ov.Slice(b * 32, 8));
    }

    private static void Dct9(ReadOnlySpan<int> x, Span<int> tmp, int j)
    {
        x = x[(j * 8)..];
        tmp = tmp[(j * 8)..];
        Vector256<int> i0 = L(x, 0), i1 = L(x, 16), i2 = L(x, 32), i3 = L(x, 48), i4 = L(x, 64), i5 = L(x, 80), i6 = L(x, 96), i7 = L(x, 112), i8 = L(x, 128);
        var t2 = i4 + i8 - i2;
        var t3 = i0 + (i6 >> 1);
        var t1 = i0 - i6;
        (t1 - (t2 >> 1)).CopyTo(tmp.Slice(6 * 8, 8));
        (t1 + t2).CopyTo(tmp.Slice(16 * 8, 8));
        var t0 = MulH((i2 + i4) << 1, s_c2);
        t1 = MulH(i4 - i8, -2 * s_c8);
        t2 = MulH((i2 + i8) << 1, -s_c4);
        (t3 - t0 - t2).CopyTo(tmp.Slice(10 * 8, 8));
        (t3 + t0 + t1).CopyTo(tmp.Slice(2 * 8, 8));
        (t3 + t2 - t1).CopyTo(tmp.Slice(14 * 8, 8));
        MulH((i5 + i7 - i1) << 1, -s_c3).CopyTo(tmp.Slice(4 * 8, 8));
        t2 = MulH((i1 + i5) << 1, s_c1);
        t3 = MulH(i5 - i7, -2 * s_c7);
        t0 = MulH(i3 << 1, s_c3);
        t1 = MulH((i1 + i7) << 1, -s_c5);
        (t2 + t3 + t0).CopyTo(tmp.Slice(0, 8));
        (t2 + t1 - t0).CopyTo(tmp.Slice(12 * 8, 8));
        (t3 - t1 - t0).CopyTo(tmp.Slice(8 * 8, 8));
    }

    /// <summary>Short block path of compute_imdct for subband j.</summary>
    private static void Imdct12x3(ReadOnlySpan<int> x, Span<int> dst, Span<int> ov, int j)
    {
        ReadOnlySpan<int> win = FixedTables.Win12.AsSpan((j & 1) * 12, 12);
        Span<int> o = stackalloc int[12];
        dst = dst[..(17 * 32 + 1)];
        ov = ov[..(17 * 32 + 1)];
        for (int i = 0; i < 6; i++) dst[i * 32] = ov[i * 32];
        Imdct12(o, x);
        for (int i = 0; i < 6; i++)
        {
            dst[(i + 6) * 32] = MulH(o[i], win[i]) + ov[(i + 6) * 32];
            ov[(i + 12) * 32] = MulH(o[i + 6], win[i + 6]);
        }
        Imdct12(o, x[1..]);
        for (int i = 0; i < 6; i++)
        {
            dst[(i + 12) * 32] = MulH(o[i], win[i]) + ov[(i + 12) * 32];
            ov[i * 32] = MulH(o[i + 6], win[i + 6]);
        }
        Imdct12(o, x[2..]);
        for (int i = 0; i < 6; i++)
        {
            ov[i * 32] = MulH(o[i], win[i]) + ov[i * 32];
            ov[(i + 6) * 32] = MulH(o[i + 6], win[i + 6]);
            ov[(i + 12) * 32] = 0;
        }
    }

    private static void Imdct12(Span<int> o, ReadOnlySpan<int> x)
    {
        o = o[..12];
        int in0 = x[0], in1 = x[3] + x[0], in2 = x[6] + x[3], in3 = x[9] + x[6], in4 = x[12] + x[9], in5 = x[15] + x[12];
        in5 += in3;
        in3 += in1;
        in2 = MulH(2 * in2, s_c3);
        in3 = MulH(4 * in3, s_c3);
        int t1 = in0 - in4, t2 = MulH(2 * (in1 - in5), s_k4);
        o[7] = o[10] = t1 + t2;
        o[1] = o[4] = t1 - t2;
        in0 += in4 >> 1;
        in4 = in0 + in2;
        in5 += 2 * in1;
        in1 = MulH(in5 + in3, s_k5);
        o[8] = o[9] = in4 + in1;
        o[2] = o[3] = in4 - in1;
        in0 -= in2;
        in5 = MulH(2 * (in5 - in3), s_k6);
        o[0] = o[5] = in0 - in5;
        o[6] = o[11] = in0 + in5;
    }
}
