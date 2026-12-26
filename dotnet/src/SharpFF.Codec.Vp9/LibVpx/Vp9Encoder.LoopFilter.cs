// Port of libvpx vp9/encoder/vp9_picklpf.c and of vp9_loop_filter_frame* in vp9/common/vp9_loopfilter.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using SharpFF.Codec.Dsp;
using SharpFF.Codec.Vpx;
using static SharpFF.Codec.LibVpx.Vp9Const;
using static SharpFF.Codec.LibVpx.Vp9EncTables;

namespace SharpFF.Codec.LibVpx;

/// <summary>Chooses the strength of the loop filter and applies it.</summary>
internal sealed partial class Vp9Encoder
{
    private readonly Vp9LoopFilter _lf = new();
    /// <summary>The luma before the loop filter, while levels are tried.</summary>
    private readonly VpxFrame _lastFrameUnfiltered = new();
    private readonly byte[] _lfLevel = new byte[64], _lfMask = new byte[128];

    /// <summary>vp9_loop_filter_frame_init.</summary>
    private void InitLoopFilterLevels(int level)
    {
        var lf = Cm.Lf;
        if (lf.LastSharpnessLevel != lf.SharpnessLevel)
        {
            _lf.SetSharpness(lf.SharpnessLevel);
            lf.LastSharpnessLevel = lf.SharpnessLevel;
        }
        int scale = 1 << (level >> 5);
        for (int s = 0; s < MaxSegments; s++)
        {
            int l = level;
            if (Cm.Seg.Active(s, SegAltLf)) l = Math.Clamp(Cm.Seg.Get(s, SegAltLf) + (Cm.Seg.AbsDelta ? 0 : level), 0, MaxLoopFilter);
            for (int r = 0; r < 4; r++)
                for (int m = 0; m < 2; m++)
                    lf.Levels[(s * 4 + r) * 2 + m] = (byte)(!lf.DeltaEnabled ? l
                        : Math.Clamp(l + lf.RefDeltas[r] * scale + (r == IntraFrame ? 0 : lf.ModeDeltas[m] * scale), 0, MaxLoopFilter));
        }
    }

    /// <summary>vp9_loop_filter_frame.</summary>
    private void FilterFrame(VpxFrame f, int level, bool lumaOnly)
    {
        if (level == 0) return;
        InitLoopFilterLevels(level);
        if (!f.High) FilterFrame<Px8>(f, lumaOnly);
        else if (Cm.BitDepth == 10) FilterFrame<Px10>(f, lumaOnly);
        else FilterFrame<Px12>(f, lumaOnly);
    }

    private void FilterFrame<P>(VpxFrame f, bool lumaOnly) where P : struct, IPixel
    {
        for (int row = 0; row < Cm.MiRows; row += 8)
            for (int col = 0; col < Cm.MiCols; col += 8)
            {
                BuildLoopFilterMasks(row, col, lumaOnly);
                for (int p = 0; p < (lumaOnly ? 1 : 3); p++)
                {
                    int sx = p == 0 ? 0 : f.SubX, sy = p == 0 ? 0 : f.SubY;
                    var b = f.Plane(p);
                    int d = (b.Off + (row * 8 >> sy) * b.Stride + (col * 8 >> sx)) * P.Size;
                    var m = _lfMask.AsSpan((sx | sy) * 64, 64);
                    _lf.FilterCols<P>(col, sx, sy, _lfLevel, m[..32], b.Buf, d, b.Stride * P.Size);
                    _lf.FilterRows<P>(row, sx, sy, _lfLevel, m[32..], b.Buf, d, b.Stride * P.Size);
                }
            }
    }

    private void BuildLoopFilterMasks(int miRow, int miCol, bool lumaOnly)
    {
        int rows = Cm.MiRows, cols = Cm.MiCols;
        Array.Clear(_lfMask);
        for (int r = 0; r < 8 && miRow + r < rows; r++)
            for (int c = 0; c < 8 && miCol + c < cols;)
            {
                int row = miRow + r, col = miCol + c, at = Cm.MiOrigin + row * Cm.MiStride + col;
                var mi = Cm.MiGrid[at]!;
                int w = Num8x8BlocksWideLookup[mi.SbType], h = Num8x8BlocksHighLookup[mi.SbType], next = c + w;
                // each block once, at its top row
                if (r > 0 && ReferenceEquals(Cm.MiGrid[at - Cm.MiStride], mi))
                {
                    c = next;
                    continue;
                }
                int level = Cm.Lf.Levels[(mi.SegmentId * 4 + mi.RefFrame[0]) * 2 + (mi.Mode >= NearestMv && mi.Mode != ZeroMv ? 1 : 0)];
                if (level != 0)
                {
                    for (int y = r; y < r + h; y++) _lfLevel.AsSpan(8 * y + c, w).Fill((byte)level);
                    int cw = Math.Min(cols - col, w), ch = Math.Min(rows - row, h);
                    bool skip = mi.Skip != 0 && mi.IsInter;
                    Vp9LoopFilter.MaskEdges(_lfMask.AsSpan(0, 64), 0, 0, r, c, cw, ch, 0, 0, mi.TxSize, skip);
                    if (!lumaOnly && (Cm.SubX | Cm.SubY) != 0)
                        Vp9LoopFilter.MaskEdges(_lfMask.AsSpan(64), Cm.SubX, Cm.SubY, r, c, cw, ch, (cols & 1) != 0 && col + w >= cols ? cols & 7 : 0,
                            (rows & 1) != 0 && row + h >= rows ? rows & 7 : 0, X.Planes[1].UvTxSize(mi), skip);
                }
                c = next;
            }
    }

    /// <summary>vpx_get_y_sse.</summary>
    public static long LumaSse(VpxFrame a, VpxFrame b)
    {
        long sum = 0;
        for (int y = 0; y < a.YCropHeight; y++)
        {
            int i = a.YOff + y * a.YStride, j = b.YOff + y * b.YStride;
            sum += a.High ? RowSse(a.Data.AsSpan(2 * i, 2 * a.YCropWidth), b.Data.AsSpan(2 * j, 2 * a.YCropWidth), true) : RowSse(a.Data.AsSpan(i, a.YCropWidth), b.Data.AsSpan(j, a.YCropWidth), false);
        }
        return sum;
    }

    /// <summary>The squared differences of a plane, for the PSNR.</summary>
    public static long PlaneSse(VpxFrame a, VpxFrame b, int plane)
    {
        Buf2D p = a.Plane(plane), q = b.Plane(plane);
        int s = a.SampleShift, n = a.CropWidth(plane) << s;
        long sum = 0;
        for (int y = 0; y < a.CropHeight(plane); y++) sum += RowSse(p.Buf.AsSpan((p.Off + y * p.Stride) << s, n), q.Buf.AsSpan((q.Off + y * q.Stride) << s, n), a.High);
        return sum;
    }

    private static long RowSse(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, bool high) => high ? VpxDsp.RowSse16(a, b) : VpxDsp.RowSse8(a, b);

    private uint SectionIntraRating => Cm.FrameType == KeyFrame ? TwoPass.KeyFrameSectionIntraRating : TwoPass.SectionIntraRating;
    private int MaxFilterLevel => Oxcf.Pass == 2 && SectionIntraRating > 8 ? MaxLoopFilter * 3 / 4 : MaxLoopFilter;

    private long TryFilterLevel(VpxFrame source, int level)
    {
        FilterFrame(Cm.FrameToShow, level, true);
        long error = LumaSse(source, Cm.FrameToShow);
        Cm.FrameToShow.CopyLumaFrom(_lastFrameUnfiltered);
        return error;
    }

    /// <summary>search_filter_level: walks to a minimum of the error, in steps that get smaller.</summary>
    private int SearchFilterLevel(VpxFrame source)
    {
        int max = MaxFilterLevel, direction = 0, mid = Math.Clamp(Cm.Lf.LastFilterLevel, 0, max), step = mid < 16 ? 4 : mid / 4, best = mid;
        uint rating = SectionIntraRating;
        Span<long> errors = stackalloc long[MaxLoopFilter + 1];
        errors.Fill(-1);
        _lastFrameUnfiltered.CopyLumaFrom(Cm.FrameToShow);
        long bestError = errors[mid] = TryFilterLevel(source, mid);
        while (step > 0)
        {
            int high = Math.Min(mid + step, max), low = Math.Max(mid - step, 0);
            long bias = (bestError >> (15 - mid / 8)) * step;
            if (Oxcf.Pass == 2 && rating < 20) bias = bias * rating / 20;
            if (Cm.TxMode != Only4x4) bias >>= 1;
            if (direction <= 0 && low != mid)
            {
                if (errors[low] < 0) errors[low] = TryFilterLevel(source, low);
                if (errors[low] - bias < bestError)
                {
                    bestError = Math.Min(bestError, errors[low]);
                    best = low;
                }
            }
            if (direction >= 0 && high != mid)
            {
                if (errors[high] < 0) errors[high] = TryFilterLevel(source, high);
                if (errors[high] < bestError - bias)
                {
                    bestError = errors[high];
                    best = high;
                }
            }
            if (best == mid)
            {
                step /= 2;
                direction = 0;
            }
            else
            {
                direction = best < mid ? -1 : 1;
                mid = best;
            }
        }
        return best;
    }

    /// <summary>vp9_pick_filter_level.</summary>
    private void PickFilterLevel(VpxFrame source)
    {
        var lf = Cm.Lf;
        lf.SharpnessLevel = 0;
        if (Sf.LpfPick == LpfPickMethod.FullImage)
        {
            lf.FilterLevel = SearchFilterLevel(source);
            return;
        }
        int q = Cm.AcQuant(Cm.BaseQIndex, 0);
        int guess = Cm.BitDepth switch
        {
            8 => q * 20723 + 1015158 + (1 << 17) >> 18,
            10 => q * 20723 + 4060632 + (1 << 19) >> 20,
            _ => q * 20723 + 16242526 + (1 << 21) >> 22,
        };
        if (Oxcf.Pass == 0 && Oxcf.RcMode == RateControlMode.Cbr && Oxcf.AqMode == AqMode.CyclicRefresh && Cm.Seg.Enabled && (Cm.BaseQIndex < 200 || Cm.Width * Cm.Height > 320 * 240)
            && Oxcf.Content != TuneContent.Screen && Cm.FrameType != KeyFrame) guess = 5 * guess >> 3;
        if (Cm.FrameType == KeyFrame) guess -= 4;
        lf.FilterLevel = Math.Clamp(guess, 0, MaxFilterLevel);
    }

    /// <summary>loopfilter_frame.</summary>
    private void LoopFilterFrame()
    {
        var lf = Cm.Lf;
        bool isReference = UseSvc && Svc.LayeringMode == Vp9Svc.Bypass ? !Svc.NonReferenceFrame : Cm.FrameType == KeyFrame || RefreshLastFrame || RefreshGoldenFrame || RefreshAltRefFrame;
        if (Cm.ShowExistingFrame)
        {
            lf.FilterLevel = 0;
            return;
        }
        if (X.Lossless) lf.FilterLevel = lf.LastFilterLevel = 0;
        else if (Rc.IsSrcFrameAltRef) lf.FilterLevel = 0;
        else
        {
            if (Cm.FrameType == KeyFrame && !Rc.ThisKeyFrameForced) lf.LastFilterLevel = 0;
            PickFilterLevel(Source!);
            lf.LastFilterLevel = lf.FilterLevel;
        }
        if (isReference) FilterFrame(Cm.FrameToShow, lf.FilterLevel, false);
        Cm.FrameToShow.ExtendInnerBorders();
    }
}
