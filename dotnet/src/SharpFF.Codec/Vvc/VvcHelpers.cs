// Port of small parts of libavcodec/cbs.c, vvc/ctu.c, vvc/ps.c, vvc/filter.c, vvc/inter.c and vvc/intra.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.CPort;
using SharpFF.Util;
using static SharpFF.Codec.CPort.Lib;

namespace SharpFF.Codec.Vvc;

/// <summary>Hands out objects that all become free at the same time: when the CTUs they describe have been reconstructed.</summary>
internal sealed class VvcPool<T> where T : class, new()
{
    private T[] _items = [];
    private int _used;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Get()
    {
        if (_used == _items.Length) Grow();
        return _items[_used++];
    }

    private void Grow()
    {
        int n = _items.Length;
        Array.Resize(ref _items, Math.Max(256, n * 2));
        for (int i = n; i < _items.Length; i++) _items[i] = new T();
    }

    public void Reset() => _used = 0;
}

/// <summary>Palettes of the three components of a coding unit.</summary>
internal sealed class PaletteSet
{
    public readonly Palette[] Plt = Mem.NewArray<Palette>(3);
}

internal sealed partial class VvcLocal
{
    public VvcLocal() => (Pred, Sao, Alf, Rc) = (new(), new(), new(), new());

    /// <summary>For the same thread, with the same scratch memory, which only holds something within a stage of a CTU.</summary>
    public VvcLocal(VvcLocal other) => (Pred, Sao, Alf, Rc) = (other.Pred, other.Sao, other.Alf, other.Rc);

    public readonly byte[] ScaleTmp = new byte[4096], PaletteRunType = new byte[4096], PaletteIndex = new byte[4096];
    /// <summary>The result of loads that are only done to have the data in the cache.</summary>
    public int Touched;
    public readonly VvcPool<CodingUnit> CuPool = new();
    public readonly VvcPool<TransformUnit> TuPool = new();
    public readonly VvcPool<PaletteSet> PalettePool = new();
    /// <summary>
    /// The coefficients of the CTUs that have been parsed and not yet reconstructed. C has room for a whole picture and gives each CTU its
    /// own place in it; the few CTUs that are needed at a time stay in the cache if they share one.
    /// </summary>
    private int[] _coeffs = [];
    private int _coeffsUsed;

    /// <summary>Room for the coefficients of one CTU, starting where the last one of this thread has stopped.</summary>
    public void StartCoeffs(int count, int ctusPerRow)
    {
        if (Coeffs.A == _coeffs) _coeffsUsed = Coeffs.O;
        if (_coeffs.Length - _coeffsUsed < count)
        {
            // the blocks that have been parsed keep the old array
            _coeffs = new int[Math.Max(count * ctusPerRow, _coeffs.Length * (_coeffsUsed == 0 ? 1 : 2))];
            _coeffsUsed = 0;
        }
        Coeffs = new(_coeffs, _coeffsUsed);
    }

    /// <summary>All that this thread has parsed is reconstructed.</summary>
    public void ReleaseUnits()
    {
        CuPool.Reset();
        TuPool.Reset();
        PalettePool.Reset();
        Coeffs = default;
        _coeffsUsed = 0;
    }
}

internal static partial class Vvc
{
    internal static readonly byte[] VvcDefaultScaleM = CreateDefaultScale();

    private static byte[] CreateDefaultScale()
    {
        var t = new byte[64 * 64];
        t.AsSpan().Fill(16);
        return t;
    }

    // ------------------------------------------------------------------ coded bitstream reading

    private static void Need(BitCtx rw, int n)
    {
        if (rw.SizeInBits - rw.Index < n) throw SharpFFException.InvalidData("invalid value: bitstream ended");
    }

    private static uint InRange(uint v, uint min, uint max)
    {
        if (v < min || v > max) throw SharpFFException.InvalidData("syntax element out of range");
        return v;
    }

    internal static uint CbsU(BitCtx rw, int width, uint min, uint max)
    {
        Need(rw, width);
        return InRange(width == 0 ? 0 : GetBitsLong(rw, width), min, max);
    }

    private static uint Golomb(BitCtx rw)
    {
        int zeros = 0;
        while (true)
        {
            Need(rw, 1);
            if (GetBits1(rw) != 0) break;
            if (++zeros >= 32) throw SharpFFException.InvalidData("invalid Exp-Golomb code");
        }
        if (zeros == 0) return 0;
        Need(rw, zeros);
        return (uint)((1UL << zeros) - 1 + GetBitsLong(rw, zeros));
    }

    internal static uint CbsUe(BitCtx rw, uint min, uint max) => InRange(Golomb(rw), min, max);

    internal static int CbsSe(BitCtx rw, int min, int max)
    {
        uint u = Golomb(rw);
        int v = (u & 1) != 0 ? (int)((u + 1L) >> 1) : (int)-(u >> 1);
        if (v < min || v > max) throw SharpFFException.InvalidData("syntax element out of range");
        return v;
    }

    /// <summary>ff_cbs_h2645_read_more_rbsp_data.</summary>
    internal static int CbsMore(BitCtx rw) => VvcPacket.MoreRbspData(rw) ? 1 : 0;

    /// <summary>cbs_h266_read_extension_data.</summary>
    internal static void SkipExtension(BitCtx rw)
    {
        while (VvcPacket.MoreRbspData(rw)) rw.Move(1);
    }

    internal static void SkipPayloadExtension(BitCtx rw, uint size, int pos)
    {
        int left = (int)(size * 8) - pos;
        if (left <= 0 || left <= 7 && ((int)(rw.Cache(rw.Index) >> (32 - left)) & (1 << (left - 1)) - 1) == 0) return;
        int n = Math.Min(left, 8), last = (int)(rw.Cache(rw.Index + left - n) >> (32 - n));
        if (last == 0) throw SharpFFException.InvalidData("no payload_bit_equal_to_one");
        rw.Move(left - System.Numerics.BitOperations.TrailingZeroCount(last) - 1);
    }

    // ------------------------------------------------------------------ parameter sets

    internal static uint[] NewUint(uint n) => new uint[n];
    internal static ushort[] NewUshort(uint n) => new ushort[n];
    internal static uint[] NewUint(int n) => new uint[n];
    internal static ushort[] NewUshort(int n) => new ushort[n];
    internal static int FrameDimCheck(int w, int h) => w > 0 && h > 0 && (long)(w + 128) * (h + 128) < int.MaxValue / 8 ? 0 : ErrInvalidData;

    /// <summary>memcmp of the parsed structures, which contain a pointer to the extension data.</summary>
    internal static int SameSps(H266RawSPS a, H266RawSPS b) => a == b || (b.SpsExtension7bits == 0 && a.Raw.AsSpan().SequenceEqual(b.Raw)) ? 1 : 0;

    internal static int SpsMapPixelFormat(VvcSps sps)
    {
        int c = sps.R.SpsChromaFormatIdc;
        if (sps.BitDepth is not (8 or 10 or 12 or 14 or 16)) return ErrInvalidData;
        PixelFormat[] row = sps.BitDepth switch
        {
            8 => [PixelFormat.Gray, PixelFormat.Yuv420p, PixelFormat.Yuv422p, PixelFormat.Yuv444p],
            10 => [PixelFormat.Gray10le, PixelFormat.Yuv420p10le, PixelFormat.Yuv422p10le, PixelFormat.Yuv444p10le],
            12 => [PixelFormat.Gray12le, PixelFormat.Yuv420p12le, PixelFormat.Yuv422p12le, PixelFormat.Yuv444p12le],
            14 => [PixelFormat.Gray14le, PixelFormat.Yuv420p14le, PixelFormat.Yuv422p14le, PixelFormat.Yuv444p14le],
            _ => [PixelFormat.Gray16le, PixelFormat.Yuv420p16le, PixelFormat.Yuv422p16le, PixelFormat.Yuv444p16le],
        };
        sps.PixFmt = row[c];
        sps.Hshift[0] = sps.Vshift[0] = 0;
        sps.Hshift[1] = sps.Hshift[2] = (byte)(c is 1 or 2 ? 1 : 0);
        sps.Vshift[1] = sps.Vshift[2] = (byte)(c == 1 ? 1 : 0);
        sps.PixelShift = (byte)(sps.BitDepth > 8 ? 1 : 0);
        return 0;
    }

    internal const int VVC_RADL_NUT = 2, VVC_RSV_IRAP_11 = 11, VVC_EOS_NUT = 21, VVC_EOB_NUT = 22, VVC_PREFIX_SEI_NUT = 23, VVC_SUFFIX_SEI_NUT = 24;

    internal static int WinDiffers(Ptr<VvcWindow> a, Ptr<VvcWindow> b) => a.V.LeftOffset != b.V.LeftOffset || a.V.RightOffset != b.V.RightOffset ||
        a.V.TopOffset != b.V.TopOffset || a.V.BottomOffset != b.V.BottomOffset ? 1 : 0;

    // ------------------------------------------------------------------ coding units

    internal static CodingUnit AllocCu(VvcLocal lc)
    {
        var cu = lc.CuPool.Get();
        cu.Next = null!;
        cu.Plt = null!;
        if (lc.Cu is not null) lc.Cu.Next = cu;
        else lc.Parse.Units.Head = cu;
        return lc.Cu = cu;
    }

    internal static TransformUnit AllocTu(VvcLocal lc, CodingUnit cu)
    {
        var tu = lc.TuPool.Get();
        tu.Next = null!;
        if (cu.Tus.Tail is not null) cu.Tus.Tail.Next = tu;
        else cu.Tus.Head = tu;
        return cu.Tus.Tail = tu;
    }

    internal static Palette[] NewPalette(VvcLocal lc)
    {
        var p = lc.PalettePool.Get().Plt;
        foreach (var c in p)
        {
            c.Size = 0;
            c.Entries.AsSpan().Clear();
        }
        return p;
    }

    /// <summary>
    /// The rectangle of a coding unit or transform block in the tables that have one value per minimum block. The parser writes the same
    /// rectangle of up to five tables in a row, so the geometry is computed once and the width is looked at once.
    /// </summary>
    internal readonly struct TabArea(int off, int stride, int width, int height)
    {
        private readonly int _off = off, _stride = stride, _width = width;
        /// <summary>The distance from the first value of the first row to the first value of the last one; negative if there is no row.</summary>
        private readonly int _last = (height - 1) * stride;

        public static TabArea OfCu(VvcFrameCtx fc, CodingUnit cu)
        {
            int log2 = fc.Ps.Sps.MinCbLog2SizeY, stride = fc.Ps.Pps.MinCbWidth;
            return new((cu.Y0 >> log2) * stride + (cu.X0 >> log2), stride, cu.CbWidth >> log2, cu.CbHeight >> log2);
        }

        public static TabArea OfTb(VvcFrameCtx fc, TransformBlock tb)
        {
            var sps = fc.Ps.Sps;
            int c = tb.CIdx, stride = fc.Ps.Pps.MinTuWidth;
            int width = tb.TbWidth << sps.Hshift[c], height = tb.TbHeight << sps.Vshift[c];
            return new((tb.Y0 >> MIN_TU_LOG2) * stride + (tb.X0 >> MIN_TU_LOG2), stride, Max(1, width >> MIN_TU_LOG2), height + MIN_TU_SIZE - 1 >> MIN_TU_LOG2);
        }

        public void Fill(HPtr<byte> a, int va)
        {
            if (_last < 0) return;
            uint v = (byte)va * 0x01010101u;
            switch (_width)
            {
                case 1: Rows<Row1>(a, v); break;
                case 2: Rows<Row2>(a, v); break;
                case 4: Rows<Row4>(a, v); break;
                case 8: Rows<Row8>(a, v); break;
                default: WideRows(a, v); break;
            }
        }

        public void Fill(HPtr<byte> a, int va, HPtr<byte> b, int vb)
        {
            if (_last < 0) return;
            uint v = (byte)va * 0x01010101u, w = (byte)vb * 0x01010101u;
            switch (_width)
            {
                case 1: Rows<Row1>(a, v, b, w); break;
                case 2: Rows<Row2>(a, v, b, w); break;
                case 4: Rows<Row4>(a, v, b, w); break;
                case 8: Rows<Row8>(a, v, b, w); break;
                default: WideRows(a, v); WideRows(b, w); break;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Rows<TRow>(HPtr<byte> a, uint v) where TRow : struct, IRow
        {
            var pa = a.A.AsSpan(a.O + _off);
            for (int o = 0; o <= _last; o += _stride) TRow.Put(pa, o, v);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Rows<TRow>(HPtr<byte> a, uint v, HPtr<byte> b, uint w) where TRow : struct, IRow
        {
            var pa = a.A.AsSpan(a.O + _off);
            var pb = b.A.AsSpan(b.O + _off);
            for (int o = 0; o <= _last; o += _stride)
            {
                TRow.Put(pa, o, v);
                TRow.Put(pb, o, w);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void WideRows(HPtr<byte> a, uint v)
        {
            for (int o = 0; o <= _last; o += _stride) Dsp.Simd.Fill((a + (_off + o)).Span(_width), (byte)v);
        }

        /// <summary>One row of 1, 2, 4 or 8 values, given the value four times.</summary>
        private interface IRow
        {
            static abstract void Put(Span<byte> d, int o, uint v);
        }

        private readonly struct Row1 : IRow
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Put(Span<byte> d, int o, uint v) => d[o] = (byte)v;
        }

        private readonly struct Row2 : IRow
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Put(Span<byte> d, int o, uint v) => BinaryPrimitives.WriteUInt16LittleEndian(d[o..], (ushort)v);
        }

        private readonly struct Row4 : IRow
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Put(Span<byte> d, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d[o..], v);
        }

        private readonly struct Row8 : IRow
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Put(Span<byte> d, int o, uint v) => BinaryPrimitives.WriteUInt64LittleEndian(d[o..], (ulong)v << 32 | v);
        }
    }

    internal static void SortModes(Span<int> cand) => cand.Sort();

    /// <summary>coding_tree[split - 1].</summary>
    private static int CodingTree(int split, VvcLocal lc, int x0, int y0, int w, int h, int qgOnY, int qgOnC, int cbSubDiv, int cqtDepth, int mttDepth, int depthOffset, int treeType, int modeType) => split switch
    {
        0 => CodingTreeTth(lc, x0, y0, w, h, qgOnY, qgOnC, cbSubDiv, cqtDepth, mttDepth, depthOffset, treeType, modeType),
        1 => CodingTreeBth(lc, x0, y0, w, h, qgOnY, qgOnC, cbSubDiv, cqtDepth, mttDepth, depthOffset, treeType, modeType),
        2 => CodingTreeTtv(lc, x0, y0, w, h, qgOnY, qgOnC, cbSubDiv, cqtDepth, mttDepth, depthOffset, treeType, modeType),
        3 => CodingTreeBtv(lc, x0, y0, w, h, qgOnY, qgOnC, cbSubDiv, cqtDepth, mttDepth, depthOffset, treeType, modeType),
        _ => CodingTreeQt(lc, x0, y0, w, h, qgOnY, qgOnC, cbSubDiv, cqtDepth, mttDepth, depthOffset, treeType, modeType),
    };

    // ------------------------------------------------------------------ inter

    internal static int HasInterLuma(CodingUnit cu) => cu.PredMode != MODE_INTRA && cu.PredMode != MODE_PLT && cu.TreeType != DUAL_TREE_CHROMA ? 1 : 0;

    private static bool IsInterLuma(CodingUnit cu) => (cu.PredMode is MODE_INTER or MODE_SKIP) && cu.TreeType != DUAL_TREE_CHROMA;

    private static long Sign(long a) => a > 0 ? 1 : -1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool SameMv(Mv a, Mv b) => a.X == b.X && a.Y == b.Y;

    internal static bool SameMvs(ReadOnlySpan<Mv> a, ReadOnlySpan<Mv> b, int n)
    {
        for (int i = 0; i < n; i++) if (a[i].X != b[i].X || a[i].Y != b[i].Y) return false;
        return true;
    }

    // ------------------------------------------------------------------ copies

    internal static void PutPalette(HPtr<byte> dst, int stride, HPtr<int> src, int w, int h, int ps)
    {
        for (int y = 0; y < h; y++, dst += stride, src += w)
        {
            var s = src.Span(w);
            if (ps == 0) for (int x = 0; x < s.Length; x++) dst[x] = (byte)s[x];
            else for (int x = 0; x < s.Length; x++) BinaryPrimitives.WriteUInt16LittleEndian(dst.Rest()[(2 * x)..], (ushort)s[x]);
        }
    }

    internal static void CopyCtb(HPtr<byte> dst, HPtr<byte> src, int width, int height, int dstStride, int srcStride)
    {
        byte[] d = dst.A!, s = src.A!;
        int o = dst.O, i = src.O;
        // the borders of the in-loop filters are 1 to 8 samples wide
        switch (width)
        {
            case 1:
                for (; height > 0; height--, o += dstStride, i += srcStride) d[o] = s[i];
                break;
            case 2:
                for (; height > 0; height--, o += dstStride, i += srcStride)
                    BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(o, 2), BinaryPrimitives.ReadUInt16LittleEndian(s.AsSpan(i, 2)));
                break;
            case 4:
                for (; height > 0; height--, o += dstStride, i += srcStride)
                    BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(o, 4), BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(i, 4)));
                break;
            case 6:
                for (; height > 0; height--, o += dstStride, i += srcStride)
                {
                    Span<byte> to = d.AsSpan(o, 6);
                    ReadOnlySpan<byte> from = s.AsSpan(i, 6);
                    uint v = BinaryPrimitives.ReadUInt32LittleEndian(from);
                    BinaryPrimitives.WriteUInt16LittleEndian(to[4..], BinaryPrimitives.ReadUInt16LittleEndian(from[4..]));
                    BinaryPrimitives.WriteUInt32LittleEndian(to, v);
                }
                break;
            case 8:
                for (; height > 0; height--, o += dstStride, i += srcStride)
                    BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan(o, 8), BinaryPrimitives.ReadUInt64LittleEndian(s.AsSpan(i, 8)));
                break;
            default:
                for (; height > 0; height--, o += dstStride, i += srcStride) s.AsSpan(i, width).CopyTo(d.AsSpan(o, width));
                break;
        }
    }

    internal static void CopyPixel(HPtr<byte> dst, HPtr<byte> src, int pixelShift)
    {
        dst[0] = src[0];
        if (pixelShift != 0) dst[1] = src[1];
    }

    /// <summary>Repeats a column of samples to the right.</summary>
    internal static void AlfExtendVert(HPtr<byte> dst, HPtr<byte> src, int pixelShift, int width, int height, int stride)
    {
        for (int y = 0; y < height; y++, dst += stride, src += stride)
        {
            var row = dst.Span(width << pixelShift);
            if (pixelShift == 0) row.Fill(src.V);
            else for (int x = 0; x < width; x++) (row[2 * x], row[2 * x + 1]) = (src[0], src[1]);
        }
    }
}
