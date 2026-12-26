// Port of the tables of libvpx vp8/encoder/vp8_quantize.c and vp8/common/quant_common.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Numerics;
using static SharpFF.Codec.LibVpx.Vp8Const;
using static SharpFF.Codec.LibVpx.Vp8EncTables;

namespace SharpFF.Codec.LibVpx;

/// <summary>The tables of the quantizer, 16 values in raster order for each kind of block (luma, second order, chroma) and quantizer.</summary>
internal sealed class Vp8QuantTables
{
    public const int Luma = 0, SecondOrder = 1, Chroma = 2;
    private const int Size = 3 * 128 * 16;
    public readonly short[] Quant = new short[Size], QuantFast = new short[Size], Shift = new short[Size], Zbin = new short[Size], Round = new short[Size], Dequant = new short[Size];
    /// <summary>What a run of zeros of each length adds to the dead zone.</summary>
    public readonly short[] RunBoost = new short[Size];

    public static int Offset(int kind, int q) => (kind * 128 + q) * 16;

    private static int Clamp(int q) => Math.Clamp(q, 0, 127);
    public static int DcQuant(int q) => DcQLookup[Clamp(q)];

    /// <summary>vp8cx_init_quantizer.</summary>
    public void Init(int y2DcDelta, int uvDelta)
    {
        ReadOnlySpan<byte> boost = [0, 0, 8, 10, 12, 14, 16, 20, 24, 28, 32, 36, 40, 44, 44, 44];
        for (int q = 0; q < 128; q++)
            for (int kind = 0; kind < 3; kind++)
            {
                int dc = kind switch { Luma => DcQLookup[q], SecondOrder => DcQLookup[Clamp(q + y2DcDelta)] * 2, _ => Math.Min((int)DcQLookup[Clamp(q + uvDelta)], 132) };
                int ac = kind switch { Luma => AcQLookup[q], SecondOrder => Math.Max(AcQLookup[q] * 101581 >> 16, 8), _ => AcQLookup[Clamp(q + uvDelta)] };
                int o = Offset(kind, q);
                for (int i = 0; i < 16; i++)
                {
                    int d = i == 0 ? dc : ac, log = BitOperations.Log2((uint)d);
                    Dequant[o + i] = (short)d;
                    QuantFast[o + i] = (short)((1 << 16) / d);
                    Quant[o + i] = (short)(1 + (1 << (16 + log)) / d - (1 << 16));
                    Shift[o + i] = (short)(1 << (16 - log));
                    Zbin[o + i] = (short)((kind == SecondOrder ? QZbinFactorsY2 : QZbinFactors)[q] * d + 64 >> 7);
                    Round[o + i] = (short)((kind == SecondOrder ? QRoundingFactorsY2 : QRoundingFactors)[q] * d >> 7);
                    RunBoost[o + i] = (short)(d * boost[i] >> 7);
                }
            }
    }
}

internal sealed partial class Vp8Encoder
{
    public readonly Vp8QuantTables Quant = new();

    private void InitQuantizer() => Quant.Init(Y2DcDeltaQ, UvDeltaQ);

    /// <summary>vp8_set_quantizer.</summary>
    private void SetQuantizer(int q)
    {
        BaseQIndex = q;
        int y2 = q < 4 ? 4 - q : 0, uv = _oxcf.ScreenContentMode != 0 && q > 40 ? Math.Max(-(int)(0.15 * q), -15) : 0;
        bool changed = Y2DcDeltaQ != y2 || UvDeltaQ != uv;
        (Y2DcDeltaQ, UvDeltaQ) = (y2, uv);
        Array.Copy(_segmentFeature, SegmentFeature, 4);
        if (changed) InitQuantizer();
    }
}
