// Ports of libavcodec/lzw.c and lzwenc.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.Images;

/// <summary>
/// LZW decoder for GIF (LSB first, sub-blocks) and TIFF (MSB first, early change). Instead of suffix/prefix chains every code
/// remembers where its string was produced in the output.
/// </summary>
internal sealed class LzwDecoder
{
    private const int MaxBits = 12;
    private readonly int[] _start = new int[1 << MaxBits];
    private readonly int[] _length = new int[1 << MaxBits];

    /// <summary>Decodes until the output is full, the end code or an invalid code; returns the bytes produced.</summary>
    public int Decode(ReadOnlySpan<byte> src, int codeSize, bool tiff, Span<byte> dst)
    {
        if (codeSize is < 1 or >= MaxBits) throw SharpFFException.InvalidData("LZW init failed");
        int pos = 0, bs = 0, bits = 0, outPos = 0;
        ulong acc = 0;
        int cur = codeSize + 1, clear = 1 << codeSize, end = clear + 1, first = clear + 2, slot = first, top = 1 << cur, extra = tiff ? 1 : 0;
        int prevStart = -1, prevLen = 0;
        int[] starts = _start, lengths = _length;
        while (outPos < dst.Length)
        {
            if (bits < cur)
            {
                if (pos >= src.Length) break;
                if (tiff)
                    do
                    {
                        acc = acc << 8 | (pos < src.Length ? src[pos] : 0u);
                        pos++;
                        bits += 8;
                    } while (bits <= 48 && pos < src.Length || bits < cur);
                else
                    do
                    {
                        if (bs == 0) { bs = pos < src.Length ? src[pos] : 0; pos++; }
                        acc |= (ulong)(pos < src.Length ? src[pos] : 0) << bits;
                        pos++;
                        bits += 8;
                        bs--;
                    } while (bits <= 48 && bs > 0 && pos < src.Length || bits < cur);
            }
            int c;
            if (tiff) c = (int)(acc >> (bits - cur)) & (1 << cur) - 1;
            else { c = (int)acc & (1 << cur) - 1; acc >>= cur; }
            bits -= cur;
            if (c == end) break;
            if (c == clear)
            {
                cur = codeSize + 1;
                slot = first;
                top = 1 << cur;
                prevStart = -1;
                continue;
            }
            if (c > slot || (c == slot && prevStart < 0)) break;
            bool add = slot < top && prevStart >= 0;
            if (add)
            {
                starts[slot] = prevStart;
                lengths[slot] = prevLen + 1;
            }
            int at = outPos;
            if (c < clear)
            {
                dst[outPos++] = (byte)c;
                prevLen = 1;
            }
            else
            {
                if (c == slot && !add) break;
                int from = starts[c], len = lengths[c];
                prevLen = len;
                CopyString(dst, from, outPos, len);
                outPos = Math.Min(outPos + len, dst.Length);
            }
            prevStart = at;
            if (add) slot++;
            if (slot >= top - extra && cur < MaxBits)
            {
                top <<= 1;
                cur++;
            }
        }
        return outPos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyString(Span<byte> dst, int from, int to, int len)
    {
        if (len > dst.Length - to) len = dst.Length - to;
        if (to - from >= 16 && len <= 16 && to + 16 <= dst.Length)
        {
            Vector128.Create(dst.Slice(from, 16)).CopyTo(dst.Slice(to, 16));
            return;
        }
        if (from + len <= to) { dst.Slice(from, len).CopyTo(dst[to..]); return; }
        for (int i = 0; i < len; i++) dst[to + i] = dst[from + i];
    }
}

/// <summary>LZW encoder with 8 bit symbols and at most 12 bit codes, in GIF or TIFF flavour.</summary>
internal sealed class LzwEncoder(bool tiff)
{
    private const int Clear = 256, End = 257, HashBits = 14;
    /// <summary>prefix (12) | suffix (8) | code (12); 0 is free, as codes start at 258.</summary>
    private readonly uint[] _tab = new uint[1 << HashBits];
    private int _last = -1, _bits = 9, _next, _n, _pos;
    private ulong _acc;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Write(Span<byte> dst, int code)
    {
        if (tiff) _acc = _acc << _bits | (uint)code; else _acc |= (ulong)code << _n;
        _n += _bits;
        while (_n >= 8)
        {
            if (tiff) dst[_pos++] = (byte)(_acc >> (_n - 8));
            else { dst[_pos++] = (byte)_acc; _acc >>= 8; }
            _n -= 8;
        }
    }

    private void ClearTable(Span<byte> dst)
    {
        Write(dst, Clear);
        _bits = 9;
        _tab.AsSpan().Clear();
        _next = 258;
    }

    public void Start() => (_last, _bits, _n, _pos, _acc) = (-1, 9, 0, 0, 0);

    /// <summary>Appends the codes for <paramref name="src"/>; dst is the whole output buffer.</summary>
    public void Encode(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        if (src.IsEmpty) return;
        int i = 0, last = _last;
        if (last < 0)
        {
            ClearTable(dst);
            last = src[i++];
        }
        var tab = _tab;
        for (; i < src.Length; i++)
        {
            uint key = (uint)last << 8 | src[i];
            uint h = key * 0x9E3779B1u >> (32 - HashBits), e;
            while ((e = tab[(int)h & tab.Length - 1]) != 0 && e >> 12 != key) h++;
            if (e != 0) { last = (int)(e & 0xFFF); continue; }
            Write(dst, last);
            tab[(int)h & tab.Length - 1] = key << 12 | (uint)_next++;
            if (_next >= (1 << _bits) + (tiff ? 0 : 1)) _bits++;
            last = src[i];
            if (_next >= 4095) ClearTable(dst);
        }
        _last = last;
    }

    /// <summary>Returns the total number of bytes written.</summary>
    public int Finish(Span<byte> dst)
    {
        if (_last >= 0) Write(dst, _last);
        Write(dst, End);
        int n = tiff ? _n : _n + 1;
        if (n > 0) dst[_pos++] = (byte)(tiff ? _acc << (8 - _n) : _acc);
        _last = -1;
        return _pos;
    }
}
