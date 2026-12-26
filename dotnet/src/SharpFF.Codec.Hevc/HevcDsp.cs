// Port of the sample level functions of libavcodec/hevc/dsp_template.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;
using SharpFF.Codec.H264;

namespace SharpFF.Codec.Hevc;

/// <summary>Bit depth dependent functions. All plane offsets and strides are in bytes.</summary>
internal abstract partial class HevcDsp
{
    public static bool Supports(int depth) => depth is 8 or 9 or 10 or 12;

    public static HevcDsp? Create(int depth) => depth switch
    {
        8 => new HevcDsp<Px8>(),
        9 => new HevcDsp<Px9>(),
        10 => new HevcDsp<Px10>(),
        12 => new HevcDsp<Px12>(),
        _ => null,
    };

    public abstract void PutPcm(byte[] dst, int off, int stride, int w, int h, ref H264Bits gb, int pcmDepth);
    public abstract void AddResidual(byte[] dst, int off, int stride, short[] res, int log2);
    /// <summary>Adds the same residual to a whole block.</summary>
    public abstract void AddDc(byte[] dst, int off, int stride, int dc, int log2);
    /// <summary>intra_pred for the plane <paramref name="c"/>; position in luma samples.</summary>
    public abstract void IntraPred(HevcSlice s, int x0, int y0, int log2, int c);
}

internal sealed partial class HevcDsp<T> : HevcDsp where T : struct, IPixel
{
    private static int MaxValue => (1 << T.Depth) - 1;
    private static int Clip(int v) => Math.Clamp(v, 0, MaxValue);

    public override void PutPcm(byte[] dst, int off, int stride, int w, int h, ref H264Bits gb, int pcmDepth)
    {
        for (int y = 0; y < h; y++, off += stride)
            for (int x = 0; x < w; x++) T.Set(dst, off + x * T.Size, gb.Get(pcmDepth) << (T.Depth - pcmDepth));
    }

    public override void AddResidual(byte[] dst, int off, int stride, short[] res, int log2)
    {
        if (Avx2.IsSupported)
        {
            AddResidualSimd(dst, off, stride, res, log2);
            return;
        }
        int size = 1 << log2;
        for (int y = 0, r = 0; y < size; y++, off += stride)
            for (int x = 0; x < size; x++, r++) T.Set(dst, off + x * T.Size, Clip(T.Get(dst, off + x * T.Size) + res[r]));
    }

    public override void AddDc(byte[] dst, int off, int stride, int dc, int log2)
    {
        if (Avx2.IsSupported)
        {
            AddDcSimd(dst, off, stride, dc, log2);
            return;
        }
        int size = 1 << log2;
        for (int y = 0; y < size; y++, off += stride)
            for (int x = 0; x < size; x++) T.Set(dst, off + x * T.Size, Clip(T.Get(dst, off + x * T.Size) + dc));
    }
}
