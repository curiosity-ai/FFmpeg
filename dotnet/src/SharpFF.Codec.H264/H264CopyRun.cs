// Port of the whole sample case of mc_part, libavcodec/h264_mb.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.H264;

/// <summary>
/// Neighbouring 16x16 macroblocks with the same references and whole sample vectors, as in still parts of a picture, are predicted by one
/// wide copy or average. A macroblock is added to the open run when it is decoded; the samples are written when the run ends, before
/// anything else touches the picture. Only for frames with chroma planes, without MBAFF or explicit weights; implicit
/// weights only with 8 bit samples.
/// </summary>
internal sealed partial class H264Slice
{
    /// <summary>Set per slice: whether runs are possible at all.</summary>
    private bool _copyRuns;
    /// <summary>The macroblocks of the open run, 0 if there is none, and the vectors both lists share.</summary>
    private int _runCount, _runX, _runY, _runMv0, _runMv1;
    /// <summary>References (index in <see cref="RefList"/>), -1 for an unused list.</summary>
    private int _runRef0, _runRef1;
    /// <summary>Largest number of macroblocks before one of the reference blocks would reach over the right edge.</summary>
    private int _runLimit;
    /// <summary>The implicit weight of list 0 in a bidirectional run; 32 is the average.</summary>
    private int _runWeight;
    /// <summary>The bits of a vector that are zero if it is one of whole samples in all planes.</summary>
    private int _runFraction;
    /// <summary>log2 of the subsampling of the chroma planes.</summary>
    private int _runShiftX, _runShiftY;

    private void StartCopyRuns()
    {
        _runCount = 0;
        _markMotion = !_frameMbaff && PictureStructure == Pict.Frame;
        _copyRuns = _markMotion && _chromaIdc != 0 && Pwt.UseWeight != 1;
        (_runShiftX, _runShiftY) = (_chromaIdc == 3 ? 0 : 1, _chromaIdc == 1 ? 1 : 0);
        _runFraction = (4 << _runShiftX) - 1 | (4 << _runShiftY) - 1 << 16;
    }

    /// <summary>Adds the 16x16 macroblock at the current position to the open run or starts a new one; false if it must be predicted on its own.</summary>
    private bool AddToRun(int lists, int r0, int r1, int mv0, int mv1)
    {
        if (((mv0 | mv1) & _runFraction) != 0) return false;
        if (_runCount != 0)
        {
            if (((r0 ^ _runRef0) | (r1 ^ _runRef1) | (mv0 ^ _runMv0) | (mv1 ^ _runMv1)) == 0 && MbX == _runX + _runCount && MbY == _runY && _runCount < _runLimit)
            {
                _runCount++;
                return true;
            }
            EndRun();
        }
        return StartRun(lists, r0, r1, mv0, mv1);
    }

    private bool StartRun(int lists, int r0, int r1, int mv0, int mv1)
    {
        int limit = _mbWidth;
        if ((lists & 1) != 0 && ((uint)r0 >= 48u || !CanCopy(RefList[r0], mv0, ref limit))) return false;
        if ((lists & 2) != 0 && ((uint)r1 >= 48u || !CanCopy(RefList[48 + r1], mv1, ref limit))) return false;
        int weight = 32;
        if (lists == 3 && Pwt.UseWeight == 2)
        {
            weight = Pwt.Implicit[(r0 * 48 + r1) * 2 + (MbY & 1)];
            if (weight != 32 && (_bitDepth > 8 || weight != (sbyte)weight || 64 - weight != (sbyte)(64 - weight))) return false;
        }
        if (lists == 0) return false;
        (_runCount, _runX, _runY, _runLimit, _runWeight) = (1, MbX, MbY, limit, weight);
        (_runRef0, _runRef1, _runMv0, _runMv1) = (r0, r1, mv0, mv1);
        return true;
    }

    /// <summary>Whether the block lies inside a reference that is not the picture itself; lowers the limit to what fits to the right of it.</summary>
    private bool CanCopy(in H264Ref pic, int mv, ref int limit)
    {
        int x = 16 * MbX + ((short)mv >> 2), y = 16 * MbY + (mv >> 18);
        if (pic.Buf0 is null || pic.Buf1 is null || pic.Buf2 is null || pic.Buf0 == _y) return false;
        limit = Math.Min(limit, (16 * _mbWidth - x) >> 4);
        return x >= 0 && y >= 0 && limit > 0 && y + 16 <= 16 * _mbHeight;
    }

    /// <summary>Writes the samples of the open run.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EndRun()
    {
        // widths and horizontal positions in bytes
        int size = _bitDepth > 8 ? 2 : 1, w = 16 * _runCount * size, x = _runX * size;
        // the same for chroma
        int cw = w >> _runShiftX, ch = 16 >> _runShiftY, c = (16 * x >> _runShiftX) + ch * _runY * _uvls;
        _runCount = 0;
        Span<byte> y = _y.AsSpan(_yOff + 16 * (x + _runY * _ls)), cb = _cb.AsSpan(_cbOff + c), cr = _cr.AsSpan(_crOff + c);
        if (_runRef0 < 0 || _runRef1 < 0)
        {
            ref readonly var r = ref RefList[_runRef0 >= 0 ? _runRef0 : 48 + _runRef1];
            RunSource(r, _runMv0 | _runMv1, out int o, out int oc);
            H264CopyRun.Copy(y, _ls, r.Buf0.AsSpan(r.Off0 + o), r.Stride, w, 16);
            H264CopyRun.Copy(cb, _uvls, r.Buf1.AsSpan(r.Off1 + oc), r.UvStride, cw, ch);
            H264CopyRun.Copy(cr, _uvls, r.Buf2.AsSpan(r.Off2 + oc), r.UvStride, cw, ch);
            return;
        }
        ref readonly H264Ref a = ref RefList[_runRef0], b = ref RefList[48 + _runRef1];
        RunSource(a, _runMv0, out int ao, out int aoc);
        RunSource(b, _runMv1, out int bo, out int boc);
        if (size == 2)
        {
            H264CopyRun.Average16(y, _ls, a.Buf0.AsSpan(a.Off0 + ao), b.Buf0.AsSpan(b.Off0 + bo), a.Stride, w, 16);
            H264CopyRun.Average16(cb, _uvls, a.Buf1.AsSpan(a.Off1 + aoc), b.Buf1.AsSpan(b.Off1 + boc), a.UvStride, cw, ch);
            H264CopyRun.Average16(cr, _uvls, a.Buf2.AsSpan(a.Off2 + aoc), b.Buf2.AsSpan(b.Off2 + boc), a.UvStride, cw, ch);
            return;
        }
        H264CopyRun.Mix(y, _ls, a.Buf0.AsSpan(a.Off0 + ao), b.Buf0.AsSpan(b.Off0 + bo), a.Stride, w, 16, _runWeight);
        H264CopyRun.Mix(cb, _uvls, a.Buf1.AsSpan(a.Off1 + aoc), b.Buf1.AsSpan(b.Off1 + boc), a.UvStride, cw, ch, _runWeight);
        H264CopyRun.Mix(cr, _uvls, a.Buf2.AsSpan(a.Off2 + aoc), b.Buf2.AsSpan(b.Off2 + boc), a.UvStride, cw, ch, _runWeight);
    }

    /// <summary>Offsets of the first sample in the luma and chroma planes of a reference; waits until its rows are decoded.</summary>
    private void RunSource(in H264Ref pic, int mv, out int luma, out int chroma)
    {
        int x = 16 * _runX + ((short)mv >> 2), y = 16 * _runY + (mv >> 18);
        if (WaitForReferences) AwaitReference(pic, y + 16, 16 * _mbHeight);
        int size = _bitDepth > 8 ? 2 : 1;
        luma = x * size + y * pic.Stride;
        chroma = (x >> _runShiftX) * size + (y >> _runShiftY) * pic.UvStride;
    }
}
