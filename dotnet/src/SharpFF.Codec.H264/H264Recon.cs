// Port of libavcodec/h264_mb.c, h264_mb_template.c and h264_mc_template.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.H264;

internal sealed partial class H264Slice
{
    private const int EmuStride = 64, BiStride = 32, BorderSize = 96;

    /// <summary>Current picture planes: buffer, offset of the first sample and stride (always those of the frame).</summary>
    private byte[] _y = [], _cb = [], _cr = [];
    private int _yOff, _cbOff, _crOff, _ls, _uvls;
    private byte[] _topBorders = [];
    private readonly byte[] _emu = new byte[EmuStride * 24 + 64];

    /// <summary>Byte position of the 4x4 blocks inside a macroblock, in samples.</summary>
    private static ReadOnlySpan<byte> BlkX => [0, 4, 0, 4, 8, 12, 8, 12, 0, 4, 0, 4, 8, 12, 8, 12];
    private static ReadOnlySpan<byte> BlkY => [0, 0, 4, 4, 0, 0, 4, 4, 8, 8, 12, 12, 8, 8, 12, 12];

    private void ReconInit() => _topBorders = new byte[2 * BorderSize * (_h.MbStride + 1)];

    private void SetupPicture()
    {
        var p = _cur.F.Planes;
        (_y, _yOff, _ls) = (p[0].Buffer!.Array, p[0].Offset, p[0].Stride);
        if (p.Length > 2)
        {
            (_cb, _cbOff, _uvls) = (p[1].Buffer!.Array, p[1].Offset, p[1].Stride);
            (_cr, _crOff) = (p[2].Buffer!.Array, p[2].Offset);
        }
        else _uvls = 0;
        (_picture.Y, _picture.Cb, _picture.Cr) = (_y, _cb, _cr);
    }

    /// <summary>ff_h264_hl_decode_mb.</summary>
    private void HlDecodeMb()
    {
        int xy = MbXy, type = _mbType[xy];
        if (_markMotion && (type & Mb.T16x16) != 0)
        {
            int lists = Lists(type, 0), r0 = -1, r1 = -1, mv0 = 0, mv1 = 0;
            if ((lists & 1) != 0) (r0, mv0) = (_refCache[S0], _mvCache[S0]);
            if ((lists & 2) != 0) (r1, mv1) = (_refCache[40 + S0], _mvCache[40 + S0]);
            bool coded = _cbp != 0 && (type & Mb.Skip) == 0;
            if (coded) UnmarkMotion(xy);
            else MarkMotion(xy, r0, r1, mv0, mv1);
            if (_copyRuns && AddToRun(lists, r0, r1, mv0, mv1))
            {
                _listCountTab[xy] = (byte)ListCount;
                if (!coded) return;
                EndRun();
                ResidualOfRun(type);
                return;
            }
        }
        else UnmarkMotion(xy);
        if (_runCount != 0) EndRun();
        switch (_bitDepth)
        {
            case 8: HlDecodeMb<Px8>(); break;
            case 9: HlDecodeMb<Px9>(); break;
            case 10: HlDecodeMb<Px10>(); break;
            case 12: HlDecodeMb<Px12>(); break;
            default: HlDecodeMb<Px14>(); break;
        }
    }

    private void ResidualOfRun(int type)
    {
        switch (_bitDepth)
        {
            case 8: ResidualOfRun<Px8>(type); break;
            case 9: ResidualOfRun<Px9>(type); break;
            case 10: ResidualOfRun<Px10>(type); break;
            case 12: ResidualOfRun<Px12>(type); break;
            default: ResidualOfRun<Px14>(type); break;
        }
    }

    /// <summary>Adds the residual of a macroblock that has been predicted as part of a copy run.</summary>
    private void ResidualOfRun<P>(int type) where P : struct, IPixel
    {
        int x = MbX * P.Size, chroma = (16 * x >> _runShiftX) + (16 * MbY >> _runShiftY) * _uvls;
        HlResidual<P>(type, Qscale == 0 && _sps.TransformBypass, _yOff + (x + MbY * _ls) * 16, _cbOff + chroma, _crOff + chroma, _ls, _uvls);
    }

    private void HlDecodeMb<P>() where P : struct, IPixel
    {
        int mbType = _mbType[MbXy], ls = _ls, uvls = _uvls, idc = _chromaIdc;
        int blockH = idc >= 2 ? 16 : 8, cw = idc == 3 ? 16 : 8;
        int y = _yOff + (MbX * P.Size + MbY * ls) * 16;
        int cb = _cbOff + MbX * P.Size * cw + MbY * uvls * blockH, cr = _crOff + MbX * P.Size * cw + MbY * uvls * blockH;
        _listCountTab[MbXy] = (byte)ListCount;
        if (MbField)
        {
            if ((MbY & 1) != 0)
            {
                y -= ls * 15;
                cb -= uvls * (blockH - 1);
                cr -= uvls * (blockH - 1);
            }
            ls *= 2;
            uvls *= 2;
            if (_frameMbaff && (mbType & Mb.Intra) == 0) MapMbaffRefs(mbType);
        }
        if ((mbType & Mb.IntraPcm) != 0)
        {
            WritePcm<P>(y, cb, cr, ls, uvls, cw, blockH);
            return;
        }
        bool bypass = Qscale == 0 && _sps.TransformBypass;
        if ((mbType & Mb.Intra) != 0)
        {
            if (DeblockingFilter != 0) XchgBorder<P>(y, cb, cr, ls, uvls, true);
            if (idc == 3)
            {
                PredictLuma<P>(mbType, bypass, _y, y, ls, 0);
                PredictLuma<P>(mbType, bypass, _cb, cb, uvls, 1);
                PredictLuma<P>(mbType, bypass, _cr, cr, uvls, 2);
            }
            else
            {
                H264Pred.PredChroma<P>(_cb, cb, uvls, blockH, _chromaPredMode);
                H264Pred.PredChroma<P>(_cr, cr, uvls, blockH, _chromaPredMode);
                PredictLuma<P>(mbType, bypass, _y, y, ls, 0);
            }
            if (DeblockingFilter != 0) XchgBorder<P>(y, cb, cr, ls, uvls, false);
        }
        else Motion<P>(mbType, y, cb, cr, ls, uvls);
        HlResidual<P>(mbType, bypass, y, cb, cr, ls, uvls);
    }

    private void HlResidual<P>(int mbType, bool bypass, int y, int cb, int cr, int ls, int uvls) where P : struct, IPixel
    {
        int idc = _chromaIdc;
        if ((mbType & Mb.Intra16x16) != 0 || ((mbType & Mb.Intra4x4) == 0 && (_cbp & 15) != 0 && (mbType & Mb.Skip) == 0))
        {
            IdctLuma<P>(mbType, bypass, _y, y, ls, 0);
            if (idc == 3)
            {
                IdctLuma<P>(mbType, bypass, _cb, cb, uvls, 1);
                IdctLuma<P>(mbType, bypass, _cr, cr, uvls, 2);
            }
        }
        if (idc != 3 && (_cbp & 0x30) != 0 && (mbType & Mb.Skip) == 0)
        {
            ChromaResidual<P>(mbType, bypass, _cb, cb, uvls, 0);
            ChromaResidual<P>(mbType, bypass, _cr, cr, uvls, 1);
        }
    }

    private void MapMbaffRefs(int mbType)
    {
        int parity = MbY & 1;
        for (int list = 0; list < ListCount; list++)
        {
            if (!Mb.UsesList(mbType, list)) continue;
            int b = list * 40 + S0;
            if ((mbType & Mb.T16x16) != 0) Fill4x4(_refCache, b, ((16 + _refCache[b]) ^ parity));
            else
                for (int i = 0; i < 4; i++)
                {
                    int p = b + (i & 1) * 2 + (i >> 1) * 16, r = _refCache[p];
                    if (r >= 0) _refCache[p] = _refCache[p + 1] = _refCache[p + 8] = _refCache[p + 9] = (sbyte)((16 + r) ^ parity);
                }
        }
    }

    private void WritePcm<P>(int y, int cb, int cr, int ls, int uvls, int cw, int ch) where P : struct, IPixel
    {
        int bits = PcmSamples(_chromaIdc) * P.Depth;
        var gb = new H264Bits(_pcmBuf, _pcmPos >> 3, bits);
        PcmPlane<P>(ref gb, _y, y, ls, 16, 16);
        if (_chromaIdc != 0)
        {
            PcmPlane<P>(ref gb, _cb, cb, uvls, cw, ch);
            PcmPlane<P>(ref gb, _cr, cr, uvls, cw, ch);
            return;
        }
        for (int i = 0; i < ch; i++)
            for (int x = 0; x < cw; x++)
            {
                P.Set(_cb, cb + i * uvls + x * P.Size, 1 << (P.Depth - 1));
                P.Set(_cr, cr + i * uvls + x * P.Size, 1 << (P.Depth - 1));
            }
    }

    private static void PcmPlane<P>(ref H264Bits gb, byte[] d, int o, int stride, int w, int h) where P : struct, IPixel
    {
        for (int i = 0; i < h; i++, o += stride)
            for (int x = 0; x < w; x++)
                P.Set(d, o + x * P.Size, gb.Get(P.Depth));
    }

    // borders

    /// <summary>xchg_mb_border: brings back the unfiltered samples above the macroblock while predicting.</summary>
    private void XchgBorder<P>(int y, int cb, int cr, int ls, int uvls, bool xchg) where P : struct, IPixel
    {
        int topIdx = 1, s = P.Size;
        if (_frameMbaff)
        {
            if ((MbY & 1) != 0)
            {
                if (!MbField) return;
            }
            else topIdx = MbField ? 0 : 1;
        }
        bool topLeft, top;
        if (DeblockingFilter == 2)
        {
            topLeft = _sliceTab[MbXy - 1 - (MbField ? 2 * _mbStride : _mbStride)] == SliceNum;
            top = _topType != 0;
        }
        else
        {
            topLeft = MbX > 0;
            top = MbY > (MbField ? 1 : 0);
        }
        if (!top) return;
        int border = (topIdx * (_mbStride + 1) + MbX + 1) * BorderSize;
        bool right = MbX + 1 < _mbWidth;
        y -= ls;
        cb -= uvls;
        cr -= uvls;
        Swap(_y, y, border, s, topLeft, right, xchg);
        if (_chromaIdc == 3)
        {
            Swap(_cb, cb, border + 16 * s, s, topLeft, right, xchg);
            Swap(_cr, cr, border + 32 * s, s, topLeft, right, xchg);
            return;
        }
        if (topLeft)
        {
            SwapBytes(_cb, cb - 8 * s, border - BorderSize + 16 * s, 8 * s);
            SwapBytes(_cr, cr - 8 * s, border - BorderSize + 24 * s, 8 * s);
        }
        SwapBytes(_cb, cb, border + 16 * s, 8 * s);
        SwapBytes(_cr, cr, border + 24 * s, 8 * s);
    }

    private void Swap(byte[] p, int o, int border, int s, bool left, bool right, bool xchg)
    {
        if (left) SwapBytes(p, o - 8 * s, border - BorderSize + 8 * s, 8 * s);
        if (xchg) SwapBytes(p, o, border, 8 * s);
        else _topBorders.AsSpan(border, 8 * s).CopyTo(p.AsSpan(o));
        SwapBytes(p, o + 8 * s, border + 8 * s, 8 * s);
        if (right) SwapBytes(p, o + 16 * s, border + BorderSize, 8 * s);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SwapBytes(byte[] p, int o, int border, int n)
    {
        if (n == 8)
        {
            var a = Simd.Load8(p, o);
            Simd.Store8(p, o, Simd.Load8(_topBorders, border));
            Simd.Store8(_topBorders, border, a);
        }
        else
        {
            var a = Simd.Load16(p, o);
            Simd.Store16(p, o, Simd.Load16(_topBorders, border));
            Simd.Store16(_topBorders, border, a);
        }
    }

    /// <summary>backup_mb_border: saves the last rows of a macroblock (pair) before it is filtered.</summary>
    private void BackupBorder<P>(int y, int cb, int cr, int ls, int uvls) where P : struct, IPixel
    {
        int topIdx = 1, ch = _chromaIdc >= 2 ? 16 : 8;
        if (_frameMbaff)
        {
            if ((MbY & 1) != 0)
            {
                if (!MbField) SaveBorder<P>(0, y + 14 * ls, cb + (ch - 2) * uvls, cr + (ch - 2) * uvls);
            }
            else if (MbField) topIdx = 0;
            else return;
        }
        SaveBorder<P>(topIdx, y + 15 * ls, cb + (ch - 1) * uvls, cr + (ch - 1) * uvls);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SaveBorder<P>(int idx, int y, int cb, int cr) where P : struct, IPixel
    {
        int d = (idx * (_mbStride + 1) + MbX + 1) * BorderSize;
        byte[] b = _topBorders;
        CopyRow16<P>(_y, y, b, d);
        d += 16 * P.Size;
        if (_chromaIdc == 3)
        {
            CopyRow16<P>(_cb, cb, b, d);
            CopyRow16<P>(_cr, cr, b, d + 16 * P.Size);
        }
        else if (P.Size == 1)
        {
            Simd.Store8(b, d, Simd.Load8(_cb, cb));
            Simd.Store8(b, d + 8, Simd.Load8(_cr, cr));
        }
        else
        {
            Simd.Store16(b, d, Simd.Load16(_cb, cb));
            Simd.Store16(b, d + 16, Simd.Load16(_cr, cr));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyRow16<P>(byte[] s, int so, byte[] d, int o) where P : struct, IPixel
    {
        Simd.Store16(d, o, Simd.Load16(s, so));
        if (P.Size == 2) Simd.Store16(d, o + 16, Simd.Load16(s, so + 16));
    }

    // residual and intra prediction

    /// <summary>hl_decode_mb_predict_luma.</summary>
    private void PredictLuma<P>(int mbType, bool bypass, byte[] d, int o, int ls, int p) where P : struct, IPixel
    {
        int coefBase = p * 256;
        if ((mbType & Mb.Intra4x4) == 0)
        {
            H264Pred.Pred16x16<P>(d, o, ls, _intra16x16PredMode);
            if (_nnzCache[Scan8[LumaDcIndex + p]] == 0) return;
            ReadOnlySpan<int> dc = _mbLumaDc.AsSpan(p * 16, 16);
            if (!bypass)
            {
                int qp = p == 0 ? Qscale : p == 1 ? ChromaQp0 : ChromaQp1;
                H264Idct.LumaDc(_mb.AsSpan(coefBase, 256), dc, _pps.Dequant4[p][qp * 16], P.Size > 1);
                return;
            }
            ReadOnlySpan<byte> map = [0, 1, 4, 5, 2, 3, 6, 7, 8, 9, 12, 13, 10, 11, 14, 15];
            for (int i = 0; i < 16; i++) _mb[coefBase + map[i] * 16] = dc[i];
            return;
        }
        bool lossless = bypass && _sps.ProfileIdc == 244;
        if ((mbType & Mb.Dct8x8) != 0)
        {
            for (int i = 0; i < 16; i += 4)
            {
                int at = o + BlkX[i] * P.Size + BlkY[i] * ls, dir = _intraModeCache[Scan8[i]], c = coefBase + i * 16;
                bool tl = ((_topleftSamples << i) & 0x8000) != 0, tr = ((_toprightSamples << i) & 0x4000) != 0;
                if (lossless && dir <= 1)
                {
                    if ((uint)_x264Build < 151u) H264Pred.AddLossless<P>(d, at, ls, _mb, c, 8, dir == 0);
                    else H264Pred.AddLosslessFiltered<P>(d, at, ls, _mb, c, dir == 0, tl, tr);
                    continue;
                }
                H264Pred.Pred8x8L<P>(d, at, ls, dir, tl, tr);
                int nnz = _nnzCache[Scan8[i + p * 16]];
                if (nnz == 0) continue;
                if (bypass) H264Idct.AddPixels<P>(d, at, ls, _mb, c, 8);
                else if (nnz == 1 && _mb[c] != 0)
                {
                    H264Idct.Dc8<P>(d, at, ls, _mb, c);
                    _mb[c + 1] = 0; // the assembly clears 32 bits
                }
                else H264Idct.Add8<P>(d, at, ls, _mb, c);
            }
            return;
        }
        if (!bypass)
        {
            // the blocks at the upper and left picture edge have no samples around them that could be read
            if ((P.Size == 1 || Avx2.IsSupported) && MbX > 0 && MbY > (MbField ? 1 : 0)) PredictInnerLuma4x4<P>(d, o, ls, p);
            else PredictLuma4x4<P>(d, o, ls, p);
            return;
        }
        for (int i = 0; i < 16; i++)
        {
            int at = o + BlkX[i] * P.Size + BlkY[i] * ls, dir = _intraModeCache[Scan8[i]], c = coefBase + i * 16;
            if (lossless && dir <= 1)
            {
                H264Pred.AddLossless<P>(d, at, ls, _mb, c, 4, dir == 0);
                continue;
            }
            H264Pred.Pred4x4<P>(d, at, ls, dir, ((_toprightSamples << i) & 0x8000) != 0 ? at + 4 * P.Size - ls : -1);
            if (_nnzCache[Scan8[i + p * 16]] != 0) H264Idct.AddPixels<P>(d, at, ls, _mb, c, 4);
        }
    }

    /// <summary>The 16 blocks of an intra 4x4 macroblock inside the picture. Each block is stored once, with its residual.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void PredictInnerLuma4x4<P>(byte[] d, int o, int ls, int p) where P : struct, IPixel
    {
        var mb = _mb.AsSpan(p * 256, 256);
        int topright = _toprightSamples;
        ReadOnlySpan<byte> scan = Scan8.Slice(p * 16, 16);
        // the prediction modes have the layout of the first plane
        ReadOnlySpan<sbyte> modes = _intraModeCache.AsSpan(0, 40);
        ReadOnlySpan<byte> counts = _nnzCache.AsSpan(p * 40, 40);
        for (int i = 0; i < scan.Length; i++, topright <<= 1)
        {
            int k = scan[i] - p * 40, nnz = counts[k];
            var at = d.AsSpan(o + (BlkX[i] - 1) * P.Size + (BlkY[i] - 1) * ls);
            var blk = mb.Slice(i * 16, 16);
            bool dc = nnz == 1 && blk[0] != 0;
            if (P.Size == 1)
            {
                var v = H264Pred.Block4x4(at, ls, modes[k], (topright & 0x8000) != 0);
                if (dc) v = H264Idct.AddDc4x4(v, blk[0]);
                else if (nnz != 0) v = H264Idct.Add4x4(v, blk);
                H264Pred.Store4x4(at.Slice(ls + 1), ls, v);
            }
            else
            {
                var v = H264Pred.WideBlock4x4(at, ls, modes[k], (topright & 0x8000) != 0, P.Depth);
                if (dc) v = H264Idct.AddDc4x4(v, blk[0], P.Depth);
                else if (nnz != 0) v = H264Idct.Add4x4(v, blk, P.Depth);
                H264Pred.Store4x4(at.Slice(ls + 2), ls, v);
            }
            if (dc) blk[0] = blk[1] = 0; // the assembly clears 32 bits
        }
    }

    /// <summary>The 16 blocks of an intra 4x4 macroblock without transform bypass.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void PredictLuma4x4<P>(byte[] d, int o, int ls, int p) where P : struct, IPixel
    {
        var mb = _mb;
        int c = p * 256, topright = _toprightSamples;
        ReadOnlySpan<byte> scan = Scan8.Slice(p * 16, 16);
        // the prediction modes have the layout of the first plane
        var modes = _intraModeCache.AsSpan(0, 40);
        var counts = _nnzCache.AsSpan(p * 40, 40);
        for (int i = 0; i < scan.Length; i++, c += 16, topright <<= 1)
        {
            int k = scan[i] - p * 40, at = o + BlkX[i] * P.Size + BlkY[i] * ls;
            H264Pred.Pred4x4<P>(d, at, ls, modes[k], (topright & 0x8000) != 0 ? at + 4 * P.Size - ls : -1);
            int nnz = counts[k];
            if (nnz == 0) continue;
            if (nnz == 1 && mb[c] != 0)
            {
                H264Idct.Dc4<P>(d, at, ls, mb, c);
                mb[c + 1] = 0; // the assembly clears 32 bits
            }
            else H264Idct.Add4<P>(d, at, ls, mb, c);
        }
    }

    /// <summary>hl_decode_mb_idct_luma.</summary>
    private void IdctLuma<P>(int mbType, bool bypass, byte[] d, int o, int ls, int p) where P : struct, IPixel
    {
        int coefBase = p * 256;
        if (!bypass && (mbType & Mb.Dct8x8) == 0)
        {
            // pairs of blocks, as ff_h264_idct_add16(intra)_8_sse2
            bool i16 = (mbType & Mb.Intra16x16) != 0;
            for (int i = 0; i < 16; i += 2)
            {
                int k = Scan8[i + p * 16], c = coefBase + i * 16;
                if ((_nnzCache[k] | _nnzCache[k + 1]) != 0) H264Idct.Add4Pair<P>(d, o + BlkX[i] * P.Size + BlkY[i] * ls, ls, _mb, c);
                else if (i16 && (_mb[c] | _mb[c + 16]) != 0) H264Idct.Dc4Pair<P>(d, o + BlkX[i] * P.Size + BlkY[i] * ls, ls, _mb, c);
            }
            return;
        }
        if ((mbType & Mb.Intra16x16) != 0)
        {
            bool lossless = bypass && _sps.ProfileIdc == 244 && _intra16x16PredMode is H264Pred.Vert8 or H264Pred.Hor8 && bypass && _sps.ProfileIdc == 244;
            for (int i = 0; i < 16; i++)
            {
                int c = coefBase + i * 16, at = o + BlkX[i] * P.Size + BlkY[i] * ls;
                if (lossless)
                {
                    H264Pred.AddLossless<P>(d, at, ls, _mb, c, 4, _intra16x16PredMode == H264Pred.Vert8);
                    continue;
                }
                bool nnz = _nnzCache[Scan8[i + p * 16]] != 0;
                if (nnz)
                {
                    if (bypass) H264Idct.AddPixels<P>(d, at, ls, _mb, c, 4);
                    else H264Idct.Add4<P>(d, at, ls, _mb, c);
                }
                else if (_mb[c] != 0)
                {
                    if (bypass) H264Idct.AddPixels<P>(d, at, ls, _mb, c, 4);
                    else H264Idct.Dc4<P>(d, at, ls, _mb, c);
                }
            }
            return;
        }
        bool dct8 = (mbType & Mb.Dct8x8) != 0;
        for (int i = 0; i < 16; i += dct8 ? 4 : 1)
        {
            int nnz = _nnzCache[Scan8[i + p * 16]];
            if (nnz == 0) continue;
            int c = coefBase + i * 16, at = o + BlkX[i] * P.Size + BlkY[i] * ls;
            if (bypass) H264Idct.AddPixels<P>(d, at, ls, _mb, c, dct8 ? 8 : 4);
            else if (nnz == 1 && _mb[c] != 0)
            {
                if (dct8) H264Idct.Dc8<P>(d, at, ls, _mb, c);
                else H264Idct.Dc4<P>(d, at, ls, _mb, c);
            }
            else if (dct8) H264Idct.Add8<P>(d, at, ls, _mb, c);
            else H264Idct.Add4<P>(d, at, ls, _mb, c);
        }
    }

    private void ChromaResidual<P>(int mbType, bool bypass, byte[] d, int o, int ls, int c) where P : struct, IPixel
    {
        int coef = 256 * (c + 1), n = _chromaIdc == 2 ? 8 : 4;
        bool intra = (mbType & Mb.Intra) != 0;
        if (!bypass && _nnzCache[Scan8[ChromaDcIndex + c]] != 0)
        {
            int qp = (c == 0 ? ChromaQp0 : ChromaQp1) + (n == 8 ? 3 : 0);
            int qmul = _pps.Dequant4[(intra ? 1 : 4) + c][qp * 16];
            if (n == 8) H264Idct.ChromaDc422(_mb.AsSpan(coef, 128), qmul, P.Size > 1);
            else H264Idct.ChromaDc(_mb.AsSpan(coef, 64), qmul, P.Size > 1);
        }
        bool lossless = bypass && intra && _sps.ProfileIdc == 244 && (_chromaPredMode == H264Pred.Vert8 || _chromaPredMode == H264Pred.Hor8);
        if (!bypass && n == 4)
        {
            for (int i = 0; i < 4; i += 2)
            {
                int k = Scan8[16 + 16 * c + i], b = coef + i * 16;
                if ((_nnzCache[k] | _nnzCache[k + 1]) != 0) H264Idct.Add4Pair<P>(d, o + 2 * i * ls, ls, _mb, b);
                else if ((_mb[b] | _mb[b + 16]) != 0) H264Idct.Dc4Pair<P>(d, o + 2 * i * ls, ls, _mb, b);
            }
            return;
        }
        for (int i = 0; i < n; i++)
        {
            int k = i + (i & 4), b = coef + i * 16, at = o + BlkX[k] * P.Size + BlkY[k] * ls;
            if (lossless) H264Pred.AddLossless<P>(d, at, ls, _mb, b, 4, _chromaPredMode == H264Pred.Vert8);
            else if (!bypass && (i & 1) == 0 && _nnzCache[Scan8[16 + 16 * c + k]] != 0 && _nnzCache[Scan8[17 + 16 * c + k]] != 0)
            {
                // the next block, too, but never one without coefficients: a damaged macroblock may have left some behind
                H264Idct.Add4Pair<P>(d, at, ls, _mb, b);
                i++;
            }
            else if (_nnzCache[Scan8[16 + 16 * c + k]] != 0)
            {
                if (bypass) H264Idct.AddPixels<P>(d, at, ls, _mb, b, 4);
                else H264Idct.Add4<P>(d, at, ls, _mb, b);
            }
            else if (_mb[b] != 0)
            {
                if (bypass) H264Idct.AddPixels<P>(d, at, ls, _mb, b, 4);
                else H264Idct.Dc4<P>(d, at, ls, _mb, b);
            }
        }
    }

    // motion compensation

    /// <summary>Where predictions are stored: a macroblock of the picture, or the second operand of a weighted sum.</summary>
    private sealed class McTarget
    {
        public byte[] Y = [], Cb = [], Cr = [];
        public int YOff, CbOff, CrOff, YStride, CStride;
    }

    private readonly McTarget _picture = new();
    private readonly McTarget _scratch = new()
    {
        Y = new byte[BiStride * 16 + 64], Cb = new byte[BiStride * 16 + 64], Cr = new byte[BiStride * 16 + 64], YStride = BiStride, CStride = BiStride,
    };

    /// <summary>The lists a partition uses: bit 0 for list 0, bit 1 for list 1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Lists(int type, int part) => type >> (12 + part) & 1 | type >> (13 + part) & 2;

    private void Motion<P>(int mbType, int y, int cb, int cr, int ls, int uvls) where P : struct, IPixel
    {
        var d = _picture;
        (d.YOff, d.CbOff, d.CrOff, d.YStride, d.CStride) = (y, cb, cr, ls, uvls);
        if ((mbType & Mb.T16x16) != 0) McPart<P>(S0, 16, 16, 0, 0, Lists(mbType, 0));
        else if ((mbType & Mb.T16x8) != 0)
        {
            McPart<P>(S0, 16, 8, 0, 0, Lists(mbType, 0));
            McPart<P>(S0 + 16, 16, 8, 0, 8, Lists(mbType, 1));
        }
        else if ((mbType & Mb.T8x16) != 0)
        {
            McPart<P>(S0, 8, 16, 0, 0, Lists(mbType, 0));
            McPart<P>(S0 + 2, 8, 16, 8, 0, Lists(mbType, 1));
        }
        else
            for (int i = 0; i < 4; i++)
            {
                int sub = _subMbType[i], x0 = (i & 1) * 8, y0 = (i >> 1) * 8, idx = S0 + (i & 1) * 2 + (i >> 1) * 16, lists = Lists(sub, 0);
                if ((sub & Mb.T16x16) != 0) McPart<P>(idx, 8, 8, x0, y0, lists);
                else if ((sub & Mb.T16x8) != 0)
                {
                    McPart<P>(idx, 8, 4, x0, y0, lists);
                    McPart<P>(idx + 8, 8, 4, x0, y0 + 4, lists);
                }
                else if ((sub & Mb.T8x16) != 0)
                {
                    McPart<P>(idx, 4, 8, x0, y0, lists);
                    McPart<P>(idx + 1, 4, 8, x0 + 4, y0, lists);
                }
                else
                    for (int j = 0; j < 4; j++) McPart<P>(idx + (j & 1) + (j >> 1) * 8, 4, 4, x0 + (j & 1) * 4, y0 + (j >> 1) * 4, lists);
            }
    }

    /// <summary>mc_part: predicts the w x h partition at sample position (x, y) of the macroblock, whose cache index is idx.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void McPart<P>(int idx, int w, int h, int x, int y, int lists) where P : struct, IPixel
    {
        int r0 = _refCache[idx], r1 = _refCache[40 + idx];
        if (((lists & 1) != 0 && (uint)r0 >= 48u) || ((lists & 2) != 0 && (uint)r1 >= 48u)) return;
        if (Pwt.UseWeight != 0)
        {
            int w0 = lists == 3 && Pwt.UseWeight == 2 ? Pwt.Implicit[(r0 * 48 + r1) * 2 + (MbY & 1)] : 32;
            if (w0 != 32 || Pwt.UseWeight == 1)
            {
                McWeighted<P>(idx, w, h, x, y, r0, r1, lists, w0);
                return;
            }
        }
        if ((lists & 1) != 0) McDir<P, H264Qpel.Put>(_picture, ref RefList[r0], _mvCache[idx], w, h, x, y);
        if (lists == 3) McDir<P, H264Qpel.AvgOp>(_picture, ref RefList[48 + r1], _mvCache[40 + idx], w, h, x, y);
        else if (lists == 2) McDir<P, H264Qpel.Put>(_picture, ref RefList[48 + r1], _mvCache[40 + idx], w, h, x, y);
    }

    private void McWeighted<P>(int idx, int w, int h, int x, int y, int r0, int r1, int lists, int w0) where P : struct, IPixel
    {
        McTarget d = _picture, t = _scratch;
        int sx = _chromaIdc == 3 ? 0 : 1, sy = _chromaIdc < 2 ? 1 : 0, cw = w >> sx, ch = h >> sy, s = P.Size, ls = d.YStride, uvls = d.CStride;
        int dy = d.YOff + x * s + y * ls, dc = (x >> sx) * s + (y >> sy) * uvls, dcb = d.CbOff + dc, dcr = d.CrOff + dc;
        var pwt = Pwt;
        if (lists == 3)
        {
            McDir<P, H264Qpel.Put>(d, ref RefList[r0], _mvCache[idx], w, h, x, y);
            McDir<P, H264Qpel.Put>(t, ref RefList[48 + r1], _mvCache[40 + idx], w, h, x, y);
            int ty = x * s + y * BiStride, tc = (x >> sx) * s + (y >> sy) * BiStride;
            if (pwt.UseWeight == 2)
            {
                if (P.Size == 1 && _chromaIdc == 1 && w >= 8 && w0 == (sbyte)w0 && 64 - w0 == (sbyte)(64 - w0))
                {
                    H264Weight.Implicit420(_y.AsSpan(dy), ls, _cb.AsSpan(dcb), _cr.AsSpan(dcr), uvls, t.Y.AsSpan(ty), t.Cb.AsSpan(tc), t.Cr.AsSpan(tc), BiStride, w, h, w0);
                    return;
                }
                H264Weight.BiWeight<P>(_y, dy, ls, t.Y, ty, BiStride, w, h, 5, w0, 64 - w0, 0);
                H264Weight.BiWeight<P>(_cb, dcb, uvls, t.Cb, tc, BiStride, cw, ch, 5, w0, 64 - w0, 0);
                H264Weight.BiWeight<P>(_cr, dcr, uvls, t.Cr, tc, BiStride, cw, ch, 5, w0, 64 - w0, 0);
                return;
            }
            int a = r0 * 4, b = r1 * 4 + 2;
            H264Weight.BiWeight<P>(_y, dy, ls, t.Y, ty, BiStride, w, h, pwt.LumaLog2Denom, pwt.Luma[a], pwt.Luma[b], pwt.Luma[a + 1] + pwt.Luma[b + 1]);
            a *= 2;
            b *= 2;
            H264Weight.BiWeight<P>(_cb, dcb, uvls, t.Cb, tc, BiStride, cw, ch, pwt.ChromaLog2Denom, pwt.Chroma[a], pwt.Chroma[b], pwt.Chroma[a + 1] + pwt.Chroma[b + 1]);
            H264Weight.BiWeight<P>(_cr, dcr, uvls, t.Cr, tc, BiStride, cw, ch, pwt.ChromaLog2Denom, pwt.Chroma[a + 2], pwt.Chroma[b + 2], pwt.Chroma[a + 3] + pwt.Chroma[b + 3]);
            return;
        }
        int list = lists >> 1, r = list != 0 ? r1 : r0, k = r * 4 + list * 2;
        McDir<P, H264Qpel.Put>(d, ref RefList[48 * list + r], _mvCache[40 * list + idx], w, h, x, y);
        H264Weight.Weight<P>(_y, dy, ls, w, h, pwt.LumaLog2Denom, pwt.Luma[k], pwt.Luma[k + 1]);
        if (!pwt.UseWeightChroma) return;
        k *= 2;
        H264Weight.Weight<P>(_cb, dcb, uvls, cw, ch, pwt.ChromaLog2Denom, pwt.Chroma[k], pwt.Chroma[k + 1]);
        H264Weight.Weight<P>(_cr, dcr, uvls, cw, ch, pwt.ChromaLog2Denom, pwt.Chroma[k + 2], pwt.Chroma[k + 3]);
    }

    /// <summary>mc_dir_part.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void McDir<P, S>(McTarget d, ref readonly H264Ref pic, int mv, int w, int h, int x, int y) where P : struct, IPixel where S : struct, H264Qpel.IStore
    {
        if (pic.Buf0 is not { } refY) return;
        int s = P.Size, mx = (short)mv + (16 * MbX + x) * 4, my = (mv >> 16) + (16 * (MbField ? MbY >> 1 : MbY) + y) * 4;
        int fx = mx >> 2, fy = my >> 2, pw = 16 * _mbWidth, ph = 16 * _mbHeight >> (MbField ? 1 : 0), stride = pic.Stride;
        if (WaitForReferences) AwaitReference(pic, fy + h, ph);
        // the filters need three more samples around the block
        int ew = (mx & 7) != 0 ? 3 : 0, eh = (my & 7) != 0 ? 3 : 0;
        bool emu = fx < ew || fy < eh || fx + w > pw - ew || fy + h > ph - eh;
        int dy = d.YOff + x * s + y * d.YStride;
        if (s == 2 && w == 16 && !emu) TouchRows(refY.AsSpan(pic.Off0 + fx * s + (fy - 2 * (eh & 1)) * stride), stride, h + 5 * (eh & 1), w * s);
        if (!emu) H264Qpel.Luma<P, S>(d.Y, dy, d.YStride, refY, pic.Off0 + fx * s + fy * stride, stride, w, h, mx & 3, my & 3);
        else McEmuLuma<P, S>(refY, pic.Off0, stride, d.Y, dy, d.YStride, w, h, mx, my, pw, ph);
        if (pic.Buf1 is not { } refCb || pic.Buf2 is not { } refCr) return;
        stride = pic.UvStride;
        int idc = _chromaIdc, dcs = d.CStride;
        if (idc == 3)
        {
            int at = x * s + y * dcs;
            if (!emu)
            {
                H264Qpel.Luma<P, S>(d.Cb, d.CbOff + at, dcs, refCb, pic.Off1 + fx * s + fy * stride, stride, w, h, mx & 3, my & 3);
                H264Qpel.Luma<P, S>(d.Cr, d.CrOff + at, dcs, refCr, pic.Off2 + fx * s + fy * stride, stride, w, h, mx & 3, my & 3);
                return;
            }
            McEmuLuma<P, S>(refCb, pic.Off1, stride, d.Cb, d.CbOff + at, dcs, w, h, mx, my, pw, ph);
            McEmuLuma<P, S>(refCr, pic.Off2, stride, d.Cr, d.CrOff + at, dcs, w, h, mx, my, pw, ph);
            return;
        }
        int sy = idc == 2 ? 0 : 1;
        if (idc != 2 && MbField)
        {
            my += 2 * ((MbY & 1) - (pic.Reference - 1));
            emu |= (my >> 3) < 0 || (my >> 3) + (h >> 1) >= ph >> 1;
        }
        int cx = mx >> 3, cy = my >> (2 + sy), dc = (x >> 1) * s + (y >> sy) * dcs;
        w >>= 1;
        h >>= sy;
        mx &= 7;
        my = (idc == 2 ? my << 1 : my) & 7;
        if (!emu)
        {
            int at = cx * s + cy * stride;
            if (s == 2 && w == 8)
            {
                TouchRows(refCb.AsSpan(pic.Off1 + at), stride, h + (my != 0 ? 1 : 0), w * s);
                TouchRows(refCr.AsSpan(pic.Off2 + at), stride, h + (my != 0 ? 1 : 0), w * s);
            }
            if (s == 1 || P.Depth <= 10 && w >= 4) H264Qpel.ChromaPair<P, S>(d.Cb.AsSpan(d.CbOff + dc), d.Cr.AsSpan(d.CrOff + dc), dcs, refCb.AsSpan(pic.Off1 + at), refCr.AsSpan(pic.Off2 + at), stride, w, h, mx, my);
            else
            {
                H264Qpel.Chroma<P, S>(d.Cb, d.CbOff + dc, dcs, refCb, pic.Off1 + at, stride, w, h, mx, my);
                H264Qpel.Chroma<P, S>(d.Cr, d.CrOff + dc, dcs, refCr, pic.Off2 + at, stride, w, h, mx, my);
            }
        }
        else McEmuChroma<P, S>(d, dc, in pic, cx, cy, w, h, mx, my, pw >> 1, ph >> sy);
    }

    /// <summary>
    /// Reads a byte at both ends of every row of a block, so that its cache misses are served at the same time. The filters
    /// have too many instructions per row for the CPU to get that far ahead.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TouchRows(Span<byte> s, int stride, int h, int w)
    {
        while (true)
        {
            Volatile.Read(ref s[0]);
            Volatile.Read(ref s[w]);
            if (--h == 0) return;
            s = s.Slice(stride);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void McEmuChroma<P, S>(McTarget d, int dc, ref readonly H264Ref pic, int cx, int cy, int w, int h, int mx, int my, int pw, int ph)
        where P : struct, IPixel where S : struct, H264Qpel.IStore
    {
        EmulatedEdge.Copy(_emu, 0, EmuStride, pic.Buf1!, pic.Off1, pic.UvStride, w + 1, h + 1, cx, cy, pw, ph, P.Size);
        H264Qpel.Chroma<P, S>(d.Cb, d.CbOff + dc, d.CStride, _emu, 0, EmuStride, w, h, mx, my);
        EmulatedEdge.Copy(_emu, 0, EmuStride, pic.Buf2!, pic.Off2, pic.UvStride, w + 1, h + 1, cx, cy, pw, ph, P.Size);
        H264Qpel.Chroma<P, S>(d.Cr, d.CrOff + dc, d.CStride, _emu, 0, EmuStride, w, h, mx, my);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void McEmuLuma<P, S>(byte[] src, int origin, int stride, byte[] dst, int d, int ds, int w, int h, int mx, int my, int pw, int ph)
        where P : struct, IPixel where S : struct, H264Qpel.IStore
    {
        EmulatedEdge.Copy(_emu, 0, EmuStride, src, origin, stride, w + 5, h + 5, (mx >> 2) - 2, (my >> 2) - 2, pw, ph, P.Size);
        H264Qpel.Luma<P, S>(dst, d, ds, _emu, 2 * EmuStride + 2 * P.Size, EmuStride, w, h, mx & 3, my & 3);
    }
}
