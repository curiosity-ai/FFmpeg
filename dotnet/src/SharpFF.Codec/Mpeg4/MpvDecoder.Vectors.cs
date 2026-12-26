// Port of the motion vector functions of libavcodec/h263.c and libavcodec/ituh263dec.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Mpeg4;

internal abstract partial class MpvDecoder
{
    protected const int BadVector = 0xffff;
    protected bool LongVectors;

    protected static int MidPred(int a, int b, int c) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static int MidPredPacked(int a, int b, int c) => Pack(MidPred(X(a), X(b), X(c)), MidPred(Y(a), Y(b), Y(c)));

    /// <summary>ff_h263_pred_motion; returns the packed prediction, the vector's index is BlockIndex[block] + MvOff.</summary>
    protected int PredMotion(int block, int dir)
    {
        int wrap = B8Stride, i = BlockIndex[block] + MvOff, off = block switch { 0 => 2, 3 => -1, _ => 1 };
        int[] mv = CurPic!.MotionVal[dir];
        int a = mv[i - 1];
        if (!FirstSliceLine || block == 3) return MidPredPacked(a, mv[i - wrap], mv[i + off - wrap]);
        if (block < 2)
        {
            if (block == 0 && MbX == ResyncMbX) return 0;
            if (MbX + 1 != ResyncMbX || !H263Pred) return a;
            int c = mv[i + off - wrap];
            return block == 0 && MbX == 0 ? c : MidPredPacked(a, 0, c);
        }
        if (MbX == ResyncMbX) a = 0;
        return MidPredPacked(a, mv[i - wrap], mv[i + off - wrap]);
    }

    /// <summary>ff_h263_decode_motion; BadVector on error.</summary>
    protected int DecodeMotion(ref BitReader gb, int pred, int fCode)
    {
        int code = gb.ReadVlc(H263Vlc.Mv);
        if (code == 0) return pred;
        if (code < 0) return BadVector;
        bool sign = gb.ReadBit();
        int shift = fCode - 1, val = code;
        if (shift != 0) val = ((val - 1) << shift | (int)gb.Read(shift)) + 1;
        if (sign) val = -val;
        val += pred;
        if (!LongVectors)
        {
            int s = 32 - 5 - fCode;
            return val << s >> s;
        }
        if (pred < -31 && val < -63) val += 64;
        if (pred > 32 && val > 63) val -= 64;
        return val;
    }

    /// <summary>Sets the four vectors of the current macroblock in motion_val[dir].</summary>
    protected void SetMotionVal(int dir, int v)
    {
        int[] mv = CurPic!.MotionVal[dir];
        int i = BlockIndex[0] + MvOff, wrap = B8Stride;
        mv[i] = mv[i + 1] = mv[i + wrap] = mv[i + wrap + 1] = v;
    }

    private void SetDirect(int v, int i)
    {
        int x = X(v), y = Y(v), pp = PpTime, pb = PbTime;
        int[] mv = Mv;
        short[] t = DirectScaleMv;
        if ((uint)(x + 32) < 64) (mv[2 * i], mv[8 + 2 * i]) = (t[x + 32], t[64 + x + 32]);
        else (mv[2 * i], mv[8 + 2 * i]) = (x * pb / pp, x * (pb - pp) / pp);
        if ((uint)(y + 32) < 64) (mv[2 * i + 1], mv[9 + 2 * i]) = (t[y + 32], t[64 + y + 32]);
        else (mv[2 * i + 1], mv[9 + 2 * i]) = (y * pb / pp, y * (pb - pp) / pp);
    }

    /// <summary>set_direct_mv of ituh263dec.c.</summary>
    protected int SetDirectMvH263()
    {
        int mb = MbX + MbY * MbStride;
        var p = NextPic!;
        if (CodecTag == 0x33363255 && p.Type == SharpFF.Util.PictureType.I) p = LastPic!; // U263
        int[] mv = p.MotionVal[0];
        MvType = Mv8x8;
        if ((p.MbType[mb] & Mb8x8) != 0)
        {
            for (int i = 0; i < 4; i++) SetDirect(mv[BlockIndex[i] + MvOff], i);
            return MbDirect | Mb8x8 | MbBidir;
        }
        SetDirect(mv[BlockIndex[0] + MvOff], 0);
        int[] m = Mv;
        for (int i = 1; i < 4; i++) (m[2 * i], m[2 * i + 1], m[8 + 2 * i], m[9 + 2 * i]) = (m[0], m[1], m[8], m[9]);
        return MbDirect | Mb16x16 | MbBidir;
    }
}
