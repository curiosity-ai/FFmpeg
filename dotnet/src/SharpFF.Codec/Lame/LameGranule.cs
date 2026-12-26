// Port of gr_info in LAME libmp3lame/l3side.h and of init_outer_loop in quantize.c (LGPL-2.0-or-later; Copyright (c) 1999 Mark Taylor,
// 1999-2003 Takehiro Tominaga, 2000-2011 Robert Hegemann, 2001-2005 Gabriel Bouvigne).
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Lame;

[InlineArray(LameGranule.MaxBands)]
internal struct LameScalefactors { private int _first; }

[InlineArray(4)]
internal struct LameQuad { private int _first; }

/// <summary>What the side information says about a granule of a channel. A struct, because the search copies it back and forth.</summary>
internal struct LameSideInfo
{
    /// <summary>Bits of the Huffman codes, without the scale factors.</summary>
    public int Part23Length;
    /// <summary>Bits of the scale factors.</summary>
    public int Part2Length;
    /// <summary>End of the pairs, end of the quadruples; zeros follow.</summary>
    public int BigValues, Count1;
    public int GlobalGain, ScalefacCompress;
    public LameQuad TableSelect, SubblockGain;
    public int Region0Count, Region1Count, Count1TableSelect, Count1Bits;
    public bool Preflag, ScalefacScale;
    /// <summary>Last line that is not zero.</summary>
    public int MaxNonzero;
    /// <summary>Largest value of the scaled spectrum^(3/4) that is quantized.</summary>
    public float XrpowMax;
    /// <summary>MPEG-2: bits per scale factor and number of scale factors of each partition (index in <see cref="LameTables.Partitions"/>).</summary>
    public LameQuad Slen;
    public int PartitionTable;
    public LameScalefactors Scalefac;
}

/// <summary>A granule of a channel: spectrum, quantized values and side information.</summary>
internal sealed class LameGranule
{
    public const int MaxBands = 39;

    /// <summary>Spectrum; room for a vector behind the end. Short blocks: by band, window, line.</summary>
    public readonly float[] Xr = new float[576 + 8];
    public readonly int[] Quant = new int[576 + 8];
    public LameSideInfo Side;

    public LameBlockType BlockType;
    public bool IsShort => BlockType == LameBlockType.Short;
    /// <summary>Lines and window of each band; windows are 3 in long blocks, a place of SubblockGain that is always 0.</summary>
    public readonly int[] Width = new int[MaxBands], Window = new int[MaxBands];
    /// <summary>Bands with scale factors, bands with a noise limit, bands with the larger scale factors.</summary>
    public int SfbMax, PsyMax, SfbDivide;
    public readonly bool[] EnergyAboveLimit = new bool[MaxBands];

    private readonly float[] _reorder = new float[576];

    /// <summary>Fresh side information for a new spectrum; <see cref="BlockType"/> is known.</summary>
    public void Init(LameConfig cfg)
    {
        Side = default;
        Side.GlobalGain = 210;
        Side.MaxNonzero = 575;
        bool rate8K = cfg.SampleRate <= 8000;
        if (!IsShort)
        {
            SfbMax = rate8K ? 17 : 21;
            PsyMax = rate8K ? 17 : cfg.Sfb21Extra ? 22 : 21;
            SfbDivide = 11;
            for (int b = 0; b < 22; b++)
            {
                Width[b] = cfg.BandsLong[b + 1] - cfg.BandsLong[b];
                Window[b] = 3;
            }
            return;
        }
        SfbMax = 3 * (rate8K ? 9 : 12);
        PsyMax = 3 * (rate8K ? 9 : cfg.Sfb21Extra ? 13 : 12);
        SfbDivide = SfbMax - 18;
        // from three interleaved windows to one after the other in each band
        Xr.AsSpan(0, 576).CopyTo(_reorder);
        int o = 0;
        for (int b = 0; b < 13; b++)
        {
            int start = cfg.BandsShort[b], end = cfg.BandsShort[b + 1];
            for (int w = 0; w < 3; w++)
            {
                for (int l = start; l < end; l++) Xr[o++] = _reorder[3 * l + w];
                Width[3 * b + w] = end - start;
                Window[3 * b + w] = w;
            }
        }
    }
}
