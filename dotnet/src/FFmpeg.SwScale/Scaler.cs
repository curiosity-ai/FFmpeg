// The frame-level entry point (sws_scale_frame through graph.c with the legacy backend).
using FFmpeg.Util;

namespace FFmpeg.SwScale;

/// <summary>Scales and converts video frames; bit-exact with libswscale's C code paths.</summary>
public sealed class Scaler : IDisposable
{
    private readonly SwsPass? _pass;
    private readonly int _srcW, _srcH, _dstW, _dstH;
    private readonly PixelFormat _srcFmt, _dstFmt;

    public Scaler(int srcW, int srcH, PixelFormat srcFmt, int dstW, int dstH, PixelFormat dstFmt, ScalerOptions? options = null)
    {
        (_srcW, _srcH, _srcFmt, _dstW, _dstH, _dstFmt) = (srcW, srcH, srcFmt, dstW, dstH, dstFmt);
        if (srcFmt == PixelFormat.None || dstFmt == PixelFormat.None) throw FFmpegException.InvalidArgument("sws: no pixel format");
        var o = options ?? new ScalerOptions();
        var s = Side.Create(srcFmt, o.SrcColorSpace, o.SrcRange, o.SrcChromaLocation);
        var d = Side.Create(dstFmt, o.DstColorSpace, o.DstRange, o.DstChromaLocation);
        // ff_infer_chroma_loc
        if (s.Loc == 0 && s.Subsampled && d.Loc != 0) s.Loc = d.Loc;
        if (d.Loc == 0 && d.Subsampled && s.Loc != 0) d.Loc = s.Loc;
        if (srcFmt == dstFmt && srcW == dstW && srcH == dstH && s == d) return; // plain copy
        s.ChromaPos(out int shp, out int svp);
        d.ChromaPos(out int dhp, out int dvp);
        _pass = new SwsPass(new SwsConfig
        {
            SrcW = srcW, SrcH = srcH, DstW = dstW, DstH = dstH, Src = srcFmt, Dst = dstFmt, Flags = o.Flags, Dither = o.Dither, P0 = o.Param0, P1 = o.Param1,
            SrcRange = s.Range == ColorRange.Jpeg, DstRange = d.Range == ColorRange.Jpeg,
            SrcHPos = shp, SrcVPos = svp, DstHPos = dhp, DstVPos = dvp,
            InvTable = Tables.GetCoefficients(s.Csp), Table = Tables.GetCoefficients(d.Csp),
        });
    }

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

        /// <summary>ff_sws_chroma_pos.</summary>
        public readonly void ChromaPos(out int x, out int y)
        {
            int pos = (Loc == 0 ? 2 : Loc) - 1;
            x = (pos & 1) * 128 * ((1 << SubX) - 1);
            y = ((pos >> 1) ^ (pos < 4 ? 1 : 0)) * 128 * ((1 << SubY) - 1);
            if (SubX == 0) x = -513;
            if (SubY == 0) y = -513;
        }
    }

    /// <summary>True when input and output are identical and frames may be passed through.</summary>
    public bool IsNoop => _pass is null;

    /// <summary>sws_isSupportedInput / sws_isSupportedOutput, restricted to what this port implements.</summary>
    public static bool IsSupportedInput(PixelFormat f) => IsPorted(f) && (Tables.Support[(int)f] & 1) != 0;
    public static bool IsSupportedOutput(PixelFormat f) => IsPorted(f) && (Tables.Support[(int)f] & 2) != 0;
    private static bool IsPorted(PixelFormat f) => (uint)f < (uint)Tables.Support.Length && PixelFormats.TryGet(f) is { } d && !d.Has(PixFmtFlags.Bayer) && !d.Has(PixFmtFlags.Float) && !d.Has(PixFmtFlags.Xyz);

    /// <summary>Converts one frame; <paramref name="dst"/> is allocated when it has no buffers.</summary>
    public void Scale(Frame src, Frame dst)
    {
        if (src.Width != _srcW || src.Height != _srcH || src.PixelFormat != _srcFmt)
            throw FFmpegException.InvalidArgument("sws: frame does not match the scaler configuration");
        if (!dst.HasBuffers) dst.AllocVideo(_dstFmt, _dstW, _dstH);
        else if (dst.Width != _dstW || dst.Height != _dstH || dst.PixelFormat != _dstFmt)
            throw FFmpegException.InvalidArgument("sws: destination does not match the scaler configuration");
        if (_pass is null) src.CopyDataTo(dst);
        else _pass.Run(src, dst);
    }

    public void Dispose() => _pass?.Dispose();
}
