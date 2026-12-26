// Port of the motion compensation in libavcodec/hevc/dsp_template.c and h26x/h2656_inter_template.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Hevc;

internal abstract partial class HevcDsp
{
    /// <summary>put_hevc_*: prediction with 14 bit intermediate precision, 64 samples per row.</summary>
    public abstract void PutPrediction(short[] dst, byte[] src, int off, int stride, int w, int h, int mx, int my, bool luma);
    public abstract void Predict(byte[] dst, int dOff, int dStride, byte[] src, int off, int stride, int w, int h, int mx, int my, bool luma);
    public abstract void PredictWeighted(byte[] dst, int dOff, int dStride, byte[] src, int off, int stride, int w, int h, int mx, int my, bool luma,
        int denom, int weight, int offset);
    /// <summary>Second half of bi-prediction; <paramref name="first"/> holds the list 0 prediction.</summary>
    public abstract void PredictBi(byte[] dst, int dOff, int dStride, byte[] src, int off, int stride, short[] first, int w, int h, int mx, int my, bool luma);
    public abstract void PredictBiWeighted(byte[] dst, int dOff, int dStride, byte[] src, int off, int stride, short[] first, int w, int h, int mx, int my,
        bool luma, int denom, int w0, int w1, int offset);
}

internal sealed partial class HevcDsp<T>
{
    private const int TmpStride = 64;
    private readonly short[] _tmp = new short[TmpStride * 72], _second = new short[TmpStride * 65];

    public override void PutPrediction(short[] dst, byte[] src, int off, int stride, int w, int h, int mx, int my, bool luma)
    {
        if (Avx2.IsSupported)
        {
            PutAvx2<IntermediateOut>(null!, 0, 0, dst, _tmp, src, off, stride, w, h, mx, my, luma);
            return;
        }
        var filters = luma ? HevcTables.QpelFilters : HevcTables.EpelFilters;
        int taps = luma ? 8 : 4, before = taps / 2 - 1;
        var fx = filters.Slice(mx * taps, taps);
        var fy = filters.Slice(my * taps, taps);
        int shift1 = T.Depth - 8;
        if (mx == 0 && my == 0)
        {
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++) dst[y * TmpStride + x] = (short)(T.Get(src, off + y * stride + x * T.Size) << (14 - T.Depth));
            return;
        }
        if (mx == 0 || my == 0)
        {
            int step = mx != 0 ? T.Size : stride;
            var f = mx != 0 ? fx : fy;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int sum = 0, o = off + y * stride + x * T.Size - before * step;
                    for (int k = 0; k < taps; k++) sum += f[k] * T.Get(src, o + k * step);
                    dst[y * TmpStride + x] = (short)(sum >> shift1);
                }
            return;
        }
        short[] tmp = _tmp;
        for (int y = 0; y < h + taps - 1; y++)
            for (int x = 0; x < w; x++)
            {
                int sum = 0, o = off + (y - before) * stride + (x - before) * T.Size;
                for (int k = 0; k < taps; k++) sum += fx[k] * T.Get(src, o + k * T.Size);
                tmp[y * TmpStride + x] = (short)(sum >> shift1);
            }
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int sum = 0;
                for (int k = 0; k < taps; k++) sum += fy[k] * tmp[(y + k) * TmpStride + x];
                dst[y * TmpStride + x] = (short)(sum >> 6);
            }
    }

    public override void Predict(byte[] dst, int dOff, int dStride, byte[] src, int off, int stride, int w, int h, int mx, int my, bool luma)
    {
        if ((mx | my) == 0)
        {
            BlockCopy.Copy(dst, dOff, dStride, src, off, stride, w * T.Size, h);
            return;
        }
        short[] p = _second;
        if (Avx2.IsSupported)
        {
            PutAvx2<RoundOut>(dst, dOff, dStride, p, _tmp, src, off, stride, w, h, mx, my, luma);
            return;
        }
        PutPrediction(p, src, off, stride, w, h, mx, my, luma);
        int shift = 14 - T.Depth, round = 1 << (shift - 1);
        for (int y = 0; y < h; y++, dOff += dStride)
            for (int x = 0; x < w; x++) T.Set(dst, dOff + x * T.Size, Clip((p[y * TmpStride + x] + round) >> shift));
    }

    public override void PredictWeighted(byte[] dst, int dOff, int dStride, byte[] src, int off, int stride, int w, int h, int mx, int my, bool luma,
        int denom, int weight, int offset)
    {
        short[] p = _second;
        PutPrediction(p, src, off, stride, w, h, mx, my, luma);
        int shift = denom + 14 - T.Depth, round = 1 << (shift - 1);
        offset <<= T.Depth - 8;
        if (Avx2.IsSupported)
        {
            WeightAvx2(dst, dOff, dStride, p, p, w, h, weight, 0, round, shift, offset);
            return;
        }
        for (int y = 0; y < h; y++, dOff += dStride)
            for (int x = 0; x < w; x++) T.Set(dst, dOff + x * T.Size, Clip(((p[y * TmpStride + x] * weight + round) >> shift) + offset));
    }

    public override void PredictBi(byte[] dst, int dOff, int dStride, byte[] src, int off, int stride, short[] first, int w, int h, int mx, int my, bool luma)
    {
        if (Avx2.IsSupported)
        {
            PutAvx2<AverageOut>(dst, dOff, dStride, first, _tmp, src, off, stride, w, h, mx, my, luma);
            return;
        }
        short[] p = _second;
        PutPrediction(p, src, off, stride, w, h, mx, my, luma);
        int shift = 15 - T.Depth, round = 1 << (shift - 1);
        for (int y = 0; y < h; y++, dOff += dStride)
            for (int x = 0; x < w; x++) T.Set(dst, dOff + x * T.Size, Clip((p[y * TmpStride + x] + first[y * TmpStride + x] + round) >> shift));
    }

    public override void PredictBiWeighted(byte[] dst, int dOff, int dStride, byte[] src, int off, int stride, short[] first, int w, int h, int mx, int my,
        bool luma, int denom, int w0, int w1, int offset)
    {
        short[] p = _second;
        PutPrediction(p, src, off, stride, w, h, mx, my, luma);
        int log2 = denom + 14 - T.Depth, round = ((offset << (T.Depth - 8)) + 1) << log2;
        if (Avx2.IsSupported)
        {
            WeightAvx2(dst, dOff, dStride, p, first, w, h, w1, w0, round, log2 + 1, 0);
            return;
        }
        for (int y = 0; y < h; y++, dOff += dStride)
            for (int x = 0; x < w; x++)
                T.Set(dst, dOff + x * T.Size, Clip((p[y * TmpStride + x] * w1 + first[y * TmpStride + x] * w0 + round) >> (log2 + 1)));
    }
}
