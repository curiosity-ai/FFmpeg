// Port of libvpx vp9/encoder/vp9_tpl_model.c (BSD-3-Clause; Copyright (c) 2023 The WebM project authors).
using System.Runtime.Intrinsics;
using static FFmpeg.Codec.LibVpx.Vp9Const;
using static FFmpeg.Codec.LibVpx.Vp9EncTables;

namespace FFmpeg.Codec.LibVpx;

/// <summary>TplDepStats: the costs of 8x8 samples and what later pictures gain from them.</summary>
internal struct TplStats
{
    public long IntraCost, InterCost, McFlow, McDepCost;
    public Mv Mv;
    public int RefIndex;
}

/// <summary>TplDepFrame.</summary>
internal sealed class TplFrame
{
    public bool IsValid;
    public int Stride, MiRows, MiCols, BaseQIndex;
    public TplStats[] Blocks = [];
}

/// <summary>
/// The temporal dependency model: a rough encode of all pictures of a group from the last to the first, which finds out how much the pictures after a block
/// depend on it.
/// </summary>
internal sealed class TplModel(Vp9Encoder cpi)
{
    /// <summary>MAX_ARF_GOP_SIZE.</summary>
    public const int MaxGopSize = 2 * Vp9Lookahead.MaxLagBuffers;
    private const int Refs = 3, Size = 32, BlockMi = Size / 8, CostScale = 4;

    private struct Picture
    {
        public VpxFrame Frame;
        public int Ref0, Ref1, Ref2, Update;
    }

    public readonly TplFrame[] Stats = [.. Enumerable.Range(0, MaxGopSize).Select(_ => new TplFrame())];
    /// <summary>The pictures of the group; references from before it are at the indices 0 to 2.</summary>
    private readonly Picture[] _pictures = new Picture[MaxGopSize + Refs];
    private readonly byte[] _pred = new byte[2 * Size * Size + 64];
    private readonly short[] _diff = new short[Size * Size];
    private readonly int[] _coeff = new int[Size * Size];

    /// <summary>vp9_init_tpl_buffer.</summary>
    public void Allocate()
    {
        var cm = cpi.Cm;
        int cols = (cm.MiCols + 7) & ~7, rows = (cm.MiRows + 7) & ~7;
        foreach (var f in Stats)
        {
            if (f.Blocks.Length >= rows * cols && f.Stride == cols) continue;
            f.Blocks = new TplStats[rows * cols];
            (f.Stride, f.MiRows, f.MiCols, f.IsValid) = (cols, cm.MiRows, cm.MiCols, false);
        }
    }

    /// <summary>vp9_setup_tpl_stats.</summary>
    public void Run()
    {
        int count = InitGop();
        foreach (var f in Stats)
        {
            Array.Clear(f.Blocks);
            f.IsValid = false;
        }
        for (int i = count - 1; i > 0; i--)
            if (_pictures[i + Refs].Update != UpdateType.UseBuffer) Dispense(i);
        if (VTrace.On) for (int i = 0; i < count; i++) { long a = 0, b = 0, c = 0, d = 0; var f = Stats[i]; for (int y = 0; y < f.MiRows; y++) for (int x = 0; x < f.MiCols; x++) { ref var t = ref f.Blocks[y * f.Stride + x]; a += t.IntraCost; b += t.McDepCost; c += t.InterCost; d = d * 31 + t.Mv.Row * 5 + t.Mv.Col; } VTrace.W($"tpl {i} q{f.BaseQIndex} u{_pictures[i + Refs].Update} {(f.IsValid ? 1 : 0)} i{a} e{c} d{b} mv{d:x} r{_pictures[i + Refs].Ref0},{_pictures[i + Refs].Ref1},{_pictures[i + Refs].Ref2}"); } // VTRACE
        Array.Clear(_pictures);
    }

    /// <summary>init_gop_frames: which picture predicts from which.</summary>
    private int InitGop()
    {
        var gop = cpi.TwoPass.GfGroup;
        int golden = 0, last = -1, alt = -2, depth = 0, extended = 0, offset = 0, count = 2, i;
        Span<int> stack = stackalloc int[GfGroup.MaxArfLayers + 1];
        stack.Clear();
        var pictures = _pictures.AsSpan();
        pictures[Refs - 2].Frame = cpi.Cm.Pictures[cpi.RefFrameBufIndex(AltrefFrame)].Frame;
        pictures[Refs - 1].Frame = cpi.Cm.Pictures[cpi.RefFrameBufIndex(LastFrame)].Frame;
        pictures[Refs] = new Picture { Frame = cpi.Cm.Pictures[cpi.RefFrameBufIndex(GoldenFrame)].Frame, Ref0 = -Refs, Ref1 = -Refs, Ref2 = -Refs, Update = gop.Update[0] };
        pictures[Refs + 1] = new Picture { Frame = cpi.Source!, Ref0 = golden, Ref1 = last, Ref2 = alt, Update = gop.Update[1] };
        alt = 1;
        for (i = 2; i < MaxGopSize; i++)
        {
            offset = gop.FrameGopIndex[i];
            if (cpi.Lookahead!.Peek(offset - 1) is not { } entry) break;
            pictures[Refs + i] = new Picture { Frame = entry.Image, Ref0 = golden, Ref1 = last, Ref2 = alt, Update = gop.Update[i] };
            switch (gop.Update[i])
            {
                case UpdateType.AltRef:
                    stack[..depth].CopyTo(stack[1..]);
                    stack[0] = alt;
                    depth++;
                    alt = i;
                    break;
                case UpdateType.Last: last = i; break;
                case UpdateType.Overlay:
                    golden = i;
                    alt = Pop(stack, ref depth);
                    break;
                case UpdateType.UseBuffer:
                    last = alt;
                    alt = Pop(stack, ref depth);
                    break;
            }
            count++;
            if (i == gop.GroupSize) break;
        }
        // two more pictures from the next group
        alt = -1;
        i++;
        offset++;
        for (; i < Vp9Lookahead.MaxLagBuffers && extended < 2; i++, extended++, offset++)
        {
            if (cpi.Lookahead!.Peek(offset - 1) is not { } entry) break;
            Stats[i].BaseQIndex = Stats[2].BaseQIndex;
            pictures[Refs + i] = new Picture { Frame = entry.Image, Ref0 = golden, Ref1 = last, Ref2 = alt, Update = UpdateType.Last };
            last = i;
            count++;
        }
        return count;
    }

    private static int Pop(Span<int> stack, ref int depth)
    {
        int r = stack[0];
        if (depth > 0) stack[1..depth].CopyTo(stack);
        depth--;
        return r;
    }

    /// <summary>mc_flow_dispenser: measures a picture and gives the pictures it predicts from their share.</summary>
    private void Dispense(int index)
    {
        var (cm, x, frame, picture) = (cpi.Cm, cpi.X, Stats[index], _pictures[index + Refs]);
        frame.IsValid = true;
        cm.BaseQIndex = frame.BaseQIndex;
        x.Mi = cm.MiPool[cm.MiOrigin];
        x.InitPlaneQuantizers();
        for (int row = 0; row < cm.MiRows; row += BlockMi)
            for (int col = 0; col < cm.MiCols; col += BlockMi)
            {
                Estimate(picture, frame, row, col);
                Store(frame, row, col);
                for (int y = 0; y < BlockMi; y++)
                    for (int c = 0; c < BlockMi; c++) Update(frame.Blocks[(row + y) * frame.Stride + col + c], row + y, col + c);
            }
    }

    /// <summary>mode_estimation: the cost of a block with intra prediction, and with the best of the references.</summary>
    private void Estimate(in Picture picture, TplFrame frame, int row, int col)
    {
        var (cm, x, dsp) = (cpi.Cm, cpi.X, cpi.X.Dsp);
        var src = picture.Frame.Plane(0);
        int at = row * 8 * src.Stride + col * 8;
        src.Off += at;
        // C computes the distance to the edge as for a block of 8x8 samples, so that no block reaches over it
        var e = new IntraEdges { Top = row > 0, Left = col > 0, Right = false, Cols = 128, Rows = 128 };
        long intra = long.MaxValue, inter = long.MaxValue;
        for (int mode = DcPred; mode <= TmPred; mode++)
        {
            dsp.Intra(mode, Tx32x32, src.Buf, src.Off, src.Stride, _pred, 0, Size, e);
            intra = Math.Min(intra, Cost(src));
        }
        x.Limits = new MvLimits
        {
            RowMin = -(row * 8 + 17 - 8), RowMax = (cm.MiRows - 1 - row) * 8 + 17 - 8, ColMin = -(col * 8 + 17 - 8), ColMax = (cm.MiCols - 1 - col) * 8 + 17 - 8,
        };
        ref var stats = ref frame.Blocks[row * frame.Stride + col];
        for (int i = 0; i < Refs; i++)
        {
            int r = i == 0 ? picture.Ref0 : i == 1 ? picture.Ref1 : picture.Ref2;
            if (r == -Refs) continue;
            var pre = _pictures[r + Refs].Frame.Plane(0);
            pre.Off += at;
            var mv = Search(src, pre);
            dsp.Inter(pre.Buf, pre.Off + (mv.Row >> 3) * pre.Stride + (mv.Col >> 3), pre.Stride, _pred, 0, Size, Size, Size, EightTap, (mv.Col & 7) * 2, (mv.Row & 7) * 2, false);
            long cost = Cost(src);
            if (cost >= inter) continue;
            (inter, stats.Mv, stats.RefIndex) = (cost, mv, r);
        }
        intra = Math.Max(intra, 1);
        inter = Math.Min(intra, inter);
        stats.InterCost = Math.Max(1, (inter << CostScale) / (BlockMi * BlockMi));
        stats.IntraCost = Math.Max(1, (intra << CostScale) / (BlockMi * BlockMi));
    }

    /// <summary>The sum of the absolute Hadamard coefficients of the difference to the prediction.</summary>
    private long Cost(in Buf2D src)
    {
        var dsp = cpi.X.Dsp;
        dsp.Subtract(Size, Size, _diff, Size, src.Buf, src.Off, src.Stride, _pred, 0, Size);
        return Hadamard32x32Satd(_diff, _coeff, dsp.High);
    }

    /// <summary>motion_compensated_prediction.</summary>
    private Mv Search(in Buf2D src, in Buf2D pre)
    {
        var x = cpi.X;
        var sf = cpi.Sf;
        x.Planes[0].Src = src;
        x.Planes[0].Pre[0] = pre;
        Span<int> costs = stackalloc int[5];
        var limits = x.Limits;
        Mv start = default;
        Vp9BlockCoder.SetMvSearchRange(ref x.Limits, default);
        x.FullPixelSearch(Block32x32, ref start, sf.Mv.ReduceFirstStepSize ? 1 : 0, SearchMethod.Nstep, x.SadPerBit16, x.CondCosts(costs), default,
            out var mv, 0, false);
        x.Limits = limits;
        x.FindSubpel(x.SubpelMethod, ref mv, default, cpi.Cm.AllowHighPrecisionMv, x.ErrorPerBit, Size, Size, 0, sf.Mv.SubpelSearchLevel, x.CondCosts(costs), false, out _, out _, null,
            Vp9SpeedFeatures.Use2Taps);
        return mv;
    }

    /// <summary>tpl_model_store: the whole block gets the values of its first 8x8 samples.</summary>
    private static void Store(TplFrame f, int row, int col)
    {
        var first = f.Blocks[row * f.Stride + col];
        for (int y = 0; y < BlockMi; y++)
            foreach (ref var b in f.Blocks.AsSpan((row + y) * f.Stride + col, BlockMi))
            {
                long flow = b.McFlow;
                b = first;
                b.McFlow = flow;
                b.McDepCost = b.IntraCost + flow;
            }
    }

    /// <summary>tpl_model_update_b: spreads what depends on 8x8 samples over the four blocks of the reference it is predicted from.</summary>
    private void Update(in TplStats s, int row, int col)
    {
        if (s.RefIndex < 0) return;
        var r = Stats[s.RefIndex];
        int y = row * 8 + (s.Mv.Row >> 3), x = col * 8 + (s.Mv.Col >> 3), fy = y & 7, fx = x & 7;
        int top = y >> 3, left = x >> 3;
        long flow = s.McDepCost - s.McDepCost * s.InterCost / s.IntraCost;
        for (int i = 0; i < 4; i++)
        {
            int ry = top + (i >> 1), rx = left + (i & 1), area = ((i & 2) != 0 ? fy : 8 - fy) * ((i & 1) != 0 ? fx : 8 - fx);
            if ((uint)ry < (uint)r.MiRows && (uint)rx < (uint)r.MiCols) r.Blocks[ry * r.Stride + rx].McFlow += flow * area / 64;
        }
    }

    // --- Hadamard transform of 32x32 samples ---

    private static void Pass(Span<Vector256<int>> x)
    {
        x = x[..8];
        Vector256<int> b0 = x[0] + x[1], b1 = x[0] - x[1], b2 = x[2] + x[3], b3 = x[2] - x[3], b4 = x[4] + x[5], b5 = x[4] - x[5], b6 = x[6] + x[7], b7 = x[6] - x[7];
        Vector256<int> c0 = b0 + b2, c1 = b1 + b3, c2 = b0 - b2, c3 = b1 - b3, c4 = b4 + b6, c5 = b5 + b7, c6 = b4 - b6, c7 = b5 - b7;
        (x[0], x[7], x[3], x[4], x[2], x[6], x[1], x[5]) = (c0 + c4, c1 + c5, c2 + c6, c3 + c7, c0 - c4, c1 - c5, c2 - c6, c3 - c7);
    }

    /// <summary>vpx_highbd_hadamard_8x8; the order of the other coefficients does not matter, so the result stays transposed.</summary>
    private static void HighHadamard8x8(ReadOnlySpan<short> s, Span<int> o)
    {
        Span<Vector256<int>> r = stackalloc Vector256<int>[8];
        for (int i = 0; i < 8; i++) r[i] = Vector256.WidenLower(Vector256.Create(Vector128.Create(s.Slice(i * Size, 8)), default));
        Pass(r);
        for (int i = 0; i < 8; i++) r[i].CopyTo(o.Slice(8 * i, 8));
        for (int i = 0; i < 8; i++) r[i] = Vector256.Create(o[i], o[8 + i], o[16 + i], o[24 + i], o[32 + i], o[40 + i], o[48 + i], o[56 + i]);
        Pass(r);
        for (int i = 0; i < 8; i++) r[i].CopyTo(o.Slice(8 * i, 8));
    }

    /// <summary>Four transforms of a quarter each become one.</summary>
    private static Vector256<int> Merge(Span<int> o, int quarter, int shift)
    {
        var sum = Vector256<int>.Zero;
        for (int i = 0; i < quarter; i += 8)
        {
            Vector256<int> a0 = Vector256.Create((ReadOnlySpan<int>)o.Slice(i, 8)), a1 = Vector256.Create((ReadOnlySpan<int>)o.Slice(i + quarter, 8));
            Vector256<int> a2 = Vector256.Create((ReadOnlySpan<int>)o.Slice(i + 2 * quarter, 8)), a3 = Vector256.Create((ReadOnlySpan<int>)o.Slice(i + 3 * quarter, 8));
            Vector256<int> b0 = (a0 + a1) >> shift, b1 = (a0 - a1) >> shift, b2 = (a2 + a3) >> shift, b3 = (a2 - a3) >> shift;
            Vector256<int> c0 = b0 + b2, c1 = b1 + b3, c2 = b0 - b2, c3 = b1 - b3;
            sum += Vector256.Abs(c0) + Vector256.Abs(c1) + Vector256.Abs(c2) + Vector256.Abs(c3);
            c0.CopyTo(o.Slice(i, 8));
            c1.CopyTo(o.Slice(i + quarter, 8));
            c2.CopyTo(o.Slice(i + 2 * quarter, 8));
            c3.CopyTo(o.Slice(i + 3 * quarter, 8));
        }
        return sum;
    }

    /// <summary>vpx_hadamard_32x32 and vpx_satd.</summary>
    private static int Hadamard32x32Satd(ReadOnlySpan<short> diff, Span<int> coeff, bool high)
    {
        for (int i = 0; i < 4; i++)
        {
            var s = diff[((i >> 1) * 16 * Size + (i & 1) * 16)..];
            var o = coeff.Slice(256 * i, 256);
            if (!high)
            {
                Vp9BlockCoder.Hadamard16x16(s, Size, o);
                continue;
            }
            for (int k = 0; k < 4; k++) HighHadamard8x8(s[((k >> 1) * 8 * Size + (k & 1) * 8)..], o.Slice(64 * k, 64));
            Merge(o, 64, 1);
        }
        return Vector256.Sum(Merge(coeff, 256, 2));
    }
}

internal sealed partial class Vp9Encoder
{
    /// <summary>vp9_estimate_tpl_qp_gop and vp9_setup_tpl_stats.</summary>
    private void SetupTplStats()
    {
        Tpl.Allocate();
        var gop = TwoPass.GfGroup;
        int index = gop.Index;
        bool overlay = Rc.IsSrcFrameAltRef, refresh = Cm.RefreshFrameContext;
        for (int i = index; i <= gop.GroupSize; i++)
        {
            gop.Index = i;
            SetFrameTarget(gop.BitAllocation[i]);
            ConfigureBufferUpdates(i);
            int q = Math.Max(PickQTwoPass(out _, out _, i), 1);
            // C would write behind its array
            if (i < TplModel.MaxGopSize) Tpl.Stats[i].BaseQIndex = q;
        }
        gop.Index = index;
        Rc.IsSrcFrameAltRef = overlay;
        Cm.RefreshFrameContext = refresh;
        ConfigureBufferUpdates(index);
        Tpl.Run();
    }
}
