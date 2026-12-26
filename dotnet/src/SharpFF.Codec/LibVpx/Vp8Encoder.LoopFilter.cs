// Port of libvpx vp8/common/vp8_loopfilter.c, vp8/encoder/picklpf.c and the use of both in vp8/encoder/onyx_if.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.CompilerServices;
using SharpFF.Codec.Vpx;
using static SharpFF.Codec.LibVpx.Vp8Const;

namespace SharpFF.Codec.LibVpx;

/// <summary>The choice of the loop filter's level, and the filter.</summary>
internal sealed partial class Vp8Encoder
{
    /// <summary>sharpness_level, which is 0 for key pictures.</summary>
    private int _sharpness;
    /// <summary>Sharpness that <see cref="_innerLimit"/> is made for.</summary>
    private int _limitSharpness = -1;
    private readonly byte[] _innerLimit = new byte[MaxLoopFilter + 1];
    /// <summary>The level by segment, reference and class of mode.</summary>
    private readonly byte[] _filterLevels = new byte[4 * 4 * 4];

    /// <summary>mode_lf_lut.</summary>
    private static ReadOnlySpan<byte> FilterClass => [1, 1, 1, 1, 0, 2, 2, 1, 2, 3];

    public int InnerLimit(int level) => _innerLimit[level];

    /// <summary>vp8_loop_filter_init.</summary>
    private void InitLoopFilter() => UpdateSharpness();

    /// <summary>vp8_loop_filter_update_sharpness, when the sharpness has changed.</summary>
    private void UpdateSharpness()
    {
        int s = _sharpness;
        if (_limitSharpness == s) return;
        _limitSharpness = s;
        for (int i = 0; i <= MaxLoopFilter; i++)
        {
            int limit = i >> (s > 0 ? 1 : 0) >> (s > 4 ? 1 : 0);
            if (s > 0) limit = Math.Min(limit, 9 - s);
            _innerLimit[i] = (byte)Math.Max(limit, 1);
        }
    }

    private static byte ClampLevel(int v) => (byte)Math.Clamp(v, 0, MaxLoopFilter);

    /// <summary>vp8_loop_filter_frame_init.</summary>
    private void InitFilterLevels(int level)
    {
        UpdateSharpness();
        for (int segment = 0; segment < 4; segment++)
        {
            int l = SegmentationEnabled ? ClampLevel(level + SegmentFeature[4 + segment]) : level;
            var o = _filterLevels.AsSpan(16 * segment, 16);
            o[0] = ClampLevel(l + _refLfDeltas[IntraFrame] + _modeLfDeltas[0]);
            o[1] = ClampLevel(l + _refLfDeltas[IntraFrame]);
            for (int r = 1; r < 4; r++)
                for (int m = 1; m < 4; m++) o[4 * r + m] = ClampLevel(l + _refLfDeltas[r] + _modeLfDeltas[m]);
        }
    }

    /// <summary>The level for a macroblock, as the loop filter itself finds it.</summary>
    private int LevelOf(Vp8ModeInfo m) => _filterLevels[16 * m.SegmentId + 4 * m.RefFrame + FilterClass[m.Mode]];

    /// <summary>vp8_loop_filter_frame, _frame_yonly and _partial_frame: filters rows of macroblocks. Of a part of a picture the upper edge is filtered, too.</summary>
    private void FilterRows(VpxFrame f, int level, int firstRow, int rows, bool chroma, bool partial)
    {
        InitFilterLevels(level);
        bool key = FrameType == KeyFrame, simple = SimpleFilter;
        byte[] b = f.Data;
        int s = f.YStride, us = f.UvStride;
        for (int row = firstRow; row < firstRow + rows; row++)
        {
            int y = f.YOff + row * 16 * s, u = f.UOff + row * 8 * us, v = f.VOff + row * 8 * us;
            var modes = Modes.AsSpan(ModeOrigin + row * ModeStride, MbCols);
            for (int col = 0; col < modes.Length; col++, y += 16, u += 8, v += 8)
            {
                var m = modes[col];
                int l = LevelOf(m);
                if (l == 0) continue;
                bool inner = !(m.HasY2 && m.SkipCoeff), top = row > 0 || partial;
                int limit = _innerLimit[l], mbLimit = 2 * (l + 2) + limit, blockLimit = 2 * l + limit;
                if (simple)
                {
                    if (col > 0) Vp8LoopFilter.SimpleH(b, y, s, mbLimit, false);
                    if (inner)
                        for (int i = 4; i < 16; i += 4) Vp8LoopFilter.SimpleH(b, y + i, s, blockLimit, false);
                    if (top) Vp8LoopFilter.SimpleV(b, y, s, mbLimit, false);
                    if (inner)
                        for (int i = 4; i < 16; i += 4) Vp8LoopFilter.SimpleV(b, y + i * s, s, blockLimit, false);
                    continue;
                }
                int threshold = l >= 40 ? key ? 2 : 3 : l >= 20 ? key ? 1 : 2 : l >= 15 ? 1 : 0;
                if (col > 0)
                {
                    Vp8LoopFilter.H16(b, y, s, mbLimit, limit, threshold, false, false);
                    if (chroma) Vp8LoopFilter.H8Uv(b, b, u, v, us, mbLimit, limit, threshold, false, false);
                }
                if (inner)
                {
                    for (int i = 4; i < 16; i += 4) Vp8LoopFilter.H16(b, y + i, s, blockLimit, limit, threshold, true, false);
                    if (chroma) Vp8LoopFilter.H8Uv(b, b, u + 4, v + 4, us, blockLimit, limit, threshold, true, false);
                }
                if (top)
                {
                    Vp8LoopFilter.V16(b, y, s, mbLimit, limit, threshold, false, false);
                    if (chroma) Vp8LoopFilter.V8Uv(b, b, u, v, us, mbLimit, limit, threshold, false, false);
                }
                if (!inner) continue;
                for (int i = 4; i < 16; i += 4) Vp8LoopFilter.V16(b, y + i * s, s, blockLimit, limit, threshold, true, false);
                if (chroma) Vp8LoopFilter.V8Uv(b, b, u + 4 * us, v + 4 * us, us, blockLimit, limit, threshold, true, false);
            }
        }
    }

    // --- choice of the level ---

    /// <summary>What the filtered picture is compared with: the source without noise when there is a denoiser.</summary>
    private VpxFrame _filterSource = null!;

    /// <summary>get_min_filter_level and get_max_filter_level.</summary>
    private int MinFilterLevel => SourceAltRefActive && RefreshGolden && !RefreshAltRef ? 0 : BaseQIndex <= 6 ? 0 : BaseQIndex <= 16 ? 1 : BaseQIndex / 8;
    private int MaxFilterLevel => _twoPass.SectionIntraRating > 8 ? MaxLoopFilter * 3 / 4 : MaxLoopFilter;

    /// <summary>The rows of macroblocks that stand for the picture: an eighth of it from the middle on.</summary>
    private int PartialRows => Math.Max(MbRows / 8, 1);

    /// <summary>yv12_copy_partial_frame, vp8_loop_filter_partial_frame and calc_partial_ssl_err.</summary>
    private int TryPartialFilter(int level)
    {
        VpxFrame from = Frames[NewIndex], to = _filterTrial;
        int first = from.YHeight >> 5, rows = PartialRows, stride = from.YStride;
        // four rows above are filtered with the upper edge; above the picture they are like its first row
        for (int y = first * 16 - 4; y < (first + rows) * 16; y++)
            from.Data.AsSpan(from.YOff + Math.Max(y, 0) * stride, from.YWidth).CopyTo(to.Data.AsSpan(to.YOff + y * stride));
        FilterRows(to, level, first, rows, false, true);
        return LumaError(_filterSource, to, first * 16, rows * 16);
    }

    /// <summary>vp8cx_pick_filter_level_fast.</summary>
    private void PickFilterLevelFast()
    {
        int min = MinFilterLevel, max = MaxFilterLevel;
        _sharpness = FrameType == KeyFrame ? 0 : _oxcf.Sharpness;
        UpdateSharpness();
        FilterLevel = Math.Clamp(FilterLevel, min, max);
        int level = FilterLevel, best = level, bestError = TryPartialFilter(level);
        level -= 1 + (level > 10 ? 1 : 0);
        while (level >= min)
        {
            int error = TryPartialFilter(level);
            if (error >= bestError) break;
            bestError = error;
            best = level;
            level -= 1 + (level > 10 ? 1 : 0);
        }
        level = FilterLevel + 1 + (level > 10 ? 1 : 0);
        if (best == FilterLevel)
        {
            bestError -= bestError >> 10;
            while (level < max)
            {
                int error = TryPartialFilter(level);
                if (error >= bestError) break;
                bestError = error - (error >> 10);
                best = level;
                level += 1 + (level > 10 ? 1 : 0);
            }
        }
        FilterLevel = Math.Clamp(best, min, max);
    }

    private int TryFilter(int level, Span<int> errors)
    {
        if (errors[level] != 0) return errors[level];
        _filterTrial.CopyLumaFrom(Frames[NewIndex]);
        _segmentFeature.AsSpan(4).CopyTo(SegmentFeature.AsSpan(4));
        FilterRows(_filterTrial, level, 0, MbRows, false, false);
        return errors[level] = LumaError(_filterSource, _filterTrial, 0, _filterTrial.YHeight);
    }

    /// <summary>vp8cx_pick_filter_level.</summary>
    private void PickFilterLevel()
    {
        int min = MinFilterLevel, max = MaxFilterLevel;
        Span<int> errors = stackalloc int[MaxLoopFilter + 1];
        errors.Clear();
        _sharpness = FrameType == KeyFrame ? 0 : _oxcf.Sharpness;
        int mid = Math.Clamp(FilterLevel, min, max), step = mid < 16 ? 4 : mid / 4, direction = 0, best = mid;
        int bestError = TryFilter(mid, errors);
        while (step > 0)
        {
            int bias = (bestError >> (15 - mid / 8)) * step;
            if (_twoPass.SectionIntraRating < 20) bias = bias * (int)_twoPass.SectionIntraRating / 20;
            int high = Math.Min(mid + step, max), low = Math.Max(mid - step, min);
            if (direction <= 0 && low != mid)
            {
                int error = TryFilter(low, errors);
                if (error - bias < bestError)
                {
                    bestError = Math.Min(bestError, error);
                    best = low;
                }
            }
            if (direction >= 0 && high != mid)
            {
                int error = TryFilter(high, errors);
                if (error < bestError - bias)
                {
                    bestError = error;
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
        FilterLevel = best;
    }

    /// <summary>vp8_loopfilter_frame.</summary>
    private void LoopFilterFrame()
    {
        VpxFrame f = Frames[NewIndex];
        if (_noLoopFilter) FilterLevel = 0;
        else
        {
            _filterSource = _oxcf.NoiseSensitivity != 0 && FrameType != KeyFrame ? Denoiser!.RunningAverage[IntraFrame] : Source!;
            if (Sf.AutoFilter) PickFilterLevel();
            else PickFilterLevelFast();
            if (FilterLevel > 0) _segmentFeature.AsSpan(4).CopyTo(SegmentFeature.AsSpan(4));
        }
        if (FilterLevel > 0 && (RefreshLast || RefreshGolden || RefreshAltRef)) FilterRows(f, FilterLevel, 0, MbRows, true, false);
        f.ExtendBorders();
    }
}
