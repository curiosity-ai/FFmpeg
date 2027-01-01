// The frame-level entry point (sws_scale_frame through graph.c with the legacy backend).
using SharpFF.Util;

namespace SharpFF.SwScale;

/// <summary>Scales and converts video frames; bit-exact with libswscale's C code paths.</summary>
public sealed class Scaler : IDisposable
{
    /// <summary>One context for a progressive picture, two for the fields of an interlaced one, none for a plain copy.</summary>
    private readonly SwsPass[] _passes;
    private readonly Frame? _srcField, _dstField;
    private readonly int _srcW, _srcH, _dstW, _dstH;
    private readonly PixelFormat _srcFmt, _dstFmt;

    public Scaler(int srcW, int srcH, PixelFormat srcFmt, int dstW, int dstH, PixelFormat dstFmt, ScalerOptions? options = null)
    {
        (_srcW, _srcH, _srcFmt, _dstW, _dstH, _dstFmt) = (srcW, srcH, srcFmt, dstW, dstH, dstFmt);
        if (srcFmt == PixelFormat.None || dstFmt == PixelFormat.None) throw SharpFFException.InvalidArgument("sws: no pixel format");
        var o = options ?? new ScalerOptions();
        var s = Side.Create(srcFmt, o.SrcColorSpace, o.SrcRange, o.SrcChromaLocation);
        var d = Side.Create(dstFmt, o.DstColorSpace, o.DstRange, o.DstChromaLocation);
        // ff_infer_chroma_loc
        if (s.Loc == 0 && s.Subsampled && d.Loc != 0) s.Loc = d.Loc;
        if (d.Loc == 0 && d.Subsampled && s.Loc != 0) d.Loc = s.Loc;
        _passes = [];
        if (srcFmt == dstFmt && srcW == dstW && srcH == dstH && s == d) return; // plain copy
        if (!o.Interlaced)
        {
            _passes = [Pass(-1)];
            return;
        }
        if (srcH < 2 || dstH < 2) throw SharpFFException.InvalidArgument("sws: interlaced frames need at least two lines");
        if (!BottomFits(srcH, s.SubY) || !BottomFits(dstH, d.SubY)) throw SharpFFException.InvalidArgument("sws: the bottom field has fewer chroma rows than its height requires");
        _passes = [Pass(0), Pass(1)];
        (_srcField, _dstField) = (new Frame(), new Frame());

        static bool BottomFits(int h, int sub) => 2 * MathUtil.CeilRShift(h >> 1, sub) <= MathUtil.CeilRShift(h, sub);

        SwsPass Pass(int field)
        {
            s.ChromaPos(field, out int shp, out int svp);
            d.ChromaPos(field, out int dhp, out int dvp);
            return new SwsPass(new SwsConfig
            {
                SrcW = srcW, SrcH = FieldHeight(srcH, field), DstW = dstW, DstH = FieldHeight(dstH, field), Src = srcFmt, Dst = dstFmt,
                Flags = o.Flags, Dither = o.Dither, P0 = o.Param0, P1 = o.Param1, LumaScaler = o.Scaler, ChromaScaler = o.ScalerSub, AlphaBlend = o.AlphaBlend, Gamma = o.Gamma,
                SrcRange = s.Range == ColorRange.Jpeg, DstRange = d.Range == ColorRange.Jpeg,
                SrcHPos = Pos(o.SrcHChromaPos, shp), SrcVPos = Pos(o.SrcVChromaPos, svp), DstHPos = Pos(o.DstHChromaPos, dhp), DstVPos = Pos(o.DstVChromaPos, dvp),
                InvTable = Tables.GetCoefficients(s.Csp), Table = Tables.GetCoefficients(d.Csp),
            });
        }

        // legacy_chr_pos; a side without subsampling has no position at all
        static int Pos(int set, int pos) => pos == NoPos || set == NoPos ? pos : set;
    }

    private const int NoPos = -513;

    /// <summary>Lines of the top (0) or bottom (1) field, or of the whole picture (-1).</summary>
    private static int FieldHeight(int h, int field) => field < 0 ? h : (h + 1 - field) >> 1;

    /// <summary>Colour properties of one side after ff_fmt_from_frame's sanitising.</summary>
    private record struct Side(int Csp, ColorRange Range, int Loc, int SubX, int SubY)
    {
        public readonly bool Subsampled => (SubX | SubY) != 0;

        public static Side Create(PixelFormat fmt, int csp, ColorRange range, int loc)
        {
            var f = FmtInfo.Get(fmt);
            var d = f.Desc;
            if (d.Has(PixFmtFlags.Rgb) || d.Has(PixFmtFlags.Palette) || d.Has(PixFmtFlags.Bayer)) (csp, range) = (0, ColorRange.Jpeg);
            else if (d.Has(PixFmtFlags.Xyz)) (csp, range) = (2, ColorRange.Unspecified);
            else if (d.NbComponents < 3) (csp, range) = (2, ColorRange.Jpeg);
            if (fmt is PixelFormat.Yuvj420p or PixelFormat.Yuvj411p or PixelFormat.Yuvj422p or PixelFormat.Yuvj440p or PixelFormat.Yuvj444p) range = ColorRange.Jpeg;
            if ((d.Log2ChromaW | d.Log2ChromaH) == 0) loc = 0;
            return new Side(csp, range, loc, d.Log2ChromaW, d.Log2ChromaH);
        }

        /// <summary>ff_sws_chroma_pos; <paramref name="field"/> is -1 for progressive pictures.</summary>
        public readonly void ChromaPos(int field, out int x, out int y)
        {
            int pos = (Loc == 0 ? 2 : Loc) - 1;
            x = (pos & 1) * 128 * ((1 << SubX) - 1);
            y = ((pos >> 1) ^ (pos < 4 ? 1 : 0)) * 128 * ((1 << SubY) - 1);
            if (field == 1) y += (256 << SubY) - 256; // chroma lies next to the even lines
            if (field >= 0) y >>= 1;
            if (SubX == 0) x = NoPos;
            if (SubY == 0) y = NoPos;
        }
    }

    /// <summary>Whether C's graph.c would put a 3D lookup table between the two sides (ff_infer_colors, ff_sws_color_map_noop). The port has no such tables.</summary>
    public static bool NeedsColorMap(PixelFormat srcFmt, int srcPrimaries, int srcTransfer, PixelFormat dstFmt, int dstPrimaries, int dstTransfer)
    {
        Sanitize(srcFmt, ref srcPrimaries, ref srcTransfer);
        Sanitize(dstFmt, ref dstPrimaries, ref dstTransfer);
        if (dstPrimaries == 2) dstPrimaries = srcPrimaries is 1 or 4 or 5 or 6 or 7 ? srcPrimaries : 1;
        if (srcPrimaries == 2) srcPrimaries = dstPrimaries is 1 or 4 or 5 or 6 or 7 ? dstPrimaries : 1;
        if (dstTransfer == 2) dstTransfer = srcTransfer is 2 or 16 or 18 ? 1 : srcTransfer;
        if (srcTransfer == 2) srcTransfer = dstTransfer is 2 or 16 or 18 ? 1 : dstTransfer;
        return srcPrimaries != dstPrimaries || srcTransfer != dstTransfer;

        static void Sanitize(PixelFormat f, ref int primaries, ref int transfer)
        {
            var d = PixelFormats.Get(f);
            if (d.Has(PixFmtFlags.Xyz)) (primaries, transfer) = (1, 17);
            else if (d.NbComponents < 3 && !d.Has(PixFmtFlags.Rgb) && !d.Has(PixFmtFlags.Palette) && !d.Has(PixFmtFlags.Bayer)) primaries = 2;
        }
    }

    /// <summary>True when input and output are identical and frames may be passed through.</summary>
    public bool IsNoop => _passes.Length == 0;

    /// <summary>sws_isSupportedInput / sws_isSupportedOutput.</summary>
    public static bool IsSupportedInput(PixelFormat f) => (uint)f < (uint)Tables.Support.Length && (Tables.Support[(int)f] & 1) != 0;
    public static bool IsSupportedOutput(PixelFormat f) => (uint)f < (uint)Tables.Support.Length && (Tables.Support[(int)f] & 2) != 0;

    /// <summary>Converts one frame; <paramref name="dst"/> is allocated when it has no buffers.</summary>
    public void Scale(Frame src, Frame dst)
    {
        if (src.Width != _srcW || src.Height != _srcH || src.PixelFormat != _srcFmt)
            throw SharpFFException.InvalidArgument("sws: frame does not match the scaler configuration");
        if (!dst.HasBuffers) dst.AllocVideo(_dstFmt, _dstW, _dstH);
        else if (dst.Width != _dstW || dst.Height != _dstH || dst.PixelFormat != _dstFmt)
            throw SharpFFException.InvalidArgument("sws: destination does not match the scaler configuration");
        if (_passes.Length == 0) src.CopyDataTo(dst);
        else if (_passes.Length == 1) _passes[0].Run(src, dst);
        else
        {
            for (int field = 0; field < 2; field++)
            {
                View(src, _srcField!, field);
                View(dst, _dstField!, field);
                _passes[field].Run(_srcField!, _dstField!);
            }
            _srcField!.Unref();
            _dstField!.Unref();
        }
    }

    /// <summary>Makes <paramref name="view"/> refer to every other line of a frame.</summary>
    private static void View(Frame f, Frame view, int field)
    {
        bool pal = PixelFormats.Get(f.PixelFormat).Has(PixFmtFlags.Palette);
        for (int p = 0; p < f.PlaneCount; p++)
        {
            var plane = f.Planes[p];
            plane.Buffer!.AddRef();
            if (!(pal && p == 1)) (plane.Offset, plane.Stride) = (plane.Offset + field * plane.Stride, 2 * plane.Stride);
            view.SetPlane(p, plane);
        }
        (view.Width, view.Height, view.PixelFormat) = (f.Width, FieldHeight(f.Height, field), f.PixelFormat);
    }

    public void Dispose()
    {
        foreach (var p in _passes) p.Dispose();
        _srcField?.Dispose();
        _dstField?.Dispose();
    }
}
