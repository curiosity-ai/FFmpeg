// Port of libavcodec/tiertexseqv.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.MiscVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Games;

/// <summary>Tiertex SEQ video: 256x128 pixels with a palette, in blocks of 8x8 pixels.</summary>
internal sealed class TiertexSeqDecoder : KeptFrameDecoder
{
    private const int Width = 256, Height = 128;
    /// <summary>The kinds of blocks.</summary>
    private const int Same = 0, Packed = 1, Raw = 2;

    public TiertexSeqDecoder(CodecParameters par, CodecOptions o) : base(par, o) => (Par.PixelFormat, Par.Width, Par.Height) = (PixelFormat.Pal8, Width, Height);

    /// <summary>C keeps the picture.</summary>
    protected override void ResetState() => ResetTimestamps();

    protected override void Decode(Packet pkt)
    {
        if (pkt.Size == 0) return;
        Reget();
        int flags = pkt.Data[0], p = 1;
        if ((flags & 1) != 0)
        {
            var src = Take(pkt.Data, ref p, 3 * 256);
            var palette = Kept.Data(1);
            for (int i = 0; i < 256; i++) BinaryPrimitives.WriteUInt32LittleEndian(palette[(4 * i)..], 0xFF000000 | Color(src[3 * i]) << 16 | Color(src[3 * i + 1]) << 8 | Color(src[3 * i + 2]));
        }
        if ((flags & 2) != 0) DecodeBlocks(pkt.Data, p, Kept.Data(0), Kept.Stride(0));
        OutputKept(pkt);

        static uint Color(byte v) => (byte)(v << 2 | v >> 4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> Take(ReadOnlySpan<byte> src, ref int p, int n)
    {
        if (src.Length - p < n) throw SharpFFException.InvalidData("packet too small");
        p += n;
        return src.Slice(p - n, n);
    }

    private static void DecodeBlocks(ReadOnlySpan<byte> src, int p, Span<byte> dst, int stride)
    {
        // two bits for each block
        var kinds = Take(src, ref p, Width / 8 * (Height / 8) / 4);
        Span<byte> block = stackalloc byte[64];
        for (int i = 0; i < Width / 8 * (Height / 8); i++)
        {
            int kind = kinds[i >> 2] >> 2 * (i & 3) & 3;
            if (kind == Same) continue;
            var to = dst.Slice(i / (Width / 8) * 8 * stride + i % (Width / 8) * 8, 7 * stride + 8);
            if (kind == Raw) Put(Take(src, ref p, 64), to, stride);
            else if (kind == Packed) DecodePacked(src, ref p, to, stride, block);
            else
                // single pixels; the highest bit of the place marks the last one
                while (true)
                {
                    var pixel = Take(src, ref p, 2);
                    to[(pixel[0] >> 3 & 7) * stride + (pixel[0] & 7)] = pixel[1];
                    if ((pixel[0] & 0x80) != 0) break;
                }
        }
    }

    private static void Put(ReadOnlySpan<byte> block, Span<byte> dst, int stride)
    {
        for (int y = 0; y < 8; y++) BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(y * stride, 8), BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(8 * y, 8)));
    }

    /// <summary>seq_decode_op1: runs by line or by column, or up to 127 colours and their numbers.</summary>
    private static void DecodePacked(ReadOnlySpan<byte> src, ref int p, Span<byte> dst, int stride, Span<byte> block)
    {
        int colors = Take(src, ref p, 1)[0];
        if ((colors & 0x80) != 0)
        {
            switch (colors & 3)
            {
                case 1:
                    Unpack(src, ref p, block);
                    Put(block, dst, stride);
                    break;
                case 2:
                    Unpack(src, ref p, block);
                    for (int x = 0; x < 8; x++) for (int y = 0; y < 8; y++) dst[y * stride + x] = block[8 * x + y];
                    break;
            }
            return;
        }
        if (colors == 0) throw SharpFFException.InvalidData("no colors");
        int bits = BitOperations.Log2((uint)(colors - 1)) + 1, start = p;
        Take(src, ref p, colors + 8 * bits);
        // Numbers can be larger than the last colour: C reads what follows, zeros behind the packet.
        int mask = (1 << bits) - 1;
        scoped ReadOnlySpan<byte> table = src[start..];
        var indices = src.Slice(start + colors, 8 * bits);
        Span<byte> padded = stackalloc byte[128];
        if (table.Length <= mask)
        {
            padded.Clear();
            table.CopyTo(padded);
            table = padded;
        }
        for (int y = 0; y < 8; y++, indices = indices[bits..])
        {
            ulong v = 0, line = 0;
            for (int i = 0; i < bits; i++) v |= (ulong)indices[i] << 8 * i;
            for (int x = 0; x < 64; x += 8, v >>= bits) line |= (ulong)table[(int)v & mask] << x;
            BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(y * stride, 8), line);
        }
    }

    /// <summary>seq_unpack_rle_block: first the lengths of all runs, in nibbles. Negative ones repeat a byte.</summary>
    private static void Unpack(ReadOnlySpan<byte> src, ref int p, Span<byte> block)
    {
        Span<sbyte> lengths = stackalloc sbyte[64];
        int count = 0;
        for (int size = 0; count < 64 && size < block.Length; count++)
        {
            int at = p + (count >> 1);
            if (at >= src.Length) throw SharpFFException.InvalidData("packet too small");
            lengths[count] = (sbyte)((src[at] >> 4 * (count & 1) & 15 ^ 8) - 8);
            size += Math.Abs(lengths[count]);
        }
        p += count + 1 >> 1;
        foreach (int length in lengths[..count])
        {
            if (block.IsEmpty) break;
            int n = Math.Min(Math.Abs(length), block.Length);
            if (length < 0) block[..n].Fill(Take(src, ref p, 1)[0]);
            else Take(src, ref p, length)[..n].CopyTo(block);
            block = block[n..];
        }
        if (!block.IsEmpty) throw SharpFFException.InvalidData("incomplete block");
    }
}
