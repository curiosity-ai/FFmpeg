// Port of libavcodec/jpegtables.h, jpegtabs.h, jpegquanttables.c and mjpegdec_common.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.Mjpeg;

internal static class JpegTables
{
    // number of codes per length 1..16
    public static ReadOnlySpan<byte> BitsDcLuma => [0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0];
    public static ReadOnlySpan<byte> BitsDcChroma => [0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0];
    public static ReadOnlySpan<byte> ValDc => [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
    public static ReadOnlySpan<byte> BitsAcLuma => [0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7d];
    public static ReadOnlySpan<byte> BitsAcChroma => [0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 0x77];
    public static ReadOnlySpan<byte> ValAcLuma =>
    [
        0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07, 0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xa1, 0x08,
        0x23, 0x42, 0xb1, 0xc1, 0x15, 0x52, 0xd1, 0xf0, 0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0a, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x25, 0x26, 0x27, 0x28,
        0x29, 0x2a, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59,
        0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
        0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4, 0xb5, 0xb6,
        0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda, 0xe1, 0xe2,
        0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf1, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8, 0xf9, 0xfa,
    ];
    public static ReadOnlySpan<byte> ValAcChroma =>
    [
        0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71, 0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91,
        0xa1, 0xb1, 0xc1, 0x09, 0x23, 0x33, 0x52, 0xf0, 0x15, 0x62, 0x72, 0xd1, 0x0a, 0x16, 0x24, 0x34, 0xe1, 0x25, 0xf1, 0x17, 0x18, 0x19, 0x1a, 0x26,
        0x27, 0x28, 0x29, 0x2a, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58,
        0x59, 0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
        0x88, 0x89, 0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4,
        0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda,
        0xe2, 0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8, 0xf9, 0xfa,
    ];
    public static ReadOnlySpan<byte> ZigZag =>
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    ];
}

/// <summary>
/// One Huffman table of a DHT segment. <see cref="Fast"/> resolves a code together with its extra bits in one lookup:
/// bits 0-7 = bits consumed (0: use the slow path), 8-15 = index increment (AC: run + 1, end of block 64), 16-31 = value.
/// </summary>
internal sealed class JpegHuffman
{
    public const int FastBits = 11, SymBits = 9;
    public readonly int[] Fast = new int[1 << FastBits];
    /// <summary>length &lt;&lt; 8 | symbol for codes up to SymBits, else 0.</summary>
    public readonly ushort[] Symbols = new ushort[1 << SymBits];
    private readonly byte[] _bits = new byte[16], _values = new byte[256];
    private readonly int[] _limit = new int[17], _offset = new int[17]; // per length: first 16-bit aligned code beyond it, value index - code
    private int _count;
    private bool _ac;
    /// <summary>False after a broken DHT segment.</summary>
    public bool Valid { get; private set; }

    public void Build(ReadOnlySpan<byte> bits, ReadOnlySpan<byte> values, bool ac)
    {
        if (Valid && ac == _ac && values.Length == _count && bits.SequenceEqual(_bits) && values.SequenceEqual(_values.AsSpan(0, _count))) return; // typical MJPEG
        Valid = false;
        bits.CopyTo(_bits);
        values.CopyTo(_values);
        (_count, _ac) = (values.Length, ac);
        Array.Clear(Fast);
        Array.Clear(Symbols);
        int code = 0, k = 0; // 16-bit left aligned
        for (int len = 1; len <= 16; len++)
        {
            _offset[len] = k - (code >> (16 - len));
            for (int n = bits[len - 1]; n > 0; n--, k++)
            {
                if (code + (1 << (16 - len)) > 0x10000) throw SharpFFException.InvalidData("Overdetermined VLC tree");
                Fill(code, len, values[k], ac);
                code += 1 << (16 - len);
            }
            _limit[len] = code;
        }
        Valid = true;
    }

    private void Fill(int code, int len, int sym, bool ac)
    {
        if (len <= SymBits) Symbols.AsSpan(code >> (16 - SymBits), 1 << (SymBits - len)).Fill((ushort)(len << 8 | sym));
        int size = ac ? sym & 15 : sym, inc = !ac ? 0 : sym == 0 ? 64 : (sym >> 4) + 1;
        if (len + size > FastBits || size > 16) return;
        int start = code >> (16 - FastBits), step = 1 << (FastBits - len - size);
        for (int v = 0; v < 1 << size; v++)
        {
            int value = size == 0 ? 0 : v < 1 << (size - 1) ? v - (1 << size) + 1 : v;
            Fast.AsSpan(start + v * step, step).Fill(value << 16 | inc << 8 | len + size);
        }
    }

    /// <summary>Symbol of the code at the top of <paramref name="cache"/>, or -1.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int DecodeSlow(ulong cache, out int length)
    {
        int c = (int)(cache >> 48);
        for (length = 1; length <= 16; length++)
            if (c < _limit[length]) return _values[(c >> (16 - length)) + _offset[length]];
        length = 0;
        return -1;
    }
}

/// <summary>MSB first reader over the unescaped scan data, which is padded with at least 16 zero bytes.</summary>
internal struct JpegBits
{
    public ulong Cache;
    public int Count;
    private readonly byte[] _buf;
    private int _pos;
    private readonly int _limit, _end;

    public JpegBits(byte[] buf, int length)
    {
        (_buf, _pos, _end, _limit) = (buf, 0, length, length + 8);
        Refill();
    }

    /// <summary>Guarantees 32 valid bits; beyond the end zeros are delivered and BitsLeft stays negative.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Refill()
    {
        if (Count >= 32) return;
        Cache |= (ulong)BinaryPrimitives.ReadUInt32BigEndian(_buf.AsSpan(_pos, 4)) << (32 - Count);
        _pos = Math.Min(_pos + 4, _limit);
        Count += 32;
    }

    public readonly int BitsLeft => (_end - _pos) * 8 + Count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Skip(int n)
    {
        Cache <<= n;
        Count -= n;
    }

    /// <summary>Reads 0 to 16 bits, which must be in the cache.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Take(int n)
    {
        int v = (int)(Cache >> 1 >> (63 - n));
        Skip(n);
        return v;
    }

    /// <summary>get_xbits for n = 1..16.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int TakeSigned(int n)
    {
        int v = Take(n);
        return v < 1 << (n - 1) ? v - (1 << n) + 1 : v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Symbol(JpegHuffman h)
    {
        Refill();
        int e = h.Symbols[(int)(Cache >> (64 - JpegHuffman.SymBits))], len = e >> 8;
        if (len == 0) e = h.DecodeSlow(Cache, out len);
        Skip(len);
        return e < 0 ? -1 : e & 0xFF;
    }

    /// <summary>mjpeg_decode_dc; false for an invalid code.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Dc(JpegHuffman h, out int value)
    {
        Refill();
        int e = h.Fast[(int)(Cache >> (64 - JpegHuffman.FastBits))];
        if (e == 0) return DcSlow(h, out value);
        Skip(e & 0xFF);
        value = e >> 16;
        return true;
    }

    private bool DcSlow(JpegHuffman h, out int value)
    {
        int size = h.DecodeSlow(Cache, out int len);
        value = 0;
        if (size is < 0 or > 16) return false;
        Skip(len);
        value = size == 0 ? 0 : TakeSigned(size);
        return true;
    }
}
