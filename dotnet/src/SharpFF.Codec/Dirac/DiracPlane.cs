// Port of the plane and subband set-up of libavcodec/diracdec.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Dirac;

/// <summary>A subband; its coefficients lie in every 2^n-th line of the buffer of the plane.</summary>
internal sealed class DiracBand(int level, int orientation, DiracBand? parent)
{
    public const int LL = 0, HL = 1, LH = 2;

    public readonly int Level = level, Orientation = orientation;
    public readonly DiracBand? Parent = parent;
    public int Width, Height, Quant;
    /// <summary>Offset of the first coefficient and distance of the lines in bytes.</summary>
    public int Offset, Stride;
    /// <summary>The coded data, from the start of the data unit.</summary>
    public int DataStart, DataLength;
}

internal sealed class DiracPlane
{
    /// <summary>MAX_DWT_LEVELS.</summary>
    public const int MaxLevels = 5;
    /// <summary>MAX_BLOCKSIZE.</summary>
    public const int MaxBlock = 32;

    /// <summary>[level][orientation]; only level 0 has an LL band.</summary>
    public readonly DiracBand[][] Bands = new DiracBand[MaxLevels][];

    public int Width, Height;
    /// <summary>Size and line length in bytes of the coefficients.</summary>
    public int CodedWidth, CodedHeight, CoefficientStride;
    /// <summary>The coefficients; line 0 starts at Origin.</summary>
    public byte[] Coefficients = [];
    public int Origin;

    /// <summary>Block length, distance from block to block, and how far a block overlaps the ones before.</summary>
    public int BlockWidth, BlockHeight, StepX, StepY, OverlapX, OverlapY;

    public DiracPlane()
    {
        for (int level = 0; level < MaxLevels; level++)
        {
            Bands[level] = new DiracBand[4];
            for (int o = 0; o < 4; o++) Bands[level][o] = new(level, o, level > 0 ? Bands[level - 1][o] : null);
        }
    }

    /// <summary>Allocates the coefficients of a new sequence (alloc_sequence_buffers). They start as zero.</summary>
    public void Allocate(int width, int height, int shiftX, int shiftY, int sampleSize)
    {
        (Width, Height) = (width, height);
        int blockW = MaxBlock >> shiftX, blockH = MaxBlock >> shiftY, top = Math.Max(1 << MaxLevels, blockH / 2);
        int w = MathUtil.Align(width, 1 << MaxLevels), h = top + MathUtil.Align(height, 1 << MaxLevels) + blockH / 2;
        Origin = top * w * sampleSize;
        Coefficients = new byte[checked((w + blockW) * h * sampleSize)];
    }

    /// <summary>init_planes: the layout for a wavelet depth.</summary>
    public void SetLevels(int levels, int sampleSize)
    {
        CodedWidth = MathUtil.Align(Width, 1 << levels);
        CodedHeight = MathUtil.Align(Height, 1 << levels);
        CoefficientStride = MathUtil.Align(CodedWidth, 8) * sampleSize;
        for (int level = levels - 1; level >= 0; level--)
        {
            int w = CodedWidth >> levels - level, h = CodedHeight >> levels - level, stride = CoefficientStride << levels - level;
            foreach (var b in Bands[level])
            {
                (b.Width, b.Height, b.Stride) = (w, h, stride);
                b.Offset = Origin + (b.Orientation & 1) * w * sampleSize + (b.Orientation >> 1) * (stride >> 1);
            }
        }
    }

    /// <summary>The blocks of a chroma plane are those of the luma plane scaled down.</summary>
    public void SetBlocks(DiracPlane luma, int shiftX, int shiftY)
    {
        (BlockWidth, BlockHeight) = (luma.BlockWidth >> shiftX, luma.BlockHeight >> shiftY);
        (StepX, StepY) = (luma.StepX >> shiftX, luma.StepY >> shiftY);
        (OverlapX, OverlapY) = ((BlockWidth - StepX) / 2, (BlockHeight - StepY) / 2);
    }

    public void ClearCoefficients() => Coefficients.AsSpan(Origin, CoefficientStride * CodedHeight).Clear();
}
