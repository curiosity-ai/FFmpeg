// Port of libavcodec/roqvideodec.c and the block functions of roqvideo.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Images;
using SharpFF.Codec.MpegVideo;
using SharpFF.Util;

namespace SharpFF.Codec.MiscVideo;

/// <summary>
/// id RoQ video. Blocks of 8x8 and 4x4 pixels are left as they were two pictures ago, copied from the last picture, or put together from
/// codebook cells of 2x2 pixels. All planes have the full size.
/// </summary>
internal sealed class RoqDecoder : Decoder
{
    private const int QuadCodebook = 0x1002, QuadVq = 0x1011;
    /// <summary>What a block is: RoQ_ID_*.</summary>
    private const int Unchanged = 0, Motion = 1, Codebook = 2, Split = 3;

    /// <summary>A block of 4x4 pixels: its luma line by line and the chroma of its four 2x2 cells.</summary>
    private struct Quad
    {
        public Vector128<byte> Y;
        public uint U, V;
    }

    /// <summary>Little endian values; 0 after the end.</summary>
    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        public int Position;
        public readonly int Left => _data.Length - Position;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int U8()
        {
            int p = Position;
            if ((uint)p >= (uint)_data.Length) return 0;
            Position = p + 1;
            return _data[p];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Le16()
        {
            int p = Position;
            if (_data.Length - p < 2)
            {
                Position = _data.Length;
                return 0;
            }
            Position = p + 2;
            return BinaryPrimitives.ReadUInt16LittleEndian(_data.Slice(p, 2));
        }

        public uint Le32() => (uint)Le16() | (uint)Le16() << 16;
    }

    /// <summary>The picture in work, the last one, and the values from the header of the blocks.</summary>
    private readonly ref struct Picture
    {
        public readonly Span<byte> Y, U, V;
        public readonly ReadOnlySpan<byte> OldY, OldU, OldV;
        public readonly int Stride, OldStride, Width, Height;

        public Picture(Frame current, Frame last, int width, int height)
        {
            (Width, Height, Stride) = (width, height, current.Planes[0].Stride);
            Y = Plane(current, 0);
            U = Plane(current, 1);
            V = Plane(current, 2);
            if (!last.HasBuffers) return;
            OldY = Plane(last, 0);
            OldU = Plane(last, 1);
            OldV = Plane(last, 2);
            OldStride = last.Planes[0].Stride;
        }

        private static Span<byte> Plane(Frame f, int i) => f.Planes[i].Buffer!.Span[f.Planes[i].Offset..];
    }

    private readonly ulong[] _cells = new ulong[256];
    private readonly uint[] _indices = new uint[256];
    private readonly Quad[] _quads = new Quad[256];
    private Frame _current = new(), _last = new();
    private PtsCorrection _timestamps = new();

    public RoqDecoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        if (par.Width % 16 != 0 || par.Height % 16 != 0) throw SharpFFException.NotSupported("Dimensions not being a multiple of 16");
        (Par.PixelFormat, Par.ColorRange) = (PixelFormat.Yuvj444p, ColorRange.Jpeg);
    }

    protected override void ResetState() => _timestamps = new();

    protected override void Dispose(bool disposing)
    {
        _current.Dispose();
        _last.Dispose();
        base.Dispose(disposing);
    }

    protected override void Decode(Packet pkt)
    {
        if (pkt.Size == 0) return;
        // ff_reget_buffer
        if (_current.HasBuffers) _current.MakeWritable();
        else
        {
            ImageUtil.GetBuffer(_current, Par, Pictures);
            if (_last.HasBuffers) _last.CopyDataTo(_current);
        }
        DecodeChunks(pkt.Data);

        var f = NewFrame();
        f.Ref(_current);
        ImageUtil.SetProps(f, Par);
        SetTiming(f, pkt);
        (_current, _last) = (_last, _current);
        if ((f.Flags & FrameFlags.Discard) != 0) Recycle(f);
        else
        {
            f.BestEffortTimestamp = _timestamps.Guess(f.Pts, pkt.Dts);
            Output(f);
        }
    }

    /// <summary>roqvideo_decode_frame.</summary>
    private void DecodeChunks(ReadOnlySpan<byte> data)
    {
        var r = new Reader(data);
        int argument = 0;
        uint size = 0;
        bool changed = false;
        while (r.Left >= 8)
        {
            int id = r.Le16();
            size = r.Le32();
            argument = r.Le16();
            if (id == QuadVq) break;
            if (id != QuadCodebook) continue;
            ReadCodebooks(ref r, argument, size);
            changed = true;
        }
        if (changed) BuildQuads();
        var picture = new Picture(_current, _last, Par.Width, Par.Height);
        DecodeBlocks(r, (int)(r.Position + Math.Min(size, (uint)r.Left)), in picture, 8 - (sbyte)(argument >> 8), 8 - (sbyte)argument);
    }

    private void ReadCodebooks(ref Reader r, int argument, uint size)
    {
        int cells = argument >> 8, quads = argument & 255;
        if (cells == 0) cells = 256;
        if (quads == 0 && cells * 6 < size) quads = 256;
        foreach (ref ulong cell in _cells.AsSpan(0, cells))
        {
            ulong v = 0;
            for (int i = 0; i < 48; i += 8) v |= (ulong)r.U8() << i;
            cell = v;
        }
        foreach (ref uint index in _indices.AsSpan(0, quads))
        {
            uint v = 0;
            for (int i = 0; i < 32; i += 8) v |= (uint)r.U8() << i;
            index = v;
        }
    }

    /// <summary>Replaces the indices of the 4x4 blocks by their pixels.</summary>
    private void BuildQuads()
    {
        for (int i = 0; i < 256; i++)
        {
            uint n = _indices[i];
            _quads[i] = Join(_cells[(byte)n], _cells[(byte)(n >> 8)], _cells[(byte)(n >> 16)], _cells[n >> 24]);
        }
    }

    /// <summary>A block from cells, which are y0 to y3, u and v from the lowest byte.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Quad Join(ulong a, ulong b, ulong c, ulong d) => new()
    {
        Y = Vector128.Create((uint)(ushort)a | (uint)b << 16, (uint)a >> 16 | (uint)b & 0xFFFF0000, (uint)(ushort)c | (uint)d << 16, (uint)c >> 16 | (uint)d & 0xFFFF0000).AsByte(),
        U = (uint)(byte)(a >> 32) | (uint)(byte)(b >> 32) << 8 | (uint)(byte)(c >> 32) << 16 | (uint)(d >> 32) << 24,
        V = (uint)(byte)(a >> 40) | (uint)(byte)(b >> 40) << 8 | (uint)(byte)(c >> 40) << 16 | (uint)(d >> 40) << 24,
    };

    private void DecodeBlocks(Reader reader, int end, in Picture picture, int dx, int dy)
    {
        var r = reader;
        ReadOnlySpan<ulong> cells = _cells.AsSpan(0, 256);
        ReadOnlySpan<Quad> quads = _quads.AsSpan(0, 256);
        // 16 bits hold the kinds of eight blocks, from the top. A bit above them shows how many are left.
        uint kinds = 0;
        for (int row = 0, column = 0; r.Position < end;)
        {
            for (int i = 0; i < 4; i++)
            {
                int x = column + (i & 1) * 8, y = row + (i >> 1) * 8;
                if (r.Position >= end) return;
                switch (NextKind(ref r, ref kinds))
                {
                    case Unchanged: break;
                    case Motion:
                        int m = r.U8();
                        Move8(in picture, x, y, x + dx - (m >> 4), y + dy - (m & 15));
                        break;
                    case Codebook:
                        PutDoubled(in picture, x, y, in quads[r.U8()]);
                        break;
                    default:
                        for (int k = 0; k < 4; k++)
                        {
                            int x4 = x + (k & 1) * 4, y4 = y + (k >> 1) * 4;
                            if (r.Position >= end) return;
                            switch (NextKind(ref r, ref kinds))
                            {
                                case Unchanged: break;
                                case Motion:
                                    int m4 = r.U8();
                                    Move4(in picture, x4, y4, x4 + dx - (m4 >> 4), y4 + dy - (m4 & 15));
                                    break;
                                case Codebook:
                                    Put(in picture, x4, y4, in quads[r.U8()]);
                                    break;
                                default:
                                    ulong a = cells[r.U8()], b = cells[r.U8()], c = cells[r.U8()], d = cells[r.U8()];
                                    Put(in picture, x4, y4, Join(a, b, c, d));
                                    break;
                            }
                        }
                        break;
                }
            }
            column += 16;
            if (column >= picture.Width) (column, row) = (0, row + 16);
            if (row >= picture.Height) break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int NextKind(ref Reader r, ref uint kinds)
    {
        // The marker has moved to bit 16 + 16 after eight kinds.
        if ((ushort)kinds == 0) kinds = (uint)r.Le16() << 1 | 1;
        int kind = (int)(kinds >> 15 & 3);
        kinds = (kinds & 0x7FFF) << 2;
        return kind;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put4(Span<byte> d, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d.Slice(o, 4), v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put8(Span<byte> d, int o, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(d.Slice(o, 8), v);

    /// <summary>ff_apply_vector_2x2 for four cells.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(in Picture p, int x, int y, in Quad q)
    {
        int s = p.Stride, o = y * s + x;
        var d = p.Y.Slice(o, 3 * s + 4);
        var v = q.Y.AsUInt32();
        Put4(d, 0, v.ToScalar());
        Put4(d, s, v.GetElement(1));
        Put4(d, 2 * s, v.GetElement(2));
        Put4(d, 3 * s, v.GetElement(3));
        Chroma(p.U.Slice(o, 3 * s + 4), s, q.U);
        Chroma(p.V.Slice(o, 3 * s + 4), s, q.V);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Chroma(Span<byte> d, int s, uint c)
        {
            uint top = (c & 255) * 0x0101 | (c >> 8 & 255) * 0x01010000, bottom = (c >> 16 & 255) * 0x0101 | (c >> 24) * 0x01010000;
            Put4(d, 0, top);
            Put4(d, s, top);
            Put4(d, 2 * s, bottom);
            Put4(d, 3 * s, bottom);
        }
    }

    /// <summary>ff_apply_vector_4x4 for four cells: a block at twice its size.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PutDoubled(in Picture p, int x, int y, in Quad q)
    {
        int s = p.Stride, o = y * s + x;
        var d = p.Y.Slice(o, 7 * s + 8);
        // every byte twice
        var top = (Vector128.WidenLower(q.Y) * 0x0101).AsUInt64();
        var bottom = (Vector128.WidenUpper(q.Y) * 0x0101).AsUInt64();
        Twice(d, 0, s, top.ToScalar());
        Twice(d, 2 * s, s, top.GetElement(1));
        Twice(d, 4 * s, s, bottom.ToScalar());
        Twice(d, 6 * s, s, bottom.GetElement(1));
        Chroma(p.U.Slice(o, 7 * s + 8), s, q.U);
        Chroma(p.V.Slice(o, 7 * s + 8), s, q.V);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Twice(Span<byte> d, int o, int s, ulong v)
        {
            Put8(d, o, v);
            Put8(d, o + s, v);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Chroma(Span<byte> d, int s, uint c)
        {
            ulong top = (c & 255) * 0x01010101UL | (c >> 8 & 255) * 0x0101010100000000UL, bottom = (c >> 16 & 255) * 0x01010101UL | (c >> 24) * 0x0101010100000000UL;
            Twice(d, 0, s, top);
            Twice(d, 2 * s, s, top);
            Twice(d, 4 * s, s, bottom);
            Twice(d, 6 * s, s, bottom);
        }
    }

    /// <summary>apply_motion_generic: does nothing if the source is not in the picture or if there is none.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanMove(in Picture p, int x, int y, int size) => x >= 0 && x <= p.Width - size && y >= 0 && y <= p.Height - size && !p.OldY.IsEmpty;

    private static void Move8(in Picture p, int x, int y, int fromX, int fromY)
    {
        if (!CanMove(in p, fromX, fromY, 8)) return;
        int s = p.Stride, os = p.OldStride, o = y * s + x, oo = fromY * os + fromX;
        Copy(p.Y.Slice(o, 7 * s + 8), s, p.OldY.Slice(oo, 7 * os + 8), os);
        Copy(p.U.Slice(o, 7 * s + 8), s, p.OldU.Slice(oo, 7 * os + 8), os);
        Copy(p.V.Slice(o, 7 * s + 8), s, p.OldV.Slice(oo, 7 * os + 8), os);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Copy(Span<byte> d, int s, ReadOnlySpan<byte> src, int os)
        {
            for (int i = 0; i < 8; i++) Put8(d, i * s, BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(i * os, 8)));
        }
    }

    private static void Move4(in Picture p, int x, int y, int fromX, int fromY)
    {
        if (!CanMove(in p, fromX, fromY, 4)) return;
        int s = p.Stride, os = p.OldStride, o = y * s + x, oo = fromY * os + fromX;
        Copy(p.Y.Slice(o, 3 * s + 4), s, p.OldY.Slice(oo, 3 * os + 4), os);
        Copy(p.U.Slice(o, 3 * s + 4), s, p.OldU.Slice(oo, 3 * os + 4), os);
        Copy(p.V.Slice(o, 3 * s + 4), s, p.OldV.Slice(oo, 3 * os + 4), os);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Copy(Span<byte> d, int s, ReadOnlySpan<byte> src, int os)
        {
            for (int i = 0; i < 4; i++) Put4(d, i * s, BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(i * os, 4)));
        }
    }
}
