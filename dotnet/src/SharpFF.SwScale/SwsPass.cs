// One scaling context: ff_sws_init_single_context, sws_setColorspaceDetails (utils.c) and ff_swscale (swscale.c).
using SharpFF.Util;
using static SharpFF.Util.PixelFormat;

namespace SharpFF.SwScale;

/// <summary>The per-context configuration (the option part of SwsContext).</summary>
internal sealed record SwsConfig
{
    public required int SrcW, SrcH, DstW, DstH;
    public required PixelFormat Src, Dst;
    public required SwsFlags Flags;
    public required SwsDither Dither;
    public double P0 = ScalerOptions.DefaultParam, P1 = ScalerOptions.DefaultParam;
    public bool SrcRange, DstRange;
    /// <summary>False for contexts that libswscale creates internally and never passes to sws_setColorspaceDetails.</summary>
    public bool HasDetails = true;
    public int SrcHPos = -513, SrcVPos = -513, DstHPos = -513, DstVPos = -513;
    /// <summary>Flags that replace the scaler in <see cref="Flags"/>; contexts of a cascade do not get them.</summary>
    public SwsFlags LumaScaler, ChromaScaler;
    public SwsAlphaBlend AlphaBlend;
    public bool Gamma;
    /// <summary>The middle context of a gamma cascade (is_internal_gamma).</summary>
    public bool InternalGamma;
    public int[] InvTable = Tables.Yuv2RgbCoeffs[5], Table = Tables.Yuv2RgbCoeffs[5];
}

internal sealed class SwsPass : IDisposable
{
    private readonly FmtInfo _s, _d;
    private readonly int _srcW, _srcH, _dstW, _dstH, _src0Alpha;
    private SwsPass[]? _cascade;
    private Frame[]? _tmp;
    private readonly Unscaled? _unscaled;
    private readonly AlphaBlendAway? _blend;
    private readonly bool _gamma;
    private readonly Frame? _alphaTmp;

    // scaler state
    private readonly int _chrSrcW, _chrSrcH, _chrDstW, _chrDstH, _chrDstVSub, _sh15, _sh19;
    private readonly bool _hi, _needAlpha, _chromaScale, _dstBE;
    private readonly HFilter _hLum = null!, _hChr = null!;
    private readonly SwsFilter _vLum = null!, _vChr = null!;
    private readonly RangeConvert? _range;
    private readonly InputReader _in = null!;
    private readonly PackedOutput? _packed;
    private readonly Ring _lum = null!, _alp = null!, _u = null!, _v = null!;
    private readonly byte[] _b0 = null!, _b1 = null!;
    private readonly ushort[] _s0 = null!, _s1 = null!;
    private readonly int[] _tmpInt = null!, _offs = null!, _offs2 = null!;
    private readonly byte[] _pu = null!, _pv = null!;
    private readonly Frame? _xyzTmp;
    private readonly bool _dstXyz, _roundXyz;

    /// <summary>A circular buffer of horizontally scaled lines.</summary>
    private sealed class Ring(int lines, int width, bool hi)
    {
        public readonly int Lines = lines, Stride = MathUtil.Align(width + Vertical.Pad, 32);
        public readonly short[] S = hi ? [] : new short[lines * MathUtil.Align(width + Vertical.Pad, 32)];
        public readonly int[] L = hi ? new int[lines * MathUtil.Align(width + Vertical.Pad, 32)] : [];
        public Span<short> Short(int y) => S.AsSpan(y % Lines * Stride, Stride);
        public Span<int> Int(int y) => L.AsSpan(y % Lines * Stride, Stride);
    }

    public PixelFormat DstFormat => _d.Fmt;

    public SwsPass(SwsConfig c)
    {
        var flags = c.Flags;
        var dither = c.Dither;
        bool srcRange = c.SrcRange, dstRange = c.DstRange;
        var srcF = FmtInfo.Unjpeg(c.Src, ref srcRange);
        var dstF = FmtInfo.Unjpeg(c.Dst, ref dstRange);
        srcF = FmtInfo.Handle0Alpha(srcF, out _src0Alpha);
        dstF = FmtInfo.Handle0Alpha(dstF, out int dst0Alpha);
        bool srcXyz = HandleXyz(ref srcF), dstXyz = HandleXyz(ref dstF);
        _s = FmtInfo.Get(srcF);
        _d = FmtInfo.Get(dstF);
        (_srcW, _srcH, _dstW, _dstH) = (c.SrcW, c.SrcH, c.DstW, c.DstH);
        if (!_s.IsYuv && !_s.IsGray) srcRange = false; else if (_s.IsFloat) srcRange = true;
        if (!_d.IsYuv && !_d.IsGray) dstRange = false; else if (_d.IsFloat) dstRange = true;
        bool unscaled = _srcW == _dstW && _srcH == _dstH;
        bool endianOnly = unscaled && FmtInfo.SwapEndian(srcF) == dstF && (Tables.Support[(int)srcF] & 4) != 0;
        if (!endianOnly)
        {
            if ((Tables.Support[(int)srcF] & 1) == 0) throw SharpFFException.NotSupported($"{_s.Desc.Name} is not supported as input pixel format");
            if ((Tables.Support[(int)dstF] & 2) == 0) throw SharpFFException.NotSupported($"{_d.Desc.Name} is not supported as output pixel format");
        }
        if (_srcW < 1 || _srcH < 1 || _dstW < 1 || _dstH < 1) throw SharpFFException.InvalidArgument("sws: invalid dimensions");

        var scaler = flags & SwsFlags.ScalerMask;
        if (scaler == 0) { flags |= SwsFlags.Bicubic; scaler = SwsFlags.Bicubic; }
        else if (!int.IsPow2((int)scaler)) throw SharpFFException.InvalidArgument("sws: exactly one scaler algorithm must be chosen");
        if (scaler == SwsFlags.FastBilinear && (_srcW < 8 || _dstW <= 8 || _srcW >= 65536))
        {
            flags ^= SwsFlags.FastBilinear | SwsFlags.Bilinear;
            scaler = SwsFlags.Bilinear;
        }
        bool bicublin = scaler == SwsFlags.Bicublin;
        var chrSet = c.ChromaScaler != 0 ? c.ChromaScaler : c.LumaScaler;
        var lumScaler = c.LumaScaler != 0 ? c.LumaScaler : bicublin ? SwsFlags.Bicubic : scaler;
        var chrScaler = chrSet != 0 ? chrSet : bicublin ? SwsFlags.Bilinear : scaler;
        bool matrixDiffers = (_s.IsYuv | _s.IsGray) && (_d.IsYuv | _d.IsGray) && !c.InvTable.AsSpan().SequenceEqual(c.Table);
        _gamma = c.InternalGamma;

        // chroma subsampling decisions
        int chrSrcH = _s.Desc.Log2ChromaW, chrSrcV = _s.Desc.Log2ChromaH, chrDstH = _d.Desc.Log2ChromaW, chrDstV = _d.Desc.Log2ChromaH;
        _resetErrors = (flags & SwsFlags.BitExact) != 0;
        if (_d.IsAnyRgb && (flags & SwsFlags.FullChromaInt) == 0)
        {
            if ((_dstW & 1) != 0) flags |= SwsFlags.FullChromaInt;
            if (chrSrcH == 0 && chrSrcV == 0 && dither != SwsDither.Bayer && (flags & SwsFlags.FastBilinear) == 0) flags |= SwsFlags.FullChromaInt;
        }
        if (dither == SwsDither.Auto && (flags & SwsFlags.ErrorDiffusion) != 0) dither = SwsDither.ErrorDiffusion;
        if (dstF is Bgr4_byte or Rgb4_byte or Bgr8 or Rgb8)
        {
            if (dither == SwsDither.Auto) dither = (flags & SwsFlags.FullChromaInt) != 0 ? SwsDither.ErrorDiffusion : SwsDither.Bayer;
            if ((flags & SwsFlags.FullChromaInt) == 0 && dither is SwsDither.ErrorDiffusion or SwsDither.ADither or SwsDither.XDither or SwsDither.None
                && (flags & SwsFlags.FullChromaInt) == 0) flags |= SwsFlags.FullChromaInt;
            if ((flags & SwsFlags.FullChromaInt) != 0 && dither == SwsDither.Bayer) dither = SwsDither.ErrorDiffusion;
        }
        if (_d.IsPlanarRgb) flags |= SwsFlags.FullChromaInt;
        if (_d.IsAnyRgb && !_d.IsPlanarRgb && !(dstF is Rgba64le or Rgba64be or Bgra64le or Bgra64be or Rgb48le or Rgb48be or Bgr48le or Bgr48be or
            Rgba or Argb or Bgra or Abgr or Rgb24 or Bgr24 or Bgr4_byte or Rgb4_byte or Bgr8 or Rgb8 or X2rgb10le or X2bgr10le or Rgbf32le or Rgbf32be or Rgbaf32le or Rgbaf32be))
            flags &= ~SwsFlags.FullChromaInt;
        bool full = (flags & SwsFlags.FullChromaInt) != 0;
        if (_d.IsAnyRgb && !full) chrDstH = 1;
        bool halfIn = false;
        if (_s.IsAnyRgb && (_srcW & 1) == 0 && (flags & SwsFlags.FullChromaInp) == 0 && !NoHalfInput(_s) &&
            ((_dstW >> chrDstH) <= (_srcW >> 1) || (flags & SwsFlags.FastBilinear) != 0))
        {
            chrSrcH = 1;
            halfIn = true;
        }
        _chrDstVSub = chrDstV;
        _chrSrcW = MathUtil.CeilRShift(_srcW, chrSrcH);
        _chrSrcH = MathUtil.CeilRShift(_srcH, chrSrcV);
        _chrDstW = MathUtil.CeilRShift(_dstW, chrDstH);
        _chrDstH = MathUtil.CeilRShift(_dstH, chrDstV);

        int srcBpc = Math.Max(_s.Depth, 8), dstBpc = Math.Max(_d.Depth, 8);
        if (_s.IsAnyRgb || srcF == Pal8) srcBpc = 16;
        _hi = dstBpc > 14;
        int lumXInc = (int)((((long)_srcW << 16) + (_dstW >> 1)) / _dstW), lumYInc = (int)((((long)_srcH << 16) + (_dstH >> 1)) / _dstH);
        int chrXInc = (int)((((long)_chrSrcW << 16) + (_chrDstW >> 1)) / _chrDstW), chrYInc = (int)((((long)_chrSrcH << 16) + (_chrDstH >> 1)) / _chrDstH);
        if ((flags & SwsFlags.FastBilinear) != 0 && dstBpc <= 14)
        {
            lumXInc = (int)(((long)(_srcW - 2) << 16) / (_dstW - 2)) - 20;
            chrXInc = _chrDstW > 2 ? (int)(((long)(_chrSrcW - 2) << 16) / (_chrDstW - 2)) - 20 : chrXInc;
        }
        if (Math.Min(Math.Min(lumXInc, lumYInc), Math.Min(chrXInc, chrYInc)) < 10) throw SharpFFException.InvalidArgument("sws: scaling ratio out of range");

        // what libswscale passes on to the contexts it creates itself; only one of them gets the colour details
        var def = Tables.Yuv2RgbCoeffs[5];
        var sub = c with
        {
            Src = srcF, Dst = dstF, Flags = flags, Dither = SwsDither.Auto, LumaScaler = 0, ChromaScaler = 0, AlphaBlend = SwsAlphaBlend.None, Gamma = false, InternalGamma = false,
            SrcHPos = -513, SrcVPos = -513, DstHPos = -513, DstVPos = -513, HasDetails = false, SrcRange = false, DstRange = false, InvTable = def, Table = def,
        };
        var main = c.HasDetails ? sub with { HasDetails = true, SrcRange = srcRange, DstRange = dstRange, InvTable = c.InvTable, Table = c.Table } : sub;

        if (!unscaled && c.Gamma && (srcF != Rgba64le || dstF != Rgba64le))
        {
            var toLinear = new SwsPass(main with { DstW = _srcW, DstH = _srcH, Dst = Rgba64le, SrcHPos = c.SrcHPos, SrcVPos = c.SrcVPos });
            var scale = new SwsPass(sub with { Src = Rgba64le, Dst = Rgba64le, InternalGamma = true });
            _cascade = dstF == Rgba64le ? [toLinear, scale] :
                [toLinear, scale, new SwsPass(sub with { SrcW = _dstW, SrcH = _dstH, Src = Rgba64le, DstHPos = c.DstHPos, DstVPos = c.DstVPos })];
            _tmp = dstF == Rgba64le ? [NewFrame(Rgba64le, _srcW, _srcH)] : [NewFrame(Rgba64le, _srcW, _srcH), NewFrame(Rgba64le, _dstW, _dstH)];
            return;
        }

        if (unscaled && !_s.IsGray)
        {
            if (_d.Desc.Log2ChromaW != 0 && FilterInit.CenterOffset(chrSrcH, c.SrcHPos) != FilterInit.CenterOffset(chrDstH, c.DstHPos)) unscaled = false;
            if (_d.Desc.Log2ChromaH != 0 && FilterInit.CenterOffset(chrSrcV, c.SrcVPos) != FilterInit.CenterOffset(chrDstV, c.DstVPos)) unscaled = false;
        }
        if (_s.IsBayer && !_d.IsBayer && (!unscaled || !(dstF is Rgb24 or Yuv420p or Rgb48le)))
        {
            // demosaic first; the second context keeps the default colour space and range like in C
            var tf = _s.Desc.Comp[0].Step == 2 ? Rgb48le : Rgb24;
            _cascade =
            [
                new SwsPass(main with { DstW = _srcW, DstH = _srcH, Dst = tf, SrcRange = false, DstRange = false }),
                new SwsPass(sub with { Src = tf, DstHPos = c.DstHPos, DstVPos = c.DstVPos }),
            ];
            _tmp = [NewFrame(tf, _srcW, _srcH)];
            return;
        }

        if (c.AlphaBlend != SwsAlphaBlend.None && _src0Alpha == 0 && _s.IsAlpha && !_d.IsAlpha && AlphaBlendAway.Target(srcF) is not None and var opaque)
        {
            if (!unscaled || dstF != opaque || srcRange != dstRange)
            {
                _cascade =
                [
                    new SwsPass(sub with { DstW = _srcW, DstH = _srcH, Dst = opaque, AlphaBlend = c.AlphaBlend }),
                    new SwsPass(main with { Src = opaque, SrcRange = srcRange, DstRange = dstRange, SrcHPos = c.SrcHPos, SrcVPos = c.SrcVPos, DstHPos = c.DstHPos, DstVPos = c.DstVPos }),
                ];
                _tmp = [NewFrame(opaque, _srcW, _srcH)];
                return;
            }
            if (!matrixDiffers)
            {
                _blend = new AlphaBlendAway(_s, _srcW, _srcH, c.AlphaBlend == SwsAlphaBlend.Checkerboard);
                return;
            }
        }
        if (unscaled && matrixDiffers)
        {
            ThroughRgb();
            return;
        }

        bool needRgbOut = !_d.IsYuv && !_d.IsGray;
        var rgb2yuv = new Rgb2Yuv(c.Table);
        var yuv2rgb = needRgbOut ? new Yuv2Rgb(c.InvTable, srcRange, _d, _s.IsAlpha) : null;
        if (_src0Alpha != 0 && dst0Alpha == 0 && _d.IsAlpha) _alphaTmp = NewFrame(srcF, _srcW, _srcH);
        if (srcXyz && !dstXyz) _xyzTmp = NewFrame(srcF, _srcW, _srcH);
        _dstXyz = dstXyz && !srcXyz;

        if (unscaled && (srcRange == dstRange || _d.IsAnyRgb || _s.IsBayer))
        {
            _unscaled = Unscaled.TryCreate(_s, _d, _srcW, _srcH, flags, dither, srcRange, chrDstH, chrDstV, chrSrcH, chrSrcV, rgb2yuv, yuv2rgb);
            if (_unscaled is not null) return;
        }

        var hl = FilterInit.Create(lumXInc, _srcW, _dstW, 4, 1 << 14, lumScaler, flags, c.P0, c.P1, FilterInit.LocalPos(0, 0), FilterInit.LocalPos(0, 0));
        var hc = FilterInit.Create(chrXInc, _chrSrcW, _chrDstW, 4, 1 << 14, chrScaler, flags, c.P0, c.P1,
            FilterInit.LocalPos(chrSrcH, c.SrcHPos), FilterInit.LocalPos(chrDstH, c.DstHPos));
        var vl = FilterInit.Create(lumYInc, _srcH, _dstH, 2, 1 << 12, lumScaler, flags, c.P0, c.P1, FilterInit.LocalPos(0, 0), FilterInit.LocalPos(0, 0));
        var vc = FilterInit.Create(chrYInc, _chrSrcH, _chrDstH, 2, 1 << 12, chrScaler, flags, c.P0, c.P1,
            FilterInit.LocalPos(chrSrcV, c.SrcVPos), FilterInit.LocalPos(chrDstV, c.DstVPos));
        if (hl is null || hc is null || vl is null || vc is null)
        {
            if (_srcW * (long)_srcH <= _dstW * (long)_dstH * 4) throw SharpFFException.InvalidArgument("sws: initFilter failed");
            int tw = (int)Math.Sqrt(_srcW * (long)_dstW), th = (int)Math.Sqrt(_srcH * (long)_dstH);
            var tf = _s.IsAlpha ? Yuva420p : Yuv420p;
            _cascade =
            [
                new SwsPass(main with { DstW = tw, DstH = th, Dst = tf, SrcHPos = c.SrcHPos, SrcVPos = c.SrcVPos }),
                new SwsPass(sub with { SrcW = tw, SrcH = th, Src = tf, DstHPos = c.DstHPos, DstVPos = c.DstVPos }),
            ];
            _tmp = [NewFrame(tf, tw, th)];
            return;
        }
        if (matrixDiffers)
        {
            ThroughRgb();
            return;
        }
        _hLum = new HFilter(hl, _srcW, _dstW);
        _hChr = new HFilter(hc, _chrSrcW, _chrDstW);
        (_vLum, _vChr) = (vl, vc);
        _needAlpha = _s.IsAlpha && _d.IsAlpha;
        _chromaScale = !(_s.IsGray || _d.IsGray || _s.IsMono);
        if (srcRange != dstRange && !_d.IsAnyRgb) _range = new RangeConvert(dstBpc, srcRange);
        bool rgbSrc = _s.IsAnyRgb || srcF == Pal8;
        int depth = _s.Desc.Comp[0].Depth;
        _sh15 = depth - 1;
        if (_sh15 < 15) { if (rgbSrc) _sh15 = 13; }
        _sh19 = depth - 1 - 4;
        if (rgbSrc && depth < 16) _sh19 = 9;
        if (_s.IsFloat) (_sh15, _sh19) = (15, 11); // float lines are read as 16 bit
        _roundXyz = srcXyz && dstXyz;

        _in = new InputReader(_s, rgb2yuv, _srcW, srcBpc == 8, halfIn);
        bool planarOut = (_d.IsPlanarYuv || (_d.IsGray && !_d.IsAlpha)) && !_d.IsPacked;
        if (!planarOut) _packed = new PackedOutput(_d, _dstW, full, dither, _needAlpha, yuv2rgb);
        _dstBE = _d.BE;
        _lum = new Ring(vl.Size, _dstW, _hi);
        if (_needAlpha) _alp = new Ring(vl.Size, _dstW, _hi);
        _u = new Ring(vc.Size, _chrDstW, _hi);
        _v = new Ring(vc.Size, _chrDstW, _hi);
        if (!_chromaScale)
        {
            _u.S.AsSpan().Fill(1 << 14);
            _v.S.AsSpan().Fill(1 << 14);
            _u.L.AsSpan().Fill(1 << 18);
            _v.L.AsSpan().Fill(1 << 18);
        }
        int sw = MathUtil.Align(_srcW, 32) + 64;
        _b0 = srcBpc == 8 ? new byte[sw] : [];
        _b1 = srcBpc == 8 ? new byte[sw] : [];
        _s0 = srcBpc == 8 ? [] : new ushort[sw];
        _s1 = srcBpc == 8 ? [] : new ushort[sw];
        _offs = new int[Math.Max(vl.Size, vc.Size)];
        _offs2 = new int[Math.Max(vl.Size, vc.Size)];
        _tmpInt = planarOut && _d.Depth >= 16 ? new int[_dstW + Vertical.Pad] : [];
        if (_d.IsSemiPlanar)
        {
            _pu = new byte[2 * _chrDstW + 64];
            _pv = new byte[2 * _chrDstW + 64];
        }

        // sws_setColorspaceDetails: different matrices go through RGB
        void ThroughRgb()
        {
            bool alpha = _s.IsAlpha && _d.IsAlpha;
            var tmpF = _d.IsN || _d.Is16 ? alpha ? Bgra64le : Bgr48le : alpha ? Bgra : Bgr24;
            bool small = _srcW * (long)_srcH > _dstW * (long)_dstH;
            int tw = small ? _dstW : _srcW, th = small ? _dstH : _srcH;
            _cascade =
            [
                new SwsPass(main with { DstW = tw, DstH = th, Dst = tmpF, AlphaBlend = c.AlphaBlend, SrcHPos = c.SrcHPos, SrcVPos = c.SrcVPos }),
                new SwsPass(main with { SrcW = tw, SrcH = th, Src = tmpF, DstHPos = c.DstHPos, DstVPos = c.DstVPos }),
            ];
            _tmp = [NewFrame(tmpF, tw, th)];
        }
    }

    private static bool NoHalfInput(FmtInfo f) => f.Fmt is Rgb8 or Bgr8 or Rgb4 or Bgr4 or Rgb4_byte or Bgr4_byte || (f.IsPlanarRgb && f.Depth > 8);

    private static Frame NewFrame(PixelFormat f, int w, int h)
    {
        var r = new Frame();
        r.AllocVideo(f, w, h);
        return r;
    }

    public void Run(Frame src, Frame dst)
    {
        if (_cascade is not null)
        {
            for (int i = 0; i < _cascade.Length; i++) _cascade[i].Run(i == 0 ? src : _tmp![i - 1], i == _cascade.Length - 1 ? dst : _tmp![i]);
            return;
        }
        if (_blend is not null)
        {
            _blend.Run(src, dst);
            return;
        }
        if (_gamma) GammaTable.Apply(src, _srcW, _srcH, GammaTable.Input);
        if (_alphaTmp is not null)
        {
            int x = _src0Alpha - 1, n = 4 * _srcW;
            for (int y = 0; y < _srcH; y++)
            {
                var d = _alphaTmp.Row(0, y, n);
                src.Row(0, y, n).CopyTo(d);
                for (int i = x; i < d.Length; i += 4) d[i] = 0xff;
            }
            src = _alphaTmp;
        }
        if (_xyzTmp is not null)
        {
            for (int y = 0; y < _srcH; y++) Xyz.ToRgb.Row(src.Row(0, y, 6 * _srcW), _xyzTmp.Row(0, y, 6 * _srcW), _srcW, _s.BE);
            src = _xyzTmp;
        }
        if (_unscaled is not null) _unscaled.Run(src, dst);
        else
        {
            Scale(src, dst);
            if (_gamma) GammaTable.Apply(dst, _dstW, _dstH, GammaTable.Output);
            if (_roundXyz) for (int y = 0; y < _dstH; y++) Xyz.Round12(dst.Row(0, y, 6 * _dstW), _d.BE);
        }
        if (!_dstXyz) return;
        for (int y = 0; y < _dstH; y++)
        {
            var row = dst.Row(0, y, 6 * _dstW);
            Xyz.ToXyz.Row(row, row, _dstW, _d.BE);
        }
    }

    /// <summary>handle_xyz: XYZ is scaled as if it were RGB48.</summary>
    private static bool HandleXyz(ref PixelFormat f)
    {
        if (f is not (Xyz12le or Xyz12be)) return false;
        f = f == Xyz12le ? Rgb48le : Rgb48be;
        return true;
    }

    private void LumaLine(Frame src, int y)
    {
        if (_in.Is8)
        {
            var s = _in.Luma8(src, y, _srcW, _b0);
            if (_hi) _hLum.Scale8To19(s, _lum.Int(y)); else _hLum.Scale8To15(s, _lum.Short(y));
        }
        else
        {
            _in.Luma16(src, y, _srcW, _s0);
            if (_hi) _hLum.Scale16To19(_s0, _lum.Int(y), _sh19); else _hLum.Scale16To15(_s0, _lum.Short(y), _sh15);
        }
        if (_range is not null) { if (_hi) _range.Luma(_lum.Int(y)[.._dstW]); else _range.Luma(_lum.Short(y)[.._dstW]); }
        // the C filter tables repeat the last output, which odd-width packed writers rely on
        if (_hi) _lum.Int(y).Slice(_dstW, 8).Fill(_lum.Int(y)[_dstW - 1]); else _lum.Short(y).Slice(_dstW, 8).Fill(_lum.Short(y)[_dstW - 1]);
        if (!_needAlpha) return;
        if (_in.Is8)
        {
            var s = _in.Alpha8(src, y, _srcW, _b0);
            if (_hi) _hLum.Scale8To19(s, _alp.Int(y)); else _hLum.Scale8To15(s, _alp.Short(y));
        }
        else
        {
            _in.Alpha16(src, y, _srcW, _s0);
            if (_hi) _hLum.Scale16To19(_s0, _alp.Int(y), _sh19); else _hLum.Scale16To15(_s0, _alp.Short(y), _sh15);
        }
    }

    private void ChromaLine(Frame src, int y)
    {
        if (_in.Is8)
        {
            _in.Chroma8(src, y, _chrSrcW, _b0, _b1, out var u, out var v);
            if (_hi)
            {
                _hChr.Scale8To19(u, _u.Int(y));
                _hChr.Scale8To19(v, _v.Int(y));
            }
            else
            {
                _hChr.Scale8To15(u, _u.Short(y));
                _hChr.Scale8To15(v, _v.Short(y));
            }
        }
        else
        {
            _in.Chroma16(src, y, _chrSrcW, _s0, _s1);
            if (_hi)
            {
                _hChr.Scale16To19(_s0, _u.Int(y), _sh19);
                _hChr.Scale16To19(_s1, _v.Int(y), _sh19);
            }
            else
            {
                _hChr.Scale16To15(_s0, _u.Short(y), _sh15);
                _hChr.Scale16To15(_s1, _v.Short(y), _sh15);
            }
        }
        if (_range is null) return;
        if (_hi)
        {
            _range.Chroma(_u.Int(y)[.._chrDstW]);
            _range.Chroma(_v.Int(y)[.._chrDstW]);
        }
        else
        {
            _range.Chroma(_u.Short(y)[.._chrDstW]);
            _range.Chroma(_v.Short(y)[.._chrDstW]);
        }
    }

    private static VLines Lines(Ring r, ReadOnlySpan<int> offs, ReadOnlySpan<short> coefs) => new(r.S, r.L, offs, coefs);

    /// <summary>Error diffusion carries over from frame to frame unless SWS_BITEXACT is set.</summary>
    private readonly bool _resetErrors;

    private void Scale(Frame src, Frame dst)
    {
        _in.BeginFrame(src);
        if (_resetErrors) _packed?.ResetErrors();
        int lastLum = -1, lastChr = -1, ls = _vLum.Size, cs = _vChr.Size;
        bool chroma = _chromaScale && !(_packed?.LumaOnly ?? false) && !(_packed is null && _d.Desc.NbComponents < 3);
        bool dith = _s.IsN || _s.Is16;
        int dstDepth = _d.Desc.Comp[0].Depth, msb = _d.Desc.Comp[0].Shift;
        int vMask = (1 << _chrDstVSub) - 1;
        ReadOnlySpan<byte> flat = [64, 64, 64, 64, 64, 64, 64, 64];
        bool fillAlpha = _d.IsPlanar && _d.IsAlpha && !_needAlpha && dst.PlaneCount > 3;
        for (int y = 0; y < _dstH; y++)
        {
            int cy = y >> _chrDstVSub;
            int first = Math.Max(1 - ls, _vLum.Pos[y]), cfirst = Math.Max(1 - cs, _vChr.Pos[cy]);
            int need = Math.Min(first + ls, _srcH) - 1;
            for (int l = Math.Max(lastLum + 1, first); l <= need; l++) { LumaLine(src, l); }
            lastLum = Math.Max(lastLum, need);
            if (chroma)
            {
                need = Math.Min(cfirst + cs, _chrSrcH) - 1;
                for (int l = Math.Max(lastChr + 1, cfirst); l <= need; l++) ChromaLine(src, l);
                lastChr = Math.Max(lastChr, need);
            }
            for (int j = 0; j < ls; j++) _offs[j] = Math.Clamp(first + j, 0, _srcH - 1) % _lum.Lines * _lum.Stride;
            for (int j = 0; j < cs; j++) _offs2[j] = Math.Clamp(cfirst + j, 0, _chrSrcH - 1) % _u.Lines * _u.Stride;
            var lc = _vLum.Coeffs.AsSpan(y * ls, ls);
            var cc = _vChr.Coeffs.AsSpan(cy * cs, cs);
            var lo = _offs.AsSpan(0, ls);
            var co = _offs2.AsSpan(0, cs);
            var ld = dith ? Tables.Dither8x8_128.Slice((y & 7) * 8, 8) : flat;
            var cd = dith ? Tables.Dither8x8_128.Slice((cy & 7) * 8, 8) : flat;
            var vl = Lines(_lum, lo, lc);
            var vu = Lines(_u, co, cc);
            var vv = Lines(_v, co, cc);
            var va = _needAlpha ? Lines(_alp, lo, lc) : default;
            if (_packed is not null)
            {
                _packed.Write(dst, y, vl, vu, vv, va);
                continue;
            }
            int bytes = dstDepth == 32 ? 4 : dstDepth > 8 ? 2 : 1;
            Plane(vl, dst.Row(0, y, bytes * _dstW), _dstW, ld, 0, dstDepth, msb);
            if ((y & vMask) == 0 && _d.Desc.NbComponents >= 3)
            {
                if (_d.IsSemiPlanar)
                {
                    var row = dst.Row(1, cy, 2 * bytes * _chrDstW);
                    int cs0 = _d.Desc.Comp[1].Shift;
                    Plane(vu, _pu, _chrDstW, cd, 0, dstDepth, cs0);
                    Plane(vv, _pv, _chrDstW, cd, 3, dstDepth, cs0);
                    var (a, b) = _d.IsSwappedChroma ? (_pv, _pu) : (_pu, _pv);
                    if (bytes == 2) Pixels.Interleave16(a, b, row, _chrDstW); else Pixels.Interleave(a, b, row, _chrDstW);
                }
                else
                {
                    var c1 = _d.Desc.Comp[1];
                    var c2 = _d.Desc.Comp[2];
                    Plane(vu, dst.Row(c1.Plane, cy, bytes * _chrDstW), _chrDstW, cd, 0, dstDepth, c1.Shift);
                    Plane(vv, dst.Row(c2.Plane, cy, bytes * _chrDstW), _chrDstW, cd, 3, dstDepth, c2.Shift);
                }
            }
            if (_needAlpha) Plane(va, dst.Row(3, y, bytes * _dstW), _dstW, ld, 0, dstDepth, msb);
        }
        if (fillAlpha)
        {
            for (int y = 0; y < _dstH; y++)
            {
                if (dstDepth == 8) { dst.Row(3, y, _dstW).Fill(255); continue; }
                if (dstDepth == 32) { FloatRows.FillOne(dst.Row(3, y, 4 * _dstW), _dstW, _dstBE); continue; }
                var row = dst.Row(3, y, 2 * _dstW);
                ushort v = (ushort)((1 << dstDepth) - 1);
                byte hi = (byte)(v >> 8), lo = (byte)v;
                for (int i = 0; i < row.Length; i += 2) (row[i], row[i + 1]) = _dstBE ? (hi, lo) : (lo, hi);
            }
        }
    }

    private void Plane(in VLines l, Span<byte> dst, int w, ReadOnlySpan<byte> dither, int off, int depth, int msb)
    {
        if (depth == 8) Vertical.Plane8(l, dst, w, dither, off);
        else if (depth == 16) Vertical.Plane16(l, dst, w, _dstBE, _tmpInt);
        else if (depth == 32) Vertical.PlaneFloat(l, dst, w, _dstBE, _tmpInt);
        else Vertical.PlaneN(l, dst, w, depth, msb, _dstBE);
    }

    public void Dispose()
    {
        if (_cascade is not null) foreach (var c in _cascade) c.Dispose();
        if (_tmp is not null) foreach (var t in _tmp) t.Dispose();
        _alphaTmp?.Dispose();
        _xyzTmp?.Dispose();
    }
}
