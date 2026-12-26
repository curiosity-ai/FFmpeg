// Port of the coefficient and alpha coding shared by libavcodec/proresenc_anatoliy.c and proresenc_kostya.c, and of
// ff_jpeg_fdct_islow_10 in jfdctint_template.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.ProRes;

/// <summary>
/// One colour plane of a slice while it is encoded. Coefficients are kept in coding order (all DCs, then coefficient 1 of every
/// block, ...), so quantising is a flat vector loop and zero runs are found with bit masks.
/// </summary>
internal sealed class ProResPlane
{
    private readonly short[] _coef = new short[32 * 64], _levels = new short[32 * 64];
    private int _blocks;

    /// <summary>Transforms the blocks of a plane. Chroma of 4:4:4 orders the blocks of a macroblock by columns.</summary>
    public void Load(ReadOnlySpan<byte> src, int stride, int mbCount, int blocksPerMb, bool chroma, ReadOnlySpan<byte> scan)
    {
        _blocks = mbCount * blocksPerMb;
        for (int i = 0; i < mbCount; i++) LoadMacroblock(src[(i * blocksPerMb * 8)..], stride, i, blocksPerMb, chroma, scan);
    }

    public void SetBlockCount(int mbCount, int blocksPerMb) => _blocks = mbCount * blocksPerMb;

    /// <summary>For macroblocks completely outside of the picture.</summary>
    public void ClearMacroblock(int mb, int blocksPerMb)
    {
        for (int b = mb * blocksPerMb; b < (mb + 1) * blocksPerMb; b++)
            for (int i = 0; i < 64; i++) _coef[i * _blocks + b] = 0;
    }

    public void LoadMacroblock(ReadOnlySpan<byte> src, int stride, int mb, int blocksPerMb, bool chroma, ReadOnlySpan<byte> scan)
    {
        Span<short> tmp = stackalloc short[64];
        scan = scan[..64];
        int n = _blocks;
        for (int k = 0; k < blocksPerMb; k++)
        {
            int col, row;
            if (blocksPerMb == 2) (col, row) = (0, k);
            else if (chroma) (col, row) = (k >> 1, k & 1);
            else (col, row) = (k & 1, k >> 1);
            Fdct(src[(col * 16 + row * 8 * stride)..], stride, tmp);
            var c = _coef.AsSpan(mb * blocksPerMb + k);
            for (int i = 0, p = 0; i < 64; i++, p += n) c[p] = tmp[scan[i] & 63];
        }
    }

    /// <summary>Divides by the matrix (in scan order), rounding towards zero. Returns the sum of the AC remainders.</summary>
    private int Quantize(ReadOnlySpan<short> qmat)
    {
        int n = _blocks, error = 0;
        for (int i = 1; i < 64; i++)
        {
            int q = qmat[i];
            var src = _coef.AsSpan(i * n, n);
            var dst = _levels.AsSpan(i * n, n);
            if (Avx2.IsSupported && n >= 16)
            {
                // division of 15 bit numbers by multiplication (Granlund and Montgomery)
                int l = BitOperations.Log2((uint)(q - 1)) + 1;
                var mul = Vector256.Create((ushort)(((1 << (15 + l)) + q - 1) / q));
                var qv = Vector256.Create((short)q);
                var sum = Vector256<int>.Zero;
                for (; src.Length >= 16; src = src[16..], dst = dst[16..])
                {
                    var x = Vector256.Create((ReadOnlySpan<short>)src);
                    var a = Avx2.Abs(x);
                    var level = (Avx2.MultiplyHigh(a, mul) >> (l - 1)).AsInt16();
                    sum += Avx2.MultiplyAddAdjacent(a.AsInt16() - level * qv, Vector256<short>.One);
                    Avx2.Sign(level, x).CopyTo(dst);
                }
                error += Vector256.Sum(sum);
                continue;
            }
            for (int k = 0; k < src.Length; k++)
            {
                int level = src[k] / q;
                dst[k] = (short)level;
                error += Math.Abs(src[k] - level * q);
            }
        }
        return error;
    }

    // ---------------------------------------------------------------- variable length codes

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteCode(ref BitWriter bw, int codebook, int val)
    {
        int switchBits = (codebook & 3) + 1, riceOrder = codebook >> 5, expOrder = codebook >> 2 & 7;
        int switchVal = switchBits << riceOrder;
        if (val >= switchVal)
        {
            val -= switchVal - (1 << expOrder);
            int e = BitOperations.Log2((uint)val);
            bw.Write(e - expOrder + switchBits, 0);
            bw.Write(e + 1, (uint)val);
        }
        else bw.Write((val >> riceOrder) + 1 + riceOrder, (uint)(1 << riceOrder | val & ((1 << riceOrder) - 1)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CodeLength(int codebook, int val)
    {
        int switchBits = (codebook & 3) + 1, riceOrder = codebook >> 5, expOrder = codebook >> 2 & 7;
        int switchVal = switchBits << riceOrder;
        if (val >= switchVal) return BitOperations.Log2((uint)(val - switchVal + (1 << expOrder))) * 2 - expOrder + switchBits + 1;
        return (val >> riceOrder) + riceOrder + 1;
    }

    /// <summary>encode_slice_plane. Returns the number of bytes written; the plane is padded to a byte boundary.</summary>
    public int Encode(Span<byte> buffer, ReadOnlySpan<short> qmat)
    {
        Quantize(qmat);
        var bw = new BitWriter(buffer);
        int n = _blocks, scale = qmat[0];
        int prevDc = (_coef[0] - 0x4000) / scale, sign = 0, codebook = 5;
        WriteCode(ref bw, 0xB8, prevDc * 2 ^ prevDc >> 31);
        ReadOnlySpan<byte> dcCodebook = ProResData.DcCodebook, runToCb = ProResData.RunToCb, levelToCb = ProResData.LevelToCb;
        for (int i = 1; i < n; i++)
        {
            int dc = (_coef[i] - 0x4000) / scale, delta = dc - prevDc, newSign = delta >> 31;
            delta = (delta ^ sign) - sign;
            int code = delta * 2 ^ delta >> 31;
            WriteCode(ref bw, dcCodebook[codebook], code);
            codebook = Math.Min(code, 6);
            sign = newSign;
            prevDc = dc;
        }

        int prevRun = 4, prevLevel = 2, last = n - 1;
        ReadOnlySpan<short> levels = _levels.AsSpan(0, n * 64);
        for (int p = n; p < levels.Length; p += 16)
        {
            for (uint mask = NonZero(levels, p); mask != 0; mask &= mask - 1)
            {
                int i = p + BitOperations.TrailingZeroCount(mask);
                int level = levels[i], abs = Math.Abs(level), run = i - last - 1;
                last = i;
                WriteCode(ref bw, runToCb[prevRun], run);
                WriteCode(ref bw, levelToCb[prevLevel], abs - 1);
                bw.Write(1, (uint)level >> 31);
                prevRun = Math.Min(run, 15);
                prevLevel = Math.Min(abs, 9);
            }
        }
        bw.Flush();
        return bw.BytesWritten;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint NonZero(ReadOnlySpan<short> levels, int p)
    {
        if (p + 16 <= levels.Length)
            return ~Vector256.Equals(Vector256.Create(levels.Slice(p, 16)), Vector256<short>.Zero).ExtractMostSignificantBits() & 0xffff;
        uint m = 0;
        for (int i = p; i < levels.Length; i++) if (levels[i] != 0) m |= 1u << (i - p);
        return m;
    }

    /// <summary>estimate_slice_plane: size in bits, rounded up to bytes; adds the quantisation error.</summary>
    public int Estimate(ReadOnlySpan<short> qmat, ref int error)
    {
        error += Quantize(qmat);
        int n = _blocks, scale = qmat[0];
        int prevDc = (_coef[0] - 0x4000) / scale, sign = 0, codebook = 5;
        int bits = CodeLength(0xB8, prevDc * 2 ^ prevDc >> 31);
        error += Math.Abs(_coef[1] - 0x4000) % scale; // block 1 instead of 0, as in C
        ReadOnlySpan<byte> dcCodebook = ProResData.DcCodebook, runToCb = ProResData.RunToCb, levelToCb = ProResData.LevelToCb;
        for (int i = 1; i < n; i++)
        {
            int dc = (_coef[i] - 0x4000) / scale, delta = dc - prevDc, newSign = delta >> 31;
            error += Math.Abs(_coef[i] - 0x4000) % scale;
            delta = (delta ^ sign) - sign;
            int code = delta * 2 ^ delta >> 31;
            bits += CodeLength(dcCodebook[codebook], code);
            codebook = Math.Min(code, 6);
            sign = newSign;
            prevDc = dc;
        }

        int prevRun = 4, prevLevel = 2, last = n - 1;
        ReadOnlySpan<short> levels = _levels.AsSpan(0, n * 64);
        for (int p = n; p < levels.Length; p += 16)
        {
            for (uint mask = NonZero(levels, p); mask != 0; mask &= mask - 1)
            {
                int i = p + BitOperations.TrailingZeroCount(mask);
                int abs = Math.Abs((int)levels[i]), run = i - last - 1;
                last = i;
                bits += CodeLength(runToCb[prevRun], run) + CodeLength(levelToCb[prevLevel], abs - 1) + 1;
                prevRun = Math.Min(run, 15);
                prevLevel = Math.Min(abs, 9);
            }
        }
        return MathUtil.Align(bits, 8);
    }

    // ---------------------------------------------------------------- alpha

    /// <summary>encode_alpha_plane. Returns the number of bytes written.</summary>
    public static int EncodeAlpha(Span<byte> buffer, ReadOnlySpan<ushort> samples, int bits)
    {
        var bw = new BitWriter(buffer);
        int prev = (1 << bits) - 1;
        for (int i = 0; i < samples.Length;)
        {
            int cur = samples[i];
            WriteAlphaDiff(ref bw, cur, prev, bits);
            prev = cur;
            int run = RunLength(samples[(i + 1)..], (ushort)cur);
            i += run + 1;
            if (run == 0) bw.Write(1, 1);
            else if (run < 16) bw.Write(5, (uint)run);
            else bw.Write(16, (uint)run);
        }
        bw.Flush();
        return bw.BytesWritten;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RunLength(ReadOnlySpan<ushort> s, ushort v)
    {
        if (s.IsEmpty || s[0] != v) return 0;
        int n = s.IndexOfAnyExcept(v);
        return n < 0 ? s.Length : n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AlphaDiff(int cur, int prev, int bits, int size)
    {
        int diff = cur - prev & ((1 << bits) - 1);
        return diff >= (1 << bits) - size ? diff - (1 << bits) : diff;
    }

    private static void WriteAlphaDiff(ref BitWriter bw, int cur, int prev, int bits)
    {
        int dbits = bits == 8 ? 4 : 7, size = 1 << (dbits - 1), diff = AlphaDiff(cur, prev, bits, size);
        if (diff < -size || diff > size || diff == 0) bw.Write(bits + 1, 1u << bits | (uint)diff);
        else bw.Write(dbits + 1, (uint)(Math.Abs(diff) - 1) << 1 | (uint)diff >> 31);
    }

    /// <summary>estimate_alpha_plane; a trailing run of zero is not counted, as in C.</summary>
    public static int EstimateAlpha(ReadOnlySpan<ushort> samples, int bits)
    {
        int prev = (1 << bits) - 1, total = 0, dbits = bits == 8 ? 4 : 7, size = 1 << (dbits - 1);
        for (int i = 0; i < samples.Length;)
        {
            int cur = samples[i], diff = AlphaDiff(cur, prev, bits, size);
            total += diff < -size || diff > size || diff == 0 ? bits + 1 : dbits + 1;
            prev = cur;
            int run = RunLength(samples[(i + 1)..], (ushort)cur);
            i += run + 1;
            total += run == 0 ? i < samples.Length ? 1 : 0 : run < 16 ? 4 : 15;
        }
        return total;
    }

    // ---------------------------------------------------------------- forward DCT

    private const int F0298 = 2446, F0390 = 3196, F0541 = 4433, F0765 = 6270, F0899 = 7373, F1175 = 9633, F1501 = 12299,
        F1847 = 15137, F1961 = 16069, F2053 = 16819, F2562 = 20995, F3072 = 25172;

    /// <summary>ff_jpeg_fdct_islow_10 on 8x8 16-bit samples; row-major output.</summary>
    public static void Fdct(ReadOnlySpan<byte> src, int stride, Span<short> block)
    {
        block = block[..64];
        var r0 = Load(src, 0);
        var r1 = Load(src, stride);
        var r2 = Load(src, stride * 2);
        var r3 = Load(src, stride * 3);
        var r4 = Load(src, stride * 4);
        var r5 = Load(src, stride * 5);
        var r6 = Load(src, stride * 6);
        var r7 = Load(src, stride * 7);
        Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Pass(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7, false);
        Transpose(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Pass(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7, true);
        r0.CopyTo(block);
        r1.CopyTo(block[8..]);
        r2.CopyTo(block[16..]);
        r3.CopyTo(block[24..]);
        r4.CopyTo(block[32..]);
        r5.CopyTo(block[40..]);
        r6.CopyTo(block[48..]);
        r7.CopyTo(block[56..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Load(ReadOnlySpan<byte> src, int o) => Vector128.Create(src.Slice(o, 16)).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Widen(Vector128<short> v) =>
        Avx2.IsSupported ? Avx2.ConvertToVector256Int32(v) : Vector256.Create(Vector128.WidenLower(v), Vector128.WidenUpper(v));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Narrow(Vector256<int> v) => Vector128.Narrow(v.GetLower(), v.GetUpper());

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Pass(ref Vector128<short> r0, ref Vector128<short> r1, ref Vector128<short> r2, ref Vector128<short> r3,
        ref Vector128<short> r4, ref Vector128<short> r5, ref Vector128<short> r6, ref Vector128<short> r7, bool columns)
    {
        Vector256<int> x0 = Widen(r0), x1 = Widen(r1), x2 = Widen(r2), x3 = Widen(r3), x4 = Widen(r4), x5 = Widen(r5), x6 = Widen(r6), x7 = Widen(r7);
        var t0 = x0 + x7;
        var t7 = x0 - x7;
        var t1 = x1 + x6;
        var t6 = x1 - x6;
        var t2 = x2 + x5;
        var t5 = x2 - x5;
        var t3 = x3 + x4;
        var t4 = x3 - x4;
        var t10 = t0 + t3;
        var t13 = t0 - t3;
        var t11 = t1 + t2;
        var t12 = t1 - t2;
        if (columns)
        {
            var two = Vector256.Create(2);
            r0 = Narrow((t10 + t11 + two) >> 2);
            r4 = Narrow((t10 - t11 + two) >> 2);
        }
        else
        {
            r0 = Narrow((t10 + t11) << 1);
            r4 = Narrow((t10 - t11) << 1);
        }
        int shift = columns ? 15 : 12;
        var round = Vector256.Create(1 << (shift - 1));
        var z1 = (t12 + t13) * F0541 + round;
        r2 = Narrow((z1 + t13 * F0765) >> shift);
        r6 = Narrow((z1 - t12 * F1847) >> shift);

        var z5 = (t4 + t6 + t5 + t7) * F1175 + round;
        var z3 = z5 - (t4 + t6) * F1961;
        var z4 = z5 - (t5 + t7) * F0390;
        z1 = (t4 + t7) * F0899;
        var z2 = (t5 + t6) * F2562;
        r7 = Narrow((t4 * F0298 - z1 + z3) >> shift);
        r5 = Narrow((t5 * F2053 - z2 + z4) >> shift);
        r3 = Narrow((t6 * F3072 - z2 + z3) >> shift);
        r1 = Narrow((t7 * F1501 - z1 + z4) >> shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ref Vector128<short> r0, ref Vector128<short> r1, ref Vector128<short> r2, ref Vector128<short> r3,
        ref Vector128<short> r4, ref Vector128<short> r5, ref Vector128<short> r6, ref Vector128<short> r7)
    {
        var a0 = Simd.ZipLow(r0, r1).AsInt32();
        var a1 = Simd.ZipHigh(r0, r1).AsInt32();
        var a2 = Simd.ZipLow(r2, r3).AsInt32();
        var a3 = Simd.ZipHigh(r2, r3).AsInt32();
        var a4 = Simd.ZipLow(r4, r5).AsInt32();
        var a5 = Simd.ZipHigh(r4, r5).AsInt32();
        var a6 = Simd.ZipLow(r6, r7).AsInt32();
        var a7 = Simd.ZipHigh(r6, r7).AsInt32();
        var b0 = Simd.ZipLow(a0, a2);
        var b1 = Simd.ZipHigh(a0, a2);
        var b2 = Simd.ZipLow(a1, a3);
        var b3 = Simd.ZipHigh(a1, a3);
        var b4 = Simd.ZipLow(a4, a6);
        var b5 = Simd.ZipHigh(a4, a6);
        var b6 = Simd.ZipLow(a5, a7);
        var b7 = Simd.ZipHigh(a5, a7);
        r0 = Simd.Low64(b0, b4).AsInt16();
        r1 = Simd.High64(b0, b4).AsInt16();
        r2 = Simd.Low64(b1, b5).AsInt16();
        r3 = Simd.High64(b1, b5).AsInt16();
        r4 = Simd.Low64(b2, b6).AsInt16();
        r5 = Simd.High64(b2, b6).AsInt16();
        r6 = Simd.Low64(b3, b7).AsInt16();
        r7 = Simd.High64(b3, b7).AsInt16();
    }

    // ---------------------------------------------------------------- headers

    /// <summary>ff_mov_csp_translate with allow_zero.</summary>
    public static void WriteColour(Span<byte> dst, Frame f)
    {
        int p = f.ColorPrimaries, t = f.ColorTransfer, m = f.ColorSpace;
        dst[0] = (byte)(p is < 0 or > 255 ? 2 : p == 7 ? 6 : p);
        dst[1] = (byte)(t is < 0 or > 255 or 4 or 5 ? 2 : t is 6 or 14 or 15 ? 1 : t);
        dst[2] = (byte)(m is < 0 or > 255 ? 2 : m == 5 ? 6 : m);
    }

    public static int ParseProfile(string? s) => s switch
    {
        null or "auto" => -99, "proxy" => 0, "lt" => 1, "standard" => 2, "hq" => 3, "4444" => 4, "4444xq" => 5,
        _ => int.TryParse(s, out int v) ? v : throw SharpFFException.InvalidArgument($"unknown ProRes profile '{s}'"),
    };

    public static uint Tag(int profile) => Bytes.Tag(profile switch { 0 => "apco", 1 => "apcs", 2 => "apcn", 3 => "apch", 4 => "ap4h", _ => "ap4x" });

    public static void FinishPacket(Packet pkt, Frame f, ReadOnlySpan<byte> data, Rational timeBase)
    {
        pkt.CopyFrom(data);
        pkt.Pts = pkt.Dts = f.Pts;
        pkt.Duration = f.Duration;
        pkt.Flags = PacketFlags.Key;
        pkt.TimeBase = timeBase;
    }
}
