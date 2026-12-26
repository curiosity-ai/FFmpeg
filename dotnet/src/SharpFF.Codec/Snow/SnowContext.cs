// Port of libavcodec/snow.c and libavcodec/snow.h (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.H264;
using SharpFF.Util;

namespace SharpFF.Codec.Snow;

internal struct BlockNode
{
    public const byte Intra = 1, Opt = 2;
    public short Mx, My;
    public byte Ref, C0, C1, C2, Type, Level;

    public readonly int Color(int plane) => plane == 0 ? C0 : plane == 1 ? C1 : C2;
}

/// <summary>Three planes of samples; the arrays may be the same.</summary>
internal struct SnowPic
{
    public byte[]? B0, B1, B2;
    public int O0, O1, O2, S0, S1;

    public readonly byte[] Buffer(int p) => (p == 0 ? B0 : p == 1 ? B1 : B2)!;
    public readonly int Origin(int p) => p == 0 ? O0 : p == 1 ? O1 : O2;
    public readonly int Stride(int p) => p == 0 ? S0 : S1;
}

internal sealed class SubBand
{
    /// <summary>Strides and offset are in coefficients of the plane buffer.</summary>
    public int Width, Height, Stride, Offset, QLog;
    public SubBand? Parent;
    public readonly byte[] State = new byte[34 * 32];
}

internal sealed class SnowPlane
{
    public int Width, Height, HTaps, LastHTaps;
    public bool DiagMc, FastMc, LastDiagMc;
    public readonly int[] HCoeff = new int[4], LastHCoeff = new int[4];
    /// <summary>[level * 4 + orientation].</summary>
    public readonly SubBand[] Band = new SubBand[SnowIdwt.MaxDecompositions * 4];

    public SnowPlane()
    {
        for (int i = 0; i < Band.Length; i++) Band[i] = new();
    }
}

/// <summary>State and prediction that the decoder and the encoder share.</summary>
internal sealed class SnowContext
{
    public const int LosslessQLog = -128, FracBits = 4, MaxRefFrames = 8, MbSize = 16, QExpShift = 11, QRoot = 32, BlockStride = 64;

    public readonly int Width, Height;
    public readonly byte[] HeaderState = new byte[32], BlockState = new byte[128 + 32 * 128];
    public bool KeyFrame, AlwaysReset, SpatialScalability;
    public int DecompositionType, LastDecompositionType, DecompositionCount = 1, LastDecompositionCount, TemporalType, TemporalCount;
    public int MaxRef = 1, RefFrames, ColorSpaceType, HShift, VShift;
    public int QLog, LastQLog, MvScale, LastMvScale, QBias, LastQBias, BlockMaxDepth, LastBlockMaxDepth, NbPlanes;
    public int BWidth, BHeight;
    public BlockNode[] Block = [];
    public readonly SnowPlane[] Planes = [new(), new(), new()];
    public short[] Idwt = [], IdwtTemp = [];

    /// <summary>Reference pictures; the owner rotates them.</summary>
    public readonly SnowPic[] Last = new SnowPic[MaxRefFrames];

    // four predicted blocks of up to 16 samples, then the blocks of the edge emulation and of the filters
    private readonly byte[] _pred = new byte[4 * BlockStride * 16 + 32], _emu = new byte[BlockStride * 48 + 64], _hpel = new byte[2 * BlockStride * 40], _hpelV = new byte[BlockStride * 40];
    private readonly short[] _hpelI = new short[BlockStride * 40];

    public SnowContext(int width, int height)
    {
        (Width, Height) = (width, height);
        AllocBlocks();
    }

    public void AllocBlocks()
    {
        BWidth = (Width + 15) >> 4;
        BHeight = (Height + 15) >> 4;
        int n = BWidth * BHeight << 2 * BlockMaxDepth;
        if (Block.Length != n) Block = new BlockNode[n];
        else Block.AsSpan().Clear();
    }

    public void ResetContexts()
    {
        foreach (var p in Planes)
            foreach (var b in p.Band) b.State.AsSpan().Fill(128);
        HeaderState.AsSpan().Fill(128);
        BlockState.AsSpan().Fill(128);
    }

    /// <summary>ff_snow_common_init_after_header.</summary>
    public void InitAfterHeader()
    {
        if (Idwt.Length == 0)
        {
            Idwt = new short[Width * Height];
            IdwtTemp = new short[2 * Width + 64];
        }
        for (int i = 0; i < NbPlanes; i++)
        {
            var p = Planes[i];
            int w = p.Width = i == 0 ? Width : (Width + (1 << HShift) - 1) >> HShift, h = p.Height = i == 0 ? Height : (Height + (1 << VShift) - 1) >> VShift;
            for (int level = DecompositionCount - 1; level >= 0; level--)
            {
                for (int o = level != 0 ? 1 : 0; o < 4; o++)
                {
                    var b = p.Band[level * 4 + o];
                    b.Stride = p.Width << (DecompositionCount - level);
                    b.Width = (w + ((o & 1) ^ 1)) >> 1;
                    b.Height = (h + (o > 1 ? 0 : 1)) >> 1;
                    b.Offset = ((o & 1) != 0 ? (w + 1) >> 1 : 0) + (o > 1 ? b.Stride >> 1 : 0);
                    b.Parent = level != 0 ? p.Band[(level - 1) * 4 + o] : null;
                }
                w = (w + 1) >> 1;
                h = (h + 1) >> 1;
            }
        }
    }

    // ---------------------------------------------------------------- block tree

    /// <summary>Neighbours of a block for prediction and context selection.</summary>
    public ref struct Neighbours
    {
        public ref BlockNode Left, Top, Tl, Tr;
    }

    private static readonly BlockNode[] s_null = [new() { C0 = 128, C1 = 128, C2 = 128 }];
    public static ref BlockNode Null => ref s_null[0];

    public Neighbours GetNeighbours(int level, int x, int y)
    {
        int w = BWidth << BlockMaxDepth, rem = BlockMaxDepth - level, index = (x + y * w) << rem, trx = (x + 1) << rem;
        var b = Block;
        Neighbours n = default;
        n.Left = ref (x != 0 ? ref b[index - 1] : ref Null);
        n.Top = ref (y != 0 ? ref b[index - w] : ref Null);
        n.Tl = ref (y != 0 && x != 0 ? ref b[index - w - 1] : ref n.Left);
        n.Tr = ref (y != 0 && trx < w && ((x & 1) == 0 || level == 0) ? ref b[index - w + (1 << rem)] : ref n.Tl);
        return n;
    }

    public static int MidPred(int a, int b, int c) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));

    /// <summary>pred_mv.</summary>
    public void PredMv(out int mx, out int my, int r, in BlockNode left, in BlockNode top, in BlockNode tr)
    {
        if (RefFrames == 1)
        {
            mx = MidPred(left.Mx, top.Mx, tr.Mx);
            my = MidPred(left.My, top.My, tr.My);
            return;
        }
        int l = Scale(left.Ref), t = Scale(top.Ref), c = Scale(tr.Ref);
        mx = MidPred((left.Mx * l + 128) >> 8, (top.Mx * t + 128) >> 8, (tr.Mx * c + 128) >> 8);
        my = MidPred((left.My * l + 128) >> 8, (top.My * t + 128) >> 8, (tr.My * c + 128) >> 8);

        int Scale(int j) => 256 * (r + 1) / (j + 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Same(in BlockNode a, in BlockNode b) =>
        (a.Type & b.Type & BlockNode.Intra) != 0 ? a.C0 == b.C0 && a.C1 == b.C1 && a.C2 == b.C2
            : a.Mx == b.Mx && a.My == b.My && a.Ref == b.Ref && ((a.Type ^ b.Type) & BlockNode.Intra) == 0;

    public void SetBlocks(int level, int x, int y, int l, int cb, int cr, int mx, int my, int r, int type)
    {
        int w = BWidth << BlockMaxDepth, rem = BlockMaxDepth - level, index = (x + y * w) << rem, n = 1 << rem;
        var b = new BlockNode { Mx = (short)mx, My = (short)my, Ref = (byte)r, C0 = (byte)l, C1 = (byte)cb, C2 = (byte)cr, Type = (byte)type, Level = (byte)level };
        for (int j = 0; j < n; j++) Block.AsSpan(index + j * w, n).Fill(b);
    }

    // ---------------------------------------------------------------- motion compensation

    private static ReadOnlySpan<byte> Weight =>
    [
        8, 7, 6, 5, 4, 3, 2, 1, 7, 7, 0, 0, 0, 0, 0, 1, 6, 0, 6, 0, 0, 0, 2, 0, 5, 0, 0, 5, 0, 3, 0, 0,
        4, 0, 0, 0, 4, 0, 0, 0, 3, 0, 0, 5, 0, 3, 0, 0, 2, 0, 6, 0, 0, 0, 2, 0, 1, 7, 0, 0, 0, 0, 0, 1,
    ];

    private static ReadOnlySpan<byte> Brane =>
    [
        0x00, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x11, 0x12, 0x12, 0x12, 0x12, 0x12, 0x12, 0x12,
        0x04, 0x05, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0x41, 0x15, 0x16, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0x52,
        0x04, 0xcc, 0x05, 0xcc, 0xcc, 0xcc, 0x41, 0xcc, 0x15, 0xcc, 0x16, 0xcc, 0xcc, 0xcc, 0x52, 0xcc,
        0x04, 0xcc, 0xcc, 0x05, 0xcc, 0x41, 0xcc, 0xcc, 0x15, 0xcc, 0xcc, 0x16, 0xcc, 0x52, 0xcc, 0xcc,
        0x04, 0xcc, 0xcc, 0xcc, 0x41, 0xcc, 0xcc, 0xcc, 0x15, 0xcc, 0xcc, 0xcc, 0x16, 0xcc, 0xcc, 0xcc,
        0x04, 0xcc, 0xcc, 0x41, 0xcc, 0x05, 0xcc, 0xcc, 0x15, 0xcc, 0xcc, 0x52, 0xcc, 0x16, 0xcc, 0xcc,
        0x04, 0xcc, 0x41, 0xcc, 0xcc, 0xcc, 0x05, 0xcc, 0x15, 0xcc, 0x52, 0xcc, 0xcc, 0xcc, 0x16, 0xcc,
        0x04, 0x41, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0x05, 0x15, 0x52, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0x16,
        0x44, 0x45, 0x45, 0x45, 0x45, 0x45, 0x45, 0x45, 0x55, 0x56, 0x56, 0x56, 0x56, 0x56, 0x56, 0x56,
        0x48, 0x49, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0x85, 0x59, 0x5A, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0x96,
        0x48, 0xcc, 0x49, 0xcc, 0xcc, 0xcc, 0x85, 0xcc, 0x59, 0xcc, 0x5A, 0xcc, 0xcc, 0xcc, 0x96, 0xcc,
        0x48, 0xcc, 0xcc, 0x49, 0xcc, 0x85, 0xcc, 0xcc, 0x59, 0xcc, 0xcc, 0x5A, 0xcc, 0x96, 0xcc, 0xcc,
        0x48, 0xcc, 0xcc, 0xcc, 0x49, 0xcc, 0xcc, 0xcc, 0x59, 0xcc, 0xcc, 0xcc, 0x96, 0xcc, 0xcc, 0xcc,
        0x48, 0xcc, 0xcc, 0x85, 0xcc, 0x49, 0xcc, 0xcc, 0x59, 0xcc, 0xcc, 0x96, 0xcc, 0x5A, 0xcc, 0xcc,
        0x48, 0xcc, 0x85, 0xcc, 0xcc, 0xcc, 0x49, 0xcc, 0x59, 0xcc, 0x96, 0xcc, 0xcc, 0xcc, 0x5A, 0xcc,
        0x48, 0x85, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0x49, 0x59, 0x96, 0xcc, 0xcc, 0xcc, 0xcc, 0xcc, 0x5A,
    ];

    private static ReadOnlySpan<byte> Needs => [0, 1, 0, 0, 2, 4, 2, 0, 0, 1, 0, 0, 15, 0, 0, 0];

    /// <summary>A plane of integer or half samples of the default filter, which is the one of H.264; n as in mc_block's hpel table.</summary>
    private static void HalfPlane(byte[] dst, byte[] src, ref int s, ref int stride, out byte[] buf, int n, int w, int h, int slot)
    {
        int o = s + ((n & 2) >> 1) + ((n & 8) != 0 ? stride : 0);
        if ((n & 5) == 0)
        {
            (buf, s) = (src, o);
            return;
        }
        int d = slot * 32;
        H264Qpel.Luma<Px8, H264Qpel.Put>(dst, d, BlockStride, src, o, stride, w, h, (n & 1) << 1, (n & 4) >> 1);
        (buf, s, stride) = (dst, d, BlockStride);
    }

    /// <summary>mc_block for the default filter. src points at the block position (C: three rows and columns before it); w is 8 or 16.</summary>
    private void McFast(byte[] dst, int d, byte[] src, int s, int stride, int w, int h, int dx, int dy)
    {
        int lr = Brane[dx + 16 * dy];
        if (lr != 0xcc)
        {
            int sa = s, sb = s, ta = stride, tb = stride, a = Weight[(dx & 7) + 8 * (dy & 7)];
            HalfPlane(_hpel, src, ref sa, ref ta, out byte[] pa, lr >> 4, w, h, 0);
            HalfPlane(_hpel, src, ref sb, ref tb, out byte[] pb, lr & 15, w, h, 1);
            Vector128<short> va = Vector128.Create((short)a), vb = Vector128.Create((short)(8 - a)), four = Vector128.Create((short)4);
            for (; h > 0; h--, d += BlockStride, sa += ta, sb += tb)
                for (int x = 0; x < w; x += 8)
                    Simd.Store8(dst, d + x, Pack((Simd.Widen8(Simd.Load8(pa, sa + x)) * va + Simd.Widen8(Simd.Load8(pb, sb + x)) * vb + four) >> 3));
            return;
        }
        int n = dx / 8 + dy / 8 * 4;
        int s1 = s, s2 = s, s3 = s, s4 = s, t1 = stride, t2 = stride, t3 = stride, t4 = stride;
        HalfPlane(_hpel, src, ref s1, ref t1, out byte[] p1, n, w, h, 0);
        HalfPlane(_hpel, src, ref s2, ref t2, out byte[] p2, n + 1, w, h, 1);
        HalfPlane(_hpelV, src, ref s3, ref t3, out byte[] p3, n + 4, w, h, 0);
        HalfPlane(_hpelV, src, ref s4, ref t4, out byte[] p4, n + 5, w, h, 1);
        dx &= 7;
        dy &= 7;
        Vector128<short> w1 = Vector128.Create((short)((8 - dx) * (8 - dy))), w2 = Vector128.Create((short)(dx * (8 - dy))),
            w3 = Vector128.Create((short)((8 - dx) * dy)), w4 = Vector128.Create((short)(dx * dy)), round = Vector128.Create((short)32);
        for (; h > 0; h--, d += BlockStride, s1 += t1, s2 += t2, s3 += t3, s4 += t4)
            for (int x = 0; x < w; x += 8)
            {
                var v = Simd.Widen8(Simd.Load8(p1, s1 + x)) * w1 + Simd.Widen8(Simd.Load8(p2, s2 + x)) * w2
                    + Simd.Widen8(Simd.Load8(p3, s3 + x)) * w3 + Simd.Widen8(Simd.Load8(p4, s4 + x)) * w4 + round;
                Simd.Store8(dst, d + x, Pack(v >> 6));
            }

        static Vector128<byte> Pack(Vector128<short> v) => Vector128.Narrow(v.AsUInt16(), v.AsUInt16());
    }

    /// <summary>mc_block with the filter of the stream. src points three rows and columns before the block.</summary>
    private void McSlow(SnowPlane p, byte[] dst, int d, byte[] src, int s, int stride, int bw, int bh, int dx, int dy)
    {
        int lr = Brane[dx + 16 * dy], r = lr & 15, l = lr >> 4, need = p.DiagMc ? Needs[l] | Needs[r] : 15;
        int h0 = p.HCoeff[0], h1 = p.HCoeff[1], h2 = p.HCoeff[2], h3 = p.HCoeff[3];
        byte[] tmp = _hpel, tv = _hpelV;
        const int Second = BlockStride * 40;
        if ((need & 5) != 0)
            for (int y = 0; y < bh + 7; y++)
            {
                var row = src.AsSpan(s + y * stride, bw + 7);
                for (int x = 0; x < bw; x++)
                {
                    int am = h0 * (row[x + 3] + row[x + 4]) + h1 * (row[x + 2] + row[x + 5]) + h2 * (row[x + 1] + row[x + 6]) + h3 * (row[x] + row[x + 7]);
                    _hpelI[y * 64 + x] = (short)am;
                    tmp[y * 64 + x] = (byte)Math.Clamp((am + 32) >> 6, 0, 255);
                }
            }
        s += 3;
        if ((need & 2) != 0)
            for (int y = 0; y < bh; y++)
                for (int x = 0; x < bw + 1; x++)
                {
                    int o = s + y * stride + x;
                    int am = h0 * (src[o + 3 * stride] + src[o + 4 * stride]) + h1 * (src[o + 2 * stride] + src[o + 5 * stride]) + h2 * (src[o + stride] + src[o + 6 * stride]) + h3 * (src[o] + src[o + 7 * stride]);
                    tv[y * 64 + x] = (byte)Math.Clamp((am + 32) >> 6, 0, 255);
                }
        s += 3 * stride;
        if ((need & 4) != 0)
        {
            var t = _hpelI;
            for (int y = 0; y < bh; y++)
                for (int x = 0; x < bw; x++)
                {
                    int o = y * 64 + x;
                    int am = h0 * (t[o + 192] + t[o + 256]) + h1 * (t[o + 128] + t[o + 320]) + h2 * (t[o + 64] + t[o + 384]) + h3 * (t[o] + t[o + 448]);
                    tmp[Second + o] = (byte)Math.Clamp((am + 2048) >> 12, 0, 255);
                }
        }
        if (need == 15)
        {
            int n = dx / 8 + dy / 8 * 4;
            var (p1, s1, t1) = Plane(n);
            var (p2, s2, t2) = Plane(n + 1);
            var (p3, s3, t3) = Plane(n + 4);
            var (p4, s4, t4) = Plane(n + 5);
            dx &= 7;
            dy &= 7;
            for (int y = 0; y < bh; y++, d += BlockStride, s1 += t1, s2 += t2, s3 += t3, s4 += t4)
                for (int x = 0; x < bw; x++)
                    dst[d + x] = (byte)(((8 - dx) * (8 - dy) * p1[s1 + x] + dx * (8 - dy) * p2[s2 + x] + (8 - dx) * dy * p3[s3 + x] + dx * dy * p4[s4 + x] + 32) >> 6);
        }
        else
        {
            var (p1, s1, t1) = Plane(l);
            var (p2, s2, t2) = Plane(r);
            int a = Weight[(dx & 7) + 8 * (dy & 7)], b = 8 - a;
            for (int y = 0; y < bh; y++, d += BlockStride, s1 += t1, s2 += t2)
                for (int x = 0; x < bw; x++) dst[d + x] = (byte)((a * p1[s1 + x] + b * p2[s2 + x] + 4) >> 3);
        }

        (byte[], int, int) Plane(int i) => i switch
        {
            0 => (src, s, stride),
            1 => (tmp, 64 * 3, 64),
            2 => (src, s + 1, stride),
            4 => (tv, 0, 64),
            5 => (tmp, Second, 64),
            6 => (tv, 1, 64),
            8 => (src, s + stride, stride),
            9 => (tmp, 64 * 4, 64),
            _ => (src, s + stride + 1, stride),
        };
    }

    /// <summary>ff_snow_pred_block; dst has rows of BlockStride samples and may be written up to the next multiple of 8 or 16.</summary>
    public void PredBlock(byte[] dst, int d, int sx, int sy, int bw, int bh, in BlockNode block, int plane, int w, int h)
    {
        if ((block.Type & BlockNode.Intra) != 0)
        {
            byte c = (byte)block.Color(plane);
            for (int y = 0; y < bh; y++) dst.AsSpan(d + y * BlockStride, bw).Fill(c);
            return;
        }
        ref var pic = ref Last[block.Ref];
        byte[] src = pic.Buffer(plane);
        int stride = pic.Stride(plane), scale = plane != 0 ? (2 * MvScale) >> HShift : 2 * MvScale;
        int mx = block.Mx * scale, my = block.My * scale, dx = mx & 15, dy = my & 15;
        sx += (mx >> 4) - 3;
        sy += (my >> 4) - 3;
        int s = pic.Origin(plane) + sy * stride + sx;
        if ((uint)sx >= (uint)Math.Max(w - bw - 6, 0) || (uint)sy >= (uint)Math.Max(h - bh - 6, 0))
        {
            EmulatedEdge.Copy(_emu, 0, BlockStride, src, pic.Origin(plane), stride, bw + 7, bh + 7, sx, sy, w, h, 1);
            (src, s, stride) = (_emu, 0, BlockStride);
        }
        var p = Planes[plane];
        if (!p.FastMc)
        {
            McSlow(p, dst, d, src, s, stride, bw, bh, dx, dy);
            return;
        }
        s += 3 + 3 * stride;
        for (int x = 0; x < bw; x += 16)
        {
            int cw = bw - x <= 8 ? 8 : 16;
            if (((dx | dy) & 3) == 0) H264Qpel.Luma<Px8, H264Qpel.Put>(dst, d + x, BlockStride, src, s + x, stride, cw, bh, dx >> 2, dy >> 2);
            else McFast(dst, d + x, src, s + x, stride, cw, bh, dx, dy);
        }
    }

    // ---------------------------------------------------------------- overlapped blocks

    public static ReadOnlySpan<byte> ObmcTab(int i) => i switch { 0 => SnowTables.Obmc32, 1 => SnowTables.Obmc16, 2 => SnowTables.Obmc8, _ => SnowTables.Obmc4 };

    /// <summary>
    /// add_yblock. Adds the prediction to the residual in buf and stores samples in dst8, or subtracts it from buf. Without buf the residual is zero.
    /// </summary>
    public void AddYBlock(short[]? buf, int o, int bufStride, byte[]? dst8, int d8, int dst8Stride, int srcX, int srcY, int bw, int bh, int w, int h, int obmcStride,
        int bx, int by, bool add, bool offsetDst, int plane)
    {
        int bWidth = BWidth << BlockMaxDepth, bHeight = BHeight << BlockMaxDepth, lt = bx + by * bWidth, rt = lt + 1, lb = lt + bWidth, rb = lb + 1, ob = 0;
        if (bx < 0) (lt, lb) = (rt, rb);
        else if (bx + 1 >= bWidth) (rt, rb) = (lt, lb);
        if (by < 0) (lt, rt) = (lb, rb);
        else if (by + 1 >= bHeight) (lb, rb) = (lt, rt);
        if (srcX < 0)
        {
            ob -= srcX;
            bw += srcX;
            if (!offsetDst) o -= srcX;
            srcX = 0;
        }
        if (srcX + bw > w) bw = w - srcX;
        if (srcY < 0)
        {
            ob -= srcY * obmcStride;
            bh += srcY;
            if (!offsetDst) o -= srcY * bufStride;
            srcY = 0;
        }
        if (srcY + bh > h) bh = h - srcY;
        if (bw <= 0 || bh <= 0) return;
        if (offsetDst) o += srcX + srcY * bufStride;
        d8 += srcX + srcY * dst8Stride;

        const int Step = BlockStride * 16;
        var t = Block;
        byte[] pr = _pred;
        int p0 = 0, p1 = 0, p2 = 0, p3 = 0;
        PredBlock(pr, 0, srcX, srcY, bw, bh, t[lt], plane, w, h);
        if (!Same(t[lt], t[rt])) PredBlock(pr, p1 = Step, srcX, srcY, bw, bh, t[rt], plane, w, h);
        if (Same(t[lt], t[lb])) p2 = p0;
        else if (Same(t[rt], t[lb])) p2 = p1;
        else PredBlock(pr, p2 = 2 * Step, srcX, srcY, bw, bh, t[lb], plane, w, h);
        if (Same(t[lt], t[rb])) p3 = p0;
        else if (Same(t[rt], t[rb])) p3 = p1;
        else if (Same(t[lb], t[rb])) p3 = p2;
        else PredBlock(pr, p3 = 3 * Step, srcX, srcY, bw, bh, t[rb], plane, w, h);

        bool flat = (p1 | p2 | p3) == 0; // all weights together are 64
        var obmc = plane != 0 ? ObmcTab(BlockMaxDepth + HShift) : ObmcTab(BlockMaxDepth);
        int half = obmcStride >> 1, lower = obmcStride * half;
        for (int y = 0; y < bh; y++, ob += obmcStride, p0 += BlockStride, p1 += BlockStride, p2 += BlockStride, p3 += BlockStride, o += bufStride, d8 += dst8Stride)
        {
            int x = 0;
            var res = buf != null ? buf.AsSpan(o, bw) : default;
            ReadOnlySpan<byte> o1 = obmc.Slice(ob, bw), o2 = obmc.Slice(ob + half, bw), o3 = obmc.Slice(ob + lower, bw), o4 = obmc.Slice(ob + lower + half, bw);
            for (; x <= bw - 8; x += 8)
            {
                Vector128<short> v;
                if (flat) v = Simd.Widen8(Simd.Load8(pr, p0 + x)) << 4;
                else
                    v = (W(o1, x) * Simd.Widen8(Simd.Load8(pr, p3 + x)) + W(o2, x) * Simd.Widen8(Simd.Load8(pr, p2 + x))
                        + W(o3, x) * Simd.Widen8(Simd.Load8(pr, p1 + x)) + W(o4, x) * Simd.Widen8(Simd.Load8(pr, p0 + x))) >> 2;
                if (add)
                {
                    if (buf != null) v += Vector128.Create<short>(res.Slice(x, 8));
                    v = (v + Vector128.Create((short)8)) >> 4;
                    Simd.Store8(dst8!, d8 + x, Simd.PackUs(v, v));
                }
                else
                {
                    var r = res.Slice(x, 8);
                    (Vector128.Create<short>(r) - v).CopyTo(r);
                }
            }
            for (; x < bw; x++)
            {
                int v = (o1[x] * pr[p3 + x] + o2[x] * pr[p2 + x] + o3[x] * pr[p1 + x] + o4[x] * pr[p0 + x]) >> 2;
                if (add) dst8![d8 + x] = (byte)Math.Clamp((v + (buf != null ? res[x] : 0) + 8) >> 4, 0, 255);
                else res[x] -= (short)v;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<short> W(ReadOnlySpan<byte> s, int i) => Vector128.WidenLower(Vector128.CreateScalar(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(i, 8))).AsByte()).AsInt16();
    }

    /// <summary>predict_plane on the coefficient buffer.</summary>
    public void PredictPlane(int plane, bool add, byte[] dst, int origin, int stride)
    {
        var p = Planes[plane];
        int w = p.Width, h = p.Height;
        var buf = Idwt;
        if (KeyFrame)
        {
            for (int y = 0; y < h; y++)
            {
                var r = buf.AsSpan(y * w, w);
                int x = 0;
                if (!add)
                {
                    for (; x < w; x++) r[x] -= 128 << FracBits;
                    continue;
                }
                var d = dst.AsSpan(origin + y * stride, w);
                var bias = Vector128.Create((short)8);
                var mid = Vector128.Create((short)128);
                for (; x <= w - 16; x += 16)
                {
                    // the samples are only a few bits wide, so that the addition saturates far away from them
                    var a = (Vector128.AddSaturate(Vector128.Create<short>(r.Slice(x, 8)), bias) >> 4) + mid;
                    var b = (Vector128.AddSaturate(Vector128.Create<short>(r.Slice(x + 8, 8)), bias) >> 4) + mid;
                    Simd.PackUs(a, b).CopyTo(d.Slice(x, 16));
                }
                for (; x < w; x++) d[x] = (byte)Math.Clamp((r[x] + (128 << FracBits) + 8) >> FracBits, 0, 255);
            }
            return;
        }
        int size = MbSize >> BlockMaxDepth, bw = plane != 0 ? size >> HShift : size, bh = plane != 0 ? size >> VShift : size;
        int os = plane != 0 ? (2 * size) >> HShift : 2 * size, mbW = BWidth << BlockMaxDepth, mbH = BHeight << BlockMaxDepth;
        for (int y = 0; y <= mbH; y++)
            for (int x = 0; x <= mbW; x++)
                AddYBlock(buf, 0, w, dst, origin, stride, bw * x - bw / 2, bh * y - bh / 2, bw, bh, w, h, os, x - 1, y - 1, add, true, plane);
    }
}
