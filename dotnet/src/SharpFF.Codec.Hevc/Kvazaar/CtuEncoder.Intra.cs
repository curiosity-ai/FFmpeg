// Port of kvazaar src/intra.c (BSD-3-Clause; Copyright (c) 2021, Tampere University,
// ITU/ISO/IEC, project contributors). See licences/kvazaar.txt.
namespace SharpFF.Codec.Kvazaar;

internal sealed partial class CtuEncoder
{
    /// <summary>The mode of a neighbour that is not there; as a predictor it is the same as DC.</summary>
    private const int NoMode = 1;

    private readonly IntraPredictor _intra = new();
    private readonly byte[] _prediction = new byte[32 * 32];

    private static int NeighbourMode(in CuInfo cu) => cu.Type == CuType.Intra ? cu.IntraMode : NoMode;

    /// <summary>kvz_intra_get_dir_luma_predictor: the three most probable modes.</summary>
    private static void GetModePredictors(int y, int left, int above, Span<sbyte> modes)
    {
        if ((y & 63) == 0) above = NoMode;
        (int, int, int) m = left != above ? (left, above, left != 0 && above != 0 ? 0 : left + above < 2 ? 26 : 1)
            : left > 1 ? (left, (left + 29) % 32 + 2, (left - 1) % 32 + 2)
            : (0, 1, 26);
        (modes[0], modes[1], modes[2]) = ((sbyte)m.Item1, (sbyte)m.Item2, (sbyte)m.Item3);
    }

    /// <summary>Predicts one plane of a transform block into the working copy.</summary>
    private void PredictIntraBlock(int plane, int x, int y, int depth, int mode, Lcu lcu)
    {
        int shift = plane == 0 ? 0 : 1, log2 = plane != 0 && depth < 4 ? 5 - depth : 6 - depth, stride = 64 >> shift, size = 1 << log2;
        _intra.Prepare(lcu, plane, x, y, log2, Tile.Width, Tile.Height);
        _intra.Predict(mode, _prediction, 0, plane == 0 && !(_cfg.Lossless && _cfg.ImplicitRdpcm));
        Pixels.Copy(_prediction, 0, size, lcu.Rec.Plane(plane), ((x & 63) >> shift) + ((y & 63) >> shift) * stride, stride, size, size);
    }

    private void ReconstructIntra(int x, int y, int depth, int modeLuma, int modeChroma, Lcu lcu) =>
        ReconstructIntra(x, y, depth, modeLuma, modeChroma, ref lcu.At(x & 63, y & 63), true, lcu);

    /// <summary>
    /// kvz_intra_recon_cu: predicts and codes a block with its transform tree; a mode of -1 leaves the plane out. <paramref name="cu"/> can be
    /// a block that is not in the working copy yet.
    /// </summary>
    private void ReconstructIntra(int x, int y, int depth, int modeLuma, int modeChroma, ref CuInfo cu, bool inPlace, Lcu lcu)
    {
        int px = x & 63, py = y & 63, half = 32 >> depth;
        bool luma = modeLuma >= 0, chroma = modeChroma >= 0;
        if (luma) Cbf.Clear(ref cu.Cbf, depth, 0);
        if (chroma)
        {
            Cbf.Clear(ref cu.Cbf, depth, 1);
            Cbf.Clear(ref cu.Cbf, depth, 2);
        }
        if (depth == 0 || cu.TransformDepth > depth)
        {
            ReconstructIntra(x, y, depth + 1, modeLuma, modeChroma, lcu);
            ReconstructIntra(x + half, y, depth + 1, modeLuma, modeChroma, lcu);
            ReconstructIntra(x, y + half, depth + 1, modeLuma, modeChroma, lcu);
            ReconstructIntra(x + half, y + half, depth + 1, modeLuma, modeChroma, lcu);
            if (depth > 3) return;
            int a = lcu.At(px + half, py).Cbf, b = lcu.At(px, py + half).Cbf, c = lcu.At(px + half, py + half).Cbf;
            if (luma) Cbf.SetFromChildren(ref cu.Cbf, a, b, c, depth, 0);
            if (chroma)
            {
                Cbf.SetFromChildren(ref cu.Cbf, a, b, c, depth, 1);
                Cbf.SetFromChildren(ref cu.Cbf, a, b, c, depth, 2);
            }
            return;
        }
        chroma &= (x & 7) == 0 && (y & 7) == 0;
        if (luma) PredictIntraBlock(0, x, y, depth, modeLuma, lcu);
        if (chroma)
        {
            PredictIntraBlock(1, x, y, depth, modeChroma, lcu);
            PredictIntraBlock(2, x, y, depth, modeChroma, lcu);
        }
        QuantizeLcuResidual(luma, chroma, x, y, depth, ref cu, lcu);
        if (inPlace) return;
        ref CuInfo there = ref lcu.At(px, py);
        if (luma) Cbf.Copy(ref there.Cbf, cu.Cbf, 0);
        if (!chroma) return;
        Cbf.Copy(ref there.Cbf, cu.Cbf, 1);
        Cbf.Copy(ref there.Cbf, cu.Cbf, 2);
    }
}
