// Port of openh264 codec/encoder/core/src/{encode_mb_aux,decode_mb_aux}.cpp (BSD-2-Clause; Copyright (c) 2013, Cisco Systems).
// See licences/openh264.txt.
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.OpenH264;

/// <summary>Quantisation, scans and statistics of 4x4 blocks: 16 coefficients in raster order.</summary>
internal static class Coefs
{
    /// <summary>Bit i is set when coefficient i is not zero. Blocks of 4 or 16.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint NonZero(ReadOnlySpan<short> c)
    {
        if (c.Length == 16) return ~Vector256.Equals(Vector256.Create(c), Vector256<short>.Zero).ExtractMostSignificantBits() & 0xffff;
        uint mask = 0;
        for (int i = 0; i < c.Length; i++) mask |= c[i] != 0 ? 1u << i : 0;
        return mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Count(Vector256<short> c) => 16 - BitOperations.PopCount(Vector256.Equals(c, Vector256<short>.Zero).ExtractMostSignificantBits());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Count(ReadOnlySpan<short> c) => BitOperations.PopCount(NonZero(c));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Row(ReadOnlySpan<short> table, int row)
    {
        var v = Vector128.Create(table.Slice(row * 8, 8));
        return Vector256.Create(v, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> MultiplyHigh(Vector256<ushort> a, Vector256<ushort> b)
    {
        if (Avx2.IsSupported) return Avx2.MultiplyHigh(a, b).AsInt16();
        var low = Vector256.WidenLower(a) * Vector256.WidenLower(b);
        var high = Vector256.WidenUpper(a) * Vector256.WidenUpper(b);
        return Vector256.Narrow(low >> 16, high >> 16).AsInt16();
    }

    /// <summary>Quantises an intra block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> QuantiseIntra(Vector256<short> block, int qp)
    {
        var c = block;
        Quantise(ref c, Row(Tables.QuantFf, qp + 6), Row(Tables.QuantMf, qp));
        return c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> Dequantise(Vector256<short> block, int qp)
    {
        var v = Vector128.Create(Tables.DequantCoeff.Slice(qp * 8, 8)).AsInt16();
        return block * Vector256.Create(v, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Quantise(Span<short> block, Vector256<short> offset, Vector256<short> factor)
    {
        var c = Vector256.Create((ReadOnlySpan<short>)block);
        var level = Quantise(ref c, offset, factor);
        c.CopyTo(block);
        return level;
    }

    /// <summary>((offset + |c|) * factor) >> 16 with the sign of c. Returns the magnitudes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Quantise(ref Vector256<short> c, Vector256<short> offset, Vector256<short> factor)
    {
        var sign = c >> 15;
        var level = MultiplyHigh((((c ^ sign) - sign) + offset).AsUInt16(), factor.AsUInt16());
        c = (level ^ sign) - sign;
        return level;
    }

    /// <summary>Quantises <paramref name="count"/> blocks. <paramref name="offsetRow"/> is the QP for inter and the QP + 6 for intra blocks.</summary>
    public static void Quantise(Span<short> blocks, int count, int qp, int offsetRow)
    {
        var offset = Row(Tables.QuantFf, offsetRow);
        var factor = Row(Tables.QuantMf, qp);
        for (int i = 0; i < count; i++) Quantise(blocks.Slice(i * 16, 16), offset, factor);
    }

    /// <summary>Quantises four blocks. Returns bit i for blocks with a level and bit i + 4 for blocks with a level above 1.</summary>
    public static int QuantiseFour(Span<short> blocks, int qp, int offsetRow)
    {
        var offset = Row(Tables.QuantFf, offsetRow);
        var factor = Row(Tables.QuantMf, qp);
        blocks = blocks[..64];
        var l0 = Quantise(blocks[..16], offset, factor);
        var l1 = Quantise(blocks.Slice(16, 16), offset, factor);
        var l2 = Quantise(blocks.Slice(32, 16), offset, factor);
        var l3 = Quantise(blocks.Slice(48, 16), offset, factor);
        // Without branches, as nothing predicts them: the levels of each block, saturated to bytes, are gathered in 32 bits.
        var half0 = Gather(l0, l1);
        var half1 = Gather(l2, l3);
        var largest = Vector128.Create(half0, half1).AsUInt32();
        uint any = ~Vector128.Equals(largest, Vector128<uint>.Zero).ExtractMostSignificantBits() & 15;
        uint large = ~Vector128.Equals(largest & Vector128.Create(0xfefefefe), Vector128<uint>.Zero).ExtractMostSignificantBits() & 15;
        return (int)(any | large << 4);

        // ORs the levels of a block; more than 1 stays visible as a higher bit.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ulong Gather(Vector256<short> a, Vector256<short> b)
        {
            var x = Dsp.Simd.PackUs(a.GetLower() | a.GetUpper(), b.GetLower() | b.GetUpper()).AsUInt32();
            x |= Vector128.Shuffle(x, Vector128.Create(1u, 0, 3, 2));
            return Vector128.Shuffle(x, Vector128.Create(0u, 2, 0, 2)).AsUInt64().ToScalar();
        }
    }

    /// <summary>All 16 coefficients with the same factors: the luma DC block.</summary>
    public static void QuantiseDc(Span<short> block, int qp, int offsetRow) =>
        Quantise(block, Vector256.Create((short)(Tables.QuantFf[offsetRow * 8] << 1)), Vector256.Create((short)(Tables.QuantMf[qp * 8] >> 1)));

    public static void Dequantise(Span<short> blocks, int count, int qp)
    {
        var v = Vector128.Create(Tables.DequantCoeff.Slice(qp * 8, 8)).AsInt16();
        var factor = Vector256.Create(v, v);
        for (int i = 0; i < count; i++)
        {
            var block = blocks.Slice(i * 16, 16);
            (Vector256.Create((ReadOnlySpan<short>)block) * factor).CopyTo(block);
        }
    }

    /// <summary>Raster to zigzag order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Scan(Span<short> levels, ReadOnlySpan<short> block) => Scan(Vector256.Create(block)).CopyTo(levels);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> Scan(Vector256<short> block) =>
        Vector256.Shuffle(block, Vector256.Create((short)0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15));

    /// <summary>Raster to zigzag order without the DC coefficient: 15 levels and a zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ScanAc(Span<short> levels, ReadOnlySpan<short> block) =>
        Vector256.Shuffle(Vector256.Create(block).WithElement(0, (short)0), Vector256.Create((short)1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15, 0)).CopyTo(levels);

    /// <summary>How expensive a block with levels of +-1 only is: isolated coefficients count more. Zigzag order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SingleCost(ReadOnlySpan<short> levels)
    {
        // The zeros below a coefficient cost 3, 2, 2, 1, 1, 1, 0...: one for each of the distances 1, 3 and 6 that reach the next
        // coefficient. Below the first one there is a virtual one.
        uint mask = NonZero(levels) << 1, below = mask << 1 | 2;
        uint three = below | below << 1 | below << 2;
        return BitOperations.PopCount(mask & below) + BitOperations.PopCount(mask & three) + BitOperations.PopCount(mask & (three | three << 3));
    }

    /// <summary>Hadamard transform of the DC coefficients of 16 blocks in coding order.</summary>
    public static void HadamardDc(Span<short> dc, ReadOnlySpan<short> blocks)
    {
        Span<int> p = stackalloc int[16];
        for (int i = 0; i < 16; i += 4)
        {
            int o = ((i & 8) << 4) + ((i & 4) << 3);
            int s0 = blocks[o] + blocks[o + 80], s3 = blocks[o] - blocks[o + 80];
            int s1 = blocks[o + 16] + blocks[o + 64], s2 = blocks[o + 16] - blocks[o + 64];
            p[i] = s0 + s1;
            p[i + 2] = s0 - s1;
            p[i + 1] = s3 + s2;
            p[i + 3] = s3 - s2;
        }
        for (int i = 0; i < 4; i++)
        {
            int s0 = p[i] + p[i + 12], s3 = p[i] - p[i + 12];
            int s1 = p[i + 4] + p[i + 8], s2 = p[i + 4] - p[i + 8];
            dc[i] = (short)Math.Clamp((s0 + s1 + 1) >> 1, -32768, 32767);
            dc[i + 8] = (short)Math.Clamp((s0 - s1 + 1) >> 1, -32768, 32767);
            dc[i + 4] = (short)Math.Clamp((s3 + s2 + 1) >> 1, -32768, 32767);
            dc[i + 12] = (short)Math.Clamp((s3 - s2 + 1) >> 1, -32768, 32767);
        }
    }

    /// <summary>Inverse Hadamard transform and dequantisation of the luma DC block.</summary>
    public static void InverseDc(Span<short> dc, int qp)
    {
        for (int i = 0; i < 16; i += 4) Butterfly(dc, i, 1);
        for (int i = 0; i < 4; i++) Butterfly(dc, i, 4);
        if (qp >= 12)
        {
            int factor = Tables.DequantCoeff[qp * 8] >> 2;
            for (int i = 0; i < 16; i++) dc[i] = (short)(dc[i] * factor);
        }
        else
        {
            int factor = Tables.DequantCoeff[qp % 6 * 8];
            int shift = 2 - qp / 6;
            for (int i = 0; i < 16; i++) dc[i] = (short)((dc[i] * factor + (1 << (shift - 1))) >> shift);
        }

        static void Butterfly(Span<short> c, int o, int step)
        {
            int s0 = (short)(c[o] + c[o + 2 * step]), s1 = (short)(c[o] - c[o + 2 * step]);
            int s2 = (short)(c[o + step] - c[o + 3 * step]), s3 = (short)(c[o + step] + c[o + 3 * step]);
            c[o] = (short)(s0 + s3);
            c[o + step] = (short)(s1 + s2);
            c[o + 2 * step] = (short)(s1 - s2);
            c[o + 3 * step] = (short)(s0 - s3);
        }
    }

    /// <summary>Transforms and quantises the DC coefficients of four chroma blocks, which are cleared. Returns how many are not zero.</summary>
    public static int ChromaDc(Span<short> blocks, Span<short> levels, int qp, int offsetRow)
    {
        Hadamard2x2(blocks, levels);
        blocks[0] = blocks[16] = blocks[32] = blocks[48] = 0;
        int offset = Tables.QuantFf[offsetRow * 8] << 1, factor = Tables.QuantMf[qp * 8] >> 1;
        int count = 0;
        for (int i = 0; i < 4; i++)
        {
            int v = levels[i];
            int level = ((offset + Math.Abs(v)) * factor) >> 16;
            levels[i] = (short)(v < 0 ? -level : level);
            if (level != 0) count++;
        }
        return count;
    }

    /// <summary>Would <see cref="ChromaDc"/> find a coefficient?</summary>
    public static bool HasChromaDc(ReadOnlySpan<short> blocks, int qp, int offsetRow)
    {
        Span<short> dc = stackalloc short[4];
        Hadamard2x2(blocks, dc);
        int threshold = (short)(65535 / (Tables.QuantMf[qp * 8] >> 1) - (Tables.QuantFf[offsetRow * 8] << 1));
        return Math.Abs((int)dc[0]) > threshold || Math.Abs((int)dc[1]) > threshold || Math.Abs((int)dc[2]) > threshold || Math.Abs((int)dc[3]) > threshold;
    }

    private static void Hadamard2x2(ReadOnlySpan<short> blocks, Span<short> dc)
    {
        int s0 = blocks[0] + blocks[32], s1 = blocks[0] - blocks[32];
        int s2 = blocks[16] + blocks[48], s3 = blocks[16] - blocks[48];
        dc[0] = (short)(s0 + s2);
        dc[1] = (short)(s0 - s2);
        dc[2] = (short)(s1 + s3);
        dc[3] = (short)(s1 - s3);
    }

    /// <summary>Puts the dequantised chroma DC levels back into the four blocks.</summary>
    public static void InverseChromaDc(Span<short> blocks, ReadOnlySpan<short> levels, int qp)
    {
        int factor = Tables.DequantCoeff[qp * 8];
        int s0 = levels[0] + levels[2], s1 = levels[0] - levels[2];
        int s2 = levels[1] + levels[3], s3 = levels[1] - levels[3];
        blocks[0] = (short)(((s0 + s2) * factor) >> 1);
        blocks[16] = (short)(((s0 - s2) * factor) >> 1);
        blocks[32] = (short)(((s1 + s3) * factor) >> 1);
        blocks[48] = (short)(((s1 - s3) * factor) >> 1);
    }
}

/// <summary>The 4x4 integer transform, for four blocks (8x8 pixels, coding order) at once where possible.</summary>
internal static class Dct
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Read8(byte[] a, int i) => BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(a, i, 8));

    /// <summary>Rows i and i + 4 of an 8x8 block, widened.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Rows(byte[] a, int o, int stride)
    {
        var v = Vector128.Create(Read8(a, o), Read8(a, o + 4 * stride)).AsByte();
        return Avx2.IsSupported ? Avx2.ConvertToVector256Int16(v) : Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v)).AsInt16();
    }

    /// <summary>Transposes the four 4x4 matrices in the 64-bit parts of the rows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ref Vector256<short> r0, ref Vector256<short> r1, ref Vector256<short> r2, ref Vector256<short> r3)
    {
        if (Avx2.IsSupported)
        {
            // Rows [a0 b0], [a1 b1].. to [a0 a1], [a2 a3] interleaved, then by pairs.
            var a01 = Avx2.UnpackLow(r0, r1).AsInt32();
            var a23 = Avx2.UnpackLow(r2, r3).AsInt32();
            var b01 = Avx2.UnpackHigh(r0, r1).AsInt32();
            var b23 = Avx2.UnpackHigh(r2, r3).AsInt32();
            var a02 = Avx2.UnpackLow(a01, a23).AsInt64();
            var a13 = Avx2.UnpackHigh(a01, a23).AsInt64();
            var b02 = Avx2.UnpackLow(b01, b23).AsInt64();
            var b13 = Avx2.UnpackHigh(b01, b23).AsInt64();
            r0 = Avx2.UnpackLow(a02, b02).AsInt16();
            r1 = Avx2.UnpackHigh(a02, b02).AsInt16();
            r2 = Avx2.UnpackLow(a13, b13).AsInt16();
            r3 = Avx2.UnpackHigh(a13, b13).AsInt16();
            return;
        }
        TransposeSlow(ref r0, ref r1, ref r2, ref r3);
    }

    private static void TransposeSlow(ref Vector256<short> r0, ref Vector256<short> r1, ref Vector256<short> r2, ref Vector256<short> r3)
    {
        Span<short> s = stackalloc short[64], d = stackalloc short[64];
        r0.CopyTo(s);
        r1.CopyTo(s[16..]);
        r2.CopyTo(s[32..]);
        r3.CopyTo(s[48..]);
        for (int m = 0; m < 16; m += 4)
        {
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 4; x++) d[y * 16 + m + x] = s[x * 16 + m + y];
            }
        }
        r0 = Vector256.Create((ReadOnlySpan<short>)d[..16]);
        r1 = Vector256.Create((ReadOnlySpan<short>)d[16..32]);
        r2 = Vector256.Create((ReadOnlySpan<short>)d[32..48]);
        r3 = Vector256.Create((ReadOnlySpan<short>)d[48..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ForwardStep(ref Vector256<short> r0, ref Vector256<short> r1, ref Vector256<short> r2, ref Vector256<short> r3)
    {
        var s0 = r0 + r3;
        var s3 = r0 - r3;
        var s1 = r1 + r2;
        var s2 = r1 - r2;
        r0 = s0 + s1;
        r2 = s0 - s1;
        r1 = s3 + s3 + s2;
        r3 = s3 - s2 - s2;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InverseStep(ref Vector256<short> r0, ref Vector256<short> r1, ref Vector256<short> r2, ref Vector256<short> r3)
    {
        var s0 = r0 + r2;
        var s1 = r0 - r2;
        var s2 = (r1 >> 1) - r3;
        var s3 = r1 + (r3 >> 1);
        r0 = s0 + s3;
        r1 = s1 + s2;
        r2 = s1 - s2;
        r3 = s0 - s3;
    }

    /// <summary>Transforms the difference of two 8x8 blocks into four blocks of 16 coefficients.</summary>
    public static void Forward8x8(Span<short> coefs, ReadOnlySpan<byte> source, ReadOnlySpan<byte> pred)
    {
        Pixels.Rows(source, out var r0, out var r1, out var r2, out var r3);
        Pixels.Rows(pred, out var p0, out var p1, out var p2, out var p3);
        r0 -= p0;
        r1 -= p1;
        r2 -= p2;
        r3 -= p3;
        ForwardStep(ref r0, ref r1, ref r2, ref r3);
        Transpose(ref r0, ref r1, ref r2, ref r3);
        ForwardStep(ref r0, ref r1, ref r2, ref r3);
        Transpose(ref r0, ref r1, ref r2, ref r3);
        coefs = coefs[..64];
        // Rows of the blocks [0 1 | 2 3] to whole blocks.
        var a0 = Vector256.Create(r0.GetLower(), r2.GetLower()).AsInt64();
        var a1 = Vector256.Create(r1.GetLower(), r3.GetLower()).AsInt64();
        var b0 = Vector256.Create(r0.GetUpper(), r2.GetUpper()).AsInt64();
        var b1 = Vector256.Create(r1.GetUpper(), r3.GetUpper()).AsInt64();
        ZipLow(a0, a1).CopyTo(coefs);
        ZipHigh(a0, a1).CopyTo(coefs[16..]);
        ZipLow(b0, b1).CopyTo(coefs[32..]);
        ZipHigh(b0, b1).CopyTo(coefs[48..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> ZipLow(Vector256<long> a, Vector256<long> b) => Avx2.IsSupported ? Avx2.UnpackLow(a, b).AsInt16()
        : Vector256.Create(a.GetElement(0), b.GetElement(0), a.GetElement(2), b.GetElement(2)).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> ZipHigh(Vector256<long> a, Vector256<long> b) => Avx2.IsSupported ? Avx2.UnpackHigh(a, b).AsInt16()
        : Vector256.Create(a.GetElement(1), b.GetElement(1), a.GetElement(3), b.GetElement(3)).AsInt16();

    /// <summary>The same for a whole macroblock.</summary>
    public static void Forward16x16(Span<short> coefs, ReadOnlySpan<byte> source, ReadOnlySpan<byte> pred)
    {
        // Half of the macroblock at a time: four blocks side by side, 0 1 4 5 in the 64 bit parts.
        for (int half = 0; half < 2; half++, source = source[64..], pred = pred[64..])
        {
            Four(coefs.Slice(half * 128, 128), source, pred);
            source = source[64..];
            pred = pred[64..];
            Four(coefs.Slice(half * 128 + 32, 96), source, pred);
        }

        static void Four(Span<short> coefs, ReadOnlySpan<byte> source, ReadOnlySpan<byte> pred)
        {
            source = source[..64];
            pred = pred[..64];
            var r0 = Row(source[..16]) - Row(pred[..16]);
            var r1 = Row(source.Slice(16, 16)) - Row(pred.Slice(16, 16));
            var r2 = Row(source.Slice(32, 16)) - Row(pred.Slice(32, 16));
            var r3 = Row(source.Slice(48, 16)) - Row(pred.Slice(48, 16));
            ForwardStep(ref r0, ref r1, ref r2, ref r3);
            Transpose(ref r0, ref r1, ref r2, ref r3);
            ForwardStep(ref r0, ref r1, ref r2, ref r3);
            Transpose(ref r0, ref r1, ref r2, ref r3);
            coefs = coefs[..96];
            var a = ZipLow(r0.AsInt64(), r1.AsInt64());
            var b = ZipLow(r2.AsInt64(), r3.AsInt64());
            Vector256.Create(a.GetLower(), b.GetLower()).CopyTo(coefs);
            Vector256.Create(a.GetUpper(), b.GetUpper()).CopyTo(coefs[64..]);
            a = ZipHigh(r0.AsInt64(), r1.AsInt64());
            b = ZipHigh(r2.AsInt64(), r3.AsInt64());
            Vector256.Create(a.GetLower(), b.GetLower()).CopyTo(coefs[16..]);
            Vector256.Create(a.GetUpper(), b.GetUpper()).CopyTo(coefs[80..]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Row(ReadOnlySpan<byte> s) => Pixels.Widen(Vector128.Create(s));
    }

    /// <summary>Adds the inverse transform of four blocks to an 8x8 prediction.</summary>
    public static void Inverse8x8(byte[] dst, int o, int stride, byte[] pred, int po, int predStride, ReadOnlySpan<short> coefs)
    {
        coefs = coefs[..64];
        var c0 = Vector256.Create(coefs[..16]).AsInt64();
        var c1 = Vector256.Create(coefs[16..32]).AsInt64();
        var c2 = Vector256.Create(coefs[32..48]).AsInt64();
        var c3 = Vector256.Create(coefs[48..]).AsInt64();
        var a0 = ZipLow(c0, c1);
        var a1 = ZipHigh(c0, c1);
        var b0 = ZipLow(c2, c3);
        var b1 = ZipHigh(c2, c3);
        var r0 = Vector256.Create(a0.GetLower(), b0.GetLower());
        var r1 = Vector256.Create(a1.GetLower(), b1.GetLower());
        var r2 = Vector256.Create(a0.GetUpper(), b0.GetUpper());
        var r3 = Vector256.Create(a1.GetUpper(), b1.GetUpper());
        Transpose(ref r0, ref r1, ref r2, ref r3);
        InverseStep(ref r0, ref r1, ref r2, ref r3);
        Transpose(ref r0, ref r1, ref r2, ref r3);
        InverseStep(ref r0, ref r1, ref r2, ref r3);
        var round = Vector256.Create((short)32);
        r0 = ((r0 + round) >> 6) + Rows(pred, po, predStride);
        r1 = ((r1 + round) >> 6) + Rows(pred, po + predStride, predStride);
        r2 = ((r2 + round) >> 6) + Rows(pred, po + 2 * predStride, predStride);
        r3 = ((r3 + round) >> 6) + Rows(pred, po + 3 * predStride, predStride);
        Store(dst, o, stride, r0, r1);
        Store(dst, o + 2 * stride, stride, r2, r3);
    }

    /// <summary>Rows i, i + 4 from the first vector, i + 1, i + 5 from the second.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(byte[] dst, int o, int stride, Vector256<short> a, Vector256<short> b)
    {
        Vector256<ulong> p;
        if (Avx2.IsSupported)
        {
            p = Avx2.PackUnsignedSaturate(a, b).AsUInt64();
        }
        else
        {
            var low = Dsp.Simd.PackUs(a.GetLower(), b.GetLower());
            var high = Dsp.Simd.PackUs(a.GetUpper(), b.GetUpper());
            p = Vector256.Create(low, high).AsUInt64();
        }
        Write8(dst, o, p.GetElement(0));
        Write8(dst, o + stride, p.GetElement(1));
        Write8(dst, o + 4 * stride, p.GetElement(2));
        Write8(dst, o + 5 * stride, p.GetElement(3));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Write8(byte[] a, int i, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(a, i, 8), v);

    public static void Inverse16x16(byte[] dst, int o, int stride, byte[] pred, ReadOnlySpan<short> coefs)
    {
        Inverse8x8(dst, o, stride, pred, 0, 16, coefs);
        Inverse8x8(dst, o + 8, stride, pred, 8, 16, coefs[64..]);
        Inverse8x8(dst, o + 8 * stride, stride, pred, 128, 16, coefs[128..]);
        Inverse8x8(dst, o + 8 * stride + 8, stride, pred, 136, 16, coefs[192..]);
    }

    /// <summary>One 4x4 block, source and prediction in raster order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<short> Forward4x4(Vector128<byte> source, Vector128<byte> pred)
    {
        var d = Transpose4x4(Pixels.Widen(source) - Pixels.Widen(pred));
        return Pass(Transpose4x4(Pass(d)));

        // One dimension: 0 1 2 3 are rows of four.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Pass(Vector256<short> v)
        {
            // [r3 r2] beside [r0 r1]: sums [s0 s1], differences [s3 s2].
            var low = v.GetLower();
            var high = Vector128.Shuffle(v.GetUpper().AsInt64(), Vector128.Create(1L, 0)).AsInt16();
            var sum = low + high;
            var difference = low - high;
            var swappedSum = Vector128.Shuffle(sum.AsInt64(), Vector128.Create(1L, 0)).AsInt16();
            var swappedDifference = Vector128.Shuffle(difference.AsInt64(), Vector128.Create(1L, 0)).AsInt16();
            // Row 0: s0 + s1, row 1: 2 s3 + s2, row 2: s0 - s1, row 3: s3 - 2 s2.
            var row0 = sum + swappedSum;
            var row2 = sum - swappedSum;
            var row1 = difference + difference + swappedDifference;
            var row3 = difference - swappedDifference - swappedDifference;
            return Rows(row0, row1, row2, row3);
        }
    }

    /// <summary>The lower halves in a row.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Rows(Vector128<short> r0, Vector128<short> r1, Vector128<short> r2, Vector128<short> r3) =>
        Vector256.Create(Pixels.LowHalves(r0.AsInt64(), r1.AsInt64()), Pixels.LowHalves(r2.AsInt64(), r3.AsInt64())).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Transpose4x4(Vector256<short> v) =>
        Vector256.Shuffle(v, Vector256.Create((short)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15));

    public static void Inverse4x4(byte[] dst, int o, int stride, Vector128<byte> pred, Vector256<short> coefs)
    {
        var c = Pass(Transpose4x4(Pass(Transpose4x4(coefs))));
        var v = ((c + Vector256.Create((short)32)) >> 6) + Pixels.Widen(pred);
        Store4x4(dst, o, stride, Dsp.Simd.PackUs(v));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Pass(Vector256<short> v)
        {
            Vector128<short> r0 = v.GetLower(), r2 = v.GetUpper();
            var r1 = Vector128.Shuffle(r0.AsInt64(), Vector128.Create(1L, 0)).AsInt16();
            var r3 = Vector128.Shuffle(r2.AsInt64(), Vector128.Create(1L, 0)).AsInt16();
            var s0 = r0 + r2;
            var s1 = r0 - r2;
            var s2 = (r1 >> 1) - r3;
            var s3 = r1 + (r3 >> 1);
            return Rows(s0 + s3, s1 + s2, s1 - s2, s0 - s3);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store4x4(byte[] dst, int o, int stride, Vector128<byte> block)
    {
        var p = block.AsUInt32();
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(dst, o, 4), p.GetElement(0));
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(dst, o + stride, 4), p.GetElement(1));
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(dst, o + 2 * stride, 4), p.GetElement(2));
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(dst, o + 3 * stride, 4), p.GetElement(3));
    }

    /// <summary>A macroblock with DC coefficients only; <paramref name="dc"/> is in raster order.</summary>
    public static void InverseDcOnly(byte[] dst, int o, int stride, byte[] pred, ReadOnlySpan<short> dc)
    {
        var rounded = ((Vector256.Create(dc[..16]) + Vector256.Create((short)32)) >> 6).AsInt64();
        for (int y = 0; y < 16; y += 4, o += 4 * stride)
        {
            // The four values of this row of blocks, each four times.
            var add = Vector256.Shuffle(Vector256.Create(rounded.GetElement(y >> 2)).AsInt16(),
                Vector256.Create((short)0, 0, 0, 0, 1, 1, 1, 1, 10, 10, 10, 10, 11, 11, 11, 11));
            for (int row = 0; row < 4; row++)
                Dsp.Simd.Store16(dst, o + row * stride, Dsp.Simd.PackUs(Dsp.Simd.Widen16(Dsp.Simd.Load16(pred, (y + row) * 16)) + add));
        }
    }
}
