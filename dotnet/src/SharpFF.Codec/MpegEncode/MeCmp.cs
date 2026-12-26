// Port of the context free functions of libavcodec/me_cmp.c, libavcodec/x86/me_cmp.asm and libavcodec/x86/me_cmp_init.c
// (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.MpegEncode;

/// <summary>FF_CMP_*.</summary>
internal static class Cmp
{
    public const int Sad = 0, Sse = 1, Satd = 2, Dct = 3, Psnr = 4, Bit = 5, Rd = 6, Zero = 7, Vsad = 8, Vsse = 9, Nsse = 10, W53 = 11, W97 = 12,
        DctMax = 13, Dct264 = 14, MedianSad = 15, Chroma = 256;
}

/// <summary>Block comparison kernels. Both blocks have the same stride; every method reads h (+ 1 for vertical half-pel) rows.</summary>
internal static class MeCmp
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> S(byte[] b, int o, int stride, int h, int w) => new(b, o, (h - 1) * stride + w);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> L16(ReadOnlySpan<byte> s, int o) => Vector128.Create(s.Slice(o, 16));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong L8(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(o, 8));
    /// <summary>Two rows of eight pixels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> L8x2(ReadOnlySpan<byte> s, int o, int stride) => Vector128.Create(L8(s, o), L8(s, o + stride)).AsByte();

    /// <summary>psadbw, the two partial sums in 64-bit lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<long> Psad(Vector128<byte> a, Vector128<byte> b)
    {
        if (Sse2.IsSupported) return Sse2.SumAbsoluteDifferences(a, b).AsInt64();
        var d = Vector128.Max(a, b) - Vector128.Min(a, b);
        return Vector128.Create((long)Vector128.Sum(Vector128.WidenLower(d)), Vector128.Sum(Vector128.WidenUpper(d)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Sum(Vector128<long> v) => (int)v.ToScalar() + (int)v.GetElement(1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Avg(Vector128<byte> a, Vector128<byte> b) => HpelDsp.Avg(a, b);

    // ---- SAD

    public static int Sad16(byte[] a, int ao, byte[] b, int bo, int stride, int h)
    {
        var p = S(a, ao, stride, h, 16);
        var q = S(b, bo, stride, h, 16);
        if (Avx2.IsSupported)
        {
            var s = Vector256<long>.Zero;
            int i = 0;
            for (; h >= 2; h -= 2, i += 2 * stride)
                s += Avx2.SumAbsoluteDifferences(Vector256.Create(L16(p, i), L16(p, i + stride)), Vector256.Create(L16(q, i), L16(q, i + stride))).AsInt64();
            var t = s.GetLower() + s.GetUpper();
            if (h > 0) t += Psad(L16(p, i), L16(q, i));
            return Sum(t);
        }
        var r = Vector128<long>.Zero;
        for (int i = 0; h > 0; h--, i += stride) r += Psad(L16(p, i), L16(q, i));
        return Sum(r);
    }

    public static int Sad8(byte[] a, int ao, byte[] b, int bo, int stride, int h)
    {
        var p = S(a, ao, stride, h, 8);
        var q = S(b, bo, stride, h, 8);
        var r = Vector128<long>.Zero;
        int i = 0;
        for (; h >= 2; h -= 2, i += 2 * stride) r += Psad(L8x2(p, i, stride), L8x2(q, i, stride));
        if (h > 0) r += Psad(Vector128.CreateScalar(L8(p, i)).AsByte(), Vector128.CreateScalar(L8(q, i)).AsByte());
        return Sum(r);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> L16x2(ReadOnlySpan<byte> s, int o, int stride) => Vector256.Create(L16(s, o), L16(s, o + stride));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<long> Psad(ReadOnlySpan<byte> s, int o, Vector256<byte> v) => Avx2.SumAbsoluteDifferences(Vector256.Create(s.Slice(o, 32)), v).AsInt64();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Sum(Vector256<long> v) => Sum(v.GetLower() + v.GetUpper());

    /// <summary>Whether the source macroblock can be compared from a copy whose rows follow each other without gaps.</summary>
    public static bool HasPacked => Avx2.IsSupported;

    /// <summary>SAD of a packed 16x16 block and the one at b.</summary>
    public static int SadPacked(byte[] a, byte[] b, int bo, int stride)
    {
        ReadOnlySpan<byte> p = a.AsSpan(0, 256), q = S(b, bo, stride, 16, 16);
        // unrolled: no checks for p
        int o = 2 * stride;
        var s = Psad(p, 0, L16x2(q, 0, stride)) + Psad(p, 32, L16x2(q, o, stride));
        s += Psad(p, 64, L16x2(q, 2 * o, stride)) + Psad(p, 96, L16x2(q, 3 * o, stride));
        s += Psad(p, 128, L16x2(q, 4 * o, stride)) + Psad(p, 160, L16x2(q, 5 * o, stride));
        s += Psad(p, 192, L16x2(q, 6 * o, stride)) + Psad(p, 224, L16x2(q, 7 * o, stride));
        return Sum(s);
    }

    /// <summary>The same with b at the half-pel position dxy (not 0), interpolated like ff_sad16_x2/y2/approx_xy2_sse2.</summary>
    public static int SadPackedHpel(byte[] a, byte[] b, int bo, int stride, int dxy)
    {
        ReadOnlySpan<byte> p = a.AsSpan(0, 256), q = S(b, bo, stride, 16 + (dxy >> 1), 16 + (dxy & 1));
        var s = Vector256<long>.Zero;
        int o = 0;
        if (dxy == 1)
            for (int i = 0; i <= p.Length - 32; i += 32, o += 2 * stride) s += Psad(p, i, Avx2.Average(L16x2(q, o, stride), L16x2(q, o + 1, stride)));
        else if (dxy == 2)
            for (int i = 0; i <= p.Length - 32; i += 32, o += 2 * stride) s += Psad(p, i, Avx2.Average(L16x2(q, o, stride), L16x2(q, o + stride, stride)));
        else
        {
            var one = Vector256.Create(Vector128<byte>.Zero, Vector128<byte>.One); // rows 1, 3, ...
            var x = Avx2.SubtractSaturate(Avx2.Average(L16x2(q, 0, stride), L16x2(q, 1, stride)), one);
            for (int i = 0; i <= p.Length - 32; i += 32)
            {
                o += 2 * stride;
                var y = i < p.Length - 32
                    ? Avx2.SubtractSaturate(Avx2.Average(L16x2(q, o, stride), L16x2(q, o + 1, stride)), one)
                    : Avg(L16(q, o), L16(q, o + 1)).ToVector256();
                s += Psad(p, i, Avx2.Average(x, Avx2.Permute2x128(x, y, 0x21)));
                x = y;
            }
        }
        return Sum(s);
    }

    /// <summary>SAD of a packed block and the average of the packed one at pred and of the one at b + dxy, interpolated exactly.</summary>
    public static int SadPackedAvg(byte[] a, byte[] preds, int pred, byte[] b, int bo, int stride, int dxy)
    {
        ReadOnlySpan<byte> p = a.AsSpan(0, 256), r = preds.AsSpan(pred, 256), q = S(b, bo, stride, 16 + (dxy >> 1), 16 + (dxy & 1));
        var s = Vector256<long>.Zero;
        int o = 0;
        switch (dxy)
        {
            case 0:
                for (int i = 0; i <= p.Length - 32; i += 32, o += 2 * stride) s += Psad(p, i, Avx2.Average(Vector256.Create(r.Slice(i, 32)), L16x2(q, o, stride)));
                break;
            case 1:
                for (int i = 0; i <= p.Length - 32; i += 32, o += 2 * stride)
                    s += Psad(p, i, Avx2.Average(Vector256.Create(r.Slice(i, 32)), Avx2.Average(L16x2(q, o, stride), L16x2(q, o + 1, stride))));
                break;
            case 2:
                for (int i = 0; i <= p.Length - 32; i += 32, o += 2 * stride)
                    s += Psad(p, i, Avx2.Average(Vector256.Create(r.Slice(i, 32)), Avx2.Average(L16x2(q, o, stride), L16x2(q, o + stride, stride))));
                break;
            default:
                // see HpelDsp.Mc16
                Vector256<byte> u = L16x2(q, 0, stride), v = L16x2(q, 1, stride), avg = Avx2.Average(u, v), xor = u ^ v;
                for (int i = 0; i <= p.Length - 32; i += 32)
                {
                    o += 2 * stride;
                    if (i < p.Length - 32) (u, v) = (L16x2(q, o, stride), L16x2(q, o + 1, stride));
                    else (u, v) = (L16(q, o).ToVector256(), L16(q, o + 1).ToVector256());
                    Vector256<byte> avg2 = Avx2.Average(u, v), xor2 = u ^ v;
                    Vector256<byte> below = Avx2.Permute2x128(avg, avg2, 0x21), xorBelow = Avx2.Permute2x128(xor, xor2, 0x21);
                    var x = Avx2.Average(avg, below) - ((xor | xorBelow) & (avg ^ below) & Vector256<byte>.One);
                    s += Psad(p, i, Avx2.Average(Vector256.Create(r.Slice(i, 32)), x));
                    (avg, xor) = (avg2, xor2);
                }
                break;
        }
        return Sum(s);
    }

    /// <summary>pix_sum16 and pix_norm1 of a packed block.</summary>
    public static (int Sum, int Norm) SumNormPacked(byte[] a)
    {
        ReadOnlySpan<byte> p = a.AsSpan(0, 256);
        if (!Avx2.IsSupported) return (PixSum(a, 0, 16), PixNorm(a, 0, 16));
        var sum = Vector256<long>.Zero;
        var norm = Vector256<int>.Zero;
        for (int i = 0; i <= p.Length - 32; i += 32)
        {
            var v = Vector256.Create(p.Slice(i, 32));
            sum += Avx2.SumAbsoluteDifferences(v, Vector256<byte>.Zero).AsInt64();
            norm += Squares(v);
        }
        return (Sum(sum), Vector256.Sum(norm));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Squares(Vector256<byte> v) =>
        Madd(Avx2.UnpackLow(v, Vector256<byte>.Zero).AsInt16()) + Madd(Avx2.UnpackHigh(v, Vector256<byte>.Zero).AsInt16());

    /// <summary>sse16 of a packed block.</summary>
    public static int SsePacked(byte[] a, byte[] b, int bo, int stride)
    {
        ReadOnlySpan<byte> p = a.AsSpan(0, 256), q = S(b, bo, stride, 16, 16);
        var s = Vector256<int>.Zero;
        if (Avx2.IsSupported)
            for (int i = 0, o = 0; i <= p.Length - 32; i += 32, o += 2 * stride)
            {
                Vector256<byte> x = Vector256.Create(p.Slice(i, 32)), y = L16x2(q, o, stride);
                s += Squares(Avx2.SubtractSaturate(x, y) | Avx2.SubtractSaturate(y, x));
            }
        else
            for (int i = 0, o = 0; i < p.Length; i += 16, o += stride) s += Madd((W16(L16(p, i)) - W16(L16(q, o))).AsInt16());
        return Vector256.Sum(s);
    }

    /// <summary>pix_abs[0][dxy]: b is at the half-pel position dxy.</summary>
    public static int Sad16Hpel(byte[] a, int ao, byte[] b, int bo, int stride, int h, int dxy, bool approx)
    {
        var r = Vector128<long>.Zero;
        if (dxy == 0) return Sad16(a, ao, b, bo, stride, h);
        var p = S(a, ao, stride, h, 16);
        int i = 0;
        if (dxy == 1)
        {
            var q = S(b, bo, stride, h, 17);
            for (; h > 0; h--, i += stride) r += Psad(L16(p, i), Avg(L16(q, i), L16(q, i + 1)));
        }
        else if (dxy == 2)
        {
            var q = S(b, bo, stride, h + 1, 16);
            var x = L16(q, 0);
            for (; h > 0; h--, i += stride)
            {
                var y = L16(q, i + stride);
                r += Psad(L16(p, i), Avg(x, y));
                x = y;
            }
        }
        else if (approx)
        {
            var q = S(b, bo, stride, h + 1, 17);
            var one = Vector128.Create((byte)1);
            var x = Avg(L16(q, 0), L16(q, 1));
            for (; h > 0; h -= 2, i += 2 * stride)
            {
                var y = SubUs(Avg(L16(q, i + stride), L16(q, i + stride + 1)), one);
                var z = Avg(L16(q, i + 2 * stride), L16(q, i + 2 * stride + 1));
                r += Psad(L16(p, i), Avg(x, y)) + Psad(L16(p, i + stride), Avg(y, z));
                x = z;
            }
        }
        else
        {
            var q = S(b, bo, stride, h + 1, 17);
            var x = Pair16(q, 0) + Vector256.Create((ushort)2);
            for (; h > 0; h--, i += stride)
            {
                var y = Pair16(q, i + stride);
                var v = (x + y) >> 2;
                r += Psad(L16(p, i), Vector128.Narrow(v.GetLower(), v.GetUpper()));
                x = y + Vector256.Create((ushort)2);
            }
        }
        return Sum(r);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> SubUs(Vector128<byte> a, Vector128<byte> b) => Sse2.IsSupported ? Sse2.SubtractSaturate(a, b) : a - Vector128.Min(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> W16(Vector128<byte> v) => Avx2.IsSupported ? Avx2.ConvertToVector256Int16(v).AsUInt16() : Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Pair16(ReadOnlySpan<byte> q, int o) => W16(L16(q, o)) + W16(L16(q, o + 1));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Pair8(ReadOnlySpan<byte> q, int o) => Vector128.WidenLower(Vector128.CreateScalar(L8(q, o)).AsByte()) + Vector128.WidenLower(Vector128.CreateScalar(L8(q, o + 1)).AsByte());

    /// <summary>pix_abs[1][dxy].</summary>
    public static int Sad8Hpel(byte[] a, int ao, byte[] b, int bo, int stride, int h, int dxy, bool approx)
    {
        if (dxy == 0) return Sad8(a, ao, b, bo, stride, h);
        var r = Vector128<long>.Zero;
        var p = S(a, ao, stride, h, 8);
        int i = 0;
        if (dxy == 1)
        {
            var q = S(b, bo, stride, h, 9);
            for (; h > 0; h -= 2, i += 2 * stride) r += Psad(L8x2(p, i, stride), Avg(L8x2(q, i, stride), L8x2(q, i + 1, stride)));
        }
        else if (dxy == 2)
        {
            var q = S(b, bo, stride, h + 1, 8);
            for (; h > 0; h -= 2, i += 2 * stride) r += Psad(L8x2(p, i, stride), Avg(L8x2(q, i, stride), L8x2(q, i + stride, stride)));
        }
        else if (approx)
        {
            var q = S(b, bo, stride, h + 1, 9);
            var one = Vector128.Create(0, 0x0101010101010101UL).AsByte(); // rows 1, 3, ...
            var x = Avg(L8x2(q, 0, stride), L8x2(q, 1, stride));
            for (; h > 0; h -= 2, i += 2 * stride)
            {
                var rows = SubUs(Avg(L8x2(q, i, stride), L8x2(q, i + 1, stride)), one).AsUInt64();
                var next = Avg(Vector128.CreateScalar(L8(q, i + 2 * stride)).AsByte(), Vector128.CreateScalar(L8(q, i + 2 * stride + 1)).AsByte()).AsUInt64();
                var below = Vector128.Create(rows.GetUpper(), next.GetLower());
                r += Psad(L8x2(p, i, stride), Avg(rows.AsByte(), below.AsByte()));
            }
        }
        else
        {
            var q = S(b, bo, stride, h + 1, 9);
            var x = Pair8(q, 0) + Vector128.Create((ushort)2);
            for (; h > 0; h--, i += stride)
            {
                var y = Pair8(q, i + stride);
                var v = (x + y) >> 2;
                r += Psad(Vector128.CreateScalar(L8(p, i)).AsByte(), Vector128.Narrow(v, v).GetLower().ToVector128());
                x = y + Vector128.Create((ushort)2);
            }
        }
        return Sum(r);
    }

    // ---- SSE

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Madd(Vector256<short> v)
    {
        if (Avx2.IsSupported) return Avx2.MultiplyAddAdjacent(v, v);
        var (l, h) = Vector256.Widen(v);
        return l * l + h * h; // lane order does not matter for sums
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Madd(Vector128<short> v)
    {
        if (Sse2.IsSupported) return Sse2.MultiplyAddAdjacent(v, v);
        var (l, h) = Vector128.Widen(v);
        return l * l + h * h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Diff16(ReadOnlySpan<byte> p, ReadOnlySpan<byte> q, int o) => (W16(L16(p, o)) - W16(L16(q, o))).AsInt16();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Diff8(ReadOnlySpan<byte> p, ReadOnlySpan<byte> q, int o) =>
        (Vector128.WidenLower(Vector128.CreateScalar(L8(p, o)).AsByte()) - Vector128.WidenLower(Vector128.CreateScalar(L8(q, o)).AsByte())).AsInt16();

    public static int Sse16(byte[] a, int ao, byte[] b, int bo, int stride, int h)
    {
        var p = S(a, ao, stride, h, 16);
        var q = S(b, bo, stride, h, 16);
        var s = Vector256<int>.Zero;
        for (int i = 0; h > 0; h--, i += stride) s += Madd(Diff16(p, q, i));
        return Vector256.Sum(s);
    }

    public static int Sse8(byte[] a, int ao, byte[] b, int bo, int stride, int h)
    {
        var p = S(a, ao, stride, h, 8);
        var q = S(b, bo, stride, h, 8);
        var s = Vector128<int>.Zero;
        for (int i = 0; h > 0; h--, i += stride) s += Madd(Diff8(p, q, i));
        return Vector128.Sum(s);
    }

    public static int Sse4(byte[] a, int ao, byte[] b, int bo, int stride, int h)
    {
        int s = 0;
        for (; h > 0; h--, ao += stride, bo += stride)
            for (int x = 0; x < 4; x++)
            {
                int d = a[ao + x] - b[bo + x];
                s += d * d;
            }
        return s;
    }

    /// <summary>Sum of squared errors of a clipped block at the picture border.</summary>
    public static int SseSmall(byte[] a, int ao, byte[] b, int bo, int w, int h, int stride)
    {
        int s = 0;
        for (; h > 0; h--, ao += stride, bo += stride)
            for (int x = 0; x < w; x++)
            {
                int d = a[ao + x] - b[bo + x];
                s += d * d;
            }
        return s;
    }

    // ---- vertical activity

    public static int Vsad(int w, byte[] a, int ao, byte[] b, int bo, int stride, int h, bool approx)
    {
        var p = S(a, ao, stride, h, w);
        var q = S(b, bo, stride, h, w);
        if (approx)
        {
            // differences wrap to 8 bits
            var r = Vector128<long>.Zero;
            var bias = Vector128.Create((byte)0x80);
            var x = Row(p, q, 0, w) ^ bias;
            for (int i = stride; h > 1; h--, i += stride)
            {
                var y = Row(p, q, i, w) ^ bias;
                r += Psad(x, y);
                x = y;
            }
            return Sum(r);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            static Vector128<byte> Row(ReadOnlySpan<byte> p, ReadOnlySpan<byte> q, int o, int w) =>
                w == 16 ? L16(p, o) - L16(q, o) : Vector128.CreateScalar(L8(p, o)).AsByte() - Vector128.CreateScalar(L8(q, o)).AsByte();
        }
        if (w == 16)
        {
            var s = Vector256<short>.Zero;
            var x = Diff16(p, q, 0);
            for (int i = stride; h > 1; h--, i += stride)
            {
                var y = Diff16(p, q, i);
                s += Vector256.Abs(x - y);
                x = y;
            }
            return Vector256.Sum(Vector256.WidenLower(s.AsUInt16()).AsInt32() + Vector256.WidenUpper(s.AsUInt16()).AsInt32());
        }
        else
        {
            var s = Vector128<short>.Zero;
            var x = Diff8(p, q, 0);
            for (int i = stride; h > 1; h--, i += stride)
            {
                var y = Diff8(p, q, i);
                s += Vector128.Abs(x - y);
                x = y;
            }
            return Vector128.Sum(Vector128.WidenLower(s.AsUInt16()).AsInt32() + Vector128.WidenUpper(s.AsUInt16()).AsInt32());
        }
    }

    public static int VsadIntra(int w, byte[] a, int ao, int stride, int h) =>
        w == 16 ? Sad16(a, ao, a, ao + stride, stride, h - 1) : Sad8(a, ao, a, ao + stride, stride, h - 1);

    public static int Vsse(int w, byte[] a, int ao, byte[] b, int bo, int stride, int h)
    {
        var p = S(a, ao, stride, h, w);
        var q = S(b, bo, stride, h, w);
        if (w == 16)
        {
            var s = Vector256<int>.Zero;
            var x = Diff16(p, q, 0);
            for (int i = stride; h > 1; h--, i += stride)
            {
                var y = Diff16(p, q, i);
                s += Madd(x - y);
                x = y;
            }
            return Vector256.Sum(s);
        }
        else
        {
            var s = Vector128<int>.Zero;
            var x = Diff8(p, q, 0);
            for (int i = stride; h > 1; h--, i += stride)
            {
                var y = Diff8(p, q, i);
                s += Madd(x - y);
                x = y;
            }
            return Vector128.Sum(s);
        }
    }

    public static int VsseIntra(int w, byte[] a, int ao, int stride, int h) =>
        w == 16 ? Sse16(a, ao, a, ao + stride, stride, h - 1) : Sse8(a, ao, a, ao + stride, stride, h - 1);

    /// <summary>hf_noise of one block: sum of |s[x] - s[x + stride] - s[x + 1] + s[x + stride + 1]|.</summary>
    private static int HfNoise(int w, byte[] a, int ao, int stride, int h)
    {
        var p = S(a, ao, stride, h, w);
        if (w == 16)
        {
            var s = Vector128<ushort>.Zero;
            // 15 differences as 7 + 8 overlapping loads (the first has a zero in lane 0)
            var (x0, x1) = Grad(p, 0);
            for (int i = stride; h > 1; h--, i += stride)
            {
                var (y0, y1) = Grad(p, i);
                s += (Vector128.Abs(x0 - y0) + Vector128.Abs(x1 - y1)).AsUInt16();
                (x0, x1) = (y0, y1);
            }
            return (int)Vector128.Sum(Vector128.WidenLower(s) + Vector128.WidenUpper(s));

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            static (Vector128<short>, Vector128<short>) Grad(ReadOnlySpan<byte> p, int o)
            {
                var v = L16(p, o);
                var (l, h) = (Vector128.WidenLower(v).AsInt16(), Vector128.WidenUpper(v).AsInt16());
                // columns 1..7 minus 0..6, and 8..15 minus 7..14
                var lm = Vector128.WidenLower(Vector128.CreateScalar(L8(p, o) << 8 | p[o]).AsByte()).AsInt16();
                var hm = Vector128.WidenLower(Vector128.CreateScalar(L8(p, o + 7)).AsByte()).AsInt16();
                return (l - lm, h - hm);
            }
        }
        int sum = 0;
        for (int i = 0; h > 1; h--, i += stride)
        {
            var r = p.Slice(i, 8);
            var n = p.Slice(i + stride, 8);
            for (int x = 0; x < 7; x++) sum += Math.Abs(r[x] - n[x] - r[x + 1] + n[x + 1]);
        }
        return sum;
    }

    public static int Nsse(int w, byte[] a, int ao, byte[] b, int bo, int stride, int h, int weight)
    {
        int s1 = w == 16 ? Sse16(a, ao, b, bo, stride, h) : Sse8(a, ao, b, bo, stride, h);
        return s1 + Math.Abs(HfNoise(w, a, ao, stride, h) - HfNoise(w, b, bo, stride, h)) * weight;
    }

    private static int MidPred(int a, int b, int c) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));

    public static int MedianSad(int w, byte[] a, int ao, byte[] b, int bo, int stride, int h)
    {
        int s = 0;
        Span<int> prev = stackalloc int[16], cur = stackalloc int[16];
        for (int y = 0; y < h; y++, ao += stride, bo += stride)
        {
            for (int x = 0; x < w; x++) cur[x] = a[ao + x] - b[bo + x];
            s += Math.Abs(y == 0 ? cur[0] : cur[0] - prev[0]);
            for (int x = 1; x < w; x++) s += Math.Abs(cur[x] - (y == 0 ? cur[x - 1] : MidPred(prev[x], cur[x - 1], prev[x] + cur[x - 1] - prev[x - 1])));
            var t = prev;
            prev = cur;
            cur = t;
        }
        return s;
    }

    // ---- SATD

    /// <summary>hadamard8_diff; saturates at 65535 like the SIMD version.</summary>
    public static int Satd8(byte[] a, int ao, byte[] b, int bo, int stride)
    {
        var p = S(a, ao, stride, 8, 8);
        var q = S(b, bo, stride, 8, 8);
        return Hadamard(Diff8(p, q, 0), Diff8(p, q, stride), Diff8(p, q, 2 * stride), Diff8(p, q, 3 * stride),
            Diff8(p, q, 4 * stride), Diff8(p, q, 5 * stride), Diff8(p, q, 6 * stride), Diff8(p, q, 7 * stride), false);
    }

    /// <summary>hadamard8_intra: without the mean; plain C, so no saturation.</summary>
    public static int SatdIntra8(byte[] a, int ao, int stride)
    {
        var p = S(a, ao, stride, 8, 8);
        return Hadamard(W(p, 0), W(p, stride), W(p, 2 * stride), W(p, 3 * stride), W(p, 4 * stride), W(p, 5 * stride), W(p, 6 * stride), W(p, 7 * stride), true);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<short> W(ReadOnlySpan<byte> p, int o) => Vector128.WidenLower(Vector128.CreateScalar(L8(p, o)).AsByte()).AsInt16();
    }

    private static int Hadamard(Vector128<short> v0, Vector128<short> v1, Vector128<short> v2, Vector128<short> v3, Vector128<short> v4, Vector128<short> v5, Vector128<short> v6, Vector128<short> v7, bool intra)
    {
        Pass(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Simd.Transpose8(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        Pass(ref v0, ref v1, ref v2, ref v3, ref v4, ref v5, ref v6, ref v7);
        // the largest coefficient is 64 * 255, so eight of them need more than 16 bits
        var s = Two(v0) + Two(v1) + Two(v2) + Two(v3) + Two(v4) + Two(v5) + Two(v6) + Two(v7);
        int sum = Vector128.Sum(s);
        return intra ? sum - Math.Abs((int)v0.ToScalar()) : Math.Min(sum, 65535);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<int> Two(Vector128<short> v)
        {
            if (Sse2.IsSupported) return Sse2.MultiplyAddAdjacent(Vector128.Abs(v), Vector128<short>.One);
            var u = Vector128.Abs(v);
            return Vector128.WidenLower(u) + Vector128.WidenUpper(u);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Pass(ref Vector128<short> v0, ref Vector128<short> v1, ref Vector128<short> v2, ref Vector128<short> v3, ref Vector128<short> v4, ref Vector128<short> v5, ref Vector128<short> v6, ref Vector128<short> v7)
        {
            var (a0, a1, a2, a3) = (v0 + v1, v0 - v1, v2 + v3, v2 - v3);
            var (a4, a5, a6, a7) = (v4 + v5, v4 - v5, v6 + v7, v6 - v7);
            var (b0, b2, b1, b3) = (a0 + a2, a0 - a2, a1 + a3, a1 - a3);
            var (b4, b6, b5, b7) = (a4 + a6, a4 - a6, a5 + a7, a5 - a7);
            (v0, v4) = (b0 + b4, b0 - b4);
            (v1, v5) = (b1 + b5, b1 - b5);
            (v2, v6) = (b2 + b6, b2 - b6);
            (v3, v7) = (b3 + b7, b3 - b7);
        }
    }

    /// <summary>sum_abs_dctelem, saturating like the SIMD version.</summary>
    public static int SumAbsDctElem(ReadOnlySpan<short> block)
    {
        block = block[..64];
        var s = Vector128<int>.Zero;
        for (int i = 0; i < 64; i += 8)
        {
            var v = Vector128.Abs(Vector128.Create(block.Slice(i, 8))).AsUInt16();
            s += (Vector128.WidenLower(v) + Vector128.WidenUpper(v)).AsInt32();
        }
        return Math.Min(Vector128.Sum(s), 65535);
    }

    public static int Dct264Sad8(ReadOnlySpan<short> diff)
    {
        Span<int> d = stackalloc int[64];
        Span<int> o = stackalloc int[8];
        int sum = 0;
        for (int i = 0; i < 64; i++) d[i] = diff[i];
        for (int i = 0; i < 8; i++)
        {
            Line(d[(8 * i)..], 1, o);
            for (int j = 0; j < 8; j++) d[8 * i + j] = (short)o[j];
        }
        for (int i = 0; i < 8; i++)
        {
            Line(d[i..], 8, o);
            for (int j = 0; j < 8; j++) sum += Math.Abs(o[j]);
        }
        return sum;

        static void Line(Span<int> s, int t, Span<int> o)
        {
            int s07 = s[0] + s[7 * t], s16 = s[t] + s[6 * t], s25 = s[2 * t] + s[5 * t], s34 = s[3 * t] + s[4 * t];
            int a0 = s07 + s34, a1 = s16 + s25, a2 = s07 - s34, a3 = s16 - s25;
            int d07 = s[0] - s[7 * t], d16 = s[t] - s[6 * t], d25 = s[2 * t] - s[5 * t], d34 = s[3 * t] - s[4 * t];
            int a4 = d16 + d25 + (d07 + (d07 >> 1)), a5 = d07 - d34 - (d25 + (d25 >> 1));
            int a6 = d07 + d34 - (d16 + (d16 >> 1)), a7 = d16 - d25 + (d34 + (d34 >> 1));
            o[0] = a0 + a1;
            o[1] = a4 + (a7 >> 2);
            o[2] = a2 + (a3 >> 1);
            o[3] = a5 + (a6 >> 2);
            o[4] = a0 - a1;
            o[5] = a6 - (a5 >> 2);
            o[6] = (a2 >> 1) - a3;
            o[7] = (a4 >> 2) - a7;
        }
    }

    // ---- mpegvideoencdsp pixel statistics

    /// <summary>pix_sum16.</summary>
    public static int PixSum(byte[] a, int ao, int stride)
    {
        var p = S(a, ao, stride, 16, 16);
        var r = Vector128<long>.Zero;
        for (int i = 0, y = 0; y < 16; y++, i += stride) r += Psad(L16(p, i), Vector128<byte>.Zero);
        return Sum(r);
    }

    /// <summary>pix_norm1.</summary>
    public static int PixNorm(byte[] a, int ao, int stride)
    {
        var p = S(a, ao, stride, 16, 16);
        var s = Vector256<int>.Zero;
        for (int i = 0, y = 0; y < 16; y++, i += stride) s += Madd(W16(L16(p, i)).AsInt16());
        return Vector256.Sum(s);
    }

    /// <summary>get_pixels.</summary>
    public static void GetPixels(Span<short> block, byte[] a, int ao, int stride)
    {
        var p = S(a, ao, stride, 8, 8);
        block = block[..64];
        for (int y = 0; y < 8; y += 2) W16(L8x2(p, y * stride, stride)).AsInt16().CopyTo(block.Slice(8 * y, 16));
    }

    /// <summary>diff_pixels: a - b.</summary>
    public static void DiffPixels(Span<short> block, byte[] a, int ao, byte[] b, int bo, int stride)
    {
        var p = S(a, ao, stride, 8, 8);
        var q = S(b, bo, stride, 8, 8);
        block = block[..64];
        for (int y = 0; y < 8; y += 2) (W16(L8x2(p, y * stride, stride)) - W16(L8x2(q, y * stride, stride))).AsInt16().CopyTo(block.Slice(8 * y, 16));
    }

    /// <summary>diff_pixels of two blocks side by side (a - b), which go to block 0 and 1 of the span, and their SADs.</summary>
    public static (int Left, int Right) Diff16x8(Span<short> blocks, byte[] a, int ao, byte[] b, int bo, int stride)
    {
        ReadOnlySpan<byte> p = S(a, ao, stride, 8, 16), q = S(b, bo, stride, 8, 16);
        Span<short> left = blocks[..64], right = blocks.Slice(64, 64);
        var sad = Vector128<long>.Zero;
        for (int y = 0, o = 0; y <= left.Length - 16; y += 16, o += 2 * stride)
        {
            Vector128<byte> u = L16(p, o), v = L16(q, o), u1 = L16(p, o + stride), v1 = L16(q, o + stride);
            sad += Psad(u, v) + Psad(u1, v1);
            Vector256<short> x = (W16(u) - W16(v)).AsInt16(), x1 = (W16(u1) - W16(v1)).AsInt16();
            (Avx2.IsSupported ? Avx2.Permute2x128(x, x1, 0x20) : Vector256.Create(x.GetLower(), x1.GetLower())).CopyTo(left.Slice(y, 16));
            (Avx2.IsSupported ? Avx2.Permute2x128(x, x1, 0x31) : Vector256.Create(x.GetUpper(), x1.GetUpper())).CopyTo(right.Slice(y, 16));
        }
        return ((int)sad.ToScalar(), (int)sad.GetElement(1));
    }

    /// <summary>diff_pixels and sad8.</summary>
    public static int DiffSad8(Span<short> block, byte[] a, int ao, byte[] b, int bo, int stride)
    {
        ReadOnlySpan<byte> p = S(a, ao, stride, 8, 8), q = S(b, bo, stride, 8, 8);
        block = block[..64];
        var sad = Vector128<long>.Zero;
        for (int y = 0, o = 0; y <= block.Length - 16; y += 16, o += 2 * stride)
        {
            Vector128<byte> u = L8x2(p, o, stride), v = L8x2(q, o, stride);
            sad += Psad(u, v);
            (W16(u) - W16(v)).AsInt16().CopyTo(block.Slice(y, 16));
        }
        return Sum(sad);
    }

    /// <summary>get_pixels of two blocks side by side.</summary>
    public static void GetPixels16x8(Span<short> blocks, byte[] a, int ao, int stride)
    {
        var p = S(a, ao, stride, 8, 16);
        Span<short> left = blocks[..64], right = blocks.Slice(64, 64);
        for (int y = 0, o = 0; y <= left.Length - 8; y += 8, o += stride)
        {
            var x = W16(L16(p, o)).AsInt16();
            x.GetLower().CopyTo(left.Slice(y, 8));
            x.GetUpper().CopyTo(right.Slice(y, 8));
        }
    }
}
