// Port of libavcodec/mss12.h (LGPL-2.1-or-later).
using FFmpeg.Codec.CPort;
using FFmpeg.Util;

namespace FFmpeg.Codec.Mss;

internal sealed partial class MSS12Context
{
    public AvCtx Avctx = null!;
    public readonly uint[] Pal = new uint[256];
    public HPtr<byte> PalPic;
    public HPtr<byte> LastPalPic;
    public int PalStride;
    public HPtr<byte> Mask;
    public int MaskStride;
    public HPtr<byte> RgbPic;
    public HPtr<byte> LastRgbPic;
    public int RgbStride;
    public int Keyframe;
    public int MvX;
    public int MvY;
    public int FreeColours, SliceSplit, FullModelSyms;
    public bool Corrupted = true;
}

internal sealed partial class Model
{
    public readonly short[] CumProb = new short[257];
    public readonly short[] Weights = new short[257];
    public readonly byte[] Idx2sym = new byte[257];
    public int NumSyms;
    public int ThrWeight;
    public int Threshold;
}

internal sealed partial class PixContext
{
    public int CacheSize;
    public int NumSyms;
    public readonly byte[] Cache = new byte[12];
    public readonly Model CacheModel = new();
    public readonly Model FullModel = new();
    public readonly Model[] SecModels = Mem.NewArray<Model>(60);
    public int SpecialInitialCache;
}

internal sealed partial class SliceContext
{
    public MSS12Context C = null!;
    public readonly Model IntraRegion = new();
    public readonly Model InterRegion = new();
    public readonly Model Pivot = new();
    public readonly Model EdgeMode = new();
    public readonly Model SplitMode = new();
    public readonly PixContext IntraPixCtx = new();
    public readonly PixContext InterPixCtx = new();
}

internal static partial class Mss12
{
    internal const int THRESH_ADAPTIVE = -1;
    internal const int THRESH_LOW = 15;
    internal const int THRESH_HIGH = 50;
    internal const int MAX_OVERREAD = 16;
    internal const int SPLIT_VERT = 0;
    internal const int SPLIT_HOR = 1;
    internal const int SPLIT_NONE = 2;

    internal static readonly int[] SecOrderSizes =
    [
        1, 7, 6, 1,
    ];
}
