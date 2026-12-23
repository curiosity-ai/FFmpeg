// Horizontal scaling (hscale.c / swscale.c) and range conversion.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Util;

namespace FFmpeg.SwScale;

/// <summary>A horizontal filter with the data layout needed by the vector kernels.</summary>
internal sealed class HFilter
{
    public readonly SwsFilter F;
    public readonly int DstW, SrcW;
    public readonly bool Identity;
    // 4 and 8 tap byte sources: per block of 8 outputs, two 16-byte loads and a shuffle
    private readonly byte[]? _shuf;
    private readonly int _blocks;

    public HFilter(SwsFilter f, int srcW, int dstW)
    {
        F = f;
        SrcW = srcW;
        DstW = dstW;
        Identity = f.Size == 1;
        for (int i = 0; Identity && i < dstW; i++) Identity = f.Pos[i] == i && f.Coeffs[i] == 1 << 14;
        if (!Identity && f.Size == 4 && Avx2.IsSupported)
        {
            // leading blocks whose two groups of four outputs each fit in one 16-byte load
            var shuf = new byte[dstW / 8 * 32];
            int b = 0;
            for (; b < dstW / 8; b++)
            {
                bool ok = true;
                for (int h = 0; h < 2 && ok; h++)
                {
                    int i0 = b * 8 + h * 4, p0 = f.Pos[i0];
                    if (p0 + 16 > srcW) { ok = false; break; }
                    for (int k = 0; k < 4; k++)
                    {
                        int d = f.Pos[i0 + k] - p0;
                        if (d < 0 || d + 3 > 15) { ok = false; break; }
                        for (int t = 0; t < 4; t++) shuf[b * 32 + h * 16 + k * 4 + t] = (byte)(d + t);
                    }
                }
                if (!ok) break;
            }
            _blocks = b;
            if (b > 0) _shuf = shuf;
        }
    }

    // ----- 8-bit sources -----

    public void Scale8To15(ReadOnlySpan<byte> src, Span<short> dst)
    {
        int w = DstW;
        if (Identity)
        {
            int k = 0;
            for (; k <= w - 32; k += 32)
            {
                var (lo, hi) = Vector256.Widen(Vector256.Create(src.Slice(k, 32)));
                (lo << 7).AsInt16().CopyTo(dst.Slice(k));
                (hi << 7).AsInt16().CopyTo(dst.Slice(k + 16));
            }
            for (; k < w; k++) dst[k] = (short)(src[k] << 7);
            return;
        }
        int i = 0, n = F.Size;
        ReadOnlySpan<short> co = F.Coeffs;
        ReadOnlySpan<int> pos = F.Pos;
        if (_shuf is not null) i = Kernel4(src, dst, default, 7);
        else if (Avx2.IsSupported && n >= 4 && (n & 3) == 0) i = KernelN(src, dst, default, 7);
        for (; i < w; i++)
        {
            int val = 0;
            var s = src.Slice(pos[i], n);
            var c = co.Slice(i * n, n);
            for (int j = 0; j < s.Length; j++) val += s[j] * c[j];
            dst[i] = (short)Math.Min(val >> 7, (1 << 15) - 1);
        }
    }

    public void Scale8To19(ReadOnlySpan<byte> src, Span<int> dst)
    {
        int w = DstW, n = F.Size;
        if (Identity)
        {
            for (int k = 0; k < w; k++) dst[k] = src[k] << 11;
            return;
        }
        int i = 0;
        if (_shuf is not null) i = Kernel4(src, default, dst, 3);
        else if (Avx2.IsSupported && n >= 4 && (n & 3) == 0) i = KernelN(src, default, dst, 3);
        ReadOnlySpan<short> co = F.Coeffs;
        ReadOnlySpan<int> pos = F.Pos;
        for (; i < w; i++)
        {
            int val = 0;
            var s = src.Slice(pos[i], n);
            var c = co.Slice(i * n, n);
            for (int j = 0; j < s.Length; j++) val += s[j] * c[j];
            dst[i] = Math.Min(val >> 3, (1 << 19) - 1);
        }
    }

    private int Kernel4(ReadOnlySpan<byte> src, Span<short> dst16, Span<int> dst32, int shift)
    {
        ReadOnlySpan<byte> shuf = _shuf;
        ReadOnlySpan<short> co = F.Coeffs;
        ReadOnlySpan<int> pos = F.Pos;
        bool wide = dst16.IsEmpty;
        var max = Vector256.Create((1 << 19) - 1);
        int b = 0;
        for (; b < _blocks; b++)
        {
            int i = b * 8;
            var v = Vector256.Create(Vector128.Create(src.Slice(pos[i], 16)), Vector128.Create(src.Slice(pos[i + 4], 16)));
            v = Avx2.Shuffle(v, Vector256.Create(shuf.Slice(b * 32, 32)));
            // v: out0..3 taps | out4..7 taps ; widen to 16 bit
            var a = Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(v.GetLower()), Vector256.Create(co.Slice(i * 4, 16)));
            var c = Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(v.GetUpper()), Vector256.Create(co.Slice(i * 4 + 16, 16)));
            // hadd -> [0 1 4 5 | 2 3 6 7]
            var r = Avx2.Permute4x64(Avx2.HorizontalAdd(a, c).AsInt64(), 0xD8).AsInt32();
            r = Vector256.ShiftRightArithmetic(r, shift);
            if (wide) Vector256.Min(r, max).CopyTo(dst32.Slice(i));
            else Sse2.PackSignedSaturate(r.GetLower(), r.GetUpper()).CopyTo(dst16.Slice(i));
        }
        return b * 8;
    }

    private int KernelN(ReadOnlySpan<byte> src, Span<short> dst16, Span<int> dst32, int shift)
    {
        int n = F.Size, w = DstW & ~3, i = 0;
        ReadOnlySpan<short> co = F.Coeffs;
        ReadOnlySpan<int> pos = F.Pos;
        bool wide = dst16.IsEmpty;
        var max = Vector128.Create((1 << 19) - 1);
        if (n == 4)
        {
            for (; i < w; i += 4)
            {
                var p = pos.Slice(i, 4);
                var x = Vector128.Create(BinaryPrimitives.ReadInt32LittleEndian(src[p[0]..]), BinaryPrimitives.ReadInt32LittleEndian(src[p[1]..]),
                    BinaryPrimitives.ReadInt32LittleEndian(src[p[2]..]), BinaryPrimitives.ReadInt32LittleEndian(src[p[3]..])).AsByte();
                var a = Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(x), Vector256.Create(co.Slice(i * 4, 16)));
                Store(Ssse3.HorizontalAdd(a.GetLower(), a.GetUpper()), dst16, dst32, i, shift, wide, max);
            }
            return i;
        }
        for (; i < w; i += 4)
        {
            var s0 = Vector128<int>.Zero;
            var s1 = s0;
            var s2 = s0;
            var s3 = s0;
            var c = co.Slice(i * n, 4 * n);
            var p = pos.Slice(i, 4);
            var r0 = src.Slice(p[0], n);
            var r1 = src.Slice(p[1], n);
            var r2 = src.Slice(p[2], n);
            var r3 = src.Slice(p[3], n);
            int j = 0;
            for (; j <= n - 8; j += 8)
            {
                s0 += Sse2.MultiplyAddAdjacent(Load8(r0, j), Vector128.Create(c.Slice(j, 8)));
                s1 += Sse2.MultiplyAddAdjacent(Load8(r1, j), Vector128.Create(c.Slice(n + j, 8)));
                s2 += Sse2.MultiplyAddAdjacent(Load8(r2, j), Vector128.Create(c.Slice(2 * n + j, 8)));
                s3 += Sse2.MultiplyAddAdjacent(Load8(r3, j), Vector128.Create(c.Slice(3 * n + j, 8)));
            }
            if (j < n)
            {
                s0 += Sse2.MultiplyAddAdjacent(Load4(r0, j), Vector64.Create(c.Slice(j, 4)).AsInt16().ToVector128());
                s1 += Sse2.MultiplyAddAdjacent(Load4(r1, j), Vector64.Create(c.Slice(n + j, 4)).AsInt16().ToVector128());
                s2 += Sse2.MultiplyAddAdjacent(Load4(r2, j), Vector64.Create(c.Slice(2 * n + j, 4)).AsInt16().ToVector128());
                s3 += Sse2.MultiplyAddAdjacent(Load4(r3, j), Vector64.Create(c.Slice(3 * n + j, 4)).AsInt16().ToVector128());
            }
            Store(Ssse3.HorizontalAdd(Ssse3.HorizontalAdd(s0, s1), Ssse3.HorizontalAdd(s2, s3)), dst16, dst32, i, shift, wide, max);
        }
        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector128<int> r, Span<short> dst16, Span<int> dst32, int i, int shift, bool wide, Vector128<int> max)
    {
        r = Vector128.ShiftRightArithmetic(r, shift);
        if (wide) Vector128.Min(r, max).CopyTo(dst32.Slice(i));
        else Sse2.PackSignedSaturate(r, r).GetLower().CopyTo(dst16.Slice(i));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Load8(ReadOnlySpan<byte> s, int j) =>
        Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadInt64LittleEndian(s.Slice(j, 8))).AsByte()).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Load4(ReadOnlySpan<byte> s, int j) =>
        Vector128.WidenLower(Vector128.CreateScalar(BinaryPrimitives.ReadInt32LittleEndian(s.Slice(j, 4))).AsByte()).AsInt16();

    // ----- 16-bit sources -----

    public void Scale16To15(ReadOnlySpan<ushort> src, Span<short> dst, int sh)
    {
        int w = DstW, n = F.Size, i = 0;
        ReadOnlySpan<short> co = F.Coeffs;
        ReadOnlySpan<int> pos = F.Pos;
        if (Identity)
        {
            // (v << 14) >> sh with sh in 8..15
            if (sh == 15)
            {
                for (; i <= w - 16; i += 16) (Vector256.Create(src.Slice(i, 16)) >>> 1).AsInt16().CopyTo(dst.Slice(i));
            }
            else
            {
                int l = 14 - sh;
                var lim = Vector256.Create((ushort)(32767 >> l));
                var max = Vector256.Create((short)32767);
                for (; i <= w - 16; i += 16)
                {
                    var v = Vector256.Create(src.Slice(i, 16));
                    Vector256.ConditionalSelect(Vector256.GreaterThan(v, lim).AsInt16(), max, (v << l).AsInt16()).CopyTo(dst.Slice(i));
                }
            }
            for (; i < w; i++) dst[i] = (short)Math.Min((src[i] << 14) >> sh, 32767);
            return;
        }
        if (Avx2.IsSupported && (n & 3) == 0) i = Kernel16(src, dst, default, sh);
        for (; i < w; i++)
        {
            int val = 0;
            var s = src.Slice(pos[i], n);
            var c = co.Slice(i * n, n);
            for (int j = 0; j < s.Length; j++) val += s[j] * c[j];
            dst[i] = (short)Math.Min(val >> sh, (1 << 15) - 1);
        }
    }

    public void Scale16To19(ReadOnlySpan<ushort> src, Span<int> dst, int sh)
    {
        int w = DstW, n = F.Size, i = 0;
        if (Identity)
        {
            for (; i < w; i++) dst[i] = Math.Min((src[i] << 14) >> sh, (1 << 19) - 1);
            return;
        }
        ReadOnlySpan<short> co = F.Coeffs;
        ReadOnlySpan<int> pos = F.Pos;
        if (Avx2.IsSupported && (n & 3) == 0) i = Kernel16(src, default, dst, sh);
        for (; i < w; i++)
        {
            int val = 0;
            var s = src.Slice(pos[i], n);
            var c = co.Slice(i * n, n);
            for (int j = 0; j < s.Length; j++) val += s[j] * c[j];
            dst[i] = Math.Min(val >> sh, (1 << 19) - 1);
        }
    }

    private int Kernel16(ReadOnlySpan<ushort> src, Span<short> dst16, Span<int> dst32, int sh)
    {
        // unsigned samples: subtract 32768 and add 32768 * sum(coeffs) back
        int n = F.Size, w = DstW & ~3, i = 0;
        ReadOnlySpan<short> co = F.Coeffs;
        ReadOnlySpan<int> pos = F.Pos;
        bool wide = dst16.IsEmpty;
        var max = Vector128.Create((1 << 19) - 1);
        var bias = Vector128.Create((short)-32768);
        var ones = Vector128.Create((short)1);
        for (; i < w; i += 4)
        {
            Vector128<int> s0 = default, s1 = default, s2 = default, s3 = default;
            var c = co.Slice(i * n, 4 * n);
            var p = pos.Slice(i, 4);
            var r0 = src.Slice(p[0], n);
            var r1 = src.Slice(p[1], n);
            var r2 = src.Slice(p[2], n);
            var r3 = src.Slice(p[3], n);
            int j = 0;
            for (; j <= n - 8; j += 8)
            {
                s0 += Mad(Vector128.Create(r0.Slice(j, 8)).AsInt16(), Vector128.Create(c.Slice(j, 8)), bias, ones);
                s1 += Mad(Vector128.Create(r1.Slice(j, 8)).AsInt16(), Vector128.Create(c.Slice(n + j, 8)), bias, ones);
                s2 += Mad(Vector128.Create(r2.Slice(j, 8)).AsInt16(), Vector128.Create(c.Slice(2 * n + j, 8)), bias, ones);
                s3 += Mad(Vector128.Create(r3.Slice(j, 8)).AsInt16(), Vector128.Create(c.Slice(3 * n + j, 8)), bias, ones);
            }
            if (j < n)
            {
                s0 += Mad(Load4(r0, j), Load4(c, j), bias, ones);
                s1 += Mad(Load4(r1, j), Load4(c, n + j), bias, ones);
                s2 += Mad(Load4(r2, j), Load4(c, 2 * n + j), bias, ones);
                s3 += Mad(Load4(r3, j), Load4(c, 3 * n + j), bias, ones);
            }
            Store(Ssse3.HorizontalAdd(Ssse3.HorizontalAdd(s0, s1), Ssse3.HorizontalAdd(s2, s3)), dst16, dst32, i, sh, wide, max);
        }
        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Load4(ReadOnlySpan<ushort> s, int j) => Vector64.Create(s.Slice(j, 4)).AsInt16().ToVector128();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Load4(ReadOnlySpan<short> s, int j) => Vector64.Create(s.Slice(j, 4)).AsInt16().ToVector128();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Mad(Vector128<short> v, Vector128<short> c, Vector128<short> bias, Vector128<short> ones) =>
        Sse2.MultiplyAddAdjacent(v ^ bias, c) + (Sse2.MultiplyAddAdjacent(c, ones) << 15);
}

/// <summary>ff_sws_init_range_convert.</summary>
internal sealed class RangeConvert
{
    private readonly bool _toJpeg, _hi;
    private readonly uint _lumCoeff, _chrCoeff;
    private readonly long _lumOff, _chrOff;

    public RangeConvert(int dstBpc, bool srcRange)
    {
        int bd = Math.Min(dstBpc, 16), srcBits = bd <= 14 ? 15 : 19, srcShift = srcBits - bd, mult = bd <= 14 ? 14 : 18;
        int mpegMin = 16 << (bd - 8), maxLum = 235 << (bd - 8), maxChr = 240 << (bd - 8), center = 128 << (bd - 8), jpeg = (1 << bd) - 1;
        _hi = bd > 14;
        _toJpeg = !srcRange;
        if (srcRange)
        {
            Solve(0, jpeg, mpegMin, maxLum, jpeg, maxLum, srcShift, mult, out _lumCoeff, out _lumOff);
            Solve(0, jpeg, mpegMin, maxChr, center, center, srcShift, mult, out _chrCoeff, out _chrOff);
        }
        else
        {
            Solve(mpegMin, maxLum, 0, jpeg, maxLum, jpeg, srcShift, mult, out _lumCoeff, out _lumOff);
            Solve(mpegMin, maxChr, 0, jpeg, center, center, srcShift, mult, out _chrCoeff, out _chrOff);
        }
    }

    private static void Solve(int srcMin, int srcMax, int dstMin, int dstMax, int srcRef, int dstRef, int srcShift, int mult, out uint coeff, out long offset)
    {
        ulong srcRange = (ulong)(srcMax - srcMin), dstRange = (ulong)(dstMax - dstMin);
        int total = mult + srcShift;
        coeff = (uint)((((dstRange << total) / srcRange) + (1UL << srcShift) - 1) >> srcShift);
        offset = ((long)dstRef << total) - ((long)srcRef << srcShift) * coeff + (1U << (mult - 1));
    }

    public void Luma(Span<short> d) => Run15(d, (int)_lumCoeff, (int)_lumOff);
    public void Chroma(Span<short> d) => Run15(d, (int)_chrCoeff, (int)_chrOff);
    public void Luma(Span<int> d) => Run19(d, _lumCoeff, _lumOff);
    public void Chroma(Span<int> d) => Run19(d, _chrCoeff, _chrOff);

    private void Run15(Span<short> d, int coeff, int offset)
    {
        int i = 0;
        int max = _toJpeg ? 32767 : int.MaxValue;
        if (Avx2.IsSupported)
        {
            var vc = Vector256.Create(coeff);
            var vo = Vector256.Create(offset);
            for (; i <= d.Length - 16; i += 16)
            {
                var a = (Avx2.ConvertToVector256Int32(Vector128.Create<short>(d.Slice(i, 8))) * vc + vo) >> 14;
                var b = (Avx2.ConvertToVector256Int32(Vector128.Create<short>(d.Slice(i + 8, 8))) * vc + vo) >> 14;
                Avx2.Permute4x64(Avx2.PackSignedSaturate(a, b).AsInt64(), 0xD8).AsInt16().CopyTo(d.Slice(i));
            }
        }
        for (; i < d.Length; i++) d[i] = (short)Math.Min((d[i] * coeff + offset) >> 14, max);
    }

    private void Run19(Span<int> d, long coeff, long offset)
    {
        long max = _toJpeg ? (1 << 19) - 1 : int.MaxValue;
        for (int i = 0; i < d.Length; i++) d[i] = (int)Math.Min((d[i] * coeff + offset) >> 18, max);
    }
}
