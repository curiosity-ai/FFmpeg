// Port of libavcodec/wmv2dsp.c, the WMV2 transforms of libavcodec/simple_idct.c and the mspel filters of libavcodec/wmv2dec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.Mpeg4;

/// <summary>
/// Transforms and motion filters of WMV2. The 8x8 transform takes column-major blocks (see <see cref="SimpleIdct.TransposeScan"/>), the 8x4 and
/// 4x8 ones row-major blocks.
/// </summary>
internal static class Wmv2Dsp
{
    private const int W0 = 2048, W1 = 2841, W2 = 2676, W3 = 2408, W5 = 1609, W6 = 1108, W7 = 565;

    public static void Put(Span<short> block, Span<byte> dst, int stride) => Run(block, dst, stride, false);
    public static void Add(Span<short> block, Span<byte> dst, int stride) => Run(block, dst, stride, true);

    private static void Run(Span<short> block, Span<byte> dst, int stride, bool add)
    {
        block = block[..64];
        if (!Avx2.IsSupported)
        {
            Scalar(block);
            for (int y = 0; y < 8; y++)
                for (int x = 0; x < 8; x++)
                {
                    ref byte d = ref dst[y * stride + x];
                    d = MathUtil.ClipUInt8((add ? d : 0) + block[8 * y + x]);
                }
            return;
        }
        ReadOnlySpan<short> b = block;
        var v01 = Vector256.Create(b);
        var v23 = Vector256.Create(b[16..]);
        var v45 = Vector256.Create(b[32..]);
        var v67 = Vector256.Create(b[48..]);
        if ((v23 | v45 | v67 | v01.WithElement(0, (short)0)) == Vector256<short>.Zero)
        {
            int dc = 256 * (short)(8 * block[0]) + 8192 >> 14;
            v01 = v23 = v45 = v67 = Vector256.Create((short)dc);
        }
        else
        {
            Pass(ref v01, ref v23, ref v45, ref v67, 0, 0, 1 << 7, 8);
            SimpleIdct.Transpose(ref v01, ref v23, ref v45, ref v67);
            Pass(ref v01, ref v23, ref v45, ref v67, 4, 3, 1 << 13, 14);
        }
        Store2(dst, stride, v01, add);
        Store2(dst[(2 * stride)..], stride, v23, add);
        Store2(dst[(4 * stride)..], stride, v45, add);
        Store2(dst[(6 * stride)..], stride, v67, add);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store2(Span<byte> dst, int stride, Vector256<short> v, bool add)
    {
        var a = dst[..8];
        var b = dst.Slice(stride, 8);
        if (add) v = Avx2.AddSaturate(v, Avx2.ConvertToVector256Int16(Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(a), BinaryPrimitives.ReadUInt64LittleEndian(b)).AsByte()));
        var p = Sse2.PackUnsignedSaturate(v.GetLower(), v.GetUpper()).AsUInt64();
        BinaryPrimitives.WriteUInt64LittleEndian(a, p.ToScalar());
        BinaryPrimitives.WriteUInt64LittleEndian(b, p.GetElement(1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Mul(Vector256<short> pairs, int a, int b) => Avx2.MultiplyAddAdjacent(pairs, Vector256.Create(a & 0xffff | b << 16).AsInt16());

    /// <summary>wmv2_idct_row / wmv2_idct_col over 8 lines at once.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass(ref Vector256<short> v01, ref Vector256<short> v23, ref Vector256<short> v45, ref Vector256<short> v67, int pre, int preShift, int round, int shift)
    {
        static Vector256<short> Zip(Vector128<short> a, Vector128<short> b) => Vector256.Create(Sse2.UnpackLow(a, b), Sse2.UnpackHigh(a, b));
        var p17 = Zip(v01.GetUpper(), v67.GetUpper());
        var p53 = Zip(v45.GetUpper(), v23.GetUpper());
        var p26 = Zip(v23.GetLower(), v67.GetLower());
        var p04 = Zip(v01.GetLower(), v45.GetLower());
        var r = Vector256.Create(pre);
        var a1 = Mul(p17, W1, W7) + r >> preShift;
        var a7 = Mul(p17, W7, -W1) + r >> preShift;
        var a5 = Mul(p53, W5, W3) + r >> preShift;
        var a3 = Mul(p53, W3, -W5) + r >> preShift;
        var a2 = Mul(p26, W2, W6) + r >> preShift;
        var a6 = Mul(p26, W6, -W2) + r >> preShift;
        var a0 = Mul(p04, W0, W0) >> preShift;
        var a4 = Mul(p04, W0, -W0) >> preShift;
        var (c181, c128, rnd) = (Vector256.Create(181), Vector256.Create(128), Vector256.Create(round));
        var d15 = a1 - a5;
        var d73 = a7 - a3;
        var s1 = (d15 + d73) * c181 + c128 >> 8;
        var s2 = (d15 - d73) * c181 + c128 >> 8;
        var o15 = a1 + a5;
        var o73 = a7 + a3;
        var e0 = a0 + a2 + rnd;
        var e3 = a0 - a2 + rnd;
        var e1 = a4 + a6 + rnd;
        var e2 = a4 - a6 + rnd;
        v01 = Vector256.Narrow(e0 + o15 >> shift, e1 + s1 >> shift);
        v23 = Vector256.Narrow(e2 + s2 >> shift, e3 + o73 >> shift);
        v45 = Vector256.Narrow(e3 - o73 >> shift, e2 - s2 >> shift);
        v67 = Vector256.Narrow(e1 - s1 >> shift, e0 - o15 >> shift);
        // the products of UnpackLow/High pairs are in order 0..7 because both halves were zipped separately
    }

    /// <summary>In: column-major coefficients; out: row-major samples.</summary>
    private static void Scalar(Span<short> b)
    {
        for (int i = 0; i < 8; i++) Line(b[i..], 0, 0, 1 << 7, 8);
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < y; x++) (b[8 * y + x], b[8 * x + y]) = (b[8 * x + y], b[8 * y + x]);
        for (int i = 0; i < 8; i++) Line(b[i..], 4, 3, 1 << 13, 14);
    }

    private static void Line(Span<short> b, int pre, int ps, int round, int shift)
    {
        int a1 = W1 * b[8] + W7 * b[56] + pre >> ps, a7 = W7 * b[8] - W1 * b[56] + pre >> ps;
        int a5 = W5 * b[40] + W3 * b[24] + pre >> ps, a3 = W3 * b[40] - W5 * b[24] + pre >> ps;
        int a2 = W2 * b[16] + W6 * b[48] + pre >> ps, a6 = W6 * b[16] - W2 * b[48] + pre >> ps;
        int a0 = W0 * b[0] + W0 * b[32] >> ps, a4 = W0 * b[0] - W0 * b[32] >> ps;
        int s1 = 181 * (a1 - a5 + a7 - a3) + 128 >> 8, s2 = 181 * (a1 - a5 - a7 + a3) + 128 >> 8;
        b[0] = (short)(a0 + a2 + a1 + a5 + round >> shift);
        b[8] = (short)(a4 + a6 + s1 + round >> shift);
        b[16] = (short)(a4 - a6 + s2 + round >> shift);
        b[24] = (short)(a0 - a2 + a7 + a3 + round >> shift);
        b[32] = (short)(a0 - a2 - a7 - a3 + round >> shift);
        b[40] = (short)(a4 - a6 - s2 + round >> shift);
        b[48] = (short)(a4 + a6 - s1 + round >> shift);
        b[56] = (short)(a0 + a2 - a1 - a5 + round >> shift);
    }

    // ---------------------------------------------------------------- ABT

    private const int S1 = 22725, S2 = 21407, S3 = 19266, S4 = 16383, S5 = 12873, S6 = 8867, S7 = 4520;

    /// <summary>ff_simple_idct84_add: 8 wide, 4 high.</summary>
    public static void Add84(Span<short> block, Span<byte> dst, int stride)
    {
        const int C1 = 3784, C2 = 1567, C3 = 2896;
        for (int i = 0; i < 4; i++) Row8(block.Slice(8 * i, 8));
        var (a0, a1, a2, a3) = (Widen(block, 0), Widen(block, 8), Widen(block, 16), Widen(block, 24));
        var round = Vector256.Create(1 << 16);
        var c0 = (a0 + a2) * C3 + round;
        var c2 = (a0 - a2) * C3 + round;
        var c1 = a1 * C1 + a3 * C2;
        var c3 = a1 * C2 - a3 * C1;
        AddRow(dst, c0 + c1 >> 17);
        AddRow(dst[stride..], c2 + c3 >> 17);
        AddRow(dst[(2 * stride)..], c2 - c3 >> 17);
        AddRow(dst[(3 * stride)..], c0 - c1 >> 17);

        static Vector256<int> Widen(ReadOnlySpan<short> b, int o)
        {
            var v = Vector128.Create(b.Slice(o, 8));
            return Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v));
        }

        static void AddRow(Span<byte> d, Vector256<int> v)
        {
            d = d[..8];
            var p = Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt64LittleEndian(d)).AsByte());
            v += Vector256.Create(Vector128.WidenLower(p), Vector128.WidenUpper(p)).AsInt32();
            v = Vector256.Min(Vector256.Max(v, Vector256<int>.Zero), Vector256.Create(255));
            var s = Vector128.Narrow(v.GetLower(), v.GetUpper());
            BinaryPrimitives.WriteUInt64LittleEndian(d, Vector128.Narrow(s, s).AsUInt64().ToScalar());
        }
    }

    /// <summary>idctRowCondDC_int16_8bit.</summary>
    private static void Row8(Span<short> r)
    {
        r = r[..8];
        if (r[1..].IndexOfAnyExcept((short)0) < 0)
        {
            r.Fill((short)(r[0] << 3));
            return;
        }
        int a = S4 * r[0] + (1 << 10);
        int a0 = a + S2 * r[2] + S4 * r[4] + S6 * r[6], a1 = a + S6 * r[2] - S4 * r[4] - S2 * r[6];
        int a2 = a - S6 * r[2] - S4 * r[4] + S2 * r[6], a3 = a - S2 * r[2] + S4 * r[4] - S6 * r[6];
        int b0 = S1 * r[1] + S3 * r[3] + S5 * r[5] + S7 * r[7], b1 = S3 * r[1] - S7 * r[3] - S1 * r[5] - S5 * r[7];
        int b2 = S5 * r[1] - S1 * r[3] + S7 * r[5] + S3 * r[7], b3 = S7 * r[1] - S5 * r[3] + S3 * r[5] - S1 * r[7];
        r[0] = (short)(a0 + b0 >> 11);
        r[7] = (short)(a0 - b0 >> 11);
        r[1] = (short)(a1 + b1 >> 11);
        r[6] = (short)(a1 - b1 >> 11);
        r[2] = (short)(a2 + b2 >> 11);
        r[5] = (short)(a2 - b2 >> 11);
        r[3] = (short)(a3 + b3 >> 11);
        r[4] = (short)(a3 - b3 >> 11);
    }

    /// <summary>ff_simple_idct48_add: 4 wide, 8 high.</summary>
    public static void Add48(Span<short> block, Span<byte> dst, int stride)
    {
        const int R1 = 30274, R2 = 12540, R3 = 23170;
        for (int i = 0; i < 8; i++)
        {
            var r = block.Slice(8 * i, 4);
            int x0 = r[0], x1 = r[1], x2 = r[2], x3 = r[3];
            int c0 = (x0 + x2) * R3 + (1 << 10), c2 = (x0 - x2) * R3 + (1 << 10), c1 = x1 * R1 + x3 * R2, c3 = x1 * R2 - x3 * R1;
            r[0] = (short)(c0 + c1 >> 11);
            r[1] = (short)(c2 + c3 >> 11);
            r[2] = (short)(c2 - c3 >> 11);
            r[3] = (short)(c0 - c1 >> 11);
        }
        var (r0, r1, r2, r3) = (Load(block, 0), Load(block, 1), Load(block, 2), Load(block, 3));
        var (r4, r5, r6, r7) = (Load(block, 4), Load(block, 5), Load(block, 6), Load(block, 7));
        var a = (r0 + Vector128.Create(32)) * S4;
        var a0 = a + r2 * S2 + r4 * S4 + r6 * S6;
        var a1 = a + r2 * S6 - r4 * S4 - r6 * S2;
        var a2 = a - r2 * S6 - r4 * S4 + r6 * S2;
        var a3 = a - r2 * S2 + r4 * S4 - r6 * S6;
        var b0 = r1 * S1 + r3 * S3 + r5 * S5 + r7 * S7;
        var b1 = r1 * S3 - r3 * S7 - r5 * S1 - r7 * S5;
        var b2 = r1 * S5 - r3 * S1 + r5 * S7 + r7 * S3;
        var b3 = r1 * S7 - r3 * S5 + r5 * S3 - r7 * S1;
        AddRow(dst, a0 + b0 >> 20);
        AddRow(dst[stride..], a1 + b1 >> 20);
        AddRow(dst[(2 * stride)..], a2 + b2 >> 20);
        AddRow(dst[(3 * stride)..], a3 + b3 >> 20);
        AddRow(dst[(4 * stride)..], a3 - b3 >> 20);
        AddRow(dst[(5 * stride)..], a2 - b2 >> 20);
        AddRow(dst[(6 * stride)..], a1 - b1 >> 20);
        AddRow(dst[(7 * stride)..], a0 - b0 >> 20);

        static Vector128<int> Load(ReadOnlySpan<short> b, int row) => Vector128.WidenLower(Vector128.Create(b.Slice(8 * row, 8)));

        static void AddRow(Span<byte> d, Vector128<int> v)
        {
            d = d[..4];
            v += Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadUInt32LittleEndian(d)).AsByte())).AsInt32();
            v = Vector128.Min(Vector128.Max(v, Vector128<int>.Zero), Vector128.Create(255));
            var s = Vector128.Narrow(v, v);
            BinaryPrimitives.WriteUInt32LittleEndian(d, Vector128.Narrow(s, s).AsUInt32().ToScalar());
        }
    }

    // ---------------------------------------------------------------- mspel

    public const int ScratchSize = 19 * 16;

    /// <summary>
    /// put_mspel_pixels_tab for a 16x16 block; the C code runs the same position independent filters on four 8x8 blocks.
    /// <paramref name="src"/> starts one line and one column before the block; 19 lines of 19 pixels are readable.
    /// </summary>
    public static void Mspel(Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int mode, Span<byte> tmp)
    {
        int at = ss + 1;
        switch (mode)
        {
            case 0:
                HpelDsp.Put16(dst, ds, src[at..], ss, 16, 0);
                break;
            case 1 or 2 or 3:
                for (int y = 0; y < 16; y++)
                {
                    var s = src.Slice(at + y * ss - 1, 19);
                    var v = H(s);
                    if (mode != 2) v = HpelDsp.Avg(v, Load(s, mode == 1 ? 1 : 2));
                    v.CopyTo(dst.Slice(y * ds, 16));
                }
                break;
            case 4:
                for (int y = 0; y < 16; y++) V(src[(at + (y - 1) * ss)..], ss).CopyTo(dst.Slice(y * ds, 16));
                break;
            default:
                tmp = tmp[..ScratchSize];
                for (int y = 0; y < 19; y++) H(src.Slice(y * ss, 19)).CopyTo(tmp.Slice(16 * y, 16));
                int col = mode == 7 ? 1 : 0;
                for (int y = 0; y < 16; y++)
                {
                    var v = V(tmp[(16 * y)..], 16);
                    if (mode != 6) v = HpelDsp.Avg(V(src[(at + col + (y - 1) * ss)..], ss), v);
                    v.CopyTo(dst.Slice(y * ds, 16));
                }
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Load(ReadOnlySpan<byte> s, int o) => Vector128.Create(s.Slice(o, 16));
    /// <summary>s starts at pixel -1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> H(ReadOnlySpan<byte> s) => Filter(Load(s, 0), Load(s, 1), Load(s, 2), Load(s, 3));
    /// <summary>s starts at line -1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> V(ReadOnlySpan<byte> s, int stride) => Filter(Load(s, 0), Load(s, stride), Load(s, 2 * stride), Load(s, 3 * stride));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Filter(Vector128<byte> a, Vector128<byte> b, Vector128<byte> c, Vector128<byte> d)
    {
        static Vector256<short> W(Vector128<byte> v) => Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v)).AsInt16();
        var v = (W(b) + W(c)) * 9 - (W(a) + W(d)) + Vector256.Create((short)8) >> 4;
        v = Vector256.Min(Vector256.Max(v, Vector256<short>.Zero), Vector256.Create((short)255));
        return Vector128.Narrow(v.GetLower().AsUInt16(), v.GetUpper().AsUInt16());
    }
}
