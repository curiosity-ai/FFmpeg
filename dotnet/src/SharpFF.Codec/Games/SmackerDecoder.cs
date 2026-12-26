// Port of the video decoder of libavcodec/smacker.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SharpFF.Codec.MiscVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Games;

/// <summary>
/// Smacker video: blocks of 4x4 pixels with a palette. Four Huffman trees with 16 bit values come with the header of the file; they
/// stay the same, but three leaves of each always have the last three values.
/// </summary>
internal sealed class SmackerDecoder : KeptFrameDecoder
{
    /// <summary>What a block is: SMK_BLK_*, the lowest bits of its type.</summary>
    private const int Mono = 0, Full = 1, Skip = 2;
    private const uint Version4 = 'S' | 'M' << 8 | 'K' << 16 | (uint)'4' << 24;
    /// <summary>What C goes on with after the end of the data where it does not check: AVERROR_INVALIDDATA.</summary>
    private const int EndOfData = -1094995529;

    /// <summary>Two colours by the bits of the map of a block.</summary>
    private readonly SmackerTree _map, _colors;
    /// <summary>Pairs of pixels.</summary>
    private readonly SmackerTree _pixels;
    private readonly SmackerTree _types;

    public SmackerDecoder(CodecParameters par, CodecOptions o) : base(par, o)
    {
        Par.PixelFormat = PixelFormat.Pal8;
        var header = par.ExtraData.AsSpan();
        if (header.Length <= 16) throw SharpFFException.InvalidArgument("Extradata missing!");
        var r = new BitReaderLE(header[16..]);
        _map = SmackerTree.Read(ref r, BinaryPrimitives.ReadUInt32LittleEndian(header));
        _colors = SmackerTree.Read(ref r, BinaryPrimitives.ReadUInt32LittleEndian(header[4..]));
        _pixels = SmackerTree.Read(ref r, BinaryPrimitives.ReadUInt32LittleEndian(header[8..]));
        _types = SmackerTree.Read(ref r, BinaryPrimitives.ReadUInt32LittleEndian(header[12..]));
        if (_map.IsMissing && _colors.IsMissing && _pixels.IsMissing && _types.IsMissing || r.BitsLeft < 0) throw SharpFFException.InvalidData("no trees");
    }

    /// <summary>C keeps the picture.</summary>
    protected override void ResetState() => ResetTimestamps();

    protected override void Decode(Packet pkt)
    {
        const int header = 1 + 3 * 256;
        if (pkt.Size == 0) return;
        if (pkt.Size <= header) throw SharpFFException.InvalidData("packet is too small");
        Reget();
        var data = pkt.Data;
        bool key = (data[0] & 2) != 0;
        Kept.IsKey = key;
        var palette = Kept.Data(1);
        for (int i = 0; i < 256; i++) BinaryPrimitives.WriteUInt32BigEndian(palette[(4 * i)..], (uint)(data[3 * i + 3] << 24 | data[3 * i + 2] << 16 | data[3 * i + 1] << 8 | 255));
        _map.Reset();
        _colors.Reset();
        _pixels.Reset();
        _types.Reset();
        DecodeBlocks(new BitReaderLE(pkt.PaddedData[header..], pkt.Size - header), Kept.Data(0), Kept.Stride(0));
        OutputKept(pkt, key, key ? PictureType.I : PictureType.P);
    }

    /// <summary>Lengths of runs of blocks.</summary>
    private static int Run(int type)
    {
        int i = type >> 2 & 63;
        return i < 59 ? i + 1 : 128 << i - 59;
    }

    /// <summary>Four bits to four bytes, all bits set where the bit is.</summary>
    private static ReadOnlySpan<uint> Spread =>
    [
        0, 0xFF, 0xFF00, 0xFFFF, 0xFF0000, 0xFF00FF, 0xFFFF00, 0xFFFFFF,
        0xFF000000, 0xFF0000FF, 0xFF00FF00, 0xFF00FFFF, 0xFFFF0000, 0xFFFF00FF, 0xFFFFFF00, 0xFFFFFFFF,
    ];

    private void DecodeBlocks(BitReaderLE r, Span<byte> dst, int stride)
    {
        int width = Par.Width >> 2, blocks = width * (Par.Height >> 2);
        for (int block = 0; block < blocks;)
        {
            int type = _types.Next(ref r, EndOfData);
            if (type < 0) throw SharpFFException.InvalidData("end of data");
            int mode = 0;
            if ((type & 3) == Full && Par.CodecTag == Version4)
            {
                if (r.BitsLeft < 1) throw SharpFFException.InvalidData("end of data");
                mode = r.ReadBit() ? 1 : r.ReadBit() ? 2 : 0;
            }
            int end = Math.Min(block + Run(type), blocks);
            if ((type & 3) == Skip)
            {
                block = end;
                continue;
            }
            while (block < end)
            {
                // the part of the run in this row of blocks
                int row = block / width, x = block - row * width, n = Math.Min(width - x, end - block);
                var line = dst.Slice((row * stride + x) * 4, 3 * stride + 4 * n);
                block += n;
                if ((type & 3) == Mono) DecodeMono(ref r, line, stride);
                else if ((type & 3) != Full) for (int y = 0; y < 4; y++) line.Slice(y * stride, 4 * n).Fill((byte)(type >> 8));
                else if (mode == 0) DecodeFull(ref r, line, stride);
                else DecodeSmall(ref r, line, stride, mode == 1);
            }
        }
    }

    private void DecodeMono(ref BitReaderLE reader, Span<byte> line, int stride)
    {
        var r = reader;
        ReadOnlySpan<uint> spread = Spread;
        for (; line.Length >= 3 * stride + 4; line = line[4..])
        {
            uint colors = (uint)_colors.Next(ref r, EndOfData), map = (uint)_map.Next(ref r, EndOfData);
            uint low = (byte)colors * 0x01010101u, change = low ^ (byte)(colors >> 8) * 0x01010101u;
            Put(line, 0, low ^ change & spread[(int)(map & 15)]);
            Put(line, stride, low ^ change & spread[(int)(map >> 4 & 15)]);
            Put(line, 2 * stride, low ^ change & spread[(int)(map >> 8 & 15)]);
            Put(line, 3 * stride, low ^ change & spread[(int)(map >> 12 & 15)]);
        }
        reader = r;
    }

    private void DecodeFull(ref BitReaderLE reader, Span<byte> line, int stride)
    {
        var r = reader;
        for (; line.Length >= 3 * stride + 4; line = line[4..])
        {
            for (int o = 0; o <= 3 * stride; o += stride)
            {
                uint right = (uint)_pixels.Next(ref r, EndOfData);
                Put(line, o, right << 16 | (ushort)_pixels.Next(ref r, EndOfData));
            }
        }
        reader = r;
    }

    /// <summary>Every line twice, and in one mode every pixel too.</summary>
    private void DecodeSmall(ref BitReaderLE reader, Span<byte> line, int stride, bool doubled)
    {
        var r = reader;
        for (; line.Length >= 3 * stride + 4; line = line[4..])
        {
            for (int o = 0; o <= 2 * stride; o += 2 * stride)
            {
                uint v = (ushort)_pixels.Next(ref r, EndOfData);
                if (doubled) v = (v & 255) * 0x0101 | (v >> 8) * 0x01010000;
                else v = v << 16 | (ushort)_pixels.Next(ref r, EndOfData);
                Put(line, o, v);
                Put(line, o + stride, v);
            }
        }
        reader = r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(Span<byte> d, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(o, 4), v);
}

/// <summary>A Huffman tree of the file header. The values of the last three different codes are also in three leaves of their own.</summary>
internal sealed class SmackerTree
{
    private const int NodeFlag = int.MinValue, ByteBits = 9, MaxDepth = 500, LookupBits = 10, LengthBits = 4;

    /// <summary>
    /// The tree in depth first order: the values of the leaves, and for inner nodes the flag with the number of entries of the branch for 0,
    /// which follows the node.
    /// </summary>
    private readonly int[] _nodes;
    /// <summary>By the next bits: the entry of the tree that they lead to, and how many of them that takes.</summary>
    private readonly int[] _lookup;
    private int _last0, _last1, _last2;

    /// <summary>The file has no such tree: every code takes no bits and is 0.</summary>
    public bool IsMissing { get; }

    private SmackerTree(int[] nodes, bool missing, int last0, int last1, int last2)
    {
        (_nodes, IsMissing, _last0, _last1, _last2) = (nodes, missing, last0, last1, last2);
        _lookup = new int[1 << LookupBits];
        for (int bits = 0; bits < _lookup.Length; bits++)
        {
            int node = 0, n = 0;
            for (; n < LookupBits && nodes[node] < 0; n++) node = Child(nodes, node, (bits >> n & 1) != 0);
            _lookup[bits] = node << LengthBits | n;
        }
    }

    private static int Child(int[] nodes, int node, bool one) => node + 1 + (one ? nodes[node] & ~NodeFlag : 0);

    /// <summary>last_reset.</summary>
    public void Reset() => _nodes[_last0] = _nodes[_last1] = _nodes[_last2] = 0;

    /// <summary>smk_get_code: the next value, or <paramref name="error"/> at the end of the data.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Next(ref BitReaderLE r, int error)
    {
        var nodes = _nodes;
        int e = _lookup[(int)r.Peek(LookupBits)], node = e >> LengthBits;
        r.SkipUnchecked(e & (1 << LengthBits) - 1);
        int v = nodes[node];
        if (v < 0 || r.BitsLeft < 0)
        {
            var copy = r;
            v = Rest(ref copy, e, error);
            r = copy;
            if (v < 0) return v;
        }
        if (v != nodes[_last0]) Remember(v);
        return v;
    }

    /// <summary>The bits of long codes, one by one.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int Rest(ref BitReaderLE r, int entry, int error)
    {
        int node = entry >> LengthBits, v = _nodes[node];
        if (entry == node << LengthBits && v >= 0) return v; // takes no bits, so that it does not matter whether there are any
        for (; v < 0 && r.BitsLeft >= 1; v = _nodes[node]) node = Child(_nodes, node, r.ReadBit());
        if (v >= 0 && r.BitsLeft >= 0) return v;
        r.Seek(r.SizeInBits);
        return error;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Remember(int v)
    {
        var nodes = _nodes;
        nodes[_last2] = nodes[_last1];
        nodes[_last1] = nodes[_last0];
        nodes[_last0] = v;
    }

    /// <summary>One tree of decode_header_trees and smacker_decode_header_tree. <paramref name="size"/>: four times the largest number of nodes.</summary>
    public static SmackerTree Read(ref BitReaderLE r, uint size)
    {
        if (!r.ReadBit()) return new(new int[2], true, 1, 1, 1);
        if (size >= uint.MaxValue >> 4) throw SharpFFException.InvalidData("size too large");
        // The values are made of two bytes with a tree each.
        var low = ByteTree.Read(ref r);
        var high = ByteTree.Read(ref r);
        var builder = new Builder { Nodes = new int[(size + 3 >> 2) + 3], Low = low, High = high };
        for (int i = 0; i < 3; i++) builder.Escapes[i] = (int)r.Read(16);
        builder.Read(ref r, 0);
        r.Skip(1);
        var last = builder.Last;
        for (int i = 0; i < 3; i++) if (last[i] < 0) last[i] = builder.Count++;
        return new(builder.Nodes, false, last[0], last[1], last[2]);
    }

    private sealed class Builder
    {
        public required int[] Nodes;
        public required ByteTree Low, High;
        public readonly int[] Escapes = new int[3], Last = [-1, -1, -1];
        public int Count;

        /// <summary>smacker_decode_bigtree: reads a node with all below it and returns their number.</summary>
        public int Read(ref BitReaderLE r, int depth)
        {
            if (depth > MaxDepth) throw SharpFFException.InvalidData("Maximum bigtree recursion level exceeded.");
            if (Count >= Nodes.Length - 3) throw SharpFFException.InvalidData("Tree size exceeded!");
            if (r.BitsLeft <= 0) throw SharpFFException.InvalidData("end of data");
            int node = Count++;
            if (r.ReadBit())
            {
                int zeros = Read(ref r, depth + 1);
                Nodes[node] = NodeFlag | zeros;
                return zeros + 1 + Read(ref r, depth + 1);
            }
            int value = Low.Next(ref r);
            value |= High.Next(ref r) << 8;
            int escape = Array.IndexOf(Escapes, value);
            if (escape >= 0) (Last[escape], value) = (node, 0);
            Nodes[node] = value;
            return 1;
        }
    }

    /// <summary>A tree for bytes, or a constant.</summary>
    private readonly struct ByteTree(Vlc? codes, int constant)
    {
        public int Next(ref BitReaderLE r) => codes is null ? constant : r.ReadVlc(codes);

        public static ByteTree Read(ref BitReaderLE r)
        {
            if (!r.ReadBit()) return new(null, 0);
            var lengths = new sbyte[256];
            var values = new int[256];
            int n = 0;
            ReadNode(ref r, lengths, values, ref n, 0);
            r.Skip(1);
            return n > 1 ? new(Vlc.FromLengths(ByteBits, lengths.AsSpan(0, n), values.AsSpan(0, n), littleEndian: true), 0) : new(null, values[0]);
        }

        /// <summary>smacker_decode_tree.</summary>
        private static void ReadNode(ref BitReaderLE r, sbyte[] lengths, int[] values, ref int n, int depth)
        {
            if (depth > 3 * ByteBits) throw SharpFFException.InvalidData("Maximum tree recursion level exceeded.");
            if (r.ReadBit())
            {
                ReadNode(ref r, lengths, values, ref n, depth + 1);
                ReadNode(ref r, lengths, values, ref n, depth + 1);
                return;
            }
            if (n >= 256) throw SharpFFException.InvalidData("Tree size exceeded!");
            if (r.BitsLeft < 8) throw SharpFFException.InvalidData("end of data");
            (lengths[n], values[n]) = ((sbyte)depth, (int)r.Read(8));
            n++;
        }
    }
}
