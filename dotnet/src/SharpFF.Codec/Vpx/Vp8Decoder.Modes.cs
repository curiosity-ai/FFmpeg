// Port of libavcodec/vp8.c: macroblock modes and motion vectors (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using SharpFF.Util;

using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Vpx;

internal sealed partial class Vp8Decoder
{
    private const int ModeI4x4 = 4, MvModeZero = 5, MvModeMv = 6, MvModeSplit = 7;
    private const int Split16x8 = 0, Split8x16 = 1, Split8x8 = 2, Split4x4 = 3, SplitNone = 4;
    private const int Margin = 16 << 2;

    private struct Macroblock
    {
        public byte Skip, Mode, RefFrame, Partitioning, ChromaPredMode, Segment;
        /// <summary>x in the low and y in the high 16 bits.</summary>
        public int Mv;
    }

    // VP8 keeps two rows with a zero column on the left; VP7 needs the modes of the whole frame first, with a zero row and column.
    private Macroblock[] _mbs = [];
    private int[] _bmv = [];
    private byte[] _i4x4 = [];
    private int _mbStride;
    private byte[] _predTop = [];
    private readonly byte[] _predLeft = new byte[4];
    private int _mvMinX, _mvMaxX, _mvMinY, _mvMaxY;

    private void AllocContexts()
    {
        _mbStride = _mbWidth + (_vp7 ? 1 : 2);
        int n = _mbStride * (_vp7 ? _mbHeight + 2 : 2) + 2;
        _mbs = new Macroblock[n];
        _bmv = new int[n * 16];
        _i4x4 = new byte[n * 16];
        _predTop = new byte[_mbWidth * 4];
        _topNnz = new byte[_mbWidth * 9];
        _topBorder = new byte[(_mbWidth + 2) * 32];
        _filterStrength = new FilterStrength[_mbWidth];
    }

    /// <summary>Index of the first macroblock of a row in _mbs.</summary>
    private int RowIndex(int mbY) => _vp7 ? _mbStride * (mbY + 1) + 1 : (mbY & 1) * _mbStride + 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PackMv(int x, int y) => (ushort)x | y << 16;

    private int ClampMv(int mv)
    {
        int x = Math.Clamp((int)(short)mv, Math.Clamp(_mvMinX, short.MinValue, short.MaxValue), Math.Clamp(_mvMaxX, short.MinValue, short.MaxValue));
        int y = Math.Clamp(mv >> 16, Math.Clamp(_mvMinY, short.MinValue, short.MaxValue), Math.Clamp(_mvMaxY, short.MinValue, short.MaxValue));
        return PackMv(x, y);
    }

    /// <summary>read_mv_component.</summary>
    private static int ReadMvComponent(ref VpxRac c, ReadOnlySpan<byte> p, bool vp7)
    {
        int x = 0;
        if (c.GetBranchy(p[0]))
        {
            for (int i = 0; i < 3; i++) x += c.Get(p[9 + i]) << i;
            for (int i = vp7 ? 7 : 9; i > 3; i--) x += c.Get(p[9 + i]) << i;
            if ((x & (vp7 ? 0xF0 : 0xFFF0)) == 0 || c.Get(p[12]) != 0) x += 8;
        }
        else
        {
            int ps = 2, bit = c.Get(p[ps]);
            ps += 1 + 3 * bit;
            x += 4 * bit;
            bit = c.Get(p[ps]);
            ps += 1 + bit;
            x += 2 * bit;
            x += c.Get(p[ps]);
        }
        return x != 0 && c.Get(p[1]) != 0 ? -x : x;
    }

    private int ReadMv(ref VpxRac c, int pred)
    {
        int y = (pred >> 16) + ReadMvComponent(ref c, _prob.Mvc.AsSpan(0, 19), _vp7);
        int x = (short)pred + ReadMvComponent(ref c, _prob.Mvc.AsSpan(19, 19), _vp7);
        return PackMv(x, y);
    }

    /// <summary>decode_splitmvs: returns the last motion vector.</summary>
    private int DecodeSplitMvs(ref VpxRac c, ref Macroblock mb, int cur, int top)
    {
        var splits = Vp8Tables.MbSplits;
        var left = splits.Slice(_mbs[cur - 1].Partitioning * 16, 16);
        var above = splits.Slice(_mbs[top].Partitioning * 16, 16);
        ReadOnlySpan<int> leftMv = _bmv.AsSpan((cur - 1) * 16, 16), topMv = _bmv.AsSpan(top * 16, 16);
        var curMv = _bmv.AsSpan(cur * 16, 16);
        var sp = Vp8Tables.MbSplitProb;
        int part = !c.GetBranchy(sp[0]) ? Split4x4 : c.GetBranchy(sp[1]) ? Split16x8 + c.Get(sp[2]) : Split8x8;
        int num = Vp8Tables.MbSplitCount[part];
        var own = splits.Slice(part * 16, 16);
        var first = Vp8Tables.MbFirstIdx.Slice(part * 16, 16);
        mb.Partitioning = (byte)part;
        for (int n = 0; n < num; n++)
        {
            int k = first[n];
            int l = (k & 3) == 0 ? leftMv[left[k + 3]] : curMv[own[k - 1]];
            int a = k <= 3 ? topMv[above[k + 12]] : curMv[own[k - 4]];
            ReadOnlySpan<byte> p;
            if (_vp7) p = Vp8Tables.Vp7SubMvProb;
            else
            {
                int ctx = l == a ? (l != 0 ? 3 : 4) : a == 0 ? 2 : l != 0 ? 0 : 1;
                p = Vp8Tables.Vp8SubMvProb.Slice(ctx * 3, 3);
            }
            curMv[n] = !c.GetBranchy(p[0]) ? l : !c.GetBranchy(p[1]) ? a : !c.GetBranchy(p[2]) ? 0 : ReadMv(ref c, mb.Mv);
        }
        return curMv[num - 1];
    }

    private void Vp8DecodeMvs(ref VpxRac c, ref Macroblock mb, int cur, int top)
    {
        Span<int> near = stackalloc int[4];
        Span<int> cnt = stackalloc int[4];
        near.Clear();
        cnt.Clear();
        int idx = 0, bias = _signBias[mb.RefFrame];
        var contexts = Vp8Tables.Vp8ModeContexts;
        for (int n = 0; n < 3; n++)
        {
            ref var edge = ref _mbs[n == 0 ? top : n == 1 ? cur - 1 : top - 1];
            if (edge.RefFrame == FrameCurrent) continue;
            int mv = edge.Mv, weight = n == 2 ? 1 : 2;
            if (mv != 0)
            {
                if (bias != _signBias[edge.RefFrame])
                {
                    uint v = ~(uint)mv;
                    mv = (int)(((v & 0x7fff7fff) + 0x00010001) ^ (v & 0x80008000));
                }
                if (n == 0 || mv != near[idx]) near[++idx] = mv;
                cnt[idx] += weight;
            }
            else cnt[0] += weight;
        }
        mb.Partitioning = SplitNone;
        if (!c.GetBranchy(contexts[cnt[0] * 4]))
        {
            mb.Mode = MvModeZero;
            mb.Mv = _bmv[cur * 16] = 0;
            return;
        }
        mb.Mode = MvModeMv;
        if (cnt[3] != 0 && near[1] == near[3]) cnt[1]++;
        if (cnt[2] > cnt[1])
        {
            (cnt[1], cnt[2]) = (cnt[2], cnt[1]);
            (near[1], near[2]) = (near[2], near[1]);
        }
        if (!c.GetBranchy(contexts[cnt[1] * 4 + 1])) mb.Mv = ClampMv(near[1]);
        else if (!c.GetBranchy(contexts[cnt[2] * 4 + 2])) mb.Mv = ClampMv(near[2]);
        else
        {
            mb.Mv = ClampMv(near[cnt[1] >= cnt[0] ? 1 : 0]);
            int split = ((_mbs[cur - 1].Mode == MvModeSplit ? 1 : 0) + (_mbs[top].Mode == MvModeSplit ? 1 : 0)) * 2 + (_mbs[top - 1].Mode == MvModeSplit ? 1 : 0);
            if (c.GetBranchy(contexts[split * 4 + 3]))
            {
                mb.Mode = MvModeSplit;
                mb.Mv = DecodeSplitMvs(ref c, ref mb, cur, top);
                return;
            }
            mb.Mv = ReadMv(ref c, mb.Mv);
        }
        _bmv[cur * 16] = mb.Mv;
    }

    private void Vp7DecodeMvs(ref VpxRac c, ref Macroblock mb, int cur, int top, int mbX, int mbY)
    {
        Span<int> near = stackalloc int[3];
        Span<int> cnt = stackalloc int[3];
        near.Clear();
        cnt.Clear();
        int vwidth = _mbWidth + 1, boundary = _profile == 0 ? 1 : 0;
        var preds = Vp8Tables.Vp7MvPred;
        var contexts = Vp8Tables.Vp7ModeContexts;
        for (int i = 0; i < 12; i++)
        {
            int idx = 0, off = (mbY + preds[i * 4]) * vwidth + mbX + preds[i * 4 + 1];
            if (off >= boundary && off % vwidth != vwidth - 1)
            {
                int e = off + vwidth + 1;
                ref var edge = ref _mbs[e];
                int mv = _bmv[e * 16 + (edge.Mode == MvModeSplit ? Vp8Tables.MbSplits[edge.Partitioning * 16 + preds[i * 4 + 2]] : 0)];
                if (mv != 0)
                {
                    if (near[1] == 0)
                    {
                        near[1] = mv;
                        idx = 1;
                    }
                    else if (mv == near[1]) idx = 1;
                    else if (near[2] == 0)
                    {
                        near[2] = mv;
                        idx = 2;
                    }
                    else if (mv == near[2]) idx = 2;
                    else continue;
                }
            }
            cnt[idx] += preds[i * 4 + 3];
        }
        mb.Partitioning = SplitNone;
        if (!c.GetBranchy(contexts[cnt[0] * 4]))
        {
            mb.Mode = MvModeZero;
            mb.Mv = _bmv[cur * 16] = 0;
            return;
        }
        mb.Mode = MvModeMv;
        if (!c.GetBranchy(contexts[cnt[1] * 4 + 1])) mb.Mv = near[1];
        else if (!c.GetBranchy(contexts[cnt[2] * 4 + 2])) mb.Mv = near[2];
        else
        {
            if (cnt[1] > cnt[2]) mb.Mv = cnt[0] > cnt[1] ? 0 : near[1];
            else mb.Mv = cnt[0] > cnt[2] ? 0 : near[2];
            if (c.GetBranchy(contexts[cnt[2] * 4 + 3]))
            {
                mb.Mode = MvModeSplit;
                mb.Mv = DecodeSplitMvs(ref c, ref mb, cur, top);
                return;
            }
            mb.Mv = ReadMv(ref c, mb.Mv);
        }
        _bmv[cur * 16] = mb.Mv;
    }

    private void DecodeIntra4x4Modes(ref VpxRac c, int cur, int mbX)
    {
        var modes = _i4x4.AsSpan(cur * 16, 16);
        var tree = Vp8Tables.Pred4x4Tree;
        if (!_keyframe)
        {
            var inter = Vp8Tables.Pred4x4ProbInter;
            for (int i = 0; i < 16; i++) modes[i] = (byte)c.Tree(tree, inter);
            return;
        }
        var top = _predTop.AsSpan(mbX * 4, 4);
        var probs = Vp8Tables.Pred4x4ProbIntra;
        for (int y = 0; y < 4; y++)
        {
            int left = _predLeft[y];
            for (int x = 0; x < 4; x++)
            {
                left = c.Tree(tree, probs.Slice((top[x] * 10 + left) * 9, 9));
                modes[y * 4 + x] = top[x] = (byte)left;
            }
            _predLeft[y] = (byte)left;
        }
    }

    private void DecodeMbMode(ref Macroblock mb, int cur, int top, int mbX, int mbY, int mbXy)
    {
        var c = _c;
        ref byte segment = ref _cur.SegMap[mbXy];
        if (_vp7)
        {
            for (int i = 0; i < 4; i++)
                if (_featureEnabled[i] && c.GetBranchy(_featurePresentProb[i])) c.Tree(Vp8Tables.Vp7FeatureIndexTree, _featureIndexProb.AsSpan(i * 3, 3));
        }
        else if (_segUpdateMap)
        {
            int bit = c.Get(_prob.SegmentId[0]);
            segment = (byte)(c.Get(_prob.SegmentId[1 + bit]) + 2 * bit);
        }
        else if (_segEnabled && _prev is { InUse: true })
        {
            if (_threaded) _prev.Progress.Await(16 * (mbXy / _mbWidth) + 8);
            segment = _prev.SegMap[mbXy];
        }
        mb.Segment = segment;
        mb.Skip = _mbSkipEnabled ? (byte)c.Get(_prob.MbSkip) : (byte)0;
        if (_keyframe)
        {
            int mode = c.Tree(Vp8Tables.Pred16x16TreeIntra, Vp8Tables.Pred16x16ProbIntra);
            mb.Mode = (byte)mode;
            if (mode == ModeI4x4) DecodeIntra4x4Modes(ref c, cur, mbX);
            else
            {
                byte m = (_vp7 ? Vp8Tables.Vp7Pred4x4Mode : Vp8Tables.Vp8Pred4x4Mode)[mode];
                Simd.Fill(_predTop.AsSpan(mbX * 4, 4), m);
                Simd.Fill(_predLeft.AsSpan(), m);
            }
            mb.ChromaPredMode = (byte)c.Tree(Vp8Tables.Pred8x8cTree, Vp8Tables.Pred8x8cProbIntra);
            mb.RefFrame = FrameCurrent;
        }
        else if (c.GetBranchy(_prob.Intra))
        {
            mb.RefFrame = !c.GetBranchy(_prob.Last) ? (byte)FramePrevious : !_vp7 && c.Get(_prob.Golden) != 0 ? (byte)FrameAltref : (byte)FrameGolden;
            if (_vp7) Vp7DecodeMvs(ref c, ref mb, cur, top, mbX, mbY); else Vp8DecodeMvs(ref c, ref mb, cur, top);
        }
        else
        {
            mb.Mode = (byte)c.Tree(Vp8Tables.Pred16x16TreeInter, _prob.Pred16x16);
            if (mb.Mode == ModeI4x4) DecodeIntra4x4Modes(ref c, cur, mbX);
            mb.ChromaPredMode = (byte)c.Tree(Vp8Tables.Pred8x8cTree, _prob.Pred8x8c);
            mb.RefFrame = FrameCurrent;
            mb.Partitioning = SplitNone;
            _bmv[cur * 16] = 0;
        }
        _c = c;
    }

    private void SetMvRowBounds(int mbY)
    {
        _mvMinY = -Margin - 64 * mbY;
        _mvMaxY = ((_mbHeight - 1) << 6) + Margin - 64 * mbY;
        _mvMinX = -Margin;
        _mvMaxX = ((_mbWidth - 1) << 6) + Margin;
    }

    /// <summary>vp78_decode_mv_mb_modes: VP7 needs all modes before the reconstruction.</summary>
    private void DecodeAllModes()
    {
        for (int y = 0; y < _mbHeight; y++)
        {
            int cur = RowIndex(y);
            Simd.Fill(_predLeft.AsSpan(), Vp8Pred.Dc);
            for (int x = 0; x < _mbWidth; x++, cur++)
            {
                if (_c.IsEnd()) throw SharpFFException.InvalidData("vp7: truncated mode partition");
                DecodeMbMode(ref _mbs[cur], cur, cur - _mbStride, x, y, y * _mbWidth + x);
            }
        }
    }
}
