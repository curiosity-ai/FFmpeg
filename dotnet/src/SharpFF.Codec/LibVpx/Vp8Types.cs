// Port of libvpx vp8/common/{blockd,mv,entropy,entropymode,entropymv}.h, vp8/common/entropymode.c, vp8/encoder/lookahead.c and vp8/common/vp8_skin_detection.c with
// vpx_dsp/skin_detection.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.CompilerServices;
using SharpFF.Util;

namespace SharpFF.Codec.LibVpx;

/// <summary>The small enumerations of VP8.</summary>
internal static class Vp8Const
{
    public const int KeyFrame = 0, InterFrame = 1;
    public const int IntraFrame = 0, LastFrame = 1, GoldenFrame = 2, AltrefFrame = 3;
    public const int LastFlag = 1, GoldFlag = 2, AltFlag = 4;
    /// <summary>MB_PREDICTION_MODE.</summary>
    public const int DcPred = 0, VPred = 1, HPred = 2, TmPred = 3, BPred = 4, NearestMv = 5, NearMv = 6, ZeroMv = 7, NewMv = 8, SplitMv = 9;
    /// <summary>B_PREDICTION_MODE.</summary>
    public const int BDcPred = 0, BTmPred = 1, BVePred = 2, BHePred = 3, BLdPred = 4, BRdPred = 5, BVrPred = 6, BVlPred = 7, BHdPred = 8, BHuPred = 9, Left4x4 = 10, Above4x4 = 11, Zero4x4 = 12, New4x4 = 13;
    public const int MaxModes = 20, MaxQ = 127, ZbinOqMax = 192, Border = 32, MaxLoopFilter = 63;
    /// <summary>The kinds of blocks, which select the coefficient probabilities.</summary>
    public const int YNoDc = 0, Y2 = 1, Uv = 2, YWithDc = 3;
    public const int EobToken = 11, EntropyNodes = 11, EntropyTokens = 12, CoefContexts = 4 * 8 * 3;
    /// <summary>Vectors are coded in quarter samples of up to this size.</summary>
    public const int MvMax = 1023;

    /// <summary>vp8_block2above and vp8_block2left: which context a block uses.</summary>
    public static ReadOnlySpan<byte> BlockAbove => [0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3, 4, 5, 4, 5, 6, 7, 6, 7, 8];
    public static ReadOnlySpan<byte> BlockLeft => [0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8];
    /// <summary>vp8_default_zig_zag1d, the inverse of it (from 1), vp8_coef_bands and vp8_prev_token_class.</summary>
    public static ReadOnlySpan<byte> ZigZag => [0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15];
    public static ReadOnlySpan<short> InvZigZag => [1, 2, 6, 7, 3, 5, 8, 13, 4, 9, 12, 14, 10, 11, 15, 16];
    public static ReadOnlySpan<byte> Bands => [0, 1, 2, 3, 6, 4, 5, 6, 6, 6, 6, 6, 6, 6, 6, 7];
    public static ReadOnlySpan<byte> TokenClass => [0, 1, 2, 2, 2, 2, 2, 2, 2, 2, 2, 0];
    /// <summary>vp8_mbsplit_count.</summary>
    public static ReadOnlySpan<byte> MbSplitCount => [2, 2, 4, 16];
    /// <summary>vp8_mbsplit_probs.</summary>
    public static ReadOnlySpan<byte> MbSplitProbs => [110, 111, 150];
}

[InlineArray(16)]
internal struct Sixteen<T> { private T _0; }

/// <summary>MODE_INFO: the decisions of a macroblock.</summary>
internal sealed class Vp8ModeInfo
{
    public int Mode, UvMode, RefFrame, Partitioning, SegmentId;
    public bool SkipCoeff, NeedToClampMvs;
    public Mv Mv;
    /// <summary>Modes of the 4x4 blocks of BPred, and vectors of those of SplitMv. C keeps them in a union, but reads each only after it wrote it.</summary>
    public Sixteen<byte> BModes;
    public Sixteen<Mv> BMvs;

    /// <summary>The macroblock has a second order block.</summary>
    public bool HasY2 => Mode is not (Vp8Const.BPred or Vp8Const.SplitMv);
}

/// <summary>FRAME_CONTEXT: the adaptive probabilities.</summary>
internal sealed class Vp8FrameContext
{
    public readonly byte[] BMode = new byte[9], YMode = new byte[4], UvMode = new byte[3], SubMvRef = new byte[3], Coef = new byte[Vp8Const.CoefContexts * Vp8Const.EntropyNodes];
    /// <summary>19 probabilities for rows, then as many for columns.</summary>
    public readonly byte[] Mv = new byte[2 * Vp8Cost.MvProbs];

    /// <summary>vp8_init_mbmode_probs and vp8_default_bmode_probs.</summary>
    public void SetDefaultModeProbs()
    {
        Vp8EncTables.BModeProb.CopyTo(BMode);
        Vp8EncTables.YModeProb.CopyTo(YMode);
        Vp8EncTables.UvModeProb.CopyTo(UvMode);
        (SubMvRef[0], SubMvRef[1], SubMvRef[2]) = (180, 162, 25);
    }

    public void CopyFrom(Vp8FrameContext o)
    {
        o.BMode.CopyTo(BMode, 0);
        o.YMode.CopyTo(YMode, 0);
        o.UvMode.CopyTo(UvMode, 0);
        o.SubMvRef.CopyTo(SubMvRef, 0);
        o.Coef.CopyTo(Coef, 0);
        o.Mv.CopyTo(Mv, 0);
    }
}

/// <summary>ENTROPY_CONTEXT_PLANES: which of the blocks at an edge of a macroblock have coefficients: four of luma, two of each chroma plane, the second order one.</summary>
[InlineArray(9)]
internal struct Vp8EntropyContext
{
    private byte _0;

    /// <summary>vp8_fix_contexts: after a macroblock without coefficients. The second order context stays when it has no such block.</summary>
    public void Clear(bool y2)
    {
        byte keep = this[8];
        this = default;
        if (!y2) this[8] = keep;
    }
}

/// <summary>struct lookahead_ctx: a queue of source pictures. The one before the next stays valid, for the first pass.</summary>
internal sealed class Vp8Lookahead
{
    private readonly LookaheadEntry[] _entries;
    private int _read, _write, _count;

    /// <summary>vp8_lookahead_depth.</summary>
    public int Count => _count;

    public Vp8Lookahead(int width, int height, int depth)
    {
        _entries = new LookaheadEntry[Math.Clamp(depth, 1, 25) + 1];
        for (int i = 0; i < _entries.Length; i++)
        {
            _entries[i] = new LookaheadEntry();
            _entries[i].Image.Allocate(width, height, 1, 1, false, Vp8Const.Border, 16);
        }
    }

    private LookaheadEntry Advance(ref int index)
    {
        var e = _entries[index];
        if (++index >= _entries.Length) index = 0;
        return e;
    }

    public bool Push(Frame frame, int firstPlane, long start, long end, int flags)
    {
        if (_count + 2 > _entries.Length) return false;
        _count++;
        var e = Advance(ref _write);
        e.Image.Import(frame, firstPlane, Vp8Const.Border, true);
        (e.Start, e.End, e.Flags) = (start, end, flags);
        return true;
    }

    public LookaheadEntry? Pop(bool drain)
    {
        if (_count == 0 || (!drain && _count != _entries.Length - 1)) return null;
        _count--;
        return Advance(ref _read);
    }

    public LookaheadEntry? PeekForward(int index) => index < _count ? _entries[(index + _read) % _entries.Length] : null;
    public LookaheadEntry PeekBackward() => _entries[_read == 0 ? _entries.Length - 1 : _read - 1];
}

/// <summary>Whether a macroblock has the colour of skin.</summary>
internal static class Vp8Skin
{
    private static ReadOnlySpan<int> MeanCb => [7463, 6400, 7040, 8320, 6800];
    private static ReadOnlySpan<int> MeanCr => [9614, 10240, 10240, 9280, 9614];
    private static ReadOnlySpan<int> Thresholds => [1400000, 800000, 800000, 800000, 800000];

    /// <summary>vpx_skin_pixel.</summary>
    private static bool SkinPixel(int y, int cb, int cr, bool motion)
    {
        if (y is < 40 or > 220 || (cb == 128 && cr == 128) || (cb > 150 && cr < 110)) return false;
        for (int i = 0; i < 5; i++)
        {
            int b = (cb << 6) - MeanCb[i], r = (cr << 6) - MeanCr[i], limit = Thresholds[i];
            int bb = (b * b + 512) >> 10, br = (b * r + 512) >> 10, rr = (r * r + 512) >> 10;
            int difference = 4107 * bb + 1663 * br + 1663 * br + 2157 * rr;
            if (difference < limit) return !(y < 60 && difference > 3 * (limit >> 2)) && (motion || difference <= limit >> 1);
            if (difference > limit << 3) return false;
        }
        return false;
    }

    private static int Average(byte[] b, int o, int stride) => (b[o] + b[o + 1] + b[o + stride] + b[o + stride + 1] + 2) >> 2;

    /// <summary>vp8_compute_skin_block for the macroblock at (x, y); <paramref name="small"/> pictures are looked at in blocks of 8x8.</summary>
    public static bool IsSkin(VpxFrame f, int x, int y, bool small, int consecZero)
    {
        if (consecZero > 60) return false;
        bool motion = consecZero <= 25;
        int luma = f.YOff + y * f.YStride + x, chroma = (y >> 1) * f.UvStride + (x >> 1), u = f.UOff + chroma, v = f.VOff + chroma;
        if (!small)
            return SkinPixel(Average(f.Data, luma + 7 * f.YStride + 7, f.YStride), Average(f.Data, u + 3 * f.UvStride + 3, f.UvStride), Average(f.Data, v + 3 * f.UvStride + 3, f.UvStride), motion);
        int count = 0;
        for (int i = 0; i < 4; i++)
        {
            int yo = (i >> 1) * 8 * f.YStride + (i & 1) * 8 + 3 * f.YStride + 3, co = (i >> 1) * 4 * f.UvStride + (i & 1) * 4 + f.UvStride + 1;
            if (SkinPixel(Average(f.Data, luma + yo, f.YStride), Average(f.Data, u + co, f.UvStride), Average(f.Data, v + co, f.UvStride), motion) && ++count >= 2) return true;
        }
        return false;
    }
}
