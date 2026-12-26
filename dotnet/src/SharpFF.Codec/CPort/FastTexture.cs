// Port of the RGTC blocks of libavcodec/texturedsp.c and the RLE rows of libavcodec/sgidec.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.CPort;

internal partial class Dsp
{
    /// <summary>The 16 values of an RGTC1 block (rgtc1_block_internal without the store).</summary>
    private static Vector128<byte> Rgtc1(ReadOnlySpan<byte> block, bool sign)
    {
        int r0 = block[0], r1 = block[1];
        if (sign) { r0 ^= 0x80; r1 ^= 0x80; }
        // (k * r0 + (n - k) * r1) / n for all indices at once; the products by 9363 and 13108 >> 16 divide by 7 and 5 exactly in this range.
        Vector128<uint> a, b;
        if (r0 > r1)
        {
            a = (Vector128.Create(7u, 0, 6, 5) * (uint)r0 + Vector128.Create(0u, 7, 1, 2) * (uint)r1) * 9363u >>> 16;
            b = (Vector128.Create(4u, 3, 2, 1) * (uint)r0 + Vector128.Create(3u, 4, 5, 6) * (uint)r1) * 9363u >>> 16;
        }
        else
        {
            a = (Vector128.Create(5u, 0, 4, 3) * (uint)r0 + Vector128.Create(0u, 5, 1, 2) * (uint)r1) * 13108u >>> 16;
            b = ((Vector128.Create(2u, 1, 0, 0) * (uint)r0 + Vector128.Create(3u, 4, 0, 0) * (uint)r1) * 13108u >>> 16) + Vector128.Create(0u, 0, 0, 255);
        }
        var table = Vector128.Narrow(Vector128.Narrow(a, b), default);
        ulong bits = BinaryPrimitives.ReadUInt64LittleEndian(block) >> 16;
        // 16 indices of 3 bits to bytes
        return Vector128.Shuffle(table, Vector128.Create(Spread((uint)bits & 0xFFFFFF), Spread((uint)(bits >> 24) & 0xFFFFFF)).AsByte());

        static ulong Spread(uint v)
        {
            ulong x = (v & 0xFFF) | (ulong)(v >> 12) << 32;
            x = (x | x << 10) & 0x003F003F003F003F;
            return (x | x << 5) & 0x0707070707070707;
        }
    }

    public static void rgtc1_block_internal(PU8 dst, long stride, PU8 block, int sign, int mono, int offset, int pix_size)
    {
        var v = Rgtc1(block.A.AsSpan(block.O, 8), sign != 0);
        for (int y = 0; y < 4; y++)
        {
            uint row = v.AsUInt32()[y];
            Span<byte> d = dst.A.AsSpan(dst.O + y * (int)stride, 4 * pix_size);
            if (mono != 0 && pix_size == 1) BinaryPrimitives.WriteUInt32LittleEndian(d, row);
            else if (mono != 0) for (int x = 0; x < 4; x++) d[x * pix_size + offset] = (byte)(row >> 8 * x);
            else for (int x = 0; x < 4; x++) BinaryPrimitives.WriteUInt32LittleEndian(d[(x * 4)..], (row >> 8 * x & 0xFF) * 0x010101 | 0xFF000000);
        }
    }

    public static void rgtc2_block_internal(PU8 dst, long stride, PU8 block, int sign)
    {
        var red = Rgtc1(block.A.AsSpan(block.O, 8), sign != 0);
        var green = Rgtc1(block.A.AsSpan(block.O + 8, 8), sign != 0);
        for (int y = 0; y < 4; y++)
        {
            var r = Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(red.AsUInt32()[y]).AsByte())).AsInt32();
            var g = Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalar(green.AsUInt32()[y]).AsByte())).AsInt32();
            var d = Vector128.Create(255 * 255) - r * r - g * g;
            d = (d + (d.AsUInt32() >>> 31).AsInt32()) >> 1; // / 2
            var root = Vector128.ConvertToInt32(Vector128.Round(Vector128.Sqrt(Vector128.ConvertToSingle(d))));
            var b = Vector128.ConditionalSelect(Vector128.GreaterThan(d, default), root, Vector128.Create(127));
            (r | g << 8 | b << 16 | Vector128.Create(255 << 24)).AsByte().CopyTo(dst.A.AsSpan(dst.O + y * (int)stride, 16));
        }
    }
}

internal partial class Sgi
{
    public int expand_rle_row8(object logctx, PU8 out_buf, GetByteContext g, uint width)
    {
        ReadOnlySpan<byte> s = g.buffer.A.AsSpan(g.buffer.O, g.buffer_end.O - g.buffer.O);
        Span<byte> d = out_buf.A.AsSpan(out_buf.O, (int)width);
        int p = 0, x = 0;
        while (x < d.Length)
        {
            if (p >= s.Length) return AVERROR_INVALIDDATA;
            int pixel = s[p++], count = pixel & 0x7F;
            if (count == 0) break;
            if (d.Length - x < count) return AVERROR_INVALIDDATA;
            if ((pixel & 0x80) != 0)
            {
                // Bytes after the end are 0.
                int n = Math.Min(count, s.Length - p);
                s.Slice(p, n).CopyTo(d[x..]);
                d.Slice(x + n, count - n).Clear();
                p += n;
            }
            else d.Slice(x, count).Fill(p < s.Length ? s[p++] : (byte)0);
            x += count;
        }
        g.buffer += p;
        return x;
    }

    public int expand_rle_row16(object logctx, PU16 out_buf, GetByteContext g, uint width)
    {
        ReadOnlySpan<byte> s = g.buffer.A.AsSpan(g.buffer.O, g.buffer_end.O - g.buffer.O);
        Span<byte> d = out_buf.A.AsSpan(out_buf.O, (int)width * 2);
        int p = 0, x = 0;
        while (x < d.Length)
        {
            if (s.Length - p < 2) return AVERROR_INVALIDDATA;
            int pixel = BinaryPrimitives.ReadUInt16BigEndian(s[p..]), count = (pixel & 0x7F) * 2;
            p += 2;
            if (count == 0) break;
            if (d.Length - x < count) return AVERROR_INVALIDDATA;
            if ((pixel & 0x80) != 0)
            {
                // A read past the end gives 0 and moves to the end.
                int n = Math.Min(count, s.Length - p & ~1);
                s.Slice(p, n).CopyTo(d[x..]);
                d.Slice(x + n, count - n).Clear();
                p = n < count ? s.Length : p + n;
            }
            else
            {
                ushort v = 0;
                if (s.Length - p >= 2) { v = BinaryPrimitives.ReadUInt16LittleEndian(s[p..]); p += 2; } else p = s.Length;
                for (int i = x; i < x + count; i += 2) BinaryPrimitives.WriteUInt16LittleEndian(d[i..], v);
            }
            x += count;
        }
        g.buffer += p;
        return x / 2;
    }
}
