// Port of libavcodec/escape124.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using FFmpeg.Codec.Images;
using FFmpeg.Codec.MpegVideo;
using FFmpeg.Util;

namespace FFmpeg.Codec.MiscVideo;

/// <summary>
/// Eidos Escape 124: RGB555 in super blocks of 8x8 pixels, which change some of their 16 cells of 2x2 pixels. Cells come from three
/// codebooks. Bits are read from the lowest one. A cell is an ulong with four pixels, the upper two in the lower half.
/// </summary>
internal sealed class Escape124Decoder : KeptFrameDecoder
{
    /// <summary>A codebook. After an error it can have a depth without cells; all its cells are black then.</summary>
    private struct Codebook
    {
        public int Depth, Size;
        public ulong[]? Cells;
    }

    private const int EntryBits = 34;

    private readonly Codebook[] _books = new Codebook[3];
    private PtsCorrection _timestamps = new();

    public Escape124Decoder(CodecParameters par, CodecOptions o) : base(par, o) => Par.PixelFormat = PixelFormat.Rgb555le;

    protected override void ResetState() => _timestamps = new();

    protected override void Decode(Packet pkt)
    {
        if (pkt.Size == 0) return;
        int width = Par.Width / 8, count = width * (Par.Height / 8);
        var r = new BitReaderLE(pkt.PaddedData, pkt.Size);
        // The least that a frame takes: the flags, the size and the numbers of skipped blocks.
        if (r.BitsLeft < 64 + count * 23L / 4320) throw FFmpegException.InvalidData("frame too short");
        uint flags = r.Read(32);
        r.Skip(32);
        if ((flags & 0x114) == 0 || (flags & 0x7800000) == 0)
        {
            Repeat(pkt);
            return;
        }
        for (int i = 0; i < 3; i++) if ((flags & 1 << 17 + i) != 0) ReadCodebook(ref r, pkt.PaddedData, i, count);

        var f = NewFrame();
        ImageUtil.GetBuffer(f, Par, Pictures);
        SetTiming(f, pkt);
        DecodeBlocks(ref r, f.Planes[0], width, count, (flags & 1 << 16) != 0);
        Kept.Unref();
        Kept.Ref(f);
        Show(f, pkt);
    }

    /// <summary>The last picture again, with its old timestamp.</summary>
    private void Repeat(Packet pkt)
    {
        if (!Kept.HasBuffers) throw FFmpegException.InvalidData("nothing to repeat");
        var f = NewFrame();
        f.Ref(Kept);
        f.PktDts = pkt.Dts;
        Show(f, pkt);
    }

    private void Show(Frame f, Packet pkt)
    {
        if ((f.Flags & FrameFlags.Discard) != 0)
        {
            Recycle(f);
            return;
        }
        f.BestEffortTimestamp = _timestamps.Guess(f.Pts, pkt.Dts);
        Output(f);
    }

    /// <summary>The header of a codebook and unpack_codebook: 4 bits that select one of two colours for the pixels, and the colours.</summary>
    private void ReadCodebook(ref BitReaderLE r, ReadOnlySpan<byte> data, int index, int blocks)
    {
        int depth, size;
        if (index == 2)
        {
            // This one can end anywhere, not only at a power of 2.
            size = (int)r.Read(20);
            if (size == 0) throw FFmpegException.InvalidData("Invalid codebook size 0.");
            depth = BitOperations.Log2((uint)(size - 1)) + 1;
        }
        else
        {
            depth = (int)r.Read(4);
            // The second codebook has its own cells for every super block.
            size = (index == 0 ? 1 : blocks) << depth;
        }
        if (blocks >= int.MaxValue >> depth) throw FFmpegException.InvalidData("Depth or num_superblocks are too large");
        ref var book = ref _books[index];
        var cells = book.Cells;
        book.Cells = null;
        if ((uint)size >= int.MaxValue / EntryBits || r.BitsLeft < size * EntryBits) throw FFmpegException.InvalidData("codebook does not fit");
        if (cells is null || cells.Length < size) cells = new ulong[BitOperations.RoundUpToPowerOf2((uint)size)];
        Unpack(data[(r.Position >> 3)..], r.Position & 7, cells.AsSpan(0, size));
        r.Skip(size * EntryBits);
        book = new() { Depth = depth, Size = size, Cells = cells };
    }

    private static void Unpack(ReadOnlySpan<byte> src, int bit, Span<ulong> cells)
    {
        foreach (ref ulong cell in cells)
        {
            ulong entry = (src.Length >= 8 ? BinaryPrimitives.ReadUInt64LittleEndian(src) : ReadLast(src)) >> bit;
            ulong first = entry >> 4 & 0x7FFF, second = entry >> 19 & 0x7FFF;
            // A bit of the mask selects the second colour.
            cell = first * 0x0001000100010001 ^ (first ^ second) * Spread[(int)(entry & 15)];
            bit += EntryBits;
            src = src[Math.Min(bit >> 3, src.Length)..];
            bit &= 7;
        }
    }

    private static ulong ReadLast(ReadOnlySpan<byte> src)
    {
        ulong v = 0;
        for (int i = 0; i < src.Length; i++) v |= (ulong)src[i] << 8 * i;
        return v;
    }

    /// <summary>Bit i of the index, in 16 bits each.</summary>
    private static ReadOnlySpan<ulong> Spread =>
    [
        0, 1, 0x10000, 0x10001, 0x100000000, 0x100000001, 0x100010000, 0x100010001,
        0x1000000000000, 0x1000000000001, 0x1000000010000, 0x1000000010001, 0x1000100000000, 0x1000100000001, 0x1000100010000, 0x1000100010001,
    ];

    /// <summary>decode_skip_count: how many blocks stay as they are; -1 at the end of the data.</summary>
    private static int ReadSkip(ref BitReaderLE r)
    {
        if (r.BitsLeft < 1) return -1;
        if (!r.ReadBit()) return 0;
        int v = 1 + (int)r.Read(3);
        if (v != 8) return v;
        v += (int)r.Read(7);
        return v != 8 + 127 ? v : v + (int)r.Read(12);
    }

    private void DecodeBlocks(ref BitReaderLE reader, FramePlane target, int width, int count, bool singles)
    {
        var r = reader;
        int stride = target.Stride, book = 1;
        var dst = target.Buffer!.Span[target.Offset..];
        ReadOnlySpan<byte> old = default;
        int oldStride = 0;
        if (Kept.HasBuffers)
        {
            old = Kept.Planes[0].Buffer!.Span[Kept.Planes[0].Offset..];
            oldStride = Kept.Planes[0].Stride;
        }
        // Where the cells are: in the order of the bits of a mask (quarters of the block), and line by line.
        Span<int> places = stackalloc int[16], quarters = stackalloc int[16];
        for (int i = 0; i < 16; i++) places[i] = (i >> 2) * 2 * stride + (i & 3) * 4;
        for (int i = 0; i < 16; i++) quarters[i] = places[i & 9 | (i & 2) << 1 | (i & 4) >> 1];

        for (int i = 0; i < count; i++)
        {
            int skip = ReadSkip(ref r);
            for (int end = skip < 0 ? count : Math.Min(i + skip, count); i < end;)
            {
                int x = i % width, n = Math.Min(width - x, end - i);
                CopyBlocks(dst[(i / width * 8 * stride + x * 16)..], stride, old, i / width * 8 * oldStride + x * 16, oldStride, n);
                i += n;
            }
            if (i >= count) break;

            int row = i / width * 8, column = (i - i / width * width) * 16;
            var block = dst.Slice(row * stride + column, 7 * stride + 16);
            CopyBlocks(block, stride, old, row * oldStride + column, oldStride, 1);
            uint changed = 0;
            while (r.BitsLeft >= 1 && !r.ReadBit())
            {
                ulong cell = ReadCell(ref r, ref book, i);
                uint mask = r.Read(16);
                changed |= mask;
                for (; mask != 0; mask &= mask - 1) Put(block, stride, quarters[BitOperations.TrailingZeroCount(mask)], cell);
            }
            if (!r.ReadBit())
            {
                // Then every changed cell comes from the stream, except those of the quarters that say which.
                uint inverted = r.Read(4);
                for (int q = 0; q < 16; q += 4, inverted >>= 1) changed ^= ((inverted & 1) != 0 ? 15 : r.Read(4)) << q;
                // from the order of the mask to line by line
                changed = changed & 0xC3C3 | (changed & 0x0C0C) << 2 | (changed & 0x3030) >> 2;
                for (; changed != 0; changed &= changed - 1) Put(block, stride, places[BitOperations.TrailingZeroCount(changed)], ReadCell(ref r, ref book, i));
            }
            else if (singles)
                while (r.BitsLeft >= 1 && !r.ReadBit())
                {
                    ulong cell = ReadCell(ref r, ref book, i);
                    Put(block, stride, places[(int)r.Read(4)], cell);
                }
        }
        reader = r;
    }

    /// <summary>insert_mb_into_sb.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(Span<byte> block, int stride, int place, ulong cell)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(block[place..], (uint)cell);
        BinaryPrimitives.WriteUInt32LittleEndian(block[(place + stride)..], (uint)(cell >> 32));
    }

    /// <summary>decode_macroblock: may change to one of the other codebooks.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ulong ReadCell(ref BitReaderLE r, ref int index, int block)
    {
        if (r.ReadBit()) index = index switch { 0 => r.ReadBit() ? 1 : 2, 1 => r.ReadBit() ? 2 : 0, _ => r.ReadBit() ? 0 : 1 };
        ref var book = ref _books[index];
        uint i = r.Read(book.Depth);
        if (index == 1) i += (uint)block << book.Depth;
        return book.Cells is { } cells && i < (uint)book.Size && i < (uint)cells.Length ? cells[i] : 0;
    }

    /// <summary>copy_superblock for n of them side by side. Without an old picture they are black.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyBlocks(Span<byte> dst, int stride, ReadOnlySpan<byte> old, int offset, int oldStride, int n)
    {
        dst = dst[..(7 * stride + 16 * n)];
        if (old.IsEmpty)
        {
            for (int y = 0; y < 8; y++) dst.Slice(y * stride, 16 * n).Clear();
            return;
        }
        old = old.Slice(offset, 7 * oldStride + 16 * n);
        if (n == 1) for (int y = 0; y < 8; y++) Vector128.Create(old.Slice(y * oldStride, 16)).CopyTo(dst.Slice(y * stride, 16));
        else for (int y = 0; y < 8; y++) old.Slice(y * oldStride, 16 * n).CopyTo(dst[(y * stride)..]);
    }
}
