// Horizontal scaling (hscale.c / swscale.c) and range conversion.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.SwScale;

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
    // 4 taps and 12 or more: per block of 8 outputs, one shuffle and for every pair of taps the 16 coefficients
    private readonly short[]? _columns;
    private readonly byte[] _wordMasks = [];
    private readonly int _wordBlocks;
    // leading outputs that use only the first two of 4 taps (bilinear)
    private readonly int _twoTaps;
    private readonly bool _closeWindows;
    // leading blocks of 8 outputs with all 4 word taps of four outputs in one 16-byte load
    private readonly int _closeWordBlocks;
    // the same for blocks of 16 outputs with one 64-byte load (64 byte samples or 32 word samples)
    private readonly short[]? _wide;
    private readonly byte[] _wideIndex = [];
    private readonly int _wideBlocks, _wideWordBlocks;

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
                if (n == 8) _masks = BuildMasks(f, srcW, dstW / 8, out _maskBlocks);
                _columns = BuildColumns(f, srcW, dstW / 8, out var masks, out int maskBlocks, out _wordMasks, out _wordBlocks);
                if (n != 8) (_masks, _maskBlocks) = (masks, maskBlocks);
                // low bytes of the mask words are at most the offset of a second tap
                _closeWindows = true;
                for (int i = 0; i < maskBlocks * 32; i += 2) _closeWindows &= masks[i] <= 13;
                if (n == 4 && _shuf is not null)
                {
                    while (_closeWordBlocks < _wordBlocks && CloseWords(_wordMasks.AsSpan(_closeWordBlocks * 32, 32))) _closeWordBlocks++;
                    while (_twoTaps < dstW && f.Coeffs[_twoTaps * 4 + 2] == 0 && f.Coeffs[_twoTaps * 4 + 3] == 0) _twoTaps++;
                }
                if (Avx512Vbmi.IsSupported) _wide = BuildWide(f, srcW, dstW / 16, out _wideIndex, out _wideBlocks, out _wideWordBlocks);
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

    /// <summary>For long filters: the same two taps of four consecutive outputs come from one 16-byte load, so no horizontal additions are needed.</summary>
    private static short[]? BuildColumns(SwsFilter f, int srcW, int blocks, out byte[] masks, out int byteBlocks, out byte[] wordMasks, out int wordBlocks)
    {
        int n = f.Size;
        masks = new byte[blocks * 32];
        wordMasks = new byte[blocks * 32];
        var co = new short[blocks * 8 * n];
        byteBlocks = wordBlocks = -1;
        for (int b = 0; b < blocks && (byteBlocks < 0 || wordBlocks < 0); b++)
        {
            var p = f.Pos.AsSpan(b * 8, 8);
            bool bytes = true, words = true;
            for (int k = 0; k < 8; k++)
            {
                int first = p[k & 4], d = p[k] - first;
                bytes &= d is >= 0 and <= 14 && first >= 0 && first + n + 14 <= srcW;
                words &= d is >= 0 and <= 6 && first >= 0 && first + n + 6 <= srcW;
                if (!bytes && !words) break;
                var m = masks.AsSpan(b * 32 + k * 4, 4);
                (m[0], m[1], m[2], m[3]) = ((byte)d, 0x80, (byte)(d + 1), 0x80);
                m = wordMasks.AsSpan(b * 32 + k * 4, 4);
                (m[0], m[1], m[2], m[3]) = ((byte)(2 * d), (byte)(2 * d + 1), (byte)(2 * d + 2), (byte)(2 * d + 3));
                for (int j = 0; j < n; j++) co[b * 8 * n + (j >> 1) * 16 + k * 2 + (j & 1)] = f.Coeffs[(b * 8 + k) * n + j];
            }
            if (byteBlocks < 0 && !bytes) byteBlocks = b;
            if (wordBlocks < 0 && !words) wordBlocks = b;
        }
        if (byteBlocks < 0) byteBlocks = blocks;
        if (wordBlocks < 0) wordBlocks = blocks;
        return byteBlocks + wordBlocks > 0 ? co : null;
    }

    private static short[]? BuildWide(SwsFilter f, int srcW, int blocks, out byte[] index, out int byteBlocks, out int wordBlocks)
    {
        int n = f.Size;
        index = new byte[blocks * 64];
        var co = new short[blocks * 16 * n];
        byteBlocks = wordBlocks = -1;
        for (int b = 0; b < blocks && (byteBlocks < 0 || wordBlocks < 0); b++)
        {
            var p = f.Pos.AsSpan(b * 16, 16);
            int max = 0;
            for (int k = 0; k < 16; k++)
            {
                int d = p[k] - p[0];
                if (d < 0) max = 64;
                max = Math.Max(max, d);
                if (max > 62) break;
                (index[b * 64 + k * 4], index[b * 64 + k * 4 + 2]) = ((byte)d, (byte)(d + 1));
                for (int j = 0; j < n; j++) co[b * 16 * n + (j >> 1) * 32 + k * 2 + (j & 1)] = f.Coeffs[(b * 16 + k) * n + j];
            }
            if (byteBlocks < 0 && (max > 62 || p[0] < 0 || p[0] + n + 62 > srcW)) byteBlocks = b;
            if (wordBlocks < 0 && (max > 30 || p[0] < 0 || p[0] + n + 30 > srcW)) wordBlocks = b;
        }
        if (byteBlocks < 0) byteBlocks = blocks;
        if (wordBlocks < 0) wordBlocks = blocks;
        return byteBlocks + wordBlocks > 0 ? co : null;
    }

    /// <summary>KernelWide for word samples, which are offset like in LoadWords.</summary>
    private int KernelWideWords(ReadOnlySpan<ushort> src, Span<short> dst16, Span<int> dst32, int shift)
    {
        int n = F.Size, i = 0;
        ReadOnlySpan<int> pos = F.Pos;
        bool wide = dst16.IsEmpty;
        var (max, sign, bias, count) = (Vector512.Create((1 << 19) - 1), Vector512.Create((short)-32768), Vector512.Create(1 << 29), Vector128.CreateScalar(shift));
        ReadOnlySpan<byte> index = _wideIndex.AsSpan(0, _wideWordBlocks * 64);
        for (ReadOnlySpan<short> co = _wide; index.Length >= 64; index = index.Slice(64), i += 16)
        {
            var idx = Vector512.Create(index).AsInt16();
            var sum = bias;
            for (var s = src.Slice(pos[i], n + 30); s.Length >= 32; s = s.Slice(2), co = co.Slice(32))
                sum += Avx512BW.MultiplyAddAdjacent(Avx512BW.PermuteVar32x16(Vector512.Create(s).AsInt16(), idx) ^ sign, Vector512.Create(co));
            sum = Avx512F.ShiftRightArithmetic(sum, count);
            if (wide) Vector512.Min(sum, max).CopyTo(dst32.Slice(i));
            else Avx512F.ConvertToVector256Int16WithSaturation(sum).CopyTo(dst16.Slice(i));
        }
        return i;
    }

    private static bool CloseWords(ReadOnlySpan<byte> masks)
    {
        for (int i = 0; i < masks.Length; i += 4)
            if (masks[i] > 8) return false;
        return true;
    }

    /// <summary>KernelWideWords for 4 taps and 15-bit output, 32 outputs per iteration.</summary>
    private int KernelWideWords4(ReadOnlySpan<ushort> src, Span<short> dst, int shift)
    {
        int i = 0, twoTaps = _twoTaps;
        ReadOnlySpan<int> pos = F.Pos.AsSpan(0, _wideWordBlocks * 16 & ~31);
        ReadOnlySpan<byte> index = _wideIndex;
        ReadOnlySpan<short> co = _wide;
        var count = Vector128.CreateScalar(shift);
        for (; i < pos.Length; i += 32)
        {
            var ix = index.Slice(i * 4, 128);
            var c = co.Slice(i * 4, 128);
            bool two = i + 32 <= twoTaps;
            var a = Four(src.Slice(pos[i], 34), Vector512.Create(ix), c, count, two);
            var b = Four(src.Slice(pos[i + 16], 34), Vector512.Create(ix.Slice(64)), c.Slice(64), count, two);
            var r = Avx512BW.PackSignedSaturate(a, b).AsInt64();
            Avx512F.PermuteVar8x64(r, Vector512.Create(0L, 2, 4, 6, 1, 3, 5, 7)).AsInt16().CopyTo(dst.Slice(i));
        }
        return i;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector512<int> Four(ReadOnlySpan<ushort> s, Vector512<byte> index, ReadOnlySpan<short> c, Vector128<int> count, bool two)
        {
            var (idx, sign) = (index.AsInt16(), Vector512.Create((short)-32768));
            var sum = Vector512.Create(1 << 29) + Avx512BW.MultiplyAddAdjacent(Avx512BW.PermuteVar32x16(Vector512.Create(s).AsInt16(), idx) ^ sign, Vector512.Create(c));
            if (!two) sum += Avx512BW.MultiplyAddAdjacent(Avx512BW.PermuteVar32x16(Vector512.Create(s.Slice(2)).AsInt16(), idx) ^ sign, Vector512.Create(c.Slice(32)));
            return Avx512F.ShiftRightArithmetic(sum, count);
        }
    }

    /// <summary>KernelColumnsWords for 4 taps and 15-bit output, 16 outputs per iteration, starting at a multiple of 16.</summary>
    private int KernelColumnsWords4(ReadOnlySpan<ushort> src, Span<short> dst, int shift, int first)
    {
        int i = first, twoTaps = _twoTaps, w = _closeWordBlocks * 8 & ~15;
        ReadOnlySpan<int> pos = F.Pos;
        ReadOnlySpan<byte> masks = _wordMasks;
        ReadOnlySpan<short> co = _columns;
        var count = Vector128.CreateScalar(shift);
        for (; i < w; i += 16)
        {
            var p = pos.Slice(i, 16);
            var m = masks.Slice(i * 4, 64);
            var c = co.Slice(i * 4, 64);
            bool two = i + 16 <= twoTaps;
            var a = Four(src.Slice(p[0], 8), src.Slice(p[4], 8), Vector256.Create(m), c, count, two);
            var b = Four(src.Slice(p[8], 8), src.Slice(p[12], 8), Vector256.Create(m.Slice(32)), c.Slice(32), count, two);
            Avx2.Permute4x64(Avx2.PackSignedSaturate(a, b).AsInt64(), 0xD8).AsInt16().CopyTo(dst.Slice(i));
        }
        return i;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Four(ReadOnlySpan<ushort> lo, ReadOnlySpan<ushort> hi, Vector256<byte> mask, ReadOnlySpan<short> c, Vector128<int> count, bool two)
        {
            var v = (Vector256.Create(Vector128.Create(lo), Vector128.Create(hi)) ^ Vector256.Create((ushort)0x8000)).AsByte();
            var sum = Vector256.Create(1 << 29) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, mask).AsInt16(), Vector256.Create(c));
            if (!two) sum += Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, mask + Vector256.Create((byte)4)).AsInt16(), Vector256.Create(c.Slice(16)));
            return Avx2.ShiftRightArithmetic(sum, count);
        }
    }

    private int KernelWide(ReadOnlySpan<byte> src, Span<short> dst16, Span<int> dst32, int shift)
    {
        int n = F.Size, i = 0;
        ReadOnlySpan<int> pos = F.Pos;
        bool wide = dst16.IsEmpty;
        var (max, low, count) = (Vector512.Create((1 << 19) - 1), Vector512.Create((short)0xFF), Vector128.CreateScalar(shift));
        ReadOnlySpan<byte> index = _wideIndex.AsSpan(0, _wideBlocks * 64);
        for (ReadOnlySpan<short> co = _wide; index.Length >= 64; index = index.Slice(64), i += 16)
        {
            var idx = Vector512.Create(index);
            var sum = Vector512<int>.Zero;
            for (var s = src.Slice(pos[i], n + 62); s.Length >= 64; s = s.Slice(2), co = co.Slice(32))
                sum += Avx512BW.MultiplyAddAdjacent(Avx512Vbmi.PermuteVar64x8(Vector512.Create(s), idx).AsInt16() & low, Vector512.Create(co));
            sum = Avx512F.ShiftRightArithmetic(sum, count);
            if (wide) Vector512.Min(sum, max).CopyTo(dst32.Slice(i));
            else Avx512F.ConvertToVector256Int16WithSaturation(sum).CopyTo(dst16.Slice(i));
        }
        return i;
    }

    /// <summary>KernelWide for the usual 4 taps and 15-bit output, 32 outputs per iteration.</summary>
    private int KernelWide4(ReadOnlySpan<byte> src, Span<short> dst)
    {
        int i = 0, twoTaps = _twoTaps;
        ReadOnlySpan<int> pos = F.Pos.AsSpan(0, _wideBlocks * 16);
        ReadOnlySpan<byte> index = _wideIndex;
        ReadOnlySpan<short> co = _wide;
        var low = Vector512.Create((short)0xFF);
        for (; i + 16 < pos.Length; i += 32)
        {
            var ix = index.Slice(i * 4, 128);
            var c = co.Slice(i * 4, 128);
            bool two = i + 32 <= twoTaps;
            var a = Four(src.Slice(pos[i], 66), Vector512.Create(ix), c, low, two);
            var b = Four(src.Slice(pos[i + 16], 66), Vector512.Create(ix.Slice(64)), c.Slice(64), low, two);
            var r = Avx512BW.PackSignedSaturate(a, b).AsInt64();
            Avx512F.PermuteVar8x64(r, Vector512.Create(0L, 2, 4, 6, 1, 3, 5, 7)).AsInt16().CopyTo(dst.Slice(i));
        }
        if (i < pos.Length)
        {
            var a = Four(src.Slice(pos[i], 66), Vector512.Create(index.Slice(i * 4, 64)), co.Slice(i * 4, 64), low, false);
            Avx512F.ConvertToVector256Int16WithSaturation(a).CopyTo(dst.Slice(i));
            i += 16;
        }
        return i;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector512<int> Four(ReadOnlySpan<byte> s, Vector512<byte> idx, ReadOnlySpan<short> c, Vector512<short> low, bool two)
        {
            var sum = Avx512BW.MultiplyAddAdjacent(Avx512Vbmi.PermuteVar64x8(Vector512.Create(s), idx).AsInt16() & low, Vector512.Create(c));
            if (!two) sum += Avx512BW.MultiplyAddAdjacent(Avx512Vbmi.PermuteVar64x8(Vector512.Create(s.Slice(2)), idx).AsInt16() & low, Vector512.Create(c.Slice(32)));
            return sum >> 7;
        }
    }

    private readonly struct Two;
    private readonly struct Four;

    /// <summary>KernelColumns for 4 taps and 15-bit output, 16 outputs per iteration.</summary>
    private int KernelColumns4(ReadOnlySpan<byte> src, Span<short> dst)
    {
        int w = Math.Min(_blocks, _maskBlocks) * 8 & ~15, two = Math.Min(w, _twoTaps & ~15);
        Columns4<Two>(src, dst, 0, two);
        Columns4<Four>(src, dst, two, w);
        return w;
    }

    private void Columns4<TTaps>(ReadOnlySpan<byte> src, Span<short> dst, int first, int end) where TTaps : struct
    {
        // every span shrinks: with indices the loop runs out of registers
        ReadOnlySpan<int> pos = F.Pos.AsSpan(first, end - first);
        ReadOnlySpan<byte> masks = _masks.AsSpan(first * 4);
        ReadOnlySpan<short> co = _columns.AsSpan(first * 4);
        dst = dst[first..];
        while (pos.Length >= 16 && masks.Length >= 64 && co.Length >= 64 && dst.Length >= 16)
        {
            var a = Sum(src.Slice(pos[0], 16), src.Slice(pos[4], 16), Vector256.Create(masks), co);
            var b = Sum(src.Slice(pos[8], 16), src.Slice(pos[12], 16), Vector256.Create(masks[32..]), co[32..]);
            Avx2.Permute4x64(Avx2.PackSignedSaturate(a, b).AsInt64(), 0xD8).AsInt16().CopyTo(dst);
            pos = pos[16..];
            masks = masks[64..];
            co = co[64..];
            dst = dst[16..];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Sum(ReadOnlySpan<byte> lo, ReadOnlySpan<byte> hi, Vector256<byte> mask, ReadOnlySpan<short> c)
        {
            var v = Vector256.Create(Vector128.Create(lo), Vector128.Create(hi));
            var sum = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, mask).AsInt16(), Vector256.Create(c));
            // the masks of taps 2 and 3 follow by addition; the zeroing bytes stay above 0x7F
            if (typeof(TTaps) == typeof(Four))
                sum += Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, mask + Vector256.Create((byte)2)).AsInt16(), Vector256.Create(c[16..]));
            return sum >> 7;
        }
    }

    /// <summary>KernelColumns for word samples, which are offset like in LoadWords. Returns the number of outputs done, at least <paramref name="first"/>.</summary>
    private int KernelColumnsWords(ReadOnlySpan<ushort> src, Span<short> dst16, Span<int> dst32, int shift, int first)
    {
        int n = F.Size, w = _wordBlocks * 8;
        if (_columns is null || first >= w) return first;
        ReadOnlySpan<short> co = _columns.AsSpan(first * n);
        ReadOnlySpan<byte> masks = _wordMasks;
        ReadOnlySpan<int> pos = F.Pos;
        bool wide = dst16.IsEmpty;
        var (max, sign, bias, count) = (Vector256.Create((1 << 19) - 1), Vector256.Create((short)-32768), Vector256.Create(1 << 29), Vector128.CreateScalar(shift));
        for (int i = first; i < w; i += 8)
        {
            var mask = Vector256.Create(masks.Slice(i * 4, 32));
            ReadOnlySpan<ushort> lo = src.Slice(pos[i], n + 6), hi = src.Slice(pos[i + 4], n + 6);
            var sum = bias;
            for (int j = 0; j <= lo.Length - 8 && j <= hi.Length - 8; j += 2)
            {
                var v = Vector256.Create(Vector128.Create(lo.Slice(j, 8)), Vector128.Create(hi.Slice(j, 8))).AsInt16() ^ sign;
                sum += Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v.AsByte(), mask).AsInt16(), Vector256.Create(co));
                co = co.Slice(16);
            }
            sum = Avx2.ShiftRightArithmetic(sum, count);
            if (wide) Vector256.Min(sum, max).CopyTo(dst32.Slice(i));
            else Sse2.PackSignedSaturate(sum.GetLower(), sum.GetUpper()).CopyTo(dst16.Slice(i));
        }
        return w;
    }

    private void KernelColumns(ReadOnlySpan<byte> src, Span<short> dst16, Span<int> dst32, int shift, int first)
    {
        int n = F.Size;
        if (first >= _maskBlocks * 8) return;
        ReadOnlySpan<short> co = _columns.AsSpan(first * n);
        ReadOnlySpan<byte> masks = _masks;
        ReadOnlySpan<int> pos = F.Pos;
        bool wide = dst16.IsEmpty;
        var max = Vector256.Create((1 << 19) - 1);
        var count = Vector128.CreateScalar(shift);
        for (int i = first; i < _maskBlocks * 8; i += 8)
        {
            var mask = Vector256.Create(masks.Slice(i * 4, 32));
            ReadOnlySpan<byte> lo = src.Slice(pos[i], n + 14), hi = src.Slice(pos[i + 4], n + 14);
            var sum = Vector256<int>.Zero;
            if (_closeWindows)
            {
                // one load has four taps of every output
                var mask2 = mask + Vector256.Create((ushort)2).AsByte();
                for (int j = 0; j <= lo.Length - 18 && j <= hi.Length - 18; j += 4)
                {
                    var v = Vector256.Create(Vector128.Create(lo.Slice(j, 16)), Vector128.Create(hi.Slice(j, 16)));
                    var c = co.Slice(j * 8, 32);
                    sum += Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, mask).AsInt16(), Vector256.Create(c)) +
                        Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, mask2).AsInt16(), Vector256.Create(c.Slice(16)));
                }
            }
            else
            {
                for (int j = 0; j <= lo.Length - 16 && j <= hi.Length - 16; j += 2)
                {
                    var v = Vector256.Create(Vector128.Create(lo.Slice(j, 16)), Vector128.Create(hi.Slice(j, 16)));
                    sum += Avx2.MultiplyAddAdjacent(Avx2.Shuffle(v, mask).AsInt16(), Vector256.Create(co.Slice(j * 8, 16)));
                }
            }
            co = co.Slice(n * 8);
            sum = Avx2.ShiftRightArithmetic(sum, count);
            if (wide) Vector256.Min(sum, max).CopyTo(dst32.Slice(i));
            else Sse2.PackSignedSaturate(sum.GetLower(), sum.GetUpper()).CopyTo(dst16.Slice(i));
        }
    }

    private void KernelMask(ReadOnlySpan<byte> src, Span<short> dst16, Span<int> dst32, int shift, int first)
    {
        if (first >= _maskBlocks * 8) return;
        ReadOnlySpan<short> co = _pairs.AsSpan(first * 8);
        ReadOnlySpan<byte> masks = _masks.AsSpan(first * 16);
        ReadOnlySpan<int> pos = F.Pos;
        bool wide = dst16.IsEmpty;
        var max = Vector256.Create((1 << 19) - 1);
        var count = Vector128.CreateScalar(shift);
        for (int i = first; i < _maskBlocks * 8; i += 8)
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
        if (_shuf is not null)
        {
            if (_wide is not null) i = KernelWide4(src, dst);
            else if (_columns is not null) i = KernelColumns4(src, dst);
            i = Kernel4(src, dst, default, 7, i / 8);
        }
        else if (_pairs is not null)
        {
            if (_wide is not null) i = KernelWide(src, dst, default, 7);
            if (_columns is not null && F.Size != 8) KernelColumns(src, dst, default, 7, i);
            else KernelMask(src, dst, default, 7, i);
            i = Kernel8<byte, LoadBytes>(src, dst, default, 7, Math.Max(_maskBlocks, i / 8), _byteBlocks);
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
        if (_shuf is not null)
        {
            if (_wide is not null) i = KernelWide(src, default, dst, 3);
            if (_columns is not null)
            {
                KernelColumns(src, default, dst, 3, i);
                i = Math.Max(i, _maskBlocks * 8);
            }
            i = Kernel4(src, default, dst, 3, i / 8);
        }
        else if (_pairs is not null)
        {
            if (_wide is not null) i = KernelWide(src, default, dst, 3);
            if (_columns is not null && F.Size != 8) KernelColumns(src, default, dst, 3, i);
            else KernelMask(src, default, dst, 3, i);
            i = Kernel8<byte, LoadBytes>(src, default, dst, 3, Math.Max(_maskBlocks, i / 8), _byteBlocks);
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

    private int Kernel4(ReadOnlySpan<byte> src, Span<short> dst16, Span<int> dst32, int shift, int first)
    {
        ReadOnlySpan<byte> shuf = _shuf;
        ReadOnlySpan<short> co = F.Coeffs;
        ReadOnlySpan<int> pos = F.Pos;
        bool wide = dst16.IsEmpty;
        var max = Vector256.Create((1 << 19) - 1);
        int b = first;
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
        if (_pairs is not null)
        {
            if (_closeWordBlocks > 0)
            {
                if (_wide is not null) i = KernelWideWords4(src, dst, sh);
                i = KernelColumnsWords4(src, dst, sh, i);
            }
            else if (_wide is not null) i = KernelWideWords(src, dst, default, sh);
            i = Kernel8<ushort, LoadWords>(src, dst, default, sh, KernelColumnsWords(src, dst, default, sh, i) / 8, DstW / 8);
        }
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
        if (_pairs is not null) i = Kernel8<ushort, LoadWords>(src, default, dst, sh, KernelColumnsWords(src, default, dst, sh, _wide is null ? 0 : KernelWideWords(src, default, dst, sh)) / 8, DstW / 8);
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
        int i = 0;
        if (Avx2.IsSupported)
        {
            var (vc, vo, vm) = (Vector256.Create((int)coeff), Vector256.Create(offset), Vector256.Create((int)max));
            for (; i <= d.Length - 8; i += 8)
            {
                var v = Vector256.Create<int>(d.Slice(i, 8));
                // the results fit in 32 bits: bits 18 to 49 of the 64-bit sums
                var even = (Avx2.Multiply(v, vc) + vo) >>> 18;
                var odd = (Avx2.Multiply(Avx2.ShiftRightLogical(v.AsInt64(), 32).AsInt32(), vc) + vo) << 14;
                Vector256.Min(Avx2.Blend(even.AsInt32(), odd.AsInt32(), 0xAA), vm).CopyTo(d.Slice(i));
            }
        }
        for (; i < d.Length; i++) d[i] = (int)Math.Min((d[i] * coeff + offset) >> 18, max);
    }
}
