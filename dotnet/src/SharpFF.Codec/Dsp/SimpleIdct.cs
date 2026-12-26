// Port of libavcodec/simple_idct_template.c (BIT_DEPTH 8) and libavcodec/x86/simple_idct10_template.asm (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Codec.Dsp;

/// <summary>
/// The default 8-bit IDCT of FFmpeg (ff_simple_idct*_int16_8bit in C, ff_simple_idct8*_avx on x86-64).
/// Blocks are 64 coefficients. <see cref="Put"/>/<see cref="Add"/>/<see cref="Transform"/> take natural row-major order; the
/// *Transposed variants take column-major blocks (FF_IDCT_PERM_TRANSPOSE, like C on x86-64) and save a transpose:
/// permute the scan table once with <see cref="TransposeScan"/> and use them in hot decoders.
/// The block contents are left unspecified by Put/Add (C clobbers them as well): clear before reuse.
/// Bit-exact with the x86 version, including for absurd coefficients, where intermediates saturate to 16 bits (plain C truncates).
/// </summary>
public static class SimpleIdct
{
    private const int W1 = 22725, W2 = 21407, W3 = 19266, W4 = 16383, W5 = 12873, W6 = 8867, W7 = 4520;
    private const int RowShift = 11, ColShift = 20;

    /// <summary>ff_simple_idct_put: writes the 8x8 clamped result.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Put(Span<short> block, Span<byte> dst, int stride) => Run<PutOp>(block, dst, stride, false);
    /// <summary>ff_simple_idct_add: adds the 8x8 result to dst with clamping.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Add(Span<short> block, Span<byte> dst, int stride) => Run<AddOp>(block, dst, stride, false);
    /// <summary><see cref="Put"/> for a block stored column-major.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PutTransposed(Span<short> block, Span<byte> dst, int stride) => Run<PutOp>(block, dst, stride, true);
    /// <summary><see cref="Add"/> for a block stored column-major.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddTransposed(Span<short> block, Span<byte> dst, int stride) => Run<AddOp>(block, dst, stride, true);

    /// <summary>The transform followed by ff_put_signed_pixels_clamped, which adds 128, for a block stored column-major.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PutSignedTransposed(Span<short> block, Span<byte> dst, int stride) => Run<PutSignedOp>(block, dst, stride, true);

    /// <summary>ff_simple_idct: in-place transform, result row-major without pixel clamping.</summary>
    public static void Transform(Span<short> block, bool transposed = false)
    {
        block = block[..64];
        if (!Avx2.IsSupported)
        {
            Scalar(block, transposed);
            return;
        }
        Load(block, transposed, out var v01, out var v23, out var v45, out var v67);
        Transform(ref v01, ref v23, ref v45, ref v67);
        // [o0|o7] [o1|o6] [o2|o5] [o3|o4]
        v01.GetLower().CopyTo(block);
        v23.GetLower().CopyTo(block[8..]);
        v45.GetLower().CopyTo(block[16..]);
        v67.GetLower().CopyTo(block[24..]);
        v67.GetUpper().CopyTo(block[32..]);
        v45.GetUpper().CopyTo(block[40..]);
        v23.GetUpper().CopyTo(block[48..]);
        v01.GetUpper().CopyTo(block[56..]);
    }

    /// <summary>The value every sample of a block has when only the DC coefficient is non-zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int DcValue(int dc) => W4 * (short)((dc << 3) + 32) >> ColShift;

    /// <summary>dst[i] = transposed(src[i]), turning a row-major scan into the one for the *Transposed methods.</summary>
    public static void TransposeScan(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        for (int i = 0; i < src.Length; i++) dst[i] = (byte)(src[i] >> 3 | (src[i] & 7) << 3);
    }

    private interface IStore { static abstract bool IsAdd { get; } static abstract bool IsSigned { get; } }
    private readonly struct PutOp : IStore { public static bool IsAdd => false; public static bool IsSigned => false; }
    private readonly struct PutSignedOp : IStore { public static bool IsAdd => false; public static bool IsSigned => true; }
    private readonly struct AddOp : IStore { public static bool IsAdd => true; public static bool IsSigned => false; }

    private static void Run<TOp>(Span<short> block, Span<byte> dst, int stride, bool transposed) where TOp : struct, IStore
    {
        block = block[..64];
        if (!Avx2.IsSupported)
        {
            RunScalar<TOp>(block, dst, stride, transposed);
            return;
        }
        var v01 = Vector256.Create((ReadOnlySpan<short>)block);
        var v23 = Vector256.Create((ReadOnlySpan<short>)block[16..]);
        var v45 = Vector256.Create((ReadOnlySpan<short>)block[32..]);
        var v67 = Vector256.Create((ReadOnlySpan<short>)block[48..]);
        if ((v23 | v45 | v67 | v01.WithElement(0, (short)0)) == Vector256<short>.Zero)
        {
            Dc<TOp>(DcValue(block[0]), dst, stride);
            return;
        }
        if (!transposed) Transpose(ref v01, ref v23, ref v45, ref v67);
        Transform(ref v01, ref v23, ref v45, ref v67);
        var (l0, l1, l2, l3) = (stride, stride * 2, stride * 3, stride * 4);
        if (TOp.IsAdd)
        {
            v01 = Avx2.AddSaturate(v01, Widen(dst, 0, 7 * stride));
            v23 = Avx2.AddSaturate(v23, Widen(dst, l0, 6 * stride));
            v45 = Avx2.AddSaturate(v45, Widen(dst, l1, 5 * stride));
            v67 = Avx2.AddSaturate(v67, Widen(dst, l2, l3));
        }
        var a = Pack<TOp>(v01, v23); // o0 o1 | o7 o6
        var b = Pack<TOp>(v45, v67); // o2 o3 | o5 o4
        Store(dst, 0, a.ToScalar());
        Store(dst, l0, a.GetElement(1));
        Store(dst, l1, b.ToScalar());
        Store(dst, l2, b.GetElement(1));
        Store(dst, l3, b.GetElement(3));
        Store(dst, 5 * stride, b.GetElement(2));
        Store(dst, 6 * stride, a.GetElement(3));
        Store(dst, 7 * stride, a.GetElement(2));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Pack<TOp>(Vector256<short> a, Vector256<short> b) where TOp : struct, IStore =>
        TOp.IsSigned ? Avx2.PackSignedSaturate(a, b).AsUInt64() ^ Vector256.Create(0x8080808080808080) : Avx2.PackUnsignedSaturate(a, b).AsUInt64();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Span<byte> dst, int offset, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(offset, 8), v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Widen(ReadOnlySpan<byte> dst, int a, int b) =>
        Avx2.ConvertToVector256Int16(Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(dst.Slice(a, 8)), BinaryPrimitives.ReadUInt64LittleEndian(dst.Slice(b, 8))).AsByte());

    private static void Dc<TOp>(int v, Span<byte> dst, int stride) where TOp : struct, IStore
    {
        if (!TOp.IsAdd)
        {
            ulong p = MathUtil.ClipUInt8(TOp.IsSigned ? v + 128 : v) * 0x0101010101010101UL;
            for (int y = 0; y < 8; y++) Store(dst, y * stride, p);
            return;
        }
        if (v == 0) return;
        // |v| can exceed 255 for broken streams, but the result saturates identically.
        var add = Vector128.Create((byte)Math.Clamp(v, 0, 255));
        var sub = Vector128.Create((byte)Math.Clamp(-v, 0, 255));
        for (int y = 0; y < 8; y += 2)
        {
            int o0 = y * stride, o1 = o0 + stride;
            var r = Vector128.Create(BinaryPrimitives.ReadUInt64LittleEndian(dst.Slice(o0, 8)), BinaryPrimitives.ReadUInt64LittleEndian(dst.Slice(o1, 8))).AsByte();
            var s = Sse2.SubtractSaturate(Sse2.AddSaturate(r, add), sub).AsUInt64();
            Store(dst, o0, s.ToScalar());
            Store(dst, o1, s.GetElement(1));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Load(ReadOnlySpan<short> block, bool transposed, out Vector256<short> v01, out Vector256<short> v23, out Vector256<short> v45, out Vector256<short> v67)
    {
        v01 = Vector256.Create(block);
        v23 = Vector256.Create(block[16..]);
        v45 = Vector256.Create(block[32..]);
        v67 = Vector256.Create(block[48..]);
        if (!transposed) Transpose(ref v01, ref v23, ref v45, ref v67);
    }

    /// <summary>8x8 transpose of a block held as two rows per vector.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Transpose(ref Vector256<short> v01, ref Vector256<short> v23, ref Vector256<short> v45, ref Vector256<short> v67)
    {
        // pair rows 0/4, 1/5, 2/6, 3/7 so that the two lanes never interact until the end
        var r04 = Avx2.Permute2x128(v01, v45, 0x20);
        var r15 = Avx2.Permute2x128(v01, v45, 0x31);
        var r26 = Avx2.Permute2x128(v23, v67, 0x20);
        var r37 = Avx2.Permute2x128(v23, v67, 0x31);
        var a = Avx2.UnpackLow(r04, r15).AsInt32();
        var b = Avx2.UnpackLow(r26, r37).AsInt32();
        var c = Avx2.UnpackHigh(r04, r15).AsInt32();
        var d = Avx2.UnpackHigh(r26, r37).AsInt32();
        // lane 0: rows 0-3, lane 1: rows 4-7; q0 = cols 0,1; q1 = cols 2,3; ...
        var q0 = Avx2.UnpackLow(a, b).AsInt64();
        var q1 = Avx2.UnpackHigh(a, b).AsInt64();
        var q2 = Avx2.UnpackLow(c, d).AsInt64();
        var q3 = Avx2.UnpackHigh(c, d).AsInt64();
        v01 = Avx2.Permute4x64(q0, 0b11_01_10_00).AsInt16();
        v23 = Avx2.Permute4x64(q1, 0b11_01_10_00).AsInt16();
        v45 = Avx2.Permute4x64(q2, 0b11_01_10_00).AsInt16();
        v67 = Avx2.Permute4x64(q3, 0b11_01_10_00).AsInt16();
    }

    /// <summary>
    /// Input: vNM = [cN | cM], each lane one coefficient index over the 8 rows. Output: [o0|o7] [o1|o6] [o2|o5] [o3|o4], rows of samples.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transform(ref Vector256<short> v01, ref Vector256<short> v23, ref Vector256<short> v45, ref Vector256<short> v67)
    {
        // rows with only a DC coefficient use dc << 3 instead of the (slightly different) full transform
        var or = v23 | v45 | v67;
        var ac = or.GetLower() | or.GetUpper() | v01.GetUpper();
        var dcOnly128 = Vector128.Equals(ac, Vector128<short>.Zero);
        var m = Avx2.Permute4x64(dcOnly128.ToVector256().AsInt64(), 0b01_01_00_00).AsInt16();
        var dc = Avx2.Permute4x64((v01.GetLower() << 3).ToVector256().AsInt64(), 0b01_01_00_00).AsInt16();

        Pass(v01, v23, v45, v67, Vector256.Create(1 << (RowShift - 1)), RowShift, out var p07, out var p16, out var p25, out var p34);
        p07 = Vector256.ConditionalSelect(m, dc, p07);
        p16 = Vector256.ConditionalSelect(m, dc, p16);
        p25 = Vector256.ConditionalSelect(m, dc, p25);
        p34 = Vector256.ConditionalSelect(m, dc, p34);

        // pXY = [oX rows 0-3, oY rows 0-3 | oX rows 4-7, oY rows 4-7] -> transpose to [row0|row1] ...
        var a01 = Avx2.UnpackLow(p07, p16).AsInt32();
        var a23 = Avx2.UnpackLow(p25, p34).AsInt32();
        var a45 = Avx2.UnpackHigh(p34, p25).AsInt32();
        var a67 = Avx2.UnpackHigh(p16, p07).AsInt32();
        var b0 = Avx2.UnpackLow(a01, a23).AsInt64();
        var b1 = Avx2.UnpackHigh(a01, a23).AsInt64();
        var c0 = Avx2.UnpackLow(a45, a67).AsInt64();
        var c1 = Avx2.UnpackHigh(a45, a67).AsInt64();
        var r04 = Avx2.UnpackLow(b0, c0).AsInt16();
        var r15 = Avx2.UnpackHigh(b0, c0).AsInt16();
        var r26 = Avx2.UnpackLow(b1, c1).AsInt16();
        var r37 = Avx2.UnpackHigh(b1, c1).AsInt16();
        v01 = Avx2.Permute2x128(r04, r15, 0x20);
        v23 = Avx2.Permute2x128(r26, r37, 0x20);
        v45 = Avx2.Permute2x128(r04, r15, 0x31);
        v67 = Avx2.Permute2x128(r26, r37, 0x31);

        // rounding: 32 is added to the 16-bit DC input (it may wrap, like in the asm)
        v01 += Vector256.Create(32, 32, 32, 32, 32, 32, 32, 32, 0, 0, 0, 0, 0, 0, 0, 0);
        Pass(v01, v23, v45, v67, Vector256<int>.Zero, ColShift, out p07, out p16, out p25, out p34);
        v01 = Avx2.Permute4x64(p07.AsInt64(), 0b11_01_10_00).AsInt16();
        v23 = Avx2.Permute4x64(p16.AsInt64(), 0b11_01_10_00).AsInt16();
        v45 = Avx2.Permute4x64(p25.AsInt64(), 0b11_01_10_00).AsInt16();
        v67 = Avx2.Permute4x64(p34.AsInt64(), 0b11_01_10_00).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Coef(short e0, short e1, short o0, short o1) =>
        Vector256.Create(e0, e1, e0, e1, e0, e1, e0, e1, o0, o1, o0, o1, o0, o1, o0, o1);

    /// <summary>One 1-D pass over 8 columns. Lane 0 of every product holds the even (a) part, lane 1 the odd (b) part.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass(Vector256<short> v01, Vector256<short> v23, Vector256<short> v45, Vector256<short> v67, Vector256<int> round, int shift,
        out Vector256<short> p07, out Vector256<short> p16, out Vector256<short> p25, out Vector256<short> p34)
    {
        var xl = Avx2.UnpackLow(v01, v23);  // [0 2 | 1 3], columns 0-3
        var xh = Avx2.UnpackHigh(v01, v23); // columns 4-7
        var yl = Avx2.UnpackLow(v45, v67);  // [4 6 | 5 7]
        var yh = Avx2.UnpackHigh(v45, v67);
        p07 = Out(xl, xh, yl, yh, Coef(W4, W2, W1, W3), Coef(W4, W6, W5, W7), round, shift);
        p16 = Out(xl, xh, yl, yh, Coef(W4, W6, W3, -W7), Coef(-W4, -W2, -W1, -W5), round, shift);
        p25 = Out(xl, xh, yl, yh, Coef(W4, -W6, W5, -W1), Coef(-W4, W2, W7, W3), round, shift);
        p34 = Out(xl, xh, yl, yh, Coef(W4, -W2, W7, -W5), Coef(W4, -W6, W3, -W1), round, shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Out(Vector256<short> xl, Vector256<short> xh, Vector256<short> yl, Vector256<short> yh, Vector256<short> cx, Vector256<short> cy, Vector256<int> round, int shift)
    {
        var l = Avx2.MultiplyAddAdjacent(xl, cx) + Avx2.MultiplyAddAdjacent(yl, cy);
        var h = Avx2.MultiplyAddAdjacent(xh, cx) + Avx2.MultiplyAddAdjacent(yh, cy);
        var a = Avx2.Permute2x128(l, h, 0x20) + round;
        var b = Avx2.Permute2x128(l, h, 0x31);
        return Avx2.PackSignedSaturate((a + b) >> shift, (a - b) >> shift);
    }

    private static void RunScalar<TOp>(Span<short> block, Span<byte> dst, int stride, bool transposed) where TOp : struct, IStore
    {
        Scalar(block, transposed);
        if (TOp.IsSigned) IdctDsp.PutSignedPixelsClamped(block, dst, stride);
        else if (TOp.IsAdd) IdctDsp.AddPixelsClamped(block, dst, stride); else IdctDsp.PutPixelsClamped(block, dst, stride);
    }

    /// <summary>Portable version; also the model the SIMD version is tested against.</summary>
    public static void Scalar(Span<short> block, bool transposed)
    {
        block = block[..64];
        if (transposed)
            for (int y = 0; y < 8; y++)
                for (int x = y + 1; x < 8; x++) (block[y * 8 + x], block[x * 8 + y]) = (block[x * 8 + y], block[y * 8 + x]);
        for (int i = 0; i < 64; i += 8)
        {
            var r = block.Slice(i, 8);
            if (!r[1..].ContainsAnyExcept((short)0)) r.Fill((short)(r[0] << 3));
            else Line(r, 1, W4 * r[0] + (1 << (RowShift - 1)), RowShift);
        }
        for (int i = 0; i < 8; i++) Line(block[i..], 8, W4 * (short)(block[i] + 32), ColShift);
    }

    private static void Line(Span<short> r, int s, int a0, int shift)
    {
        int c1 = r[s], c2 = r[2 * s], c3 = r[3 * s], c4 = r[4 * s], c5 = r[5 * s], c6 = r[6 * s], c7 = r[7 * s];
        int a1 = a0, a2 = a0, a3 = a0;
        a0 += W2 * c2 + W4 * c4 + W6 * c6;
        a1 += W6 * c2 - W4 * c4 - W2 * c6;
        a2 += -W6 * c2 - W4 * c4 + W2 * c6;
        a3 += -W2 * c2 + W4 * c4 - W6 * c6;
        int b0 = W1 * c1 + W3 * c3 + W5 * c5 + W7 * c7;
        int b1 = W3 * c1 - W7 * c3 - W1 * c5 - W5 * c7;
        int b2 = W5 * c1 - W1 * c3 + W7 * c5 + W3 * c7;
        int b3 = W7 * c1 - W5 * c3 + W3 * c5 - W1 * c7;
        r[0] = MathUtil.ClipInt16((a0 + b0) >> shift);
        r[7 * s] = MathUtil.ClipInt16((a0 - b0) >> shift);
        r[s] = MathUtil.ClipInt16((a1 + b1) >> shift);
        r[6 * s] = MathUtil.ClipInt16((a1 - b1) >> shift);
        r[2 * s] = MathUtil.ClipInt16((a2 + b2) >> shift);
        r[5 * s] = MathUtil.ClipInt16((a2 - b2) >> shift);
        r[3 * s] = MathUtil.ClipInt16((a3 + b3) >> shift);
        r[4 * s] = MathUtil.ClipInt16((a3 - b3) >> shift);
    }
}
