// Port of libavcodec/opus/pvq.c, libavcodec/x86/celt_pvq_search.asm, mpegaudioenc.c, vorbisenc.c, wavpackenc.c: their inner loops (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.CPort;

/// <summary>Access to the floats behind a C pointer.</summary>
internal static class FloatSpans
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Span<byte> F32(this PF32 p, int n) => p.A.AsSpan(p.O, 4 * n);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float F(this Span<byte> s, int i) => BinaryPrimitives.ReadSingleLittleEndian(s.Slice(4 * i, 4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SetF(this Span<byte> s, int i, float v) => BinaryPrimitives.WriteSingleLittleEndian(s.Slice(4 * i, 4), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<float> F256(this Span<byte> s, int i) => Vector256.Create((ReadOnlySpan<byte>)s.Slice(4 * i, 32)).AsSingle();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<float> F128(this Span<byte> s, int i) => Vector128.Create((ReadOnlySpan<byte>)s.Slice(4 * i, 16)).AsSingle();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Put(this Span<byte> s, int i, Vector256<float> v) => v.AsByte().CopyTo(s.Slice(4 * i, 32));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Put(this Span<byte> s, int i, Vector128<float> v) => v.AsByte().CopyTo(s.Slice(4 * i, 16));

    public static void Scale(Span<byte> x, int n, float g)
    {
        int i = 0;
        var vg = Vector256.Create(g);
        for (; i <= n - 8; i += 8) x.Put(i, x.F256(i) * vg);
        for (; i < n; i++) x.SetF(i, x.F(i) * g);
    }
}

internal partial class OpusEnc
{
    private readonly float[] _pulsesX = new float[256], _pulsesY = new float[256];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Sum(Vector128<float> v) => v[0] + v[1] + (v[2] + v[3]);

    /// <summary>
    /// ff_pvq_search_exact_avx: four lanes, each of which keeps its best position. The order of the sums and the choice between
    /// equal candidates decide which pulses are chosen, so both follow the assembly code and not ppp_pvq_search_c.
    /// </summary>
    private float ppp_pvq_search_c(PF32 X, PS32 y, int K, int N)
    {
        int n = N + 3 & ~3;
        Span<float> tx = _pulsesX.AsSpan(0, n), ty = _pulsesY.AsSpan(0, n);
        var x = X.F32(N);
        for (int i = 0; i < N; i++) tx[i] = MathF.Abs(x.F(i));
        tx[N..].Clear();
        var sx = Vector128<float>.Zero;
        for (int i = n - 4; i >= 0; i -= 4) sx = i == n - 4 ? Vector128.Create(tx.Slice(i, 4)) : sx + Vector128.Create(tx.Slice(i, 4));
        float total = Sum(sx);
        var o = y.Ints32(0, n);
        if (total == 0)
        {
            o.Clear();
            return 1;
        }

        var res = Vector128.Create(K / total);
        var pulses = Vector128<int>.Zero;
        Vector128<float> syy = Vector128<float>.Zero, sxy = syy;
        for (int i = n - 4; i >= 0; i -= 4)
        {
            var v = Vector128.Create(tx.Slice(i, 4));
            var t = Vector128.ConvertToInt32(Vector128.Round(res * v));
            pulses += t;
            var f = Vector128.ConvertToSingle(t);
            f.CopyTo(ty.Slice(i, 4));
            sxy += v * f;
            syy += f * f;
        }
        float yy = Sum(syy), xy = Sum(sxy);
        K -= Vector128.Sum(pulses);
        if (K != 0)
        {
            yy *= 0.5f; // half the sum: no factor of two in the search
            for (; K > 0; K--)
            {
                yy += 0.5f;
                int at = BestToAdd(tx, ty, yy, xy);
                xy += tx[at];
                yy += ty[at];
                ty[at] += 1;
            }
            for (; K < 0; K++)
            {
                yy += 0.5f;
                int at = BestToRemove(tx, ty, yy, xy);
                xy -= tx[at];
                yy -= ty[at];
                ty[at] -= 1;
            }
            yy += yy;
        }
        for (int i = 0; i < N; i++) o.Set(i, x.F(i) < 0 ? -(int)ty[i] : (int)ty[i]);
        for (int i = N; i < n; i++) o.Set(i, 0);
        return yy;
    }

    private static int BestToAdd(ReadOnlySpan<float> x, ReadOnlySpan<float> y, float yy, float xy)
    {
        Vector128<float> vyy = Vector128.Create(yy), vxy = Vector128.Create(xy), best = Vector128<float>.Zero;
        Vector128<int> index = default, pos = Vector128.Create(0, 1, 2, 3), four = Vector128.Create(4);
        for (; x.Length >= 4 && y.Length >= 4; x = x[4..], y = y[4..], pos += four)
        {
            var d = Vector128.Create(y) + vyy;
            var p = Vector128.Create(x) + vxy;
            p = p * p / d;
            var better = Vector128.LessThan(best, p);
            best = Vector128.ConditionalSelect(better, p, best);
            index = Vector128.ConditionalSelect(better.AsInt32(), pos, index);
        }
        return Best(best, index);
    }

    private static int BestToRemove(ReadOnlySpan<float> x, ReadOnlySpan<float> y, float yy, float xy)
    {
        Vector128<float> vyy = Vector128.Create(yy), vxy = Vector128.Create(xy), best = Vector128<float>.Zero;
        Vector128<int> index = Vector128.Create(0, 1, 2, 3), pos = index, four = Vector128.Create(4);
        for (; x.Length >= 4 && y.Length >= 4; x = x[4..], y = y[4..], pos += four)
        {
            var vy = Vector128.Create(y);
            var p = vxy - Vector128.Create(x) & Vector128.LessThan(Vector128<float>.Zero, vy);
            p = p * p / (vyy - vy);
            var better = Vector128.LessThan(best, p);
            best = Vector128.ConditionalSelect(better, p, best);
            index = Vector128.ConditionalSelect(better.AsInt32(), pos, index);
        }
        return Best(best, index);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Best(Vector128<float> p, Vector128<int> index)
    {
        (float p0, int i0) = p[0] < p[2] ? (p[2], index[2]) : (p[0], index[0]);
        (float p1, int i1) = p[1] < p[3] ? (p[3], index[3]) : (p[1], index[1]);
        return p1 >= p0 ? i1 : i0;
    }

    private static void celt_exp_rotation_impl(PF32 X, uint len, uint stride, float c, float s)
    {
        int n = (int)len, st = (int)stride;
        var x = X.F32(n);
        if (st == 1)
        {
            float carry = x.F(0);
            for (int i = 0; i < n - 1; i++)
            {
                float x2 = x.F(i + 1);
                x.SetF(i, c * carry - s * x2);
                carry = c * x2 + s * carry;
            }
            x.SetF(n - 1, carry);
            if (n < 3) return;
            carry = x.F(n - 2);
            for (int i = n - 3; i >= 0; i--)
            {
                float x1 = x.F(i);
                x.SetF(i + 1, c * carry + s * x1);
                carry = c * x1 - s * carry;
            }
            x.SetF(0, carry);
            return;
        }
        // Each group of 4 only depends on earlier groups if the distance is at least 4
        int k = 0;
        Vector128<float> vc = Vector128.Create(c), vs = Vector128.Create(s);
        if (st >= 4)
            for (; k <= n - st - 4; k += 4)
            {
                Vector128<float> x1 = x.F128(k), x2 = x.F128(k + st);
                x.Put(k + st, vc * x2 + vs * x1);
                x.Put(k, vc * x1 - vs * x2);
            }
        for (; k < n - st; k++)
        {
            float x1 = x.F(k), x2 = x.F(k + st);
            x.SetF(k + st, c * x2 + s * x1);
            x.SetF(k, c * x1 - s * x2);
        }
        k = n - 2 * st - 1;
        if (st >= 4)
            for (; k >= 3; k -= 4)
            {
                Vector128<float> x1 = x.F128(k - 3), x2 = x.F128(k - 3 + st);
                x.Put(k - 3 + st, vc * x2 + vs * x1);
                x.Put(k - 3, vc * x1 - vs * x2);
            }
        for (; k >= 0; k--)
        {
            float x1 = x.F(k), x2 = x.F(k + st);
            x.SetF(k + st, c * x2 + s * x1);
            x.SetF(k, c * x1 - s * x2);
        }
    }

    /// <summary>x * M_SQRT1_2 in double precision, as in C.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Halve(Vector128<float> v)
    {
        var r = Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v)) * 0.70710678118654757;
        return Vector128.Narrow(r.GetLower(), r.GetUpper());
    }

    private static void celt_haar1(PF32 X, int N0, int stride)
    {
        N0 >>= 1;
        var x = X.F32(2 * N0 * stride);
        if (stride < 4)
        {
            for (int i = 0; i < stride; i++)
                for (int j = i; j < x.Length / 4 - stride; j += 2 * stride)
                {
                    float x0 = x.F(j), x1 = x.F(j + stride);
                    x.SetF(j, (float)((x0 + x1) * 0.70710678118654757));
                    x.SetF(j + stride, (float)((x0 - x1) * 0.70710678118654757));
                }
            return;
        }
        for (int j = 0; j < N0; j++)
        {
            Span<byte> a = x.Slice(8 * stride * j, 4 * stride), b = x.Slice(8 * stride * j + 4 * stride, 4 * stride);
            int i = 0;
            for (; i <= stride - 4; i += 4)
            {
                Vector128<float> x0 = a.F128(i), x1 = b.F128(i);
                a.Put(i, Halve(x0 + x1));
                b.Put(i, Halve(x0 - x1));
            }
            for (; i < stride; i++)
            {
                float x0 = a.F(i), x1 = b.F(i);
                a.SetF(i, (float)((x0 + x1) * 0.70710678118654757));
                b.SetF(i, (float)((x0 - x1) * 0.70710678118654757));
            }
        }
    }

    private static void celt_stereo_ms_decouple(PF32 X, PF32 Y, int N)
    {
        Span<byte> x = X.F32(N), y = Y.F32(N);
        int i = 0;
        for (; i <= N - 4; i += 4)
        {
            Vector128<float> a = x.F128(i), b = y.F128(i);
            x.Put(i, Halve(a + b));
            y.Put(i, Halve(b - a));
        }
        for (; i < N; i++)
        {
            float a = x.F(i), b = y.F(i);
            x.SetF(i, (float)((a + b) * 0.70710678118654757));
            y.SetF(i, (float)((b - a) * 0.70710678118654757));
        }
    }

    private static void celt_stereo_is_decouple(PF32 X, PF32 Y, float e_l, float e_r, int N)
    {
        float norm = 1.0f / (MathF.Sqrt(e_l * e_l + e_r * e_r) + 1.1920928955078125e-07f);
        e_l *= norm;
        e_r *= norm;
        Span<byte> x = X.F32(N), y = Y.F32(N);
        int i = 0;
        for (; i <= N - 8; i += 8) x.Put(i, x.F256(i) * e_l + y.F256(i) * e_r);
        for (; i < N; i++) x.SetF(i, e_l * x.F(i) + e_r * y.F(i));
    }

    private static int celt_calc_theta(PF32 X, PF32 Y, int coupling, int N)
    {
        Span<byte> x = X.F32(N), y = Y.F32(N);
        float e0 = 0, e1 = 0;
        // The products of four positions at once, the sums one after the other
        int i = 0;
        for (; i <= N - 4; i += 4)
        {
            Vector128<float> a = x.F128(i), b = y.F128(i);
            if (coupling != 0) (a, b) = (a + b, a - b);
            a *= a;
            b *= b;
            var lo = Vector128.Create(e0, e1, 0, 0);
            if (Sse.IsSupported)
            {
                Vector128<float> p = Sse.UnpackLow(a, b), q = Sse.UnpackHigh(a, b);
                lo += p;
                lo += Sse.MoveHighToLow(p, p);
                lo += q;
                lo += Sse.MoveHighToLow(q, q);
                (e0, e1) = (lo[0], lo[1]);
            }
            else
                for (int k = 0; k < 4; k++)
                {
                    e0 += a[k];
                    e1 += b[k];
                }
        }
        for (; i < N; i++)
        {
            float a = x.F(i), b = y.F(i);
            if (coupling != 0) (a, b) = (a + b, a - b);
            e0 += a * a;
            e1 += b * b;
        }
        return (int)lrintf((float)(32768f * atan2f(MathF.Sqrt(e1), MathF.Sqrt(e0)) / 3.1415926535897931));
    }

    private static void celt_renormalize_vector(PF32 X, int N, float gain)
    {
        var x = X.F32(N);
        float g = 1e-15f;
        for (int i = 0; i < N; i++) g += x.F(i) * x.F(i);
        FloatSpans.Scale(x, N, gain / MathF.Sqrt(g));
    }

    private static void celt_normalize_residual(PS32 iy, PF32 X, int N, float g)
    {
        Span<byte> y = iy.Ints32(0, N), x = X.F32(N);
        int i = 0;
        for (; i <= N - 8; i += 8) x.Put(i, Vector256.ConvertToSingle(y.V256(i)) * g);
        for (; i < N; i++) x.SetF(i, g * y.I(i));
    }

    private static void celt_stereo_merge(PF32 X, PF32 Y, float mid, int N)
    {
        Span<byte> x = X.F32(N), y = Y.F32(N);
        float xp = 0, side = 0;
        for (int i = 0; i < N; i++)
        {
            float b = y.F(i);
            xp += x.F(i) * b;
            side += b * b;
        }
        xp *= mid;
        float e0 = mid * mid + side - 2 * xp, e1 = mid * mid + side + 2 * xp;
        if (e0 < 6e-4f || e1 < 6e-4f)
        {
            x.CopyTo(y);
            return;
        }
        float g0 = 1.0f / MathF.Sqrt(e0), g1 = 1.0f / MathF.Sqrt(e1);
        int j = 0;
        for (; j <= N - 8; j += 8)
        {
            Vector256<float> a = x.F256(j) * mid, b = y.F256(j);
            x.Put(j, (a - b) * g0);
            y.Put(j, (a + b) * g1);
        }
        for (; j < N; j++)
        {
            float a = mid * x.F(j), b = y.F(j);
            x.SetF(j, g0 * (a - b));
            y.SetF(j, g1 * (a + b));
        }
    }

    /// <summary>Fills a band without pulses: noise, or the lower band with a small random offset.</summary>
    private static uint c2cs_noise(PF32 X, PF32 low, int N, uint seed)
    {
        var x = X.F32(N);
        if (low.IsNull)
            for (int i = 0; i < N; i++)
            {
                seed = 1664525 * seed + 1013904223;
                x.SetF(i, (int)seed >> 20);
            }
        else
        {
            var l = low.F32(N);
            for (int i = 0; i < N; i++)
            {
                seed = 1664525 * seed + 1013904223;
                // 1/256 with the inverted bit 15 as its sign
                x.SetF(i, l.F(i) + BitConverter.UInt32BitsToSingle(0x3b800000 | (~seed & 0x8000) << 16));
            }
        }
        return seed;
    }

    private static void c2cs_scale(PF32 d, PF32 X, int n, float g)
    {
        Span<byte> o = d.F32(n), x = X.F32(n);
        int i = 0;
        for (; i <= n - 8; i += 8) o.Put(i, x.F256(i) * g);
        for (; i < n; i++) o.SetF(i, g * x.F(i));
    }

    private static float c2cs_distance(PF32 a, PF32 b, int n)
    {
        Span<byte> x = a.F32(n), y = b.F32(n);
        float sum = 0;
        for (int i = 0; i < n; i++)
        {
            float d = x.F(i) - y.F(i);
            sum += d * d;
        }
        return sum;
    }

    private uint celt_icwrsi(uint N, uint K, PS32 y)
    {
        int n = (int)N;
        var s = y.Ints32(0, n);
        var rows = ff_celt_pvq_u_row;
        uint idx = 0;
        int sum = 0;
        for (int i = n - 1; i >= 0; i--)
        {
            int v = s.I(i), left = n - i;
            if (v == 0)
            {
                idx += U(rows, left, sum);
                continue;
            }
            int next = sum + Math.Abs(v);
            idx += U(rows, left, sum);
            if (v < 0) idx += U(rows, left, next + 1);
            sum = next;
        }
        return idx;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint U(SPtr<PU32> rows, int a, int b) => a < b ? rows[a][b] : rows[b][a];
    }
}

internal partial class Mp2Enc
{
    private const int BufferSize = 4096;
    private PS32 _bands = PS32.New(32);
    private static ReadOnlySpan<byte> nb_scale_factors => [
        3, 2, 1, 2,
    ];
    private static ReadOnlySpan<ushort> quant_snr => [
        70, 110, 160, 208, 253, 316, 378, 439, 499, 559, 620, 680, 740, 800, 861, 920, 980,
    ];

    /// <summary>The window of the analysis filter: 8 products for each of 64 sums.</summary>
    private static void Window(ReadOnlySpan<byte> p, ReadOnlySpan<byte> q, Span<int> sums)
    {
        p = p[..1024];
        q = q[..1024];
        for (int i = 0; i < 64; i += 16)
        {
            Vector256<int> lo = default, hi = default;
            for (int k = 0; k < 8; k += 2)
            {
                int at = 2 * (64 * k + i);
                Vector256<short> p0 = Vector256.Create(p.Slice(at, 32)).AsInt16(), p1 = Vector256.Create(p.Slice(at + 128, 32)).AsInt16(),
                    q0 = Vector256.Create(q.Slice(at, 32)).AsInt16(), q1 = Vector256.Create(q.Slice(at + 128, 32)).AsInt16();
                if (Avx2.IsSupported)
                {
                    lo += Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(p0, p1), Avx2.UnpackLow(q0, q1));
                    hi += Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(p0, p1), Avx2.UnpackHigh(q0, q1));
                }
                else
                {
                    lo += Vector256.WidenLower(p0) * Vector256.WidenLower(q0) + Vector256.WidenLower(p1) * Vector256.WidenLower(q1);
                    hi += Vector256.WidenUpper(p0) * Vector256.WidenUpper(q0) + Vector256.WidenUpper(p1) * Vector256.WidenUpper(q1);
                }
            }
            if (Avx2.IsSupported) (lo, hi) = (Avx2.Permute2x128(lo, hi, 0x20), Avx2.Permute2x128(lo, hi, 0x31));
            lo.CopyTo(sums.Slice(i, 8));
            hi.CopyTo(sums.Slice(i + 8, 8));
        }
    }

    private void filter(MpegAudioContext s, int ch, PS16 samples, int incr)
    {
        Span<int> tmp = stackalloc int[64];
        PS32 tmp1 = _bands, o = s.sb_samples + ch * 1152;
        int offset = s.samples_offset[ch];
        var buf = s.samples_buf + ch * 4096;
        var window = s.filter_bank.A.AsSpan(s.filter_bank.O, 1024);
        for (int j = 0; j < 36; j++, o += 32)
        {
            for (int i = 31; i >= 0; i--, samples += incr) buf[offset + i] = samples.V;
            Window(buf.A.AsSpan(buf.O + 2 * offset, 1024), window, tmp);
            tmp1[0] = tmp[16] >> 14;
            for (int i = 1; i <= 16; i++) tmp1[i] = tmp[i + 16] + tmp[16 - i] >> 14;
            for (int i = 17; i <= 31; i++) tmp1[i] = tmp[i + 16] - tmp[80 - i] >> 14;
            idct32(o, tmp1);
            offset -= 32;
            if (offset >= 0) continue;
            memmove((buf + (BufferSize - 480)).U8(), buf.U8(), 960);
            offset = BufferSize - 512;
        }
        s.samples_offset[ch] = offset;
    }

    private readonly int[] _peaks = new int[96], _score = new int[64];

    /// <summary>The largest absolute value of part i, subband j; they are asked for in ascending order of j.</summary>
    private int c2cs_peak(PS32 samples, int i, int j)
    {
        if (j == 0) Peaks(samples + 384 * i, _peaks.AsSpan(32 * i, 32));
        return _peaks[32 * i + j];
    }

    /// <summary>The largest absolute value of 12 samples in each of 32 subbands.</summary>
    private static void Peaks(PS32 samples, Span<int> peaks)
    {
        var b = samples.Ints32(0, 384);
        for (int j = 0; j < 32; j += 8)
        {
            var m = Vector256.Abs(b.V256(j));
            for (int k = 1; k < 12; k++) m = Vector256.Max(m, Vector256.Abs(b.V256(32 * k + j)));
            m.CopyTo(peaks.Slice(j, 8));
        }
    }

    /// <summary>First position of the largest value, or -1 if all are int.MinValue.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Largest(ReadOnlySpan<int> v)
    {
        var m = Vector256.Create(int.MinValue);
        for (int i = 0; i <= v.Length - 8; i += 8) m = Vector256.Max(m, Vector256.Create(v.Slice(i, 8)));
        int best = int.MinValue;
        for (int i = 0; i < 8; i++) best = Math.Max(best, m[i]);
        return best == int.MinValue ? -1 : v.IndexOf(best);
    }

    /// <summary>The same steps as in C; _score holds the signal to mask ratios, int.MinValue for subbands that cannot get more bits.</summary>
    private uint compute_bit_allocation(MpegAudioContext s, PS16 smr1, PU8 bit_alloc, ref int padding)
    {
        int channels = s.nb_channels, limit = s.sblimit;
        var score = _score.AsSpan(0, 32 * channels);
        score.Fill(int.MinValue);
        for (int ch = 0; ch < channels; ch++)
            for (int i = 0; i < limit; i++) score[32 * ch + i] = smr1[32 * ch + i];
        memset(bit_alloc, 0, channels * 32);

        int max = s.frame_size;
        s.frame_frac += s.frame_frac_incr;
        s.do_padding = 0;
        if (s.frame_frac >= 65536)
        {
            s.frame_frac -= 65536;
            s.do_padding = 1;
            max += 8;
        }
        Span<int> rows = stackalloc int[32];
        rows.Clear();
        int size = 32;
        for (int i = 0, at = 0; i < limit; i++)
        {
            rows[i] = at;
            int bits = s.alloc_table[at];
            size += bits * channels;
            at += 1 << bits;
        }
        for (int band; (band = Largest(score)) >= 0;)
        {
            var alloc = s.alloc_table + rows[band & 31];
            int b = bit_alloc[band];
            int more = b == 0 ? 2 + nb_scale_factors[s.scale_code[band]] * 6 + s.total_quant_bits[alloc[1]]
                : s.total_quant_bits[alloc[b + 1]] - s.total_quant_bits[alloc[b]];
            if (size + more > max)
            {
                score[band] = int.MinValue;
                continue;
            }
            bit_alloc[band] = (byte)++b;
            size += more;
            score[band] = b == (1 << alloc[0]) - 1 ? int.MinValue : (short)(smr1[band] - quant_snr[alloc[b]]);
        }
        padding = max - size;
        return (uint)max / 8;
    }
}

internal partial class VorbisEnc
{
    private readonly Dictionary<vorbis_enc_codebook, float[]> _columns = [];

    /// <summary>The vectors of a book stored by dimension, after the constant terms; entries without a code get an infinite distance.</summary>
    private float[] Columns(vorbis_enc_codebook book)
    {
        if (_columns.TryGetValue(book, out var t)) return t;
        int n = book.nentries + 7 & ~7, dim = book.ndimensions;
        t = new float[n * (dim + 1)];
        for (int i = 0; i < n; i++) t[i] = i < book.nentries && book.lens[i] != 0 ? book.pow2[i] : float.PositiveInfinity;
        for (int i = 0; i < book.nentries; i++)
            for (int j = 0; j < dim; j++) t[(j + 1) * n + i] = book.dimensions[i * dim + j];
        return _columns[book] = t;
    }

    /// <summary>Codes the entry closest to num.</summary>
    private PF32 put_vector(vorbis_enc_codebook book, PutBitContext pb, PF32 num)
    {
        float[] t = Columns(book);
        int dim = book.ndimensions, n = t.Length / (dim + 1);
        ReadOnlySpan<byte> values = num.F32(dim);
        int entry = dim switch { 2 => Closest2(t, n, values), 4 => Closest4(t, n, values), _ => Closest(t, n, dim, values) };
        return put_codeword(pb, book, entry) != 0 ? default : book.dimensions + entry * dim;
    }

    // Eight distances at once, each calculated in the order of the C code. The searches are methods of their own so that nothing else
    // needs vector registers there.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Value(ReadOnlySpan<byte> values, int i) => Vector256.Create(BinaryPrimitives.ReadSingleLittleEndian(values.Slice(4 * i, 4)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Keep(Vector256<float> d, Vector256<int> at, ref Vector256<float> best, ref Vector256<int> index)
    {
        index = Vector256.ConditionalSelect(Vector256.LessThan(d, best).AsInt32(), at, index);
        best = Vector256.MinNative(d, best);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Closest2(ReadOnlySpan<float> t, int n, ReadOnlySpan<byte> values)
    {
        ReadOnlySpan<float> c0 = t[..n], c1 = t.Slice(n, n), c2 = t.Slice(2 * n, n);
        Vector256<float> a = Value(values, 0), b = Value(values, 1), best = Vector256.Create(float.MaxValue);
        Vector256<int> index = default, at = Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7), eight = Vector256.Create(8);
        for (; c0.Length >= 8 && c1.Length >= 8 && c2.Length >= 8; c0 = c0[8..], c1 = c1[8..], c2 = c2[8..], at += eight)
            Keep(Vector256.Create(c0) - Vector256.Create(c1) * a - Vector256.Create(c2) * b, at, ref best, ref index);
        return First(best, index);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Closest4(ReadOnlySpan<float> t, int n, ReadOnlySpan<byte> values)
    {
        ReadOnlySpan<float> c0 = t[..n], c1 = t.Slice(n, n), c2 = t.Slice(2 * n, n), c3 = t.Slice(3 * n, n), c4 = t.Slice(4 * n, n);
        Vector256<float> v0 = Value(values, 0), v1 = Value(values, 1), v2 = Value(values, 2), v3 = Value(values, 3), best = Vector256.Create(float.MaxValue);
        Vector256<int> index = default, at = Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7), eight = Vector256.Create(8);
        for (int i = 0; i <= n - 8; i += 8, at += eight)
        {
            var d = Vector256.Create(c0.Slice(i, 8)) - Vector256.Create(c1.Slice(i, 8)) * v0 - Vector256.Create(c2.Slice(i, 8)) * v1;
            Keep(d - Vector256.Create(c3.Slice(i, 8)) * v2 - Vector256.Create(c4.Slice(i, 8)) * v3, at, ref best, ref index);
        }
        return First(best, index);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Closest(ReadOnlySpan<float> t, int n, int dim, ReadOnlySpan<byte> values)
    {
        var best = Vector256.Create(float.MaxValue);
        Vector256<int> index = default, at = Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7), eight = Vector256.Create(8);
        for (int i = 0; i <= n - 8; i += 8, at += eight)
        {
            var d = Vector256.Create(t.Slice(i, 8));
            for (int j = 0; j < dim; j++) d -= Vector256.Create(t.Slice((j + 1) * n + i, 8)) * Value(values, j);
            Keep(d, at, ref best, ref index);
        }
        return First(best, index);
    }

    /// <summary>Among equal distances the first entry wins.</summary>
    private static int First(Vector256<float> best, Vector256<int> index)
    {
        float distance = float.MaxValue;
        int entry = 0;
        for (int k = 0; k < 8; k++)
            if (best[k] < distance || best[k] == distance && index[k] < entry) (distance, entry) = (best[k], index[k]);
        return entry;
    }
}

internal partial class WavPackEnc
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int I(Span<byte> s, int i) => BinaryPrimitives.ReadInt32LittleEndian(s.Slice(4 * i, 4));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void I(Span<byte> s, int i, int v) => BinaryPrimitives.WriteInt32LittleEndian(s.Slice(4 * i, 4), v);

    /// <summary>The median that follows its values: up by 5 steps, down by 2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Up(int m, int n) => m + (int)((uint)((int)((uint)m + (128u >> n)) / (128 >> n)) * 5u);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Down(int m, int n) => m - (int)((uint)((int)((uint)m + (128u >> n) - 2u) / (128 >> n)) * 2u);

    /// <summary>
    /// wavpack_encode_sample for all samples of a block. The state (held bits, medians, bit writer) is in locals. A sample ends with at most
    /// one write to the output: C's second encode_flush of a sample only appends the bits of the sample itself.
    /// </summary>
    private void c2cs_wavpack_samples(WavPackEncodeContext s, int count, int channels)
    {
        if (count <= 0) return;
        var w = s.w;
        var pb = s.pb;
        PS32 first = s.samples[0], second = channels > 1 ? s.samples[1] : first;
        Span<byte> samples0 = first.A.AsSpan(first.O, 4 * count), samples1 = second.A.AsSpan(second.O, 4 * count);
        Span<int> medians = stackalloc int[6];
        for (int i = 0; i < 6; i++) medians[i] = w.c[i / 3].median[i % 3];

        // Held back: a unary number of ones, a zero behind it if holding, and pendingBits bits
        bool holding = w.holding_zero != 0;
        int ones = w.holding_one, pendingBits = w.pend_count;
        uint pending = (uint)w.pend_data;
        Span<byte> output = pb.buf_end.A.AsSpan(0, pb.buf_end.O);
        var (position, used, buffer) = Take(pb);
        for (int i = 0; i < count; i++)
        {
            for (int ch = 0; ch < channels; ch++)
            {
                int sample = I(ch == 0 ? samples0 : samples1, i);
                if (!holding && medians[0] < 2 && medians[3] < 2)
                {
                    // Silence: a number of zeros instead of samples
                    if (sample == 0)
                    {
                        if (w.zeros_acc++ == 0) medians.Clear();
                        continue;
                    }
                    Put(pb, position, used, buffer);
                    if (w.zeros_acc != 0) encode_flush(s);
                    else put_bits(pb, 1, 0u);
                    (position, used, buffer) = Take(pb);
                }
                int sign = sample >> 31;
                uint more = Classify(medians.Slice(3 * ch, 3), (uint)(sample ^ sign), out uint rest, out uint range);

                // The rest in a truncated binary code, then the sign
                int bits = 32 - BitOperations.LeadingZeroCount(range), length = Math.Max(bits - 1, 0);
                uint extras = (uint)((1ul << bits) - range - 1), code = rest;
                if (rest >= extras && range != 0)
                {
                    uint x = rest + extras;
                    code = x >> 1 | (x & 1) << length;
                    length++;
                }
                code |= (uint)(sign & 1) << length++;

                if (!holding)
                {
                    (holding, ones, pending, pendingBits) = (true, (int)(more * 2), code, length);
                    continue;
                }
                if (more != 0) ones++;
                int n = ones + 1 + pendingBits;
                if ((uint)ones >= 16 || position + 8 > output.Length || n > 24)
                {
                    // Long numbers have another code
                    (w.holding_one, w.holding_zero, w.pend_data, w.pend_count) = (ones, 1, (int)pending, pendingBits);
                    Put(pb, position, used, buffer);
                    encode_flush(s);
                    if (more == 0) put_bits(pb, length, code);
                    (position, used, buffer) = Take(pb);
                }
                else
                {
                    ulong v = (1ul << ones) - 1 | (ulong)pending << ones + 1;
                    if (more == 0)
                    {
                        v |= (ulong)code << n;
                        n += length;
                    }
                    // n is at most 24 + 31 here, with up to 7 bits of the last byte
                    buffer |= v << used;
                    used += n;
                    BinaryPrimitives.WriteUInt64LittleEndian(output.Slice(position, 8), buffer);
                    position += used >> 3;
                    buffer >>= used & 56;
                    used &= 7;
                }
                if (more != 0) (ones, pending, pendingBits) = ((int)(more * 2) - 2, code, length);
                else (holding, ones, pending, pendingBits) = (false, 0, 0, 0);
            }
        }
        Put(pb, position, used, buffer);
        (w.holding_one, w.holding_zero, w.pend_data, w.pend_count) = (ones, holding ? 1 : 0, (int)pending, pendingBits);
        for (int i = 0; i < 6; i++) w.c[i / 3].median[i % 3] = medians[i];
    }

    /// <summary>
    /// Finds the interval of the sample between the medians, which follow the samples. Returns its number; rest is the offset within it
    /// and range the largest one.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Classify(Span<int> medians, uint sample, out uint rest, out uint range)
    {
        int m = medians[0];
        rest = sample;
        range = (uint)(m >> 4);
        // The sample and the medians are signed here in C, and not below
        if ((int)sample < (int)range + 1)
        {
            medians[0] = Down(m, 0);
            return 0;
        }
        medians[0] = Up(m, 0);
        rest -= range + 1;
        m = medians[1];
        range = (uint)(m >> 4);
        if (rest < range + 1)
        {
            medians[1] = Down(m, 1);
            return 1;
        }
        medians[1] = Up(m, 1);
        rest -= range + 1;
        m = medians[2];
        range = (uint)(m >> 4);
        if (rest < range + 1)
        {
            medians[2] = Down(m, 2);
            return 2;
        }
        medians[2] = Up(m, 2);
        uint more = rest / (range + 1);
        rest -= more * (range + 1);
        return 2 + more;
    }

    /// <summary>The state of the bit writer with less than 8 bits in the buffer.</summary>
    private static (int Position, int Used, ulong Buffer) Take(PutBitContext pb)
    {
        int position = pb.buf_ptr.O, used = 64 - pb.bit_left;
        ulong buffer = used == 0 ? 0 : pb.bit_buf;
        for (; used >= 8 && position < pb.buf_end.O; used -= 8, buffer >>= 8) pb.buf_ptr.A[position++] = (byte)buffer;
        return (position, used, buffer);
    }

    private static void Put(PutBitContext pb, int position, int used, ulong buffer) =>
        (pb.buf_ptr.O, pb.bit_left, pb.bit_buf) = (position, 64 - used, buffer);

    /// <summary>Subtracts the prediction and moves the weight by 2 in the direction of the error.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Step(int value, int sam, ref int weight)
    {
        int res = value - (weight * sam + 512 >> 10);
        if (sam != 0 && res != 0) weight -= ((sam ^ res) >> 29 & 4) - 2;
        return res;
    }

    /// <summary>The same with weights up to 1024 in both directions.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int StepClip(int value, int sam, ref int weight)
    {
        int res = value - (weight * sam + 512 >> 10);
        if (sam != 0 && res != 0)
        {
            int s = (sam ^ res) >> 31;
            weight = (Math.Min((weight ^ s) + (2 - s), 1024) ^ s) - s;
        }
        return res;
    }

    private void decorr_stereo_pass_id2(Decorr dpp, PS32 samples_l, PS32 samples_r, int nb_samples)
    {
        if (nb_samples <= 0) return;
        Span<byte> l = samples_l.A.AsSpan(samples_l.O, 4 * nb_samples), r = samples_r.A.AsSpan(samples_r.O, 4 * nb_samples);
        Span<byte> pa = dpp.samplesA.A.AsSpan(dpp.samplesA.O, 32), pb = dpp.samplesB.A.AsSpan(dpp.samplesB.O, 32);
        int wa = dpp.weightA, wb = dpp.weightB, a = I(pa, 0), b = I(pb, 0);
        switch (dpp.value)
        {
            case 17 or 18:
                int a1 = I(pa, 1), b1 = I(pb, 1);
                bool half = dpp.value == 18;
                for (int i = 0; i < nb_samples; i++)
                {
                    int sam = half ? a + (a - a1 >> 1) : 2 * a - a1, v = I(l, i);
                    (a1, a) = (a, v);
                    I(l, i, Step(v, sam, ref wa));
                    sam = half ? b + (b - b1 >> 1) : 2 * b - b1;
                    v = I(r, i);
                    (b1, b) = (b, v);
                    I(r, i, Step(v, sam, ref wb));
                }
                I(pa, 1, a1);
                I(pb, 1, b1);
                break;
            case -1:
                for (int i = 0; i < nb_samples; i++)
                {
                    int vl = I(l, i), vr = I(r, i);
                    I(l, i, StepClip(vl, a, ref wa));
                    I(r, i, StepClip(vr, vl, ref wb));
                    a = vr;
                }
                break;
            case -2:
                for (int i = 0; i < nb_samples; i++)
                {
                    int vl = I(l, i), vr = I(r, i);
                    I(r, i, StepClip(vr, b, ref wb));
                    I(l, i, StepClip(vl, vr, ref wa));
                    b = vl;
                }
                break;
            case -3:
                for (int i = 0; i < nb_samples; i++)
                {
                    int vl = I(l, i), vr = I(r, i);
                    I(r, i, StepClip(vr, b, ref wb));
                    I(l, i, StepClip(vl, a, ref wa));
                    (a, b) = (vr, vl);
                }
                break;
            default:
                Span<int> ha = stackalloc int[8], hb = stackalloc int[8];
                for (int i = 0; i < 8; i++) (ha[i], hb[i]) = (I(pa, i), I(pb, i));
                int m = 0, k = dpp.value & 7;
                for (int i = 0; i < nb_samples; i++)
                {
                    int sam = ha[m & 7], v = I(l, i);
                    ha[k & 7] = v;
                    I(l, i, Step(v, sam, ref wa));
                    sam = hb[m & 7];
                    v = I(r, i);
                    hb[k & 7] = v;
                    I(r, i, Step(v, sam, ref wb));
                    m = m + 1 & 7;
                    k = k + 1 & 7;
                }
                for (int i = 0; i < 8; i++, m = m + 1 & 7)
                {
                    I(pa, i, ha[m]);
                    I(pb, i, hb[m]);
                }
                (a, b) = (I(pa, 0), I(pb, 0));
                break;
        }
        I(pa, 0, a);
        I(pb, 0, b);
        (dpp.weightA, dpp.weightB) = (wa, wb);
    }
}
