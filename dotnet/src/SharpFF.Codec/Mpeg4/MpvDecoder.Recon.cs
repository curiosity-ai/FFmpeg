// Port of ff_mpv_reconstruct_mb of libavcodec/mpegvideo_dec.c, libavcodec/mpegvideo_unquantize.c, libavcodec/mpegvideo_motion.c and
// the loop filter of libavcodec/h263.c for H.263 type codecs (LGPL-2.1-or-later).
using SharpFF.Codec.MpegEncode;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.Mpeg4;

internal abstract partial class MpvDecoder
{
    protected const int OpPut = 0, OpPutNoRnd = 1, OpAvg = 2;
    protected const int EmuStride = 32;
    private readonly byte[] _emu = new byte[EmuStride * 40], _obmc = new byte[5 * 64], _qpelTmp = new byte[QpelDsp.ScratchSize], _fieldSrc = new byte[32 * 17], _fieldDst = new byte[32 * 16];

    /// <summary>dct_unquantize_intra is the MPEG-2 one; dct_unquantize_inter: 0 none, 1 H.263, 2 MPEG-2.</summary>
    protected bool Mpeg2UnquantIntra;
    protected int UnquantInter = 1;
    protected readonly ushort[] IntraMatrix = new ushort[64], InterMatrix = new ushort[64];

    /// <summary>ff_wmv2_add_mb and ff_mspel_motion.</summary>
    protected virtual void Wmv2AddMb() { }
    protected virtual void MspelMotion(Picture r, int op) { }
    /// <summary>ff_mpeg4_mcsel_motion.</summary>
    protected virtual void McselMotion(Picture r) { }

    private Span<short> BlockSpan(int i) => Block.AsSpan(i * 64, 64);

    protected void Reconstruct()
    {
        int xy = MbY * MbStride + MbX;
        var cur = CurPic!;
        cur.QScale[xy] = (byte)QScale;
        if (MbSkipped)
        {
            MbSkipped = false;
            MbSkipTable[xy] = 1;
        }
        else MbSkipTable[xy] = cur.Reference ? (byte)0 : (byte)1;
        if (_recording is { } w) Record(w);
        else ReconstructPixels();
    }

    private void ReconstructPixels()
    {
        var cur = CurPic!;
        int line = LineSize, uv = UvLineSize, dctLine = InterlacedDct ? line * 2 : line, dctOff = InterlacedDct ? line : line * 8;
        if (!MbIntraFlag)
        {
            int op = NoRounding && PictType != PictureType.B ? OpPutNoRnd : OpPut;
            if ((MvDir & DirForward) != 0)
            {
                Motion(0, LastPic!, op);
                op = OpAvg;
            }
            if ((MvDir & DirBackward) != 0) Motion(1, NextPic!, op);
            if (_skipIdct >= CodecOptions.DiscardNonRef && (PictType == PictureType.B || _skipIdct >= CodecOptions.DiscardNonKey && PictType != PictureType.I
                || _skipIdct >= CodecOptions.DiscardAll)) return;
            if (UnquantInter != 0)
            {
                AddDequant(0, cur.B0, Dest0, dctLine, QScale);
                AddDequant(1, cur.B0, Dest0 + 8, dctLine, QScale);
                AddDequant(2, cur.B0, Dest0 + dctOff, dctLine, QScale);
                AddDequant(3, cur.B0, Dest0 + dctOff + 8, dctLine, QScale);
                AddDequant(4, cur.B1, Dest1, uv, ChromaQScale);
                AddDequant(5, cur.B2, Dest2, uv, ChromaQScale);
            }
            else if (MsVersion != 5)
            {
                AddDct(0, cur.B0, Dest0, dctLine);
                AddDct(1, cur.B0, Dest0 + 8, dctLine);
                AddDct(2, cur.B0, Dest0 + dctOff, dctLine);
                AddDct(3, cur.B0, Dest0 + dctOff + 8, dctLine);
                AddDct(4, cur.B1, Dest1, uv);
                AddDct(5, cur.B2, Dest2, uv);
            }
            else Wmv2AddMb();
            return;
        }
        PutDct(0, cur.B0, Dest0, dctLine, QScale);
        PutDct(1, cur.B0, Dest0 + 8, dctLine, QScale);
        PutDct(2, cur.B0, Dest0 + dctOff, dctLine, QScale);
        PutDct(3, cur.B0, Dest0 + dctOff + 8, dctLine, QScale);
        PutDct(4, cur.B1, Dest1, uv, ChromaQScale);
        PutDct(5, cur.B2, Dest2, uv, ChromaQScale);
    }

    protected void AddDct(int i, byte[] dst, int offset, int stride)
    {
        if (BlockLastIndex[i] < 0) return;
        if (Wmv2Transform) Wmv2Dsp.Add(BlockSpan(i), dst.AsSpan(offset), stride);
        else if (Idct != IdctKind.Simple) DecoderIdct.Add(Idct, BlockSpan(i), dst.AsSpan(offset), stride);
        else SimpleIdct.AddTransposed(BlockSpan(i), dst.AsSpan(offset), stride);
    }

    private void AddDequant(int i, byte[] dst, int offset, int stride, int q)
    {
        if (BlockLastIndex[i] < 0) return;
        if (UnquantInter == 1) UnquantH263(BlockSpan(i), InterRasterEnd[BlockLastIndex[i]], q * 2, (q - 1) | 1);
        else UnquantMpeg2(BlockSpan(i), IntraRasterEnd[BlockLastIndex[i]], InterMatrix, q, true);
        AddDct(i, dst, offset, stride);
    }

    private void PutDct(int i, byte[] dst, int offset, int stride, int q)
    {
        var block = BlockSpan(i);
        if (!Mpeg2UnquantIntra)
        {
            short dc = H263Aic ? block[0] : (short)(block[0] * (i < 4 ? YDcScale : CDcScale));
            int last = AcPred ? 63 : BlockLastIndex[i] >= 0 ? IntraRasterEnd[BlockLastIndex[i]] : 0;
            if (last > 0) UnquantH263(block, last, q * 2, H263Aic ? 0 : (q - 1) | 1);
            block[0] = dc;
        }
        else
        {
            short dc = (short)(block[0] * (i < 4 ? YDcScale : CDcScale));
            if (!BitExact) UnquantMpeg2(block, IntraRasterEnd[Math.Max(BlockLastIndex[i], 0)], IntraMatrix, q, false);
            else
            {
                // the C version, which has mismatch control
                int sum = dc - 1;
                for (int j = 1; j < 64; j++)
                {
                    int v = block[j];
                    if (v == 0) continue;
                    v = v < 0 ? -(-v * q * 2 * IntraMatrix[j] >> 4) : v * q * 2 * IntraMatrix[j] >> 4;
                    block[j] = (short)v;
                    sum += v;
                }
                block[63] ^= (short)(sum & 1);
            }
            block[0] = dc;
        }
        if (Wmv2Transform) Wmv2Dsp.Put(block, dst.AsSpan(offset), stride);
        else if (Idct != IdctKind.Simple) DecoderIdct.Put(Idct, block, dst.AsSpan(offset), stride);
        else SimpleIdct.PutTransposed(block, dst.AsSpan(offset), stride);
    }

    /// <summary>dct_unquantize_h263_*: level * qmul + sign(level) * qadd for the first last + 1 coefficients in raster order.</summary>
    private static void UnquantH263(Span<short> block, int last, int qmul, int qadd)
    {
        var mul = Vector256.Create((short)qmul);
        var add = Vector256.Create((short)qadd);
        for (int i = 0; i <= last; i += 16)
        {
            var s = block.Slice(i, 16);
            var v = Vector256.Create((ReadOnlySpan<short>)s);
            var neg = Vector256.LessThan(v, Vector256<short>.Zero);
            var sign = ((add ^ neg) - neg) & ~Vector256.Equals(v, Vector256<short>.Zero);
            (v * mul + sign).CopyTo(s);
        }
    }

    /// <summary>dct_unquantize_mpeg2_*, with 16-bit wrap-around like the x86 versions; the mismatch control covers inter blocks only.</summary>
    private static void UnquantMpeg2(Span<short> block, int last, ushort[] matrix, int q, bool inter)
    {
        var qv = Vector256.Create((ushort)(q * 2));
        var odd = Vector256<ushort>.Zero;
        for (int i = 0; i <= last; i += 16)
        {
            var s = block.Slice(i, 16);
            var v = Vector256.Create((ReadOnlySpan<short>)s);
            var m = Vector256.Create(matrix.AsSpan(i, 16)) * qv;
            var neg = Vector256.LessThan(v, Vector256<short>.Zero);
            if (inter)
            {
                var a = ((v ^ neg) - neg).AsUInt16();
                a = ((a + a) * m + m) >> 5;
                v = ((a.AsInt16() ^ neg) - neg) & ~Vector256.Equals(v, Vector256<short>.Zero);
            }
            else v = (v * m.AsInt16() + (neg.AsUInt16() >> 12).AsInt16()) >> 4;
            odd ^= v.AsUInt16();
            v.CopyTo(s);
        }
        if (!inter) return;
        var x = odd.GetLower() ^ odd.GetUpper();
        ulong y = x.AsUInt64().ToScalar() ^ x.AsUInt64().GetElement(1);
        y ^= y >> 32;
        y ^= y >> 16;
        block[63] ^= (short)(~y & 1);
    }

    // ---------------------------------------------------------------- motion compensation

    protected static void Hpel16(int op, Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int h, int dxy)
    {
        if (op == OpPut) HpelDsp.Put16(dst, ds, src, ss, h, dxy);
        else if (op == OpAvg) HpelDsp.Avg16(dst, ds, src, ss, h, dxy);
        else HpelDsp.PutNoRnd16(dst, ds, src, ss, h, dxy);
    }

    protected void Hpel8(int op, Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int h, int dxy)
    {
        if (op == OpPut) HpelDsp.Put8(dst, ds, src, ss, h, dxy);
        else if (op == OpAvg) HpelDsp.Avg8(dst, ds, src, ss, h, dxy);
        else HpelDsp.PutNoRnd8(dst, ds, src, ss, h, dxy, BitExact);
    }

    protected ReadOnlySpan<byte> Emulate(int at, byte[] src, int origin, int stride, int w, int h, int x, int y, int edgeW, int edgeH)
    {
        EmulatedEdge.Copy(_emu, at, EmuStride, src, origin, stride, w, h, x, y, edgeW, edgeH, 1);
        return _emu.AsSpan(at);
    }

    /// <summary>hpel_motion: an 8x8 luma block.</summary>
    private void HpelMotion(int op, Span<byte> dst, int ds, Picture r, int x, int y, int mx, int my)
    {
        x = Math.Clamp(x + (mx >> 1), -16, HEdgePos);
        y = Math.Clamp(y + (my >> 1), -16, VEdgePos);
        int dxy = 0;
        if (x != HEdgePos) dxy = mx & 1;
        if (y != VEdgePos) dxy |= (my & 1) << 1;
        if ((uint)x >= (uint)Math.Max(HEdgePos - (mx & 1) - 7, 0) || (uint)y >= (uint)Math.Max(VEdgePos - (my & 1) - 7, 0))
            Hpel8(op, dst, ds, Emulate(0, r.B0, r.O0, LineSize, 9, 9, x, y, HEdgePos, VEdgePos), EmuStride, 8, dxy);
        else Hpel8(op, dst, ds, r.B0.AsSpan(r.O0 + y * LineSize + x), LineSize, 8, dxy);
    }

    /// <summary>mpeg_motion_internal: field = -1 for frame prediction, otherwise the destination field.</summary>
    private void MpegMotion(Picture r, int op, int field, bool fieldSelect, int mx, int my)
    {
        bool fb = field >= 0;
        int f = fb ? 1 : 0, h = fb ? 8 : 16, vEdge = VEdgePos >> f, line = LineSize << f, uvLine = UvLineSize << f;
        int dxy = (my & 1) << 1 | mx & 1;
        int x = MbX * 16 + (mx >> 1), y = (MbY << (4 - f)) + (my >> 1), uvdxy, ux, uy;
        if (fb && (WorkaroundBugs & BugHpelChroma) != 0)
        {
            int cx = mx >> 1 | mx & 1, cy = my >> 1;
            uvdxy = (cy & 1) << 1 | cx & 1;
            ux = MbX * 8 + (cx >> 1);
            uy = (MbY << (3 - f)) + (cy >> 1);
        }
        else
        {
            uvdxy = dxy | my & 2 | (mx & 2) >> 1;
            ux = x >> 1;
            uy = y >> 1;
        }
        bool emu = (uint)x >= (uint)Math.Max(HEdgePos - (mx & 1) - 15, 0) || (uint)y >= (uint)Math.Max(vEdge - (my & 1) - h + 1, 0);
        Fetch(r, emu, f, fieldSelect, x, y, ux, uy, line, uvLine, out var sy, out var su, out var sv, out int ss, out int uvss);
        var cur = CurPic!;
        int bottom = field == 1 ? LineSize : 0, uvBottom = field == 1 ? UvLineSize : 0;
        Hpel16(op, cur.B0.AsSpan(Dest0 + bottom), line, sy, ss, h, dxy);
        Hpel8(op, cur.B1.AsSpan(Dest1 + uvBottom), uvLine, su, uvss, h >> 1, uvdxy);
        Hpel8(op, cur.B2.AsSpan(Dest2 + uvBottom), uvLine, sv, uvss, h >> 1, uvdxy);
    }

    /// <summary>Source spans of a 16 x h block with its chroma, through the edge buffer when needed.</summary>
    private void Fetch(Picture r, bool emu, int f, bool fieldSelect, int x, int y, int ux, int uy, int line, int uvLine,
        out ReadOnlySpan<byte> sy, out ReadOnlySpan<byte> su, out ReadOnlySpan<byte> sv, out int ss, out int uvss)
    {
        if (!emu)
        {
            int sel = fieldSelect ? LineSize : 0, uvSel = fieldSelect ? UvLineSize : 0;
            sy = r.B0.AsSpan(r.O0 + y * line + x + sel);
            su = r.B1.AsSpan(r.O1 + uy * uvLine + ux + uvSel);
            sv = r.B2.AsSpan(r.O2 + uy * uvLine + ux + uvSel);
            (ss, uvss) = (line, uvLine);
            return;
        }
        int e = fieldSelect ? EmuStride : 0, u = 18 * EmuStride, v = u + ((WorkaroundBugs & BugIedge) != 0 ? 9 : 10) * EmuStride;
        sy = Emulate(0, r.B0, r.O0, LineSize, 17, 17 + f, x, y << f, HEdgePos, VEdgePos)[e..];
        su = Emulate(u, r.B1, r.O1, UvLineSize, 9, 9 + f, ux, uy << f, HEdgePos >> 1, VEdgePos >> 1)[e..];
        sv = Emulate(v, r.B2, r.O2, UvLineSize, 9, 9 + f, ux, uy << f, HEdgePos >> 1, VEdgePos >> 1)[e..];
        ss = uvss = EmuStride << f;
    }

    private void Qpel(int op, int size, Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int dxy)
    {
        // the quirky functions replace only mc11, mc31, mc12, mc32, mc13, mc33
        if ((WorkaroundBugs & BugStdQpel) != 0 && (dxy & 1) != 0 && dxy > 3) QpelDsp.Old(op == OpAvg, op != OpPutNoRnd, size, dst, ds, src, ss, dxy, _qpelTmp);
        else if (op == OpPut) QpelDsp.Put(size, dst, ds, src, ss, dxy, _qpelTmp);
        else if (op == OpAvg) QpelDsp.Avg(size, dst, ds, src, ss, dxy, _qpelTmp);
        else QpelDsp.PutNoRnd(size, dst, ds, src, ss, dxy, _qpelTmp);
    }

    private static ReadOnlySpan<byte> QpelChroma2Tab => [0, 0, 1, 1, 0, 0, 0, 1];

    /// <summary>qpel_motion.</summary>
    private void QpelMotion(Picture r, int op, int field, bool fieldSelect, int mx, int my)
    {
        bool fb = field >= 0;
        int f = fb ? 1 : 0, h = fb ? 8 : 16, vEdge = VEdgePos >> f, line = LineSize << f, uvLine = UvLineSize << f;
        int dxy = (my & 3) << 2 | mx & 3;
        int x = MbX * 16 + (mx >> 2), y = MbY * (16 >> f) + (my >> 2), cx, cy;
        if (fb) (cx, cy) = (mx / 2, my >> 1);
        else if ((WorkaroundBugs & BugQpelChroma2) != 0) (cx, cy) = ((mx >> 1) + QpelChroma2Tab[mx & 7], (my >> 1) + QpelChroma2Tab[my & 7]);
        else if ((WorkaroundBugs & BugQpelChroma) != 0) (cx, cy) = (mx >> 1 | mx & 1, my >> 1 | my & 1);
        else (cx, cy) = (mx / 2, my / 2);
        cx = cx >> 1 | cx & 1;
        cy = cy >> 1 | cy & 1;
        int uvdxy = cx & 1 | (cy & 1) << 1;
        int ux = MbX * 8 + (cx >> 1), uy = MbY * (8 >> f) + (cy >> 1);
        bool emu = (uint)x >= (uint)Math.Max(HEdgePos - (mx & 3) - 15, 0) || (uint)y >= (uint)Math.Max(vEdge - (my & 3) - h + 1, 0);
        Fetch(r, emu, f, fieldSelect, x, y, ux, uy, line, uvLine, out var sy, out var su, out var sv, out int ss, out int uvss);
        var cur = CurPic!;
        int bottom = field == 1 ? LineSize : 0, uvBottom = field == 1 ? UvLineSize : 0;
        var dst = cur.B0.AsSpan(Dest0 + bottom);
        if (!fb) Qpel(op, 16, dst, line, sy, ss, dxy);
        else if ((dxy & 3) == 0)
        {
            Qpel(op, 8, dst, line, sy, ss, dxy);
            Qpel(op, 8, dst[8..], line, sy[8..], ss, dxy);
        }
        else
        {
            // mirror the rows below the 16x8 field block (14496-2 7.6.2.2)
            int rows = (dxy & 12) != 0 ? 9 : 8;
            for (int i = 0; i < rows; i++) sy.Slice(i * ss, 17).CopyTo(_fieldSrc.AsSpan(32 * i));
            for (int i = rows; i < rows + 8; i++) _fieldSrc.AsSpan(32 * (2 * rows - 1 - i), 17).CopyTo(_fieldSrc.AsSpan(32 * i));
            for (int i = 0; i < 8; i++) dst.Slice(i * line, 16).CopyTo(_fieldDst.AsSpan(32 * i));
            Qpel(op, 16, _fieldDst, 32, _fieldSrc, 32, dxy);
            for (int i = 0; i < 8; i++) _fieldDst.AsSpan(32 * i, 16).CopyTo(dst[(i * line)..]);
        }
        Hpel8(op, cur.B2.AsSpan(Dest2 + uvBottom), uvLine, sv, uvss, h >> 1, uvdxy);
        Hpel8(op, cur.B1.AsSpan(Dest1 + uvBottom), uvLine, su, uvss, h >> 1, uvdxy);
    }

    private static int RoundChroma(int x)
    {
        ReadOnlySpan<byte> tab = [0, 0, 0, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 1, 1];
        return tab[x & 15] + (x >> 3);
    }

    /// <summary>chroma_4mv_motion.</summary>
    private void Chroma4MvMotion(Picture r, int op, int mx, int my)
    {
        mx = RoundChroma(mx);
        my = RoundChroma(my);
        int dxy = (my & 1) << 1 | mx & 1, w = HEdgePos >> 1, h = VEdgePos >> 1;
        int x = Math.Clamp(MbX * 8 + (mx >> 1), -8, w), y = Math.Clamp(MbY * 8 + (my >> 1), -8, h);
        if (x == w) dxy &= ~1;
        if (y == h) dxy &= ~2;
        bool emu = (uint)x >= (uint)Math.Max(w - (dxy & 1) - 7, 0) || (uint)y >= (uint)Math.Max(h - (dxy >> 1) - 7, 0);
        var cur = CurPic!;
        if (emu)
        {
            Hpel8(op, cur.B1.AsSpan(Dest1), UvLineSize, Emulate(0, r.B1, r.O1, UvLineSize, 9, 9, x, y, w, h), EmuStride, 8, dxy);
            Hpel8(op, cur.B2.AsSpan(Dest2), UvLineSize, Emulate(0, r.B2, r.O2, UvLineSize, 9, 9, x, y, w, h), EmuStride, 8, dxy);
            return;
        }
        int o = y * UvLineSize + x;
        Hpel8(op, cur.B1.AsSpan(Dest1), UvLineSize, r.B1.AsSpan(r.O1 + o), UvLineSize, 8, dxy);
        Hpel8(op, cur.B2.AsSpan(Dest2), UvLineSize, r.B2.AsSpan(r.O2 + o), UvLineSize, 8, dxy);
    }

    /// <summary>apply_8x8.</summary>
    private void Motion8x8(Picture r, int op, int dir)
    {
        int sx = 0, sy = 0, line = LineSize;
        byte[] dst = CurPic!.B0;
        for (int i = 0; i < 4; i++)
        {
            int mx = Mv[dir * 8 + i * 2], my = Mv[dir * 8 + i * 2 + 1], bx = MbX * 16 + (i & 1) * 8, by = MbY * 16 + (i >> 1) * 8;
            var d = dst.AsSpan(Dest0 + (i & 1) * 8 + (i >> 1) * 8 * line);
            if (!QuarterSample)
            {
                HpelMotion(op, d, line, r, bx, by, mx, my);
                sx += mx;
                sy += my;
                continue;
            }
            int dxy = (my & 3) << 2 | mx & 3;
            int x = Math.Clamp(bx + (mx >> 2), -16, HEdgePos), y = Math.Clamp(by + (my >> 2), -16, VEdgePos);
            if (x == HEdgePos) dxy &= ~3;
            if (y == VEdgePos) dxy &= ~12;
            if ((uint)x >= (uint)Math.Max(HEdgePos - (mx & 3) - 7, 0) || (uint)y >= (uint)Math.Max(VEdgePos - (my & 3) - 7, 0))
                Qpel(op, 8, d, line, Emulate(0, r.B0, r.O0, line, 9, 9, x, y, HEdgePos, VEdgePos), EmuStride, dxy);
            else Qpel(op, 8, d, line, r.B0.AsSpan(r.O0 + y * line + x), line, dxy);
            sx += mx / 2;
            sy += my / 2;
        }
        Chroma4MvMotion(r, op, sx, sy);
    }

    /// <summary>ff_mpv_motion.</summary>
    private void Motion(int dir, Picture r, int op)
    {
        AwaitReference(dir, r);
        if (Obmc && PictType != PictureType.B)
        {
            ObmcMotion(r, op);
            return;
        }
        int m = dir * 8;
        switch (MvType)
        {
            case Mv16x16:
                if (McSel) McselMotion(r);
                else if (QuarterSample) QpelMotion(r, op, -1, false, Mv[m], Mv[m + 1]);
                else if (MSpel) MspelMotion(r, op);
                else MpegMotion(r, op, -1, false, Mv[m], Mv[m + 1]);
                break;
            case Mv8x8:
                Motion8x8(r, op, dir);
                break;
            default:
                for (int i = 0; i < 2; i++)
                    if (QuarterSample) QpelMotion(r, op, i, FieldSelect[dir * 2 + i], Mv[m + 2 * i], Mv[m + 2 * i + 1]);
                    else MpegMotion(r, op, i, FieldSelect[dir * 2 + i], Mv[m + 2 * i], Mv[m + 2 * i + 1]);
                break;
        }
    }

    // ---------------------------------------------------------------- overlapped block motion compensation

    private static ReadOnlySpan<ushort> ObmcMid => [4, 5, 5, 5, 5, 5, 5, 4, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 6, 6, 6, 6, 5, 5, 5, 5, 6, 6, 6, 6, 5, 5,
        5, 5, 6, 6, 6, 6, 5, 5, 5, 5, 6, 6, 6, 6, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 4, 5, 5, 5, 5, 5, 5, 4];
    private static ReadOnlySpan<ushort> ObmcTop => [2, 2, 2, 2, 2, 2, 2, 2, 1, 1, 2, 2, 2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
    private static ReadOnlySpan<ushort> ObmcLeft => [2, 1, 1, 1, 0, 0, 0, 0, 2, 2, 1, 1, 0, 0, 0, 0, 2, 2, 1, 1, 0, 0, 0, 0, 2, 2, 1, 1, 0, 0, 0, 0,
        2, 2, 1, 1, 0, 0, 0, 0, 2, 2, 1, 1, 0, 0, 0, 0, 2, 2, 1, 1, 0, 0, 0, 0, 2, 1, 1, 1, 0, 0, 0, 0];
    private static ReadOnlySpan<ushort> ObmcRight => [0, 0, 0, 0, 1, 1, 1, 2, 0, 0, 0, 0, 1, 1, 2, 2, 0, 0, 0, 0, 1, 1, 2, 2, 0, 0, 0, 0, 1, 1, 2, 2,
        0, 0, 0, 0, 1, 1, 2, 2, 0, 0, 0, 0, 1, 1, 2, 2, 0, 0, 0, 0, 1, 1, 2, 2, 0, 0, 0, 0, 1, 1, 1, 2];
    private static ReadOnlySpan<ushort> ObmcBottom => [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 1, 1, 2, 2, 2, 2, 2, 2, 2, 2];

    private void ObmcMotion(Picture r, int op)
    {
        var cur = CurPic!;
        int xy = MbX + MbY * MbStride, stride = B8Stride, m = MbX * 2 + MbY * 2 * stride + MvOff;
        int[] mv = cur.MotionVal[0], type = cur.MbType;
        Span<int> c = stackalloc int[16];
        c[5] = mv[m];
        c[6] = mv[m + 1];
        c[9] = c[13] = mv[m + stride];
        c[10] = c[14] = mv[m + stride + 1];
        bool top = MbY == 0 || (type[xy - MbStride] & IntraMask) != 0;
        c[1] = top ? c[5] : mv[m - stride];
        c[2] = top ? c[6] : mv[m - stride + 1];
        bool left = MbX == 0 || (type[xy - 1] & IntraMask) != 0;
        c[4] = left ? c[5] : mv[m - 1];
        c[8] = left ? c[9] : mv[m - 1 + stride];
        bool right = MbX + 1 >= MbWidth || (type[xy + 1] & IntraMask) != 0;
        c[7] = right ? c[6] : mv[m + 2];
        c[11] = right ? c[10] : mv[m + 2 + stride];
        int sx = 0, sy = 0;
        for (int i = 0; i < 4; i++)
        {
            int p = (i & 1) + 1 + ((i >> 1) + 1) * 4, bx = MbX * 16 + (i & 1) * 8, by = MbY * 16 + (i >> 1) * 8, mid = c[p];
            HpelMotion(op, _obmc, 8, r, bx, by, X(mid), Y(mid));
            Neighbour(1, c[p - 4]);
            Neighbour(2, c[p - 1]);
            Neighbour(3, c[p + 1]);
            Neighbour(4, c[p + 4]);
            Overlap(cur.B0.AsSpan(Dest0 + (i & 1) * 8 + (i >> 1) * 8 * LineSize), LineSize, _obmc);
            sx += X(mid);
            sy += Y(mid);

            void Neighbour(int n, int v)
            {
                if (v == mid) _obmc.AsSpan(0, 64).CopyTo(_obmc.AsSpan(n * 64));
                else HpelMotion(op, _obmc.AsSpan(n * 64), 8, r, bx, by, X(v), Y(v));
            }
        }
        Chroma4MvMotion(r, op, sx, sy);
    }

    /// <summary>put_obmc; s holds the blocks for the mid, top, left, right and bottom vectors.</summary>
    internal static void Overlap(Span<byte> dst, int stride, ReadOnlySpan<byte> s)
    {
        s = s[..320];
        for (int y = 0; y < 8; y++)
        {
            int o = y * 8;
            var v = W(s, o) * T(ObmcMid, o) + W(s, 64 + o) * T(ObmcTop, o) + W(s, 128 + o) * T(ObmcLeft, o) + W(s, 192 + o) * T(ObmcRight, o) + W(s, 256 + o) * T(ObmcBottom, o);
            v = (v + Vector128.Create((ushort)4)) >> 3;
            Vector128.Narrow(v, v).GetLower().CopyTo(dst.Slice(y * stride, 8));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<ushort> W(ReadOnlySpan<byte> s, int o) => Vector128.WidenLower(Vector64.Create(s.Slice(o, 8)).ToVector128());
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<ushort> T(ReadOnlySpan<ushort> t, int o) => Vector128.Create(t.Slice(o, 8));
    }

    // ---------------------------------------------------------------- loop filter

    /// <summary>ff_h263_loop_filter.</summary>
    protected void LoopFilter()
    {
        var cur = CurPic!;
        int line = LineSize, uv = UvLineSize, xy = MbY * MbStride + MbX, stride = MbStride, dy = Dest0;
        int[] type = cur.MbType;
        bool lastRow = MbY + 1 == MbHeight;
        int qc = 0;
        void V(byte[] b, int pos, int ls, int q) => Mpeg4Dsp.LoopFilter(b, pos, ls, 1, q);
        void H(byte[] b, int pos, int ls, int q) => Mpeg4Dsp.LoopFilter(b, pos, 1, ls, q);
        if ((type[xy] & MbSkip) == 0)
        {
            qc = QScale;
            V(cur.B0, dy + 8 * line, line, qc);
            V(cur.B0, dy + 8 * line + 8, line, qc);
        }
        if (MbY != 0)
        {
            int qtt = (type[xy - stride] & MbSkip) != 0 ? 0 : cur.QScale[xy - stride], qtc = qc != 0 ? qc : qtt;
            if (qtc != 0)
            {
                int cq = ChromaQScaleTable[qtc];
                V(cur.B0, dy, line, qtc);
                V(cur.B0, dy + 8, line, qtc);
                V(cur.B1, Dest1, uv, cq);
                V(cur.B2, Dest2, uv, cq);
            }
            if (qtt != 0) H(cur.B0, dy - 8 * line + 8, line, qtt);
            if (MbX != 0)
            {
                int qdt = qtt != 0 || (type[xy - 1 - stride] & MbSkip) != 0 ? qtt : cur.QScale[xy - 1 - stride];
                if (qdt != 0)
                {
                    int cq = ChromaQScaleTable[qdt];
                    H(cur.B0, dy - 8 * line, line, qdt);
                    H(cur.B1, Dest1 - 8 * uv, uv, cq);
                    H(cur.B2, Dest2 - 8 * uv, uv, cq);
                }
            }
        }
        if (qc != 0)
        {
            H(cur.B0, dy + 8, line, qc);
            if (lastRow) H(cur.B0, dy + 8 * line + 8, line, qc);
        }
        if (MbX == 0) return;
        int qlc = qc != 0 || (type[xy - 1] & MbSkip) != 0 ? qc : cur.QScale[xy - 1];
        if (qlc == 0) return;
        H(cur.B0, dy, line, qlc);
        if (!lastRow) return;
        int lq = ChromaQScaleTable[qlc];
        H(cur.B0, dy + 8 * line, line, qlc);
        H(cur.B1, Dest1, uv, lq);
        H(cur.B2, Dest2, uv, lq);
    }
}
