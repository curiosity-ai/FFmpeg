// Port of libavcodec/indeo3.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Images;
using SharpFF.Codec.MiscVideo;
using SharpFF.Util;

namespace SharpFF.Codec.Indeo;

/// <summary>
/// Intel Indeo 3. A binary tree splits each plane into cells, which are copied from the other one of two frame buffers or put together
/// from codebooks, with differences to the line above or to a cell of the other buffer. Pixels have 7 bits.
/// </summary>
internal sealed class Indeo3Decoder : PictureDecoder
{
    private const int StripWidthLuma = 40, StripWidthChroma = 10, MaxDepth = 20;
    /// <summary>Flags of a frame: BS_*.</summary>
    private const int Pixels8Bit = 2, KeyFrame = 4, NonReference = 1 << 8, HalfVectors = 0x30, BufferShift = 9;

    /// <summary>What the two bits of a tree node say. The last two mean something else in either part of the tree.</summary>
    private const int SplitHeight = 0, SplitWidth = 1, IntraOrCopy = 2, VectorOrData = 3;

    private sealed class Plane
    {
        /// <summary>Two frames with a line above the picture for the prediction.</summary>
        public readonly byte[][] Buffers = new byte[2][];
        public readonly int Width, Height, Stride;

        public Plane(int width, int height)
        {
            (Width, Height, Stride) = (width, height, width + 15 & ~15);
            for (int i = 0; i < 2; i++)
            {
                Buffers[i] = new byte[Stride * (height + 1)];
                Buffers[i].AsSpan(0, Stride).Fill(64);
            }
        }

        /// <summary>The first pixel of a cell.</summary>
        public int Position(in Cell cell) => (4 * cell.Y + 1) * Stride + 4 * cell.X;
    }

    /// <summary>A part of a plane in units of 4x4 pixels.</summary>
    private struct Cell
    {
        public int X, Y, Width, Height;
        /// <summary>The second part of the tree describes the data; before it comes the one for the motion vectors.</summary>
        public bool InDataTree, HasVector;
        public sbyte VectorX, VectorY;
    }

    /// <summary>The place in the data of a plane. The bits of the tree continue after the bytes of the cells that they announce.</summary>
    private ref struct Reader(ReadOnlySpan<byte> data, int tree)
    {
        public readonly ReadOnlySpan<byte> Data = data;
        public BitReader Tree = new(data[tree..]);
        public readonly int TreeStart = tree;
        /// <summary>The next byte for a cell, valid while bits are to be skipped.</summary>
        public int NextByte;
        public int SkipBits;
        public bool MustSkip;

        public int ReadNode()
        {
            if (MustSkip && (Tree.Position & 7) == 0)
            {
                Tree.Skip(SkipBits);
                (SkipBits, MustSkip) = (0, false);
            }
            return (int)Tree.Read(2);
        }

        public void FindNextByte()
        {
            if (!MustSkip) NextByte = TreeStart + (Tree.Position + 7 >> 3);
        }

        public void Consume(int bytes)
        {
            NextByte += bytes;
            SkipBits += 8 * bytes;
            MustSkip = true;
        }
    }

    private static readonly byte[][] s_requantize = Requantize();

    private readonly Plane[] _planes = new Plane[3];
    private int _width, _height;
    private byte _codebookOffset;
    private int _current;
    /// <summary>For the modes 1 and 4: the codebooks of the odd and even lines.</summary>
    private readonly byte[] _alternatives = new byte[16];

    public Indeo3Decoder(CodecParameters par, CodecOptions options) : base(par, options)
    {
        Par.PixelFormat = PixelFormat.Yuv410p;
        Allocate(Par.Width, Par.Height);
    }

    private void Allocate(int width, int height)
    {
        width = width + 1 & ~1;
        height = height + 1 & ~1;
        if (width is < 16 or > 640 || height is < 16 or > 480) throw SharpFFException.InvalidData($"Invalid picture dimensions: {width} x {height}!");
        (_width, _height) = (width, height);
        _planes[0] = new(width, height);
        for (int i = 1; i < 3; i++) _planes[i] = new((width >> 2) + 3 & ~3, (height >> 2) + 3 & ~3);
    }

    /// <summary>build_requant_tab: maps pixels to values that do not overflow when differences of a codebook are added.</summary>
    private static byte[][] Requantize()
    {
        ReadOnlySpan<sbyte> offsets = [1, 1, 2, -3, -3, 3, 4, 4], deltas = [0, 1, 0, 4, 4, 1, 0, 1];
        var tables = new byte[8][];
        for (int i = 0; i < 8; i++)
        {
            tables[i] = new byte[128];
            for (int j = 0; j < 128; j++) tables[i][j] = (byte)((j + offsets[i]) / (i + 2) * (i + 2) + deltas[i]);
        }
        tables[0][127] = 126;
        tables[1].AsSpan(119, 2).Fill(118);
        tables[2].AsSpan(126, 2).Fill(124);
        tables[6].AsSpan(124, 4).Fill(120);
        // As the decoders of Intel do it
        tables[1][7] = tables[4][8] = 10;
        return tables;
    }

    protected override bool DecodePicture(Packet packet, Frame frame)
    {
        var data = packet.Data;
        Span<int> starts = stackalloc int[3], ends = stackalloc int[3];
        if (!ReadHeaders(data, starts, ends)) return false;
        ImageUtil.GetBuffer(frame, Par, Pictures);
        var body = data[16..];
        for (int i = 0; i < 3; i++)
            if (!DecodePlane(_planes[i], body[starts[i]..ends[i]], i == 0 ? StripWidthLuma : StripWidthChroma))
                throw SharpFFException.InvalidData("Indeo 3: damaged plane");
        for (int i = 0; i < 3; i++) OutputPlane(_planes[i], frame, i, i == 0 ? Par.Height : Par.Height + 3 >> 2);
        return true;
    }

    protected override bool HandlesSkipFrame => true;

    /// <summary>decode_frame_headers: finds the data of the planes, relative to the second header; false if there is none.</summary>
    private bool ReadHeaders(ReadOnlySpan<byte> data, Span<int> starts, Span<int> ends)
    {
        const uint Signature = 0x46524D48; // FRMH
        var r = new ByteReader(data);
        uint check = r.LE32() ^ r.LE32() ^ Signature ^ r.LE32() ^ r.LE32();
        if (check != 0) throw SharpFFException.InvalidData("OS header checksum mismatch!");
        if (r.LE16() != 32) throw SharpFFException.InvalidData("Unsupported codec version!");
        int flags = r.LE16(), size = (int)(r.LE32() + 7 >> 3);
        _codebookOffset = r.U8();
        if (size == 16) return false;
        size = Math.Min(size, data.Length - 16);
        r.Skip(3);
        int height = r.LE16(), width = r.LE16();
        if (!ImageUtil.SizeOk(width, height)) throw SharpFFException.InvalidData("invalid picture size");
        if (width != _width || height != _height)
        {
            if (width is < 16 or > 640 || height is < 16 or > 480 || ((width | height) & 3) != 0)
                throw SharpFFException.InvalidData($"Invalid picture dimensions: {width} x {height}!");
            Allocate(width, height);
            ImageUtil.SetDimensions(Par, width, height);
        }

        int y = (int)r.LE32(), v = (int)r.LE32(), u = (int)r.LE32();
        r.Skip(4);
        (starts[0], starts[1], starts[2]) = (y, u, v);
        int first = Math.Min(Math.Min(y, u), v), last = Math.Max(Math.Max(y, u), v);
        if (first < 0 || last >= size - 16 || first < r.Position) throw SharpFFException.InvalidData("One of the y/u/v offsets is invalid");
        for (int i = 0; i < 3; i++)
        {   // the order of the planes varies
            ends[i] = size;
            foreach (int start in starts)
                if (start > starts[i]) ends[i] = Math.Min(ends[i], start);
        }
        r.Copy(_alternatives);
        if ((flags & Pixels8Bit) != 0) throw SharpFFException.NotSupported("8-bit pixel format");
        if ((flags & HalfVectors) != 0) throw SharpFFException.NotSupported("Halfpel motion vectors");
        if ((flags & NonReference) != 0 && SkipFrame >= CodecOptions.DiscardNonRef || (flags & KeyFrame) == 0 && SkipFrame >= CodecOptions.DiscardNonKey) return false;
        _current = flags >> BufferShift & 1;
        return true;
    }

    private bool DecodePlane(Plane plane, ReadOnlySpan<byte> data, int stripWidth)
    {
        if (data.Length < 4) return false;
        uint vectors = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (vectors > 256 || vectors * 2 > data.Length - 4) return false;
        var reader = new Reader(data, 4 + 2 * (int)vectors);
        var whole = new Cell { Width = plane.Width >> 2, Height = plane.Height >> 2 };
        return DecodeNode(ref reader, plane, ref whole, IntraOrCopy, MaxDepth, stripWidth);
    }

    /// <summary>parse_bintree: takes a part of the parent and decodes it.</summary>
    private bool DecodeNode(ref Reader reader, Plane plane, ref Cell parent, int split, int depth, int stripWidth)
    {
        if (depth <= 0) return false;
        var cell = parent;
        if (split == SplitHeight)
        {
            cell.Height = Half(parent.Height);
            parent.Y += cell.Height;
            parent.Height -= cell.Height;
            if (parent.Height <= 0 || cell.Height <= 0) return false;
        }
        else if (split == SplitWidth)
        {
            cell.Width = cell.Width <= stripWidth ? Half(parent.Width) : cell.Width <= 2 * stripWidth ? stripWidth : 2 * stripWidth;
            parent.X += cell.Width;
            parent.Width -= cell.Width;
            if (parent.Width <= 0 || cell.Width <= 0) return false;
        }

        while (reader.Tree.BitsLeft >= 2)
        {
            int code = reader.ReadNode();
            if (code is SplitHeight or SplitWidth)
            {
                if (!DecodeNode(ref reader, plane, ref cell, code, depth - 1, stripWidth)) return false;
            }
            else if (cell.InDataTree) return code == VectorOrData ? DecodeData(ref reader, plane, cell) : CopyNode(ref reader, plane, cell);
            else
            {
                if (code == IntraOrCopy) cell.HasVector = false;
                else if (!ReadVector(ref reader, ref cell)) return false;
                cell.InDataTree = true;
            }
        }
        return false;

        static int Half(int size) => size > 2 ? size + 2 >> 2 << 1 : 1;
    }

    private static bool ReadVector(ref Reader reader, ref Cell cell)
    {
        reader.FindNextByte();
        if (reader.NextByte >= reader.Data.Length) return false;
        int index = 4 + 2 * reader.Data[reader.NextByte];
        if (index >= reader.TreeStart) return false;
        (cell.HasVector, cell.VectorY, cell.VectorX) = (true, (sbyte)reader.Data[index], (sbyte)reader.Data[index + 1]);
        reader.Consume(1);
        return true;
    }

    private bool CopyNode(ref Reader reader, Plane plane, in Cell cell)
    {
        // Code 1 would leave the cell alone; C does not implement that either.
        return reader.ReadNode() < 2 && IsInside(plane, cell) && cell.HasVector && CopyCell(plane, cell);
    }

    private bool DecodeData(ref Reader reader, Plane plane, in Cell cell)
    {
        reader.FindNextByte();
        if (!IsInside(plane, cell)) return false;
        int end = DecodeCell(plane, cell, reader.Data, reader.NextByte);
        if (end < 0) return false;
        reader.Consume(end - reader.NextByte);
        return true;
    }

    private static bool IsInside(Plane plane, in Cell cell) => cell.X + cell.Width <= plane.Width >> 2 && cell.Y + cell.Height <= plane.Height >> 2;

    /// <summary>The place in the other buffer that the vector points to, which may be the line above the picture; -1 if it is outside.</summary>
    private static int FindReference(Plane plane, in Cell cell)
    {
        int x = 4 * cell.X + cell.VectorX, y = 4 * cell.Y + cell.VectorY;
        return y < -1 || x < 0 || y + 4 * cell.Height > plane.Height || x + 4 * cell.Width > plane.Width ? -1 : (y + 1) * plane.Stride + x;
    }

    private bool CopyCell(Plane plane, in Cell cell)
    {
        int reference = FindReference(plane, cell);
        if (reference < 0) return false;
        int stride = plane.Stride, width = 4 * cell.Width, height = 4 * cell.Height;
        ReadOnlySpan<byte> from = plane.Buffers[_current ^ 1].AsSpan(reference);
        var to = plane.Buffers[_current].AsSpan(plane.Position(cell));
        for (int x = 0; x < width;)
        {
            int n = width - x;
            if (n >= 16)
            {
                for (int y = 0; y < height; y++) Vector128.Create(from.Slice(y * stride + x, 16)).CopyTo(to.Slice(y * stride + x, 16));
                x += 16;
            }
            else if (n >= 8)
            {
                for (int y = 0; y < height; y++) Copy8(from[(y * stride + x)..], to[(y * stride + x)..]);
                x += 8;
            }
            else
            {
                for (int y = 0; y < height; y++) Copy4(from[(y * stride + x)..], to[(y * stride + x)..]);
                x += 4;
            }
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Copy4(ReadOnlySpan<byte> from, Span<byte> to) => Write4(to, Read4(from));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Copy8(ReadOnlySpan<byte> from, Span<byte> to) => Write8(to, Read8(from));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Read4(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt32LittleEndian(s);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Read8(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt64LittleEndian(s);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Write4(Span<byte> s, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(s, v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Write8(Span<byte> s, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(s, v);

    /// <summary>decode_cell: returns the position after the data of the cell, or -1.</summary>
    private int DecodeCell(Plane plane, in Cell cell, ReadOnlySpan<byte> data, int position)
    {
        if (position >= data.Length) return -1;
        int descriptor = data[position++], mode = descriptor >> 4, book = descriptor & 15;
        int stride = plane.Stride, target = plane.Position(cell), reference = target - stride;
        var current = plane.Buffers[_current];
        var from = current;
        if (cell.HasVector)
        {
            if (mode >= 10)
            {   // the differences are added to the copy
                if (!CopyCell(plane, cell)) return -1;
            }
            else
            {
                reference = FindReference(plane, cell);
                if (reference < 0) return -1;
                from = plane.Buffers[_current ^ 1];
            }
        }

        int odd, even;
        if (mode is 1 or 4) (odd, even) = ((_alternatives[book] >> 4) + _codebookOffset, (_alternatives[book] & 15) + _codebookOffset);
        else odd = even = book += _codebookOffset;
        if (odd >= Indeo3Codebook.All.Length || even >= Indeo3Codebook.All.Length) return -1;
        if (book >= 8 && (!cell.HasVector || mode < 10))
        {
            ReadOnlySpan<byte> map = s_requantize[book & 7];
            foreach (ref byte v in from.AsSpan(reference, 4 * cell.Width)) v = map[v & 127];
        }

        var job = new CellJob
        {
            Data = data, Target = current.AsSpan(target), Reference = from.AsSpan(reference), Stride = stride, Width = cell.Width, Height = cell.Height,
            HasVector = cell.HasVector, AtTop = cell.Y == 0, Even = Indeo3Codebook.All[even], Odd = Indeo3Codebook.All[odd],
        };
        return mode switch
        {
            0 or 1 => DecodeBlocks<Mode4X4>(job, position),
            3 or 4 when !cell.HasVector => DecodeBlocks<Mode4X8>(job, position),
            10 when !cell.HasVector => DecodeBlocks<Mode8X8>(job, position),
            10 => DecodeBlocks<Mode8X8Inter>(job, position),
            11 when cell.HasVector => DecodeBlocks<Mode4X8Inter>(job, position),
            _ => -1,
        };
    }

    private ref struct CellJob
    {
        public ReadOnlySpan<byte> Data, Reference;
        public Span<byte> Target;
        public int Stride, Width, Height;
        public bool HasVector, AtTop;
        public Indeo3Codebook Even, Odd;
    }

    /// <summary>How the four coded lines of a block become pixels.</summary>
    private interface IMode
    {
        /// <summary>Blocks of 8 pixels, where a difference is for two pixels.</summary>
        static abstract bool Wide { get; }
        /// <summary>Two lines of pixels for one line of differences.</summary>
        static abstract bool Tall { get; }
        /// <summary>The differences are added to what is there already.</summary>
        static abstract bool InPlace { get; }
    }

    private readonly struct Mode4X4 : IMode { public static bool Wide => false; public static bool Tall => false; public static bool InPlace => false; }
    private readonly struct Mode4X8 : IMode { public static bool Wide => false; public static bool Tall => true; public static bool InPlace => false; }
    private readonly struct Mode8X8 : IMode { public static bool Wide => true; public static bool Tall => true; public static bool InPlace => false; }
    private readonly struct Mode8X8Inter : IMode { public static bool Wide => true; public static bool Tall => true; public static bool InPlace => true; }
    private readonly struct Mode4X8Inter : IMode { public static bool Wide => false; public static bool Tall => true; public static bool InPlace => true; }

    /// <summary>Codes from here on are for whole lines and blocks without differences: RLE_ESC_*.</summary>
    private const int FirstEscape = 248, SkipTwo = 249, Skip = 250, CountedBlocks = 251, RestAndNext = 252, Rest = 253;

    /// <summary>decode_cell_data: returns the position after the data, or -1.</summary>
    private static int DecodeBlocks<TMode>(CellJob job, int position) where TMode : struct, IMode
    {
        ReadOnlySpan<byte> data = job.Data, reference = job.Reference;
        var target = job.Target;
        Indeo3Codebook even = job.Even, odd = job.Odd;
        bool atTop = job.AtTop;
        int stride = job.Stride, step = TMode.Tall ? 2 * stride : stride, blockWidth = TMode.Wide ? 8 : 4, blockLines = TMode.Tall ? 2 : 1;
        if ((job.Height & (TMode.Tall ? 1 : 0)) != 0 || (job.Width & (TMode.Wide ? 1 : 0)) != 0) return -1;
        bool wideDouble = TMode.Wide && !TMode.InPlace, alternate = !TMode.InPlace && !TMode.Wide;
        int emptyBlocks = 0;
        bool skip = false;
        for (int y = 0; y < job.Height; y += blockLines)
        {
            int rowStart = 4 * y * stride;
            for (int x = 0; x < 4 * job.Width; x += blockWidth)
            {
                int at = rowStart + x;
                if (emptyBlocks > 0)
                {
                    emptyBlocks--;
                    if (wideDouble || !TMode.InPlace && (job.HasVector || !skip)) CopyLines<TMode>(job, at, 4, y == 0);
                    continue;
                }
                for (int line = 0; line < 4;)
                {
                    if (position >= data.Length) return -1;
                    int code = data[position++];
                    var book = alternate && (line & 1) == 0 ? even : odd;
                    if (code >= FirstEscape)
                    {
                        int lines = DecodeEscape(data, ref position, code, line, ref emptyBlocks, ref skip, out bool copyIntra);
                        if (lines <= 0) return -1;
                        if (!TMode.InPlace && (job.HasVector || copyIntra || wideDouble && code == CountedBlocks)) CopyLines<TMode>(job, at, lines, y == 0 && line == 0);
                        line += lines;
                        at += lines * step;
                        continue;
                    }
                    int first = -1;
                    if (code < book.PairCodes)
                    {
                        if (position >= data.Length) return -1;
                        first = data[position++];
                        if (first >= book.PairCodes) return -1;
                    }
                    if (TMode.Wide)
                    {
                        ulong difference = first >= 0 ? book.WidePairs[first] | (ulong)book.WidePairs[code] << 32 : book.WideQuads[code];
                        if (TMode.InPlace) AddWide(target[at..], stride, difference);
                        else PredictWide(reference[at..], target[at..], stride, difference, y == 0 && line == 0, atTop);
                    }
                    else
                    {
                        uint difference = first >= 0 ? book.Pairs[first] | book.Pairs[code] << 16 : book.Quads[code];
                        if (TMode.InPlace) Add(target[at..], stride, difference);
                        else if (!TMode.Tall) Write4(target[at..], Read4(reference[at..]) + difference & 0x7F7F7F7F);
                        else PredictTall(reference[at..], target[at..], stride, difference, y == 0 && line == 0 && atTop);
                    }
                    line++;
                    at += step;
                }
            }
        }
        return position;
    }

    /// <summary>Codes without differences. Returns the number of lines, or 0 for damaged data.</summary>
    /// <param name="copyIntra">Whether the lines are copied in cells without a vector too.</param>
    private static int DecodeEscape(ReadOnlySpan<byte> data, ref int position, int code, int line, ref int emptyBlocks, ref bool skip, out bool copyIntra)
    {
        copyIntra = true;
        switch (code)
        {
            case RestAndNext:
                (skip, emptyBlocks) = (false, 1);
                code = Rest;
                break;
            case CountedBlocks:
                if (position >= data.Length) return 0;
                int count = data[position++];
                emptyBlocks = (count & 31) - 1;
                if (count >= 64 || emptyBlocks < 0) return 0;
                skip = (count & 32) != 0;
                copyIntra = !skip;
                return 4 - line;
            case SkipTwo or Skip:
                if (code == SkipTwo) (skip, emptyBlocks) = (true, 1);
                copyIntra = false;
                return line == 0 ? 4 : 0;
            case FirstEscape: return 0;
        }
        return 257 - code - line;
    }

    /// <summary>Repeats the reference; without a vector this is the line above, line after line.</summary>
    private static void CopyLines<TMode>(in CellJob job, int at, int lines, bool first) where TMode : struct, IMode
    {
        int stride = job.Stride;
        var target = job.Target;
        if (TMode.Wide)
        {
            ulong above = Read8(job.Reference[at..]), v = first ? Double(above) : above;
            for (int i = first ? 1 : 0; i < 2 * lines; i++) Write8(target[(at + i * stride)..], v);
            if (first) Write8(target[at..], Average(above, v));
            return;
        }
        for (int i = 0; i < (TMode.Tall ? 2 * lines : lines); i++, at += stride) Copy4(job.Reference[at..], target[at..]);
    }

    /// <summary>Every second pixel twice.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Double(ulong v)
    {
        v &= 0x00FF00FF00FF00FF;
        return v | v << 8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Average(ulong a, ulong b) => a + b >> 1 & 0x7F7F7F7F7F7F7F7F;

    /// <summary>APPLY_DELTA_4 for the modes 3 and 4: the second line is coded, the first one lies between it and the line above.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PredictTall(ReadOnlySpan<byte> reference, Span<byte> target, int stride, uint difference, bool atTop)
    {
        uint above = Read4(reference), v = above + difference & 0x7F7F7F7F;
        Write4(target[stride..], v);
        Write4(target, atTop ? v : above + v >> 1 & 0x7F7F7F7F);
    }

    /// <summary>APPLY_DELTA_8.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PredictWide(ReadOnlySpan<byte> reference, Span<byte> target, int stride, ulong difference, bool first, bool atTop)
    {
        ulong above = Read8(reference), v = (first ? Double(above) : above) + difference & 0x7F7F7F7F7F7F7F7F;
        Write8(target[stride..], v);
        Write8(target, first && atTop ? v : Average(above, v));
    }

    /// <summary>APPLY_DELTA_1011_INTER.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddWide(Span<byte> target, int stride, ulong difference)
    {
        Write8(target, Read8(target) + difference & 0x7F7F7F7F7F7F7F7F);
        target = target[stride..];
        Write8(target, Read8(target) + difference & 0x7F7F7F7F7F7F7F7F);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add(Span<byte> target, int stride, uint difference)
    {
        Write4(target, Read4(target) + difference & 0x7F7F7F7F);
        target = target[stride..];
        Write4(target, Read4(target) + difference & 0x7F7F7F7F);
    }

    private void OutputPlane(Plane plane, Frame frame, int index, int height)
    {
        height = Math.Min(height, plane.Height);
        for (int y = 0; y < height; y++)
        {
            var source = plane.Buffers[_current].AsSpan((y + 1) * plane.Stride, plane.Stride);
            var to = frame.Row(index, y)[..plane.Stride];
            // the stride is a multiple of 16
            for (int x = 0; x <= source.Length - 16; x += 16) ((Vector128.Create<byte>(source.Slice(x, 16)) & Vector128.Create((byte)127)) << 1).CopyTo(to.Slice(x, 16));
        }
    }
}
