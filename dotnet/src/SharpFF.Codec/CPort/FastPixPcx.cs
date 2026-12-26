// Port of loops of libavcodec/aliaspixdec.c and pcx.c (LGPL-2.1-or-later).
// Hand-written replacements of the machine-translated functions (see tools/c2cs/modules_images.py).
using System.Buffers.Binary;

namespace SharpFF.Codec.CPort;

internal partial class AliasPix
{
    /// <summary>n pixels of three bytes, big endian</summary>
    public void fill24(PU8 dst, uint v, int n)
    {
        if (n <= 0) return;
        var d = dst.Bytes(n * 3);
        // bytes of the pixel in memory order, four times
        ulong b = v >> 16 & 255 | v & 0xFF00 | (v & 255) << 16;
        ulong lo = b | b << 24 | b << 48;
        uint hi = (uint)(b >> 16) | (uint)b << 8;
        for (; d.Length >= 12; d = d[12..])
        {
            BinaryPrimitives.WriteUInt64LittleEndian(d, lo);
            BinaryPrimitives.WriteUInt32LittleEndian(d[8..], hi);
        }
        for (; d.Length >= 3; d = d[3..]) { d[0] = (byte)b; d[1] = (byte)(b >> 8); d[2] = (byte)(b >> 16); }
    }
}

internal partial class Pcx
{
    public int pcx_rle_decode(GetByteContext gb, PU8 dst, uint bytes_per_scanline, int compressed)
    {
        int left = bytestream2_get_bytes_left(gb), pos = 0, i = 0;
        if (left < 1) return -1094995529;
        var d = dst.Bytes((int)bytes_per_scanline);
        ReadOnlySpan<byte> s = gb.buffer.Bytes(left);
        if (compressed != 0)
        {
            while (i < d.Length && (uint)pos < (uint)s.Length)
            {
                byte value = s[pos++];
                if (value >= 0xC0 && (uint)pos < (uint)s.Length)
                {
                    int run = value & 0x3F;
                    value = s[pos++];
                    if (d.Length - i >= 64) { d.Slice(i, 64).Fill(value); i += run; continue; }
                    run = Math.Min(run, d.Length - i);
                    d.Slice(i, run).Fill(value);
                    i += run;
                }
                else d[i++] = value;
            }
        }
        else
        {
            pos = i = Math.Min(left, d.Length);
            s[..i].CopyTo(d);
        }
        gb.buffer += pos;
        d[i..].Clear();
        return 0;
    }

    public void join_planes(PU8 dst, PU8 src, int w, int stride)
    {
        ReadOnlySpan<byte> r = src.Bytes(w), g = (src + stride).Bytes(w), b = (src + stride * 2).Bytes(w);
        var d = dst.Bytes(w * 3);
        for (int x = 0; x < r.Length && x < g.Length && x < b.Length && d.Length >= 3; x++, d = d[3..])
            (d[0], d[1], d[2]) = (r[x], g[x], b[x]);
    }
}
