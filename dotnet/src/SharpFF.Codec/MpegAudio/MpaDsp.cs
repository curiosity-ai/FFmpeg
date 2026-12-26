// Port of libavcodec/mpegaudiodsp_template.c, mpegaudiodsp.c (float) (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util.Tx;

namespace SharpFF.Codec.MpegAudio;

/// <summary>
/// Synthesis filter bank and IMDCT of MPEG audio. Unlike C, subband samples are processed eight at a time: sb samples and the
/// IMDCT overlap buffer are time-major ([time * 32 + subband]).
/// </summary>
internal static class MpaDsp
{
    private const double ImdctScalar = 1.759;
    /// <summary>[8 * coefficient set... tap * 32 + output]: factors of buf[64 * tap + 16 + output].</summary>
    private static readonly float[] s_winA = new float[256];
    /// <summary>[tap * 32 + m]: factors of buf[64 * tap + 17 + m], contributing to output 31 - m.</summary>
    private static readonly float[] s_winB = new float[256];
    /// <summary>[type * 288 + i * 8 + lane]: window of block type for 8 adjacent subbands (odd ones frequency inverted). Types 4..7: first two lanes use type 0.</summary>
    private static readonly float[] s_win36 = new float[8 * 36 * 8];
    /// <summary>[(subband &amp; 1) * 12 + i].</summary>
    private static readonly float[] s_win12 = new float[24];

    static MpaDsp()
    {
        var w = new float[513];
        for (int i = 0; i < 257; i++)
        {
            float v = MpaTables.EnWindow[i] * (float)(1.0 / (1L << (16 + 23)));
            w[i] = v;
            if ((i & 63) != 0) v = -v;
            if (i != 0) w[512 - i] = v;
        }
        for (int i = 0; i < 8; i++)
            for (int j = 0; j < 32; j++)
            {
                // output j = sum a * buf[16 + j] + b * buf[48 - j]
                float a = j < 16 ? w[64 * i + j] : -w[64 * i + 32 + j];
                float b = j < 16 ? -w[64 * i + 32 + j] : j == 16 ? 0 : -w[64 * i + j];
                s_winA[i * 32 + j] = a;
                s_winB[i * 32 + 31 - j] = b;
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
                d *= 0.5 * ImdctScalar / Math.Cos(Math.PI * (2 * i + 19) / 72);
                float v = (float)(d / 32);
                if (j == 2)
                {
                    s_win12[i / 3] = v;
                    s_win12[12 + i / 3] = (i / 3 & 1) != 0 ? -v : v;
                    continue;
                }
                for (int l = 0; l < 8; l++) s_win36[(j * 36 + i) * 8 + l] = (i & l & 1) != 0 ? -v : v;
            }
        s_win36.AsSpan(0, 4 * 288).CopyTo(s_win36.AsSpan(4 * 288));
        for (int j = 1; j < 4; j++)
            for (int i = 0; i < 36; i++) s_win36.AsSpan(i * 8, 2).CopyTo(s_win36.AsSpan(((4 + j) * 36 + i) * 8));
    }

    /// <summary>Synthesis history of one channel: 15 slots of history after 36 slots for new data, newest first.</summary>
    public const int SynthSize = (36 + 15) * 32;

    /// <summary>ff_mpa_synth_filter for n (>= 8, &lt;= 36) time slots; writes 32 * n floats as bytes.</summary>
    public static void Synth(Span<float> buf, ReadOnlySpan<float> sb, int n, Span<byte> dst)
    {
        Span<float> a = stackalloc float[256], b = stackalloc float[256];
        for (int t = 0; t < n; t += 8)
        {
            if (t > n - 8) t = n - 8;
            var x = sb.Slice(t * 32, 256);
            for (int k = 0; k < 32; k += 8) FloatTranspose.Block8x8(x[k..], 32, a[(k * 8)..], 8);
            Dct32.Transform8(a, b);
            // slot of time t is 35 - t: transpose with a negative stride by reversing afterwards is avoided by writing slot-wise
            WriteSlots(b, buf.Slice((35 - t - 7) * 32, 256));
        }
        ReadOnlySpan<float> wa = s_winA.AsSpan(0, 256), wb = s_winB.AsSpan(0, 256);
        for (int t = 0; t < n; t++)
        {
            Window(buf.Slice((35 - t) * 32, 512), wa, wb, dst.Slice(t * 128, 128));
        }
        buf.Slice((36 - n) * 32, 480).CopyTo(buf[(36 * 32)..]);
    }

    /// <summary><see cref="Synth"/> for samples stored band after band, <paramref name="stride"/> apart; n is a multiple of 8 up to 32.</summary>
    public static void SynthBands(Span<float> buf, ReadOnlySpan<float> bands, int stride, int n, Span<byte> dst)
    {
        Span<float> a = stackalloc float[256], b = stackalloc float[256];
        for (int t = 0; t < n; t += 8)
        {
            for (int k = 0; k < 32; k++) Vector256.Create(bands.Slice(k * stride + t, 8)).CopyTo(a.Slice(k * 8, 8));
            Dct32.Transform8(a, b);
            WriteSlots(b, buf.Slice((35 - t - 7) * 32, 256));
        }
        ReadOnlySpan<float> wa = s_winA.AsSpan(0, 256), wb = s_winB.AsSpan(0, 256);
        for (int t = 0; t < n; t++) Window(buf.Slice((35 - t) * 32, 512), wa, wb, dst.Slice(t * 128, 128));
        buf.Slice((36 - n) * 32, 480).CopyTo(buf[(36 * 32)..]);
    }

    /// <summary>Transposes lane-major DCT output into slots, last lane first.</summary>
    private static void WriteSlots(ReadOnlySpan<float> b, Span<float> slots)
    {
        Span<float> tmp = stackalloc float[64];
        for (int k = 0; k < 32; k += 8)
        {
            FloatTranspose.Block8x8(b[(k * 8)..], 8, tmp, 8);
            for (int i = 0; i < 8; i++) tmp.Slice(i * 8, 8).CopyTo(slots.Slice((7 - i) * 32 + k, 8));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> L(ReadOnlySpan<float> s, int i) => Vector256.Create(s.Slice(i, 8));

    private static void Window(ReadOnlySpan<float> buf, ReadOnlySpan<float> wa, ReadOnlySpan<float> wb, Span<byte> dst)
    {
        if (Vector512.IsHardwareAccelerated)
        {
            for (int j = 0; j < 32; j += 16)
            {
                int m = 16 - j;
                Vector512<float> s = default, r = default;
                for (int i = 0; i < 8; i++)
                {
                    s = Vector512.MultiplyAddEstimate(Vector512.Create(wa.Slice(i * 32 + j, 16)), Vector512.Create(buf.Slice(i * 64 + 16 + j, 16)), s);
                    r = Vector512.MultiplyAddEstimate(Vector512.Create(wb.Slice(i * 32 + m, 16)), Vector512.Create(buf.Slice(i * 64 + 17 + m, 16)), r);
                }
                r = Vector512.Shuffle(r, Vector512.Create(15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0));
                (s + r).AsByte().CopyTo(dst.Slice(j * 4, 64));
            }
            return;
        }
        for (int j = 0; j < 32; j += 8)
        {
            int m = 24 - j;
            Vector256<float> s = default, r = default;
            for (int i = 0; i < 8; i++)
            {
                s = Vector256.MultiplyAddEstimate(L(wa, i * 32 + j), L(buf, i * 64 + 16 + j), s);
                r = Vector256.MultiplyAddEstimate(L(wb, i * 32 + m), L(buf, i * 64 + 17 + m), r);
            }
            r = Vector256.Shuffle(r, Vector256.Create(7, 6, 5, 4, 3, 2, 1, 0));
            (s + r).AsByte().CopyTo(dst.Slice(j * 4, 32));
        }
    }

    private const float C1 = 0.98480775301220805936f, C2 = 0.93969262078590838405f, C3 = 0.86602540378443864676f, C4 = 0.76604444311897803520f,
        C5 = 0.64278760968653932632f, C7 = 0.34202014332566873304f, C8 = 0.17364817766693034885f;
    private static ReadOnlySpan<float> Icos36 =>
    [
        0.50190991877167369479f, 0.51763809020504152469f, 0.55168895948124587824f, 0.61038729438072803416f, 0.70710678118654752439f,
        0.87172339781054900991f, 1.18310079157624925896f, 1.93185165257813657349f, 5.73685662283492756461f,
    ];

    /// <summary>
    /// imdct36 for 8 adjacent subbands: hybrid holds 8 * 18 coefficients (subband-major), output and overlap are time-major with stride 32.
    /// window: block type, + 4 when the first two subbands use the normal window (switch point).
    /// </summary>
    public static void Imdct36x8(ReadOnlySpan<float> hybrid, Span<float> dst, Span<float> overlap, int window)
    {
        Span<float> x = stackalloc float[18 * 8];
        FloatTranspose.Block8x8(hybrid, 18, x, 8);
        FloatTranspose.Block8x8(hybrid[8..], 18, x[64..], 8);
        FloatTranspose.Block8x8(hybrid[10..], 18, x[80..], 8);
        // in[i] += in[i-1] for all i, then in[i] += in[i-2] for odd i
        var prev = L(x, 0);
        var prevOdd = Vector256<float>.Zero;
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
        Span<float> tmp = stackalloc float[18 * 8];
        Dct9(x, tmp, 0);
        Dct9(x, tmp, 1);

        ReadOnlySpan<float> win = s_win36.AsSpan(window * 288, 288);
        for (int j = 0; j < 4; j++)
        {
            int i = 4 * j;
            Vector256<float> t0 = L(tmp, i * 8), t1 = L(tmp, (i + 2) * 8), t2 = L(tmp, (i + 1) * 8), t3 = L(tmp, (i + 3) * 8);
            Vector256<float> s0 = t1 + t0, s2 = t1 - t0, s1 = (t3 + t2) * Icos36[j], s3 = (t3 - t2) * Icos36[8 - j];
            Out(s0 + s1, s0 - s1, dst, overlap, win, 9 + j, 8 - j);
            Out(s2 + s3, s2 - s3, dst, overlap, win, 17 - j, j);
        }
        {
            Vector256<float> s0 = L(tmp, 16 * 8), s1 = L(tmp, 17 * 8) * Icos36[4];
            Out(s0 + s1, s0 - s1, dst, overlap, win, 13, 4);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Out(Vector256<float> t0, Vector256<float> t1, Span<float> dst, Span<float> ov, ReadOnlySpan<float> win, int a, int b)
    {
        Vector256.MultiplyAddEstimate(t1, L(win, a * 8), L(ov, a * 32)).CopyTo(dst.Slice(a * 32, 8));
        Vector256.MultiplyAddEstimate(t1, L(win, b * 8), L(ov, b * 32)).CopyTo(dst.Slice(b * 32, 8));
        (t0 * L(win, (18 + a) * 8)).CopyTo(ov.Slice(a * 32, 8));
        (t0 * L(win, (18 + b) * 8)).CopyTo(ov.Slice(b * 32, 8));
    }

    /// <summary>The "for (j = 0; j &lt; 2; j++)" body of imdct36.</summary>
    private static void Dct9(ReadOnlySpan<float> x, Span<float> tmp, int j)
    {
        x = x[(j * 8)..];
        tmp = tmp[(j * 8)..];
        Vector256<float> i0 = L(x, 0), i1 = L(x, 16), i2 = L(x, 32), i3 = L(x, 48), i4 = L(x, 64), i5 = L(x, 80), i6 = L(x, 96), i7 = L(x, 112), i8 = L(x, 128);
        var t2 = i4 + i8 - i2;
        var t3 = i0 + i6 * 0.5f;
        var t1 = i0 - i6;
        (t1 - t2 * 0.5f).CopyTo(tmp.Slice(6 * 8, 8));
        (t1 + t2).CopyTo(tmp.Slice(16 * 8, 8));
        var t0 = (i2 + i4) * C2;
        t1 = (i4 - i8) * -C8;
        t2 = (i2 + i8) * -C4;
        (t3 - t0 - t2).CopyTo(tmp.Slice(10 * 8, 8));
        (t3 + t0 + t1).CopyTo(tmp.Slice(2 * 8, 8));
        (t3 + t2 - t1).CopyTo(tmp.Slice(14 * 8, 8));
        ((i5 + i7 - i1) * -C3).CopyTo(tmp.Slice(4 * 8, 8));
        t2 = (i1 + i5) * C1;
        t3 = (i5 - i7) * -C7;
        t0 = i3 * C3;
        t1 = (i1 + i7) * -C5;
        (t2 + t3 + t0).CopyTo(tmp.Slice(0, 8));
        (t2 + t1 - t0).CopyTo(tmp.Slice(12 * 8, 8));
        (t3 - t1 - t0).CopyTo(tmp.Slice(8 * 8, 8));
    }

    /// <summary>Short block path of compute_imdct for subband j: three windowed 12 point IMDCTs. dst/ov start at the subband (stride 32).</summary>
    public static void Imdct12x3(ReadOnlySpan<float> x, Span<float> dst, Span<float> ov, int j)
    {
        ReadOnlySpan<float> win = s_win12.AsSpan((j & 1) * 12, 12);
        Span<float> o = stackalloc float[12];
        dst = dst[..(17 * 32 + 1)];
        ov = ov[..(17 * 32 + 1)];
        for (int i = 0; i < 6; i++) dst[i * 32] = ov[i * 32];
        Imdct12(o, x);
        for (int i = 0; i < 6; i++)
        {
            dst[(i + 6) * 32] = o[i] * win[i] + ov[(i + 6) * 32];
            ov[(i + 12) * 32] = o[i + 6] * win[i + 6]; // C drops the previous overlap, which is zero after a start block
        }
        Imdct12(o, x[1..]);
        for (int i = 0; i < 6; i++)
        {
            dst[(i + 12) * 32] = o[i] * win[i] + ov[(i + 12) * 32];
            ov[i * 32] = o[i + 6] * win[i + 6];
        }
        Imdct12(o, x[2..]);
        for (int i = 0; i < 6; i++)
        {
            ov[i * 32] = o[i] * win[i] + ov[i * 32];
            ov[(i + 6) * 32] = o[i + 6] * win[i + 6];
            ov[(i + 12) * 32] = 0;
        }
    }

    private static void Imdct12(Span<float> o, ReadOnlySpan<float> x)
    {
        const float K3 = 0.86602540378443864676f, K4 = 0.70710678118654752439f, K5 = 0.51763809020504152469f / 2, K6 = 1.93185165257813657349f / 2;
        float in0 = x[0], in1 = x[3] + x[0], in2 = x[6] + x[3], in3 = x[9] + x[6], in4 = x[12] + x[9], in5 = x[15] + x[12];
        in5 += in3;
        in3 += in1;
        in2 *= K3;
        in3 *= 2 * K3;
        float t1 = in0 - in4, t2 = (in1 - in5) * K4;
        o[7] = o[10] = t1 + t2;
        o[1] = o[4] = t1 - t2;
        in0 += in4 * 0.5f;
        in4 = in0 + in2;
        in5 += 2 * in1;
        in1 = (in5 + in3) * K5;
        o[8] = o[9] = in4 + in1;
        o[2] = o[3] = in4 - in1;
        in0 -= in2;
        in5 = (in5 - in3) * K6;
        o[0] = o[5] = in0 - in5;
        o[6] = o[11] = in0 + in5;
    }
}
