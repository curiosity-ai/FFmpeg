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
    private readonly int _blocks, _byteBlocks;
    // taps padded to multiples of 8: coefficients of outputs k and k + 4 side by side
    private readonly short[]? _pairs;
    private readonly byte[] _masks = [];
    private readonly int _maskBlocks;

    public HFilter(SwsFilter f, int srcW, int dstW)
    {
        F = f;
        SrcW = srcW;
        DstW = dstW;
        Identity = srcW == dstW;
        for (int i = 0; Identity && i < dstW; i++)
        {
            int k = i - f.Pos[i];
            Identity = k >= 0 && k < f.Size && f.Coeffs[i * f.Size + k] == 1 << 14 && f.Coeffs.AsSpan(i * f.Size, f.Size).IndexOfAnyExcept((short)0) == k &&
                f.Coeffs.AsSpan(i * f.Size + k + 1, f.Size - k - 1).IndexOfAnyExcept((short)0) < 0;
        }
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
        if (!Identity && (f.Size & 3) == 0 && Avx2.IsSupported)
        {
            int n = f.Size, m = (n + 7) & ~7, d = 0;
            bool exact = true;
            for (int i = 0; i < dstW && exact; i++)
            {
                int sum = 0;
                foreach (short c in f.Coeffs.AsSpan(i * n, n)) sum += c;
                exact = sum == 1 << 14;
            }
            if (exact)
            {
                var pairs = new short[dstW / 8 * 8 * m];
                Span<short> tap = stackalloc short[8];
                for (int b = 0; b < dstW / 8; b++)
                {
                    for (int j = 0; j < m; j += 8)
                    {
                        for (int k = 0; k < 8; k++, d += 8)
                        {
                            tap.Clear();
                            f.Coeffs.AsSpan((b * 8 + (k >> 1) + (k & 1) * 4) * n + j, Math.Min(8, n - j)).CopyTo(tap);
                            tap.CopyTo(pairs.AsSpan(d));
                        }
                    }
                }
                _pairs = pairs;
                // byte rows may end right after the picture: stop before any 8-byte load would cross it
                for (_byteBlocks = 0; _byteBlocks < dstW / 8; _byteBlocks++)
                    if (f.Pos.AsSpan(_byteBlocks * 8, 8).IndexOfAnyExceptInRange(0, srcW - m) >= 0) break;
                if (m == 8 && _shuf is null) _masks = BuildMasks(f, srcW, dstW / 8, out _maskBlocks);
            }
        }
    }

    /// <summary>For 8 taps: when the windows of four consecutive outputs fit in 16 bytes, one load serves all of them.</summary>
    private static byte[] BuildMasks(SwsFilter f, int srcW, int blocks, out int count)
    {
        var masks = new byte[blocks * 128];
        for (count = 0; count < blocks; count++)
        {
            for (int h = 0; h < 2; h++)
            {
                var p = f.Pos.AsSpan(count * 8 + h * 4, 4);
                if (p[0] < 0 || p[0] + 16 > srcW) return masks;
                for (int k = 0; k < 4; k++)
                {
                    int d = p[k] - p[0];
                    if (d < 0 || d + 8 > 16) return masks;
                    for (int t = 0; t < 8; t++)
                    {
                        masks[count * 128 + k * 32 + h * 16 + 2 * t] = (byte)(d + t);
                        masks[count * 128 + k * 32 + h * 16 + 2 * t + 1] = 0x80;
                    }
                }
            }
        }
        return masks;
    }

    private void KernelMask(ReadOnlySpan<byte> src, Span<short> dst16, Span<int> dst32, int shift)
    {
        ReadOnlySpan<short> co = _pairs;
        ReadOnlySpan<byte> masks = _masks;
        ReadOnlySpan<int> pos = F.Pos;
        bool wide = dst16.IsEmpty;
        var max = Vector256.Create((1 << 19) - 1);
        var count = Vector128.CreateScalar(shift);
        for (int i = 0; i < _maskBlocks * 8; i += 8)
        {
            var v = Vector256.Create(Vector128.Create(src.Slice(pos[i], 16)), Vector128.Create(src.Slice(pos[i + 4], 16)));
            var m = masks.Slice(0, 128);
            var k = co.Slice(0, 64);
            masks = masks.Slice(128);
            co = co.Slice(64);
            var a = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, Vector256.Create(m)).AsInt16(), Vector256.Create(k));
            var b = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, Vector256.Create(m.Slice(32))).AsInt16(), Vector256.Create(k.Slice(16)));
            var c = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, Vector256.Create(m.Slice(64))).AsInt16(), Vector256.Create(k.Slice(32)));
            var d = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, Vector256.Create(m.Slice(96))).AsInt16(), Vector256.Create(k.Slice(48)));
            var r = Avx2.ShiftRightArithmetic(Avx2.HorizontalAdd(Avx2.HorizontalAdd(a, b), Avx2.HorizontalAdd(c, d)), count);
            if (wide) Vector256.Min(r, max).CopyTo(dst32.Slice(i));
            else Sse2.PackSignedSaturate(r.GetLower(), r.GetUpper()).CopyTo(dst16.Slice(i));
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
        else if (_pairs is not null)
        {
            KernelMask(src, dst, default, 7);
            i = Kernel8<byte, LoadBytes>(src, dst, default, 7, _maskBlocks, _byteBlocks);
        }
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
            int k = 0;
            for (; k <= w - 16; k += 16)
            {
                var v = Vector256.WidenLower(Vector256.Create(Vector128.Create(src.Slice(k, 16)), Vector128<byte>.Zero));
                (Vector256.WidenLower(v) << 11).AsInt32().CopyTo(dst.Slice(k));
                (Vector256.WidenUpper(v) << 11).AsInt32().CopyTo(dst.Slice(k + 8));
            }
            for (; k < w; k++) dst[k] = src[k] << 11;
            return;
        }
        int i = 0;
        if (_shuf is not null) i = Kernel4(src, default, dst, 3);
        else if (_pairs is not null)
        {
            KernelMask(src, default, dst, 3);
            i = Kernel8<byte, LoadBytes>(src, default, dst, 3, _maskBlocks, _byteBlocks);
        }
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

    private interface ILoad<T>
    {
        static abstract int Bias { get; }
        static abstract Vector256<short> Load(ReadOnlySpan<T> a, ReadOnlySpan<T> b);
    }

    private readonly struct LoadBytes : ILoad<byte>
    {
        public static int Bias => 0;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<short> Load(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) =>
            Avx2.ConvertToVector256Int16(Vector128.Create(BinaryPrimitives.ReadInt64LittleEndian(a), BinaryPrimitives.ReadInt64LittleEndian(b)).AsByte());
    }

    /// <summary>Unsigned samples are offset by -32768; the coefficients sum to 1 &lt;&lt; 14, so the correction is constant.</summary>
    private readonly struct LoadWords : ILoad<ushort>
    {
        public static int Bias => 1 << 29;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<short> Load(ReadOnlySpan<ushort> a, ReadOnlySpan<ushort> b) =>
            Vector256.Create(Vector128.Create(a.Slice(0, 8)), Vector128.Create(b.Slice(0, 8))).AsInt16() ^ Vector256.Create((short)-32768);
    }

    /// <summary>Eight outputs per iteration; the taps are padded to a multiple of eight. Word sources are padded buffers.</summary>
    private int Kernel8<T, TLoad>(ReadOnlySpan<T> src, Span<short> dst16, Span<int> dst32, int shift, int first, int blocks) where TLoad : struct, ILoad<T>
    {
        int n = (F.Size + 7) & ~7, w = blocks * 8;
        ReadOnlySpan<short> co = _pairs.AsSpan(first * 8 * n);
        ReadOnlySpan<int> pos = F.Pos;
        bool wide = dst16.IsEmpty;
        var max = Vector256.Create((1 << 19) - 1);
        var bias = Vector256.Create(TLoad.Bias);
        for (int i = first * 8; i < w; i += 8)
        {
            var p = pos.Slice(i, 8);
            Vector256<int> a = default, b = default, c = default, d = default;
            for (int j = 0; j < n; j += 8)
            {
                var k = co.Slice(0, 64);
                co = co.Slice(64);
                a += Avx2.MultiplyAddAdjacent(TLoad.Load(src.Slice(p[0] + j), src.Slice(p[4] + j)), Vector256.Create(k));
                b += Avx2.MultiplyAddAdjacent(TLoad.Load(src.Slice(p[1] + j), src.Slice(p[5] + j)), Vector256.Create(k.Slice(16)));
                c += Avx2.MultiplyAddAdjacent(TLoad.Load(src.Slice(p[2] + j), src.Slice(p[6] + j)), Vector256.Create(k.Slice(32)));
                d += Avx2.MultiplyAddAdjacent(TLoad.Load(src.Slice(p[3] + j), src.Slice(p[7] + j)), Vector256.Create(k.Slice(48)));
            }
            var r = Avx2.HorizontalAdd(Avx2.HorizontalAdd(a, b), Avx2.HorizontalAdd(c, d)) + bias;
            r = Avx2.ShiftRightArithmetic(r, Vector128.CreateScalar(shift));
            if (wide) Vector256.Min(r, max).CopyTo(dst32.Slice(i));
            else Sse2.PackSignedSaturate(r.GetLower(), r.GetUpper()).CopyTo(dst16.Slice(i));
        }
        return Math.Max(w, first * 8);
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
            r = Shift.A(r, shift);
            if (wide) Vector256.Min(r, max).CopyTo(dst32.Slice(i));
            else Sse2.PackSignedSaturate(r.GetLower(), r.GetUpper()).CopyTo(dst16.Slice(i));
        }
        return b * 8;
    }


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
                var lim = Vector256.Create((ushort)((32767 >> l) + 1));
                var max = Vector256.Create((ushort)32767);
                for (; i <= w - 16; i += 16) Vector256.Min(Shift.L(Vector256.Min(Vector256.Create(src.Slice(i, 16)), lim), l), max).AsInt16().CopyTo(dst.Slice(i));
            }
            for (; i < w; i++) dst[i] = (short)Math.Min((src[i] << 14) >> sh, 32767);
            return;
        }
        if (_pairs is not null) i = Kernel8<ushort, LoadWords>(src, dst, default, sh, 0, DstW / 8);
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
            var cap = Vector256.Create((1 << 19) - 1);
            for (; i <= w - 16; i += 16)
            {
                var (lo, hi) = Vector256.Widen(Vector256.Create(src.Slice(i, 16)));
                Vector256.Min(Shift.A((lo << 14).AsInt32(), sh), cap).CopyTo(dst.Slice(i));
                Vector256.Min(Shift.A((hi << 14).AsInt32(), sh), cap).CopyTo(dst.Slice(i + 8));
            }
            for (; i < w; i++) dst[i] = Math.Min((src[i] << 14) >> sh, (1 << 19) - 1);
            return;
        }
        ReadOnlySpan<short> co = F.Coeffs;
        ReadOnlySpan<int> pos = F.Pos;
        if (_pairs is not null) i = Kernel8<ushort, LoadWords>(src, default, dst, sh, 0, DstW / 8);
        for (; i < w; i++)
        {
            int val = 0;
            var s = src.Slice(pos[i], n);
            var c = co.Slice(i * n, n);
            for (int j = 0; j < s.Length; j++) val += s[j] * c[j];
            dst[i] = Math.Min(val >> sh, (1 << 19) - 1);
        }
    }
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
