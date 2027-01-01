// Port of the MPEG-1/2 paths of libavcodec/mpegvideo_motion.c and mpv_reconstruct_mb_internal in mpegvideo_dec.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.MpegVideo;

internal sealed partial class Mpeg12Decoder
{
    /// <summary>The three planes of a picture as arrays and offsets.</summary>
    private struct PlaneSet
    {
        public byte[] Y, U, V;
        public int YOff, UOff, VOff;

        public static PlaneSet From(Picture? p, bool swapUv)
        {
            if (p is null) return new() { Y = [], U = [], V = [] };
            return swapUv
                ? new() { Y = p.B0, U = p.B2, V = p.B1, YOff = p.O0, UOff = p.O2, VOff = p.O1 }
                : new() { Y = p.B0, U = p.B1, V = p.B2, YOff = p.O0, UOff = p.O1, VOff = p.O2 };
        }
    }

    /// <summary>Destination (shifted by one line for bottom fields), and the reference pictures. CurRef: the first field of the same frame.</summary>
    private PlaneSet _dst, _lastRef, _nextRef, _curRef;
    private int _lineSize, _uvLineSize;       // of the frame
    private int _picLineSize, _picUvLineSize; // of the current picture structure
    private int _vEdgePos;
    private int _dest0, _dest1;               // offsets relative to _dst

    /// <summary>End of mpeg_field_start: planes and line sizes for the current picture structure.</summary>
    private void SetupPlanes(bool secondField)
    {
        bool swap = _codecTag == TagVcr2;
        var f = _cur!.F;
        (_lineSize, _uvLineSize) = (f.Stride(0), f.Stride(1));
        int field = _pictureStructure != PictFrame ? 1 : 0;
        (_picLineSize, _picUvLineSize) = (_lineSize << field, _uvLineSize << field);
        _curRef = PlaneSet.From(_cur, false);
        _dst = PlaneSet.From(_cur, swap);
        if (_pictureStructure == PictBottom)
        {
            _dst.YOff += _lineSize;
            _dst.UOff += _uvLineSize;
            _dst.VOff += _uvLineSize;
        }
        _lastRef = PlaneSet.From(_last, swap);
        _nextRef = PlaneSet.From(_next, swap);
    }

    /// <summary>ff_init_block_index.</summary>
    private void InitDest()
    {
        int y = _pictureStructure == PictFrame ? _mbY : _mbY >> 1;
        _dest0 = _mbX * 16 + y * 16 * _picLineSize;
        _dest1 = _mbX * (16 >> _chromaXShift) + y * (16 >> _chromaYShift) * _picUvLineSize;
    }

    /// <summary>mpv_reconstruct_mb_internal: motion compensation and residual.</summary>
    private void Reconstruct()
    {
        _mbSkipTable[_mbX + _mbY * _mbStride] = _mbSkipped || _pictType == Util.PictureType.B ? (byte)1 : (byte)0;
        _mbSkipped = false;
        int lineSize = _picLineSize, uv = _picUvLineSize;
        int dct = _interlacedDct ? 1 : 0;
        int dctLine = lineSize << dct, dctOffset = _interlacedDct ? lineSize : lineSize * 8;
        int o = _dst.YOff + _dest0, oc = _dest1;
        ReadOnlySpan<int> blockOffsets = [o, o + 8, o + dctOffset, o + dctOffset + 8];
        var blocks = _blocks.AsSpan();
        byte[] y = _dst.Y, u = _dst.U, v = _dst.V;
        if (_mbIntra)
        {
            for (int i = 0; i < 4; i++) PutIdct(blocks.Slice(i * 64, 64), y.AsSpan(blockOffsets[i]), dctLine);
            if (_chromaYShift != 0)
            {
                PutIdct(blocks.Slice(4 * 64, 64), u.AsSpan(_dst.UOff + oc), uv);
                PutIdct(blocks.Slice(5 * 64, 64), v.AsSpan(_dst.VOff + oc), uv);
            }
            else ReconstructChroma422(true);
            return;
        }

        if ((_mvDir & MbType.Forward) != 0)
        {
            Predict(in _lastRef, 0, false);
            if ((_mvDir & MbType.Backward) != 0) Predict(in _nextRef, 8, true);
        }
        else if ((_mvDir & MbType.Backward) != 0) Predict(in _nextRef, 8, false);

        if (_skipIdct >= CodecOptions.DiscardNonRef && (_pictType == Util.PictureType.B || _skipIdct >= CodecOptions.DiscardNonKey && _pictType != Util.PictureType.I
            || _skipIdct >= CodecOptions.DiscardAll)) return;
        int coded = _codedBlocks;
        if (coded == 0) return;
        for (int i = 0; i < 4; i++)
            if ((coded & 0x800 >> i) != 0) AddIdct(blocks.Slice(i * 64, 64), y.AsSpan(blockOffsets[i]), dctLine);
        if (_chromaYShift != 0)
        {
            if ((coded & 0x80) != 0) AddIdct(blocks.Slice(4 * 64, 64), u.AsSpan(_dst.UOff + oc), uv);
            if ((coded & 0x40) != 0) AddIdct(blocks.Slice(5 * 64, 64), v.AsSpan(_dst.VOff + oc), uv);
        }
        else ReconstructChroma422(false);
    }

    /// <summary>Chroma residual of 4:2:2 and 4:4:4.</summary>
    private void ReconstructChroma422(bool intra)
    {
        int uv = _picUvLineSize;
        int line = _interlacedDct ? uv << 1 : uv, offset = _interlacedDct ? uv : uv * 8;
        int count = _chromaXShift != 0 ? 8 : 12;
        for (int i = 4; i < count; i++)
        {
            if (!intra && (_codedBlocks & 0x800 >> i) == 0) continue;
            int pos = _dest1 + ((i & 2) != 0 ? offset : 0) + (i >= 8 ? 8 : 0);
            var dst = (i & 1) == 0 ? _dst.U.AsSpan(_dst.UOff + pos) : _dst.V.AsSpan(_dst.VOff + pos);
            var block = _blocks.AsSpan(i * 64, 64);
            if (intra) PutIdct(block, dst, line);
            else AddIdct(block, dst, line);
        }
    }

    /// <summary>mpv_motion_internal for one direction; mvBase is dir * 8.</summary>
    private void Predict(in PlaneSet reference, int mvBase, bool avg)
    {
        int[] mv = _mv;
        int sel = mvBase >> 2;
        bool frame = _pictureStructure == PictFrame;
        switch (_mvType)
        {
            case MvType.Mv16x16:
                Motion(in reference, 0, 0, 0, mv[mvBase], mv[mvBase + 1], 16, 0, _mbY, 0, avg);
                break;
            case MvType.Field when frame:
                Motion(in reference, 1, 0, _fieldSelect[sel], mv[mvBase], mv[mvBase + 1], 8, 0, _mbY, 0, avg);
                Motion(in reference, 1, 1, _fieldSelect[sel + 1], mv[mvBase + 2], mv[mvBase + 3], 8, 0, _mbY, 0, avg);
                break;
            case MvType.Field:
            {
                bool same = _pictureStructure != _fieldSelect[sel] + 1 && _pictType != Util.PictureType.B && !_firstField;
                Motion(in same ? ref _curRef : ref reference, 0, 0, _fieldSelect[sel], mv[mvBase], mv[mvBase + 1], 16, 0, _mbY >> 1, 0, avg);
                break;
            }
            case MvType.Mv16x8:
                for (int i = 0; i < 2; i++)
                {
                    bool other = _pictureStructure == _fieldSelect[sel + i] + 1 || _pictType == Util.PictureType.B || _firstField;
                    Motion(in other ? ref reference : ref _curRef, 0, 0, _fieldSelect[sel + i], mv[mvBase + i * 2], mv[mvBase + i * 2 + 1],
                        8, 1, (_mbY & ~1) + i, i, avg);
                }
                break;
            default:
                if (frame)
                {
                    for (int i = 0; i < 2; i++)
                    {
                        for (int j = 0; j < 2; j++)
                            Motion(in reference, 1, j, j ^ i, mv[mvBase + 4 * i + 2 * j], mv[mvBase + 4 * i + 2 * j + 1], 8, 0, _mbY, 0, avg);
                        avg = true;
                    }
                }
                else
                {
                    Motion(in reference, 0, 0, _pictureStructure != 1 ? 1 : 0, mv[mvBase], mv[mvBase + 1], 16, 0, _mbY >> 1, 0, avg);
                    // the opposite parity is in the same frame if this is the second field
                    Motion(in _firstField ? ref reference : ref _curRef, 0, 0, _pictureStructure != 2 ? 1 : 0, mv[mvBase + 4], mv[mvBase + 5],
                        16, 0, _mbY >> 1, 0, true);
                }
                break;
        }
    }

    /// <summary>mpeg_motion_internal. part: 1 for the lower half of 16x8 prediction.</summary>
    private void Motion(in PlaneSet r, int fieldBased, int bottomField, int fieldSelect, int mx, int my, int h, int is16x8, int mbY, int part, bool avg)
    {
        int lineSize = _picLineSize << fieldBased, uvLineSize = _picUvLineSize << fieldBased;
        int half = fieldBased | is16x8;
        int dxy = (my & 1) << 1 | mx & 1;
        int srcX = _mbX * 16 + (mx >> 1), srcY = (mbY << (4 - half)) + (my >> 1);
        if ((uint)srcX >= (uint)Math.Max(_mbWidth * 16 - (mx & 1) - 15, 0) ||
            (uint)srcY >= (uint)Math.Max((_vEdgePos >> fieldBased) - (my & 1) - h + 1, 0)) // vector out of the picture
        {
            if (_recording) SaveMacroblock();
            return;
        }

        int uvDxy, uvX, uvY, uvH = h >> _chromaYShift;
        if (_chromaXShift != 0)
        {
            int cx = mx / 2;
            uvX = _mbX * 8 + (cx >> 1);
            if (_chromaYShift != 0)
            {
                int cy = my / 2;
                uvDxy = (cy & 1) << 1 | cx & 1;
                uvY = (mbY << (3 - half)) + (cy >> 1);
            }
            else
            {
                uvDxy = (my & 1) << 1 | cx & 1;
                uvY = srcY;
            }
        }
        else (uvDxy, uvX, uvY) = (dxy, srcX, srcY);

        int dy = _dest0 + (bottomField * _lineSize) + part * 16 * _lineSize;
        int dc = _dest1 + (bottomField * _uvLineSize) + part * (16 >> _chromaYShift) * _uvLineSize;
        int sy = srcY * lineSize + srcX + fieldSelect * _lineSize;
        int sc = uvY * uvLineSize + uvX + fieldSelect * _uvLineSize;

        var dstY = _dst.Y.AsSpan(_dst.YOff + dy);
        var srcYs = r.Y.AsSpan(r.YOff + sy);
        var dstU = _dst.U.AsSpan(_dst.UOff + dc);
        var srcU = r.U.AsSpan(r.UOff + sc);
        var dstV = _dst.V.AsSpan(_dst.VOff + dc);
        var srcV = r.V.AsSpan(r.VOff + sc);
        if (avg) HpelDsp.Avg16(dstY, lineSize, srcYs, lineSize, h, dxy);
        else HpelDsp.Put16(dstY, lineSize, srcYs, lineSize, h, dxy);
        if (_chromaXShift != 0)
        {
            if (avg)
            {
                HpelDsp.Avg8(dstU, uvLineSize, srcU, uvLineSize, uvH, uvDxy);
                HpelDsp.Avg8(dstV, uvLineSize, srcV, uvLineSize, uvH, uvDxy);
            }
            else
            {
                HpelDsp.Put8(dstU, uvLineSize, srcU, uvLineSize, uvH, uvDxy);
                HpelDsp.Put8(dstV, uvLineSize, srcV, uvLineSize, uvH, uvDxy);
            }
        }
        else if (avg)
        {
            HpelDsp.Avg16(dstU, uvLineSize, srcU, uvLineSize, uvH, uvDxy);
            HpelDsp.Avg16(dstV, uvLineSize, srcV, uvLineSize, uvH, uvDxy);
        }
        else
        {
            HpelDsp.Put16(dstU, uvLineSize, srcU, uvLineSize, uvH, uvDxy);
            HpelDsp.Put16(dstV, uvLineSize, srcV, uvLineSize, uvH, uvDxy);
        }
    }
}
