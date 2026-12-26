// Port of kvazaar src/encoder.c (BSD-3-Clause; Copyright (c) 2021, Tampere University, ITU/ISO/IEC, project
// contributors). See licences/kvazaar.txt.
using SharpFF.Util;

namespace SharpFF.Codec.Kvazaar;

/// <summary>What stays the same for the whole stream (encoder_control_t).</summary>
internal sealed class EncoderControl
{
    /// <summary>Log2 sizes: transform blocks have 4 to 32 pixels; inter blocks are not split into smaller transforms than necessary.</summary>
    public const int MaxTransformSize = 32, TrDepthInter = 0;
    /// <summary>How far a motion vector may point to the right and down into a picture that is still being encoded, in CTUs.</summary>
    public const int MaxInterRefLcu = 1;

    public readonly Config Config;
    public readonly int Width, Height, WidthInLcu, HeightInLcu, LcuCount, PixelsPerPicture;
    public readonly int PocLsbBits, Owf, SliceCount;
    public readonly int[] SliceAddresses, ColumnBoundaries, RowBoundaries, RsToTs, TsToRs, TileIds;
    public readonly bool DependentSlices;
    public readonly double TargetBitsPerPicture;
    public readonly double[] LayerWeights = new double[Config.MaxGopLayers];
    public readonly ScalingLists ScalingLists;

    public EncoderControl(Config cfg)
    {
        Config = cfg;
        if (cfg.GopLength > 0 && cfg.LowDelay) cfg.BuildLowDelayGop();
        if (cfg.IntraQpOffsetAuto) cfg.IntraQpOffset = cfg.GopLength > 1 ? Math.Max(-Tables.CeilLog2(cfg.GopLength) + 1, -3) : 0;
        if (cfg.IntraPeriod == 1) cfg.GopLength = cfg.IntraQpOffset = 0;
        PocLsbBits = Math.Max(4, Tables.CeilLog2(cfg.GopLength * 2 + 1));

        Width = cfg.Width + 7 & ~7;
        Height = cfg.Height + 7 & ~7;
        WidthInLcu = Width + 63 >> 6;
        HeightInLcu = Height + 63 >> 6;
        LcuCount = WidthInLcu * HeightInLcu;
        PixelsPerPicture = Width * Height;
        Owf = cfg.Owf >= 0 ? cfg.Owf : AutomaticOwf(cfg);

        TargetBitsPerPicture = cfg.FrameRateNum != 0 ? cfg.TargetBitrate / ((double)cfg.FrameRateNum / cfg.FrameRateDen) : cfg.TargetBitrate / cfg.FrameRate;
        if (cfg.TargetBitrate > 0) SetLayerWeights(TargetBitsPerPicture / PixelsPerPicture);

        if (cfg.TileColumns > WidthInLcu) throw Invalid($"Too many tiles ({cfg.TileColumns}x{cfg.TileRows}): the picture has {WidthInLcu}x{HeightInLcu} CTUs.");
        if (cfg.TileRows > HeightInLcu) throw Invalid($"Too many tiles ({cfg.TileColumns}x{cfg.TileRows}): the picture has {WidthInLcu}x{HeightInLcu} CTUs.");
        ColumnBoundaries = Boundaries(cfg.TileColumns, cfg.TileColumnSplit, WidthInLcu);
        RowBoundaries = Boundaries(cfg.TileRows, cfg.TileRowSplit, HeightInLcu);
        (RsToTs, TsToRs, TileIds) = (new int[LcuCount], new int[LcuCount], new int[LcuCount]);
        int ts = 0, tile = 0;
        for (int row = 0; row < cfg.TileRows; row++)
        {
            for (int column = 0; column < cfg.TileColumns; column++, tile++)
            {
                for (int y = RowBoundaries[row]; y < RowBoundaries[row + 1]; y++)
                {
                    for (int x = ColumnBoundaries[column]; x < ColumnBoundaries[column + 1]; x++, ts++)
                    {
                        int rs = y * WidthInLcu + x;
                        (RsToTs[rs], TsToRs[ts], TileIds[ts]) = (ts, rs, tile);
                    }
                }
            }
        }
        SliceAddresses = CreateSlices(cfg);
        SliceCount = SliceAddresses.Length;
        DependentSlices = (cfg.Slices & SliceModes.Wpp) != 0;
        ScalingLists = new ScalingLists(cfg.ScalingList == ScalingListMode.Default);

        if (cfg.Lossless) (cfg.Deblock, cfg.Sao, cfg.SignHiding, cfg.TransformSkip) = (false, SaoModes.None, false, false);
        if (cfg.VpsPeriod >= 0) cfg.VpsPeriod *= cfg.IntraPeriod;
        else cfg.VpsPeriod = -1;
    }

    private static SharpFFException Invalid(string message) => new(ErrorCode.InvalidArgument, message);

    private static int[] Boundaries(int count, int[]? split, int size)
    {
        var bounds = new int[count + 1];
        if (split == null)
        {
            for (int i = 0; i < count; i++) bounds[i + 1] = bounds[i] + (i + 1) * size / count - i * size / count;
            return bounds;
        }
        // In pixels, and the width of each tile is rounded down, not its edge.
        for (int i = 0; i < count - 1; i++) bounds[i + 1] = bounds[i] + (split[i] - (i > 0 ? split[i - 1] : 0)) / 64;
        bounds[count] = size;
        for (int i = 0; i < count; i++)
        {
            if (bounds[i + 1] <= bounds[i]) throw Invalid("The tile boundaries are not inside the picture.");
        }
        return bounds;
    }

    private int[] CreateSlices(Config cfg)
    {
        if ((cfg.Slices & SliceModes.Tiles) != 0)
        {
            var starts = new List<int>();
            for (int ts = 0; ts < LcuCount; ts++)
            {
                if (ts == 0 || TileIds[ts] != TileIds[ts - 1]) starts.Add(ts);
            }
            return [.. starts];
        }
        if ((cfg.Slices & SliceModes.Wpp) != 0) return [0];
        if (cfg.SliceCount == 0) return [0];
        if (cfg.SliceAddresses != null) return cfg.SliceAddresses[..cfg.SliceCount];
        var addresses = new int[cfg.SliceCount];
        for (int i = 0; i < addresses.Length; i++) addresses[i] = LcuCount * i / addresses.Length;
        return addresses;
    }

    /// <summary>
    /// The number of frames that C encodes at the same time. It shows in the output with rate control, whose feedback comes that much later,
    /// although this port computes them one after the other.
    /// </summary>
    private int AutomaticOwf(Config cfg)
    {
        int threads = Math.Max(1, cfg.Threads < 0 ? Environment.ProcessorCount : cfg.Threads);
        int best = 0, owf = 0;
        for (; ; owf++)
        {
            int parallelism = MaxParallelism(cfg, owf);
            if (parallelism <= best) return owf + 1;
            best = parallelism;
            if (best >= threads) return owf + 2;
        }
    }

    /// <summary>How many CTUs can be in progress at once on average.</summary>
    private int MaxParallelism(Config cfg, int owf)
    {
        int w = WidthInLcu, h = HeightInLcu, limit = Math.Min(h, (w + 1) / 2), tiles = cfg.TileColumns * cfg.TileRows;
        if (cfg.IntraPeriod == 1)
        {
            // Divided by two because the frames cannot all be at their maximum at the same time.
            return (owf + 1) * (cfg.Wpp ? limit : tiles) / 2;
        }
        if (!cfg.Wpp) return tiles;
        int last = w - 1 + (h - 1) * 2, diagonal = (last + 1) / 2, step = 2 + 2 * MaxInterRefLcu, direction = -1, sum = 0;
        int delay = step;
        for (int i = 0; i <= owf; i++)
        {
            if (diagonal < 0 || diagonal > last) break;
            sum += diagonal < Math.Min(2 * h, w) ? 1 + diagonal / 2 : Math.Min(limit, h + (w + 1) / 2 - 1 - (diagonal + 1) / 2);
            diagonal += direction * step;
            step += delay;
            direction = -direction;
        }
        return sum;
    }

    private void SetLayerWeights(double bpp)
    {
        Config cfg = Config;
        int layers = 0;
        for (int i = 0; i < cfg.GopLength; i++) layers = Math.Max(layers, cfg.Gop[i].Layer);
        switch (layers)
        {
            case 0 or 1:
                LayerWeights[0] = 1;
                break;
            case <= 4:
                double[] weights = cfg.LowDelay
                    ? bpp <= 0.05 ? [14, 3, 2, 1] : bpp <= 0.1 ? [12, 3, 2, 1] : bpp <= 0.2 ? [10, 3, 2, 1] : [6, 3, 2, 1]
                    : bpp <= 0.05 ? [30, 8, 4, 1] : bpp <= 0.1 ? [25, 7, 4, 1] : bpp <= 0.2 ? [20, 6, 4, 1] : [15, 5, 4, 1];
                weights.CopyTo(LayerWeights, 0);
                break;
            case 5 when !cfg.LowDelay:
                LayerWeights[0] = 13.0060187535 * Math.Pow(bpp, -0.3727651453);
                LayerWeights[1] = 7.3654107392 * Math.Pow(bpp, -0.0854329266);
                LayerWeights[2] = 3.6563990701 * Math.Pow(bpp, -0.0576990493);
                LayerWeights[3] = 2.1486937288 * Math.Pow(bpp, -0.0155389471);
                LayerWeights[4] = 1;
                break;
            case > 5 when !cfg.LowDelay && cfg.GopLength == 16:
                for (int i = 0; i < LayerWeights.Length; i++) LayerWeights[i] = i == 0 ? 10 : 2;
                break;
            default:
                throw Invalid("Rate control does not support this GOP structure.");
        }
        double total = 0;
        for (int i = 0; i < cfg.GopLength; i++) total += LayerWeights[cfg.Gop[i].Layer - 1];
        for (int i = 0; i < layers; i++) LayerWeights[i] /= total;
    }
}
