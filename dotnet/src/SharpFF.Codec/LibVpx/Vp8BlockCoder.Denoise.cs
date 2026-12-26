// Port of vp8_denoiser_denoise_mb of libvpx vp8/encoder/denoising.c (BSD-3-Clause; Copyright (c) 2012 The WebM project authors).
using SharpFF.Codec.Vpx;
using static SharpFF.Codec.LibVpx.Vp8Const;

namespace SharpFF.Codec.LibVpx;

internal sealed partial class Vp8BlockCoder
{
    /// <summary>Filters the source of the macroblock along the vector which the mode decision found to fit best.</summary>
    private void Denoise(uint bestSse, uint zeroMvSse, int consecZero)
    {
        var n = _enc.Denoiser!;
        var average = n.RunningAverage[IntraFrame];
        int y = 16 * (_row * average.YStride + _col), uv = 8 * (_row * average.UvStride + _col), ay = average.YOff + y, au = average.UOff + uv, av = average.VOff + uv;
        bool filter = Noise.BestZeroMvReference != IntraFrame, chroma = n.Mode != Vp8Denoiser.OnY, filteredU = false, filteredV = false;
        uint motion = 0;
        if (filter)
        {
            var keep = new Decision(_mi);
            zeroMvSse = (uint)((long)zeroMvSse * n.MvBias / 100);
            int difference = (int)zeroMvSse - (int)bestSse, reference = Noise.BestReference;
            (_mi.RefFrame, _mi.Mode, _mi.Mv) = (reference, Noise.BestMode, Noise.BestMv);
            int limit = Square(Noise.BestMv) <= Vp8Denoiser.NoiseMotionThreshold ? Vp8Denoiser.SseDiffThreshold : 0;
            if (reference == IntraFrame || difference <= limit)
            {
                DenoiseZeroMv = true;
                reference = Noise.BestZeroMvReference;
                (_mi.RefFrame, _mi.Mode, _mi.Mv) = (reference, ZeroMv, default);
                (Noise.BestMode, Noise.BestMv) = (ZeroMv, default);
                bestSse = zeroMvSse;
            }
            motion = Square(Noise.BestMv);
            if (motion < (uint)(n.IncreaseScale * Vp8Denoiser.NoiseMotionThreshold)) IncreaseDenoising = true;
            uint threshold = (uint)(n.SseScale * 16 * 16 * (IncreaseDenoising ? 80 : 40));
            filter = bestSse <= threshold && motion <= (uint)(n.MotionScale * Vp8Denoiser.NoiseMotionThreshold) && !(IsSkin && (consecZero < 2 || motion > 0));
            if (filter)
            {
                var (pre, py, pu, pv) = (_pre, _preY, _preU, _preV);
                _pre = n.RunningAverage[reference];
                (_preY, _preU, _preV) = (_pre.YOff + y, _pre.UOff + uv, _pre.VOff + uv);
                var to = n.Compensated;
                if (!_skip && _mi.Mode == SplitMv) PredictSplit(to.Data, to.YOff + y, to.UOff + uv, to.VOff + uv, to.YStride, to.UvStride);
                else PredictWhole(to.Data, to.YOff + y, to.UOff + uv, to.VOff + uv, to.YStride, to.UvStride);
                (_pre, _preY, _preU, _preV) = (pre, py, pu, pv);
                keep.To(_mi);
                filter = Vp8Denoiser.Filter(to.Data, to.YOff + y, to.YStride, average.Data, ay, average.YStride, Mb, 0, 16, 16, motion, IncreaseDenoising);
                n.State[_mbIndex] = motion > 0 ? Vp8Denoiser.FilterNonZeroMv : Vp8Denoiser.FilterZeroMv;
                if (chroma && motion == 0 && filter)
                {
                    filteredU = Vp8Denoiser.Filter(to.Data, to.UOff + uv, to.UvStride, average.Data, au, average.UvStride, _src.Data, _srcU, _src.UvStride, 8, 0, false);
                    filteredV = Vp8Denoiser.Filter(to.Data, to.VOff + uv, to.UvStride, average.Data, av, average.UvStride, _src.Data, _srcV, _src.UvStride, 8, 0, false);
                }
            }
        }
        if (!filter)
        {
            DenoiseZeroMv = false;
            Vp8Mc.Copy(average.Data, ay, average.YStride, Mb, 0, 16, 16, 16);
            n.State[_mbIndex] = Vp8Denoiser.NoFilter;
        }
        if (chroma)
        {
            if (!filteredU) Vp8Mc.Copy(average.Data, au, average.UvStride, _src.Data, _srcU, _src.UvStride, 8, 8);
            if (!filteredV) Vp8Mc.Copy(average.Data, av, average.UvStride, _src.Data, _srcV, _src.UvStride, 8, 8);
        }
        // the edges to neighbours that were treated differently
        byte state = n.State[_mbIndex];
        bool column = _haveLeft && !(state == n.State[_mbIndex - 1] && state != Vp8Denoiser.FilterNonZeroMv);
        bool row = _haveTop && !(state == n.State[_mbIndex - _enc.MbCols] && state != Vp8Denoiser.FilterNonZeroMv);
        const int level = 48;
        int inner = _enc.InnerLimit(level), edge = 2 * (level + 2) + inner;
        if (column) Vp8LoopFilter.H16(average.Data, ay, average.YStride, edge, inner, 3, false, false);
        if (row) Vp8LoopFilter.V16(average.Data, ay, average.YStride, edge, inner, 3, false, false);
        if (column || row) Vp8Mc.Copy(Mb, 0, 16, average.Data, ay, average.YStride, 16, 16);
    }

    private static uint Square(Mv mv) => (uint)(mv.Row * mv.Row + mv.Col * mv.Col);
}
