// Port of libavcodec/mpegvideo_motion.c and the loop filter of libavcodec/h261.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using FFmpeg.Codec.Dsp;
using FFmpeg.Codec.Mpeg4;
using FFmpeg.Util;

namespace FFmpeg.Codec.MpegEncode;

internal sealed partial class MpvContext
{
    private const int OpPut = 0, OpPutNoRnd = 1, OpAvg = 2, EmuStride = 32;

    private void Hpel16(int op, Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int h, int dxy)
    {
        if (op == OpPut) HpelDsp.Put16(dst, ds, src, ss, h, dxy);
        else if (op == OpAvg) HpelDsp.Avg16(dst, ds, src, ss, h, dxy);
        else HpelDsp.PutNoRnd16(dst, ds, src, ss, h, dxy);
    }

    private void Hpel8(int op, Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int h, int dxy)
    {
        if (op == OpPut) HpelDsp.Put8(dst, ds, src, ss, h, dxy);
        else if (op == OpAvg) HpelDsp.Avg8(dst, ds, src, ss, h, dxy);
        else PutNoRnd8(dst, ds, src, ss, h, dxy);
    }

    /// <summary>put_no_rnd_pixels_tab[1]: the x86 versions for one direction are approximations unless bitexact is set.</summary>
    private void PutNoRnd8(Span<byte> d, int ds, ReadOnlySpan<byte> s, int ss, int h, int dxy)
    {
        if (M.BitExact || dxy == 0 || dxy == 3)
        {
            HpelDsp.PutNoRnd8(d, ds, s, ss, h, dxy);
            return;
        }
        var one = Vector128<byte>.One;
        if (dxy == 1)
        {
            for (int y = 0; y < h; y++)
            {
                var r = s.Slice(y * ss, 9);
                Store(HpelDsp.Avg(Vector128.SubtractSaturate(L(r), one), L(r[1..])), d.Slice(y * ds, 8));
            }
            return;
        }
        // rows 1, 3, 5, ... are decremented before both of their averages
        var prev = L(s);
        for (int y = 0; y < h; y++)
        {
            var next = L(s[((y + 1) * ss)..]);
            if ((y & 1) == 0) next = Vector128.SubtractSaturate(next, one);
            Store(HpelDsp.Avg(prev, next), d.Slice(y * ds, 8));
            prev = next;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<byte> L(ReadOnlySpan<byte> s) => Vector64.Create(s[..8]).ToVector128();
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Store(Vector128<byte> v, Span<byte> d) => v.GetLower().CopyTo(d);
    }

    private ReadOnlySpan<byte> Emulate(int at, byte[] src, int origin, int stride, int w, int h, int x, int y, int edgeW, int edgeH)
    {
        EmulatedEdge.Copy(EdgeBuf, at, EmuStride, src, origin, stride, w, h, x, y, edgeW, edgeH, 1);
        return EdgeBuf.AsSpan(at);
    }

    /// <summary>hpel_motion: an 8x8 luma block.</summary>
    private void HpelMotion(int op, Span<byte> dst, int ds, EncPic r, int x, int y, int mx, int my)
    {
        x = Math.Clamp(x + (mx >> 1), -16, HEdgePos);
        y = Math.Clamp(y + (my >> 1), -16, VEdgePos);
        int dxy = 0;
        if (x != HEdgePos) dxy = mx & 1;
        if (y != VEdgePos) dxy |= (my & 1) << 1;
        if ((uint)x >= (uint)Math.Max(HEdgePos - (mx & 1) - 7, 0) || (uint)y >= (uint)Math.Max(VEdgePos - (my & 1) - 7, 0))
            Hpel8(op, dst, ds, Emulate(0, r.B, r.O0, Line, 9, 9, x, y, HEdgePos, VEdgePos), EmuStride, 8, dxy);
        else Hpel8(op, dst, ds, r.B.AsSpan(r.O0 + y * Line + x), Line, 8, dxy);
    }

    /// <summary>mpeg_motion_internal: field = -1 for frame prediction, otherwise the destination field.</summary>
    private void MpegMotion(EncPic r, int op, int field, int fieldSelect, int mx, int my)
    {
        bool fb = field >= 0;
        int f = fb ? 1 : 0, h = fb ? 8 : 16, vEdge = VEdgePos >> f, line = Line << f, uvLine = UvLine << f;
        int dxy = (my & 1) << 1 | mx & 1, cxs = ChromaXShift, cys = ChromaYShift;
        int x = MbX * 16 + (mx >> 1), y = (MbY << (4 - f)) + (my >> 1), uvdxy, ux, uy;
        if (M.Format == OutFormat.H263)
        {
            uvdxy = dxy | my & 2 | (mx & 2) >> 1;
            ux = x >> 1;
            uy = y >> 1;
        }
        else if (M.Format == OutFormat.H261)
        {
            uvdxy = 0;
            ux = MbX * 8 + mx / 4;
            uy = MbY * 8 + my / 4;
        }
        else if (cxs == 0)
        {
            uvdxy = dxy;
            ux = x;
            uy = y;
        }
        else
        {
            int cx = mx / 2;
            ux = MbX * 8 + (cx >> 1);
            if (cys != 0)
            {
                int cy = my / 2;
                uvdxy = (cy & 1) << 1 | cx & 1;
                uy = (MbY << (3 - f)) + (cy >> 1);
            }
            else
            {
                uvdxy = (my & 1) << 1 | cx & 1;
                uy = y;
            }
        }
        bool emu = (uint)x >= (uint)Math.Max(HEdgePos - (mx & 1) - 15, 0) || (uint)y >= (uint)Math.Max(vEdge - (my & 1) - h + 1, 0);
        if (emu && M.Format == OutFormat.Mpeg1) return; // MPEG motion vector out of boundary
        Fetch(r, emu, f, fieldSelect, x, y, ux, uy, line, uvLine, out var sy, out var su, out var sv, out int ss, out int uvss);
        int bottom = field == 1 ? Line : 0, uvBottom = field == 1 ? UvLine : 0;
        byte[] d = DestB;
        Hpel16(op, d.AsSpan(Dest0 + bottom), line, sy, ss, h, dxy);
        if (cxs != 0)
        {
            Hpel8(op, d.AsSpan(Dest1 + uvBottom), uvLine, su, uvss, h >> cys, uvdxy);
            Hpel8(op, d.AsSpan(Dest2 + uvBottom), uvLine, sv, uvss, h >> cys, uvdxy);
        }
        else
        {
            Hpel16(op, d.AsSpan(Dest1 + uvBottom), uvLine, su, uvss, h, uvdxy);
            Hpel16(op, d.AsSpan(Dest2 + uvBottom), uvLine, sv, uvss, h, uvdxy);
        }
        if (M.Format == OutFormat.H261 && (MType & MbH261Fil) != 0)
        {
            H261Filter(d.AsSpan(Dest0), Line);
            H261Filter(d.AsSpan(Dest0 + 8), Line);
            H261Filter(d.AsSpan(Dest0 + 8 * Line), Line);
            H261Filter(d.AsSpan(Dest0 + 8 * Line + 8), Line);
            H261Filter(d.AsSpan(Dest1), UvLine);
            H261Filter(d.AsSpan(Dest2), UvLine);
        }
    }

    /// <summary>mtype, the macroblock type of H.261.</summary>
    public uint MType;

    private static void H261Filter(Span<byte> src, int stride)
    {
        Span<int> t = stackalloc int[64];
        for (int x = 0; x < 8; x++)
        {
            t[x] = 4 * src[x];
            t[x + 56] = 4 * src[x + 7 * stride];
        }
        for (int y = 1; y < 7; y++)
            for (int x = 0; x < 8; x++)
            {
                int xy = y * stride + x;
                t[y * 8 + x] = src[xy - stride] + 2 * src[xy] + src[xy + stride];
            }
        for (int y = 0; y < 8; y++)
        {
            var d = src.Slice(y * stride, 8);
            var s = t.Slice(y * 8, 8);
            d[0] = (byte)((s[0] + 2) >> 2);
            d[7] = (byte)((s[7] + 2) >> 2);
            for (int x = 1; x < 7; x++) d[x] = (byte)((s[x - 1] + 2 * s[x] + s[x + 1] + 8) >> 4);
        }
    }

    /// <summary>Source spans of a 16 x h block with its chroma, through the edge buffer when needed.</summary>
    private void Fetch(EncPic r, bool emu, int f, int fieldSelect, int x, int y, int ux, int uy, int line, int uvLine,
        out ReadOnlySpan<byte> sy, out ReadOnlySpan<byte> su, out ReadOnlySpan<byte> sv, out int ss, out int uvss)
    {
        if (!emu)
        {
            sy = r.B.AsSpan(r.O0 + y * line + x + fieldSelect * Line);
            su = r.B.AsSpan(r.O1 + uy * uvLine + ux + fieldSelect * UvLine);
            sv = r.B.AsSpan(r.O2 + uy * uvLine + ux + fieldSelect * UvLine);
            (ss, uvss) = (line, uvLine);
            return;
        }
        int e = fieldSelect * EmuStride, u = 18 * EmuStride, v = u + 10 * EmuStride;
        sy = Emulate(0, r.B, r.O0, Line, 17, 17 + f, x, y << f, HEdgePos, VEdgePos)[e..];
        su = Emulate(u, r.B, r.O1, UvLine, 9, 9 + f, ux, uy << f, HEdgePos >> 1, VEdgePos >> 1)[e..];
        sv = Emulate(v, r.B, r.O2, UvLine, 9, 9 + f, ux, uy << f, HEdgePos >> 1, VEdgePos >> 1)[e..];
        ss = uvss = EmuStride << f;
    }

    private void Qpel(int op, int size, Span<byte> dst, int ds, ReadOnlySpan<byte> src, int ss, int dxy)
    {
        if (op == OpPut) QpelDsp.Put(size, dst, ds, src, ss, dxy, _qpelTmp);
        else if (op == OpAvg) QpelDsp.Avg(size, dst, ds, src, ss, dxy, _qpelTmp);
        else QpelDsp.PutNoRnd(size, dst, ds, src, ss, dxy, _qpelTmp);
    }

    /// <summary>qpel_motion.</summary>
    private void QpelMotion(EncPic r, int op, int field, int fieldSelect, int mx, int my)
    {
        bool fb = field >= 0;
        int f = fb ? 1 : 0, h = fb ? 8 : 16, vEdge = VEdgePos >> f, line = Line << f, uvLine = UvLine << f;
        int dxy = (my & 3) << 2 | mx & 3;
        int x = MbX * 16 + (mx >> 2), y = MbY * (16 >> f) + (my >> 2);
        int cx = mx / 2, cy = fb ? my >> 1 : my / 2;
        cx = cx >> 1 | cx & 1;
        cy = cy >> 1 | cy & 1;
        int uvdxy = cx & 1 | (cy & 1) << 1;
        int ux = MbX * 8 + (cx >> 1), uy = MbY * (8 >> f) + (cy >> 1);
        bool emu = (uint)x >= (uint)Math.Max(HEdgePos - (mx & 3) - 15, 0) || (uint)y >= (uint)Math.Max(vEdge - (my & 3) - h + 1, 0);
        Fetch(r, emu, f, fieldSelect, x, y, ux, uy, line, uvLine, out var sy, out var su, out var sv, out int ss, out int uvss);
        int bottom = field == 1 ? Line : 0, uvBottom = field == 1 ? UvLine : 0;
        byte[] db = DestB;
        var dst = db.AsSpan(Dest0 + bottom);
        if (!fb) Qpel(op, 16, dst, line, sy, ss, dxy);
        else if ((dxy & 3) == 0)
        {
            Qpel(op, 8, dst, line, sy, ss, dxy);
            Qpel(op, 8, dst[8..], line, sy[8..], ss, dxy);
        }
        else
        {
            Span<byte> fs = stackalloc byte[32 * 17], fd = stackalloc byte[32 * 16];
            int rows = (dxy & 12) != 0 ? 9 : 8;
            for (int i = 0; i < rows; i++) sy.Slice(i * ss, 17).CopyTo(fs[(32 * i)..]);
            for (int i = rows; i < rows + 8; i++) fs.Slice(32 * (2 * rows - 1 - i), 17).CopyTo(fs[(32 * i)..]);
            for (int i = 0; i < 8; i++) dst.Slice(i * line, 16).CopyTo(fd[(32 * i)..]);
            Qpel(op, 16, fd, 32, fs, 32, dxy);
            for (int i = 0; i < 8; i++) fd.Slice(32 * i, 16).CopyTo(dst[(i * line)..]);
        }
        Hpel8(op, db.AsSpan(Dest2 + uvBottom), uvLine, sv, uvss, h >> 1, uvdxy);
        Hpel8(op, db.AsSpan(Dest1 + uvBottom), uvLine, su, uvss, h >> 1, uvdxy);
    }

    /// <summary>chroma_4mv_motion.</summary>
    private void Chroma4MvMotion(EncPic r, int op, int mx, int my)
    {
        mx = H263RoundChroma(mx);
        my = H263RoundChroma(my);
        int dxy = (my & 1) << 1 | mx & 1, w = HEdgePos >> 1, h = VEdgePos >> 1;
        int x = Math.Clamp(MbX * 8 + (mx >> 1), -8, w), y = Math.Clamp(MbY * 8 + (my >> 1), -8, h);
        if (x == w) dxy &= ~1;
        if (y == h) dxy &= ~2;
        byte[] d = DestB;
        if ((uint)x >= (uint)Math.Max(w - (dxy & 1) - 7, 0) || (uint)y >= (uint)Math.Max(h - (dxy >> 1) - 7, 0))
        {
            Hpel8(op, d.AsSpan(Dest1), UvLine, Emulate(0, r.B, r.O1, UvLine, 9, 9, x, y, w, h), EmuStride, 8, dxy);
            Hpel8(op, d.AsSpan(Dest2), UvLine, Emulate(0, r.B, r.O2, UvLine, 9, 9, x, y, w, h), EmuStride, 8, dxy);
            return;
        }
        int o = y * UvLine + x;
        Hpel8(op, d.AsSpan(Dest1), UvLine, r.B.AsSpan(r.O1 + o), UvLine, 8, dxy);
        Hpel8(op, d.AsSpan(Dest2), UvLine, r.B.AsSpan(r.O2 + o), UvLine, 8, dxy);
    }

    /// <summary>apply_8x8.</summary>
    private void Motion8x8(EncPic r, int op, int dir)
    {
        int sx = 0, sy = 0, line = Line;
        for (int i = 0; i < 4; i++)
        {
            int mx = Mv[dir * 8 + i * 2], my = Mv[dir * 8 + i * 2 + 1], bx = MbX * 16 + (i & 1) * 8, by = MbY * 16 + (i >> 1) * 8;
            var d = DestB.AsSpan(Dest0 + (i & 1) * 8 + (i >> 1) * 8 * line);
            if (!M.QuarterSample)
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
                Qpel(op, 8, d, line, Emulate(0, r.B, r.O0, line, 9, 9, x, y, HEdgePos, VEdgePos), EmuStride, dxy);
            else Qpel(op, 8, d, line, r.B.AsSpan(r.O0 + y * line + x), line, dxy);
            sx += mx / 2;
            sy += my / 2;
        }
        Chroma4MvMotion(r, op, sx, sy);
    }

    private void ObmcMotion(EncPic r, int op)
    {
        int xy = Xy(), stride = B8Stride, m = BIdx + MbX * 2 + MbY * 2 * stride;
        var mv = Cur.MotionVal;
        uint[] type = Cur.MbType;
        Span<Vec> c = stackalloc Vec[16];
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
        Span<byte> obmc = stackalloc byte[5 * 64];
        ReadOnlySpan<sbyte> near = [0, -4, -1, 1, 4];
        for (int i = 0; i < 4; i++)
        {
            int p = (i & 1) + 1 + ((i >> 1) + 1) * 4, bx = MbX * 16 + (i & 1) * 8, by = MbY * 16 + (i >> 1) * 8;
            var mid = c[p];
            for (int n = 0; n < 5; n++)
            {
                var v = c[p + near[n]];
                if (n != 0 && v.X == mid.X && v.Y == mid.Y) obmc[..64].CopyTo(obmc[(n * 64)..]);
                else HpelMotion(op, obmc[(n * 64)..], 8, r, bx, by, v.X, v.Y);
            }
            MpvDecoder.Overlap(DestB.AsSpan(Dest0 + (i & 1) * 8 + (i >> 1) * 8 * Line), Line, obmc);
            sx += mid.X;
            sy += mid.Y;
        }
        Chroma4MvMotion(r, op, sx, sy);
    }

    /// <summary>ff_mpv_motion.</summary>
    private void Motion(int dir, EncPic r, int op)
    {
        if (M.Obmc && PictType != PictureType.B)
        {
            ObmcMotion(r, op);
            return;
        }
        int m = dir * 8;
        bool qpel = M.QuarterSample;
        switch (MvType)
        {
            case Mv16x16:
                if (qpel) QpelMotion(r, op, -1, 0, Mv[m], Mv[m + 1]);
                else MpegMotion(r, op, -1, 0, Mv[m], Mv[m + 1]);
                break;
            case Mv8x8:
                Motion8x8(r, op, dir);
                break;
            default:
                for (int i = 0; i < 2; i++)
                    if (qpel) QpelMotion(r, op, i, FieldSelect[dir * 2 + i], Mv[m + 2 * i], Mv[m + 2 * i + 1]);
                    else MpegMotion(r, op, i, FieldSelect[dir * 2 + i], Mv[m + 2 * i], Mv[m + 2 * i + 1]);
                break;
        }
    }

    /// <summary>The motion compensation of encode_mb_internal and mpv_reconstruct_mb.</summary>
    public void Predict()
    {
        int op = PictType == PictureType.B || !NoRounding ? OpPut : OpPutNoRnd;
        if ((MvDir & DirForward) != 0)
        {
            Motion(0, Last!, op);
            op = OpAvg;
        }
        if ((MvDir & DirBackward) != 0) Motion(1, Next!, op);
    }
}
