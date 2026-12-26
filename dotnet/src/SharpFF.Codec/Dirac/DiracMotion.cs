// Port of the motion compensation of libavcodec/diracdec.c and libavcodec/diracdsp.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.Dirac;

/// <summary>A block of a predicted picture. Four values: the vectors (x, y) for reference 1 and 2, or the three DC values.</summary>
internal struct DiracBlock
{
    [InlineArray(4)]
    internal struct Four { private short _first; }

    /// <summary>Bits of <see cref="Mode"/>: the references in use and whether the vectors come from the global motion.</summary>
    public const int Reference1 = 1, Reference2 = 2, Global = 4;

    public Four Values;
    public byte Mode;
}

/// <summary>The prediction data of a picture (blocks, vectors, weights) and the overlapped block motion compensation.</summary>
internal sealed class DiracMotion
{
    /// <summary>The vectors are in units of 1 / 2^Precision samples.</summary>
    public int Precision;

    private struct GlobalMotion
    {
        public int PanX, PanY, A00, A01, A10, A11, PerspectiveX, PerspectiveY, MatrixShift, PerspectiveShift;
    }

    private readonly GlobalMotion[] _global = new GlobalMotion[2];
    private bool _useGlobal;
    private int _references, _weightShift, _weight1, _weight2;

    private int _superWidth, _superHeight, _blocksX, _blocksY;
    private byte[] _split = [];
    private DiracBlock[] _blocks = [];
    private readonly DiracArith[] _arith = new DiracArith[8];

    private const int Block = DiracPlane.MaxBlock;
    /// <summary>The weights of the blocks at the left border, in the middle and at the right border.</summary>
    /// <summary>For the first, the middle and the last block of a row: two columns of 16 samples.</summary>
    private readonly Vector256<ushort>[][] _weights = [new Vector256<ushort>[2 * Block], new Vector256<ushort>[2 * Block], new Vector256<ushort>[2 * Block]];
    private readonly byte[] _prediction = new byte[2 * Block * Block], _edges = new byte[4 * Block * Block];
    /// <summary>The sum of the weighted predictions for the plane.</summary>
    private ushort[] _sum = [];

    // ---- picture header ----

    /// <summary>dirac_unpack_prediction_parameters.</summary>
    public void ReadParameters(ref DiracBitReader r, DiracPlane[] planes, int references, int shiftX, int shiftY)
    {
        _references = references;
        var p = planes[0];
        r.Align();
        uint index = r.ReadUe();
        if (index > 4) throw SharpFFException.InvalidData("Block prediction index too high");
        if (index == 0)
        {
            (p.BlockWidth, p.BlockHeight) = ((byte)r.ReadUe(), (byte)r.ReadUe());
            (p.StepX, p.StepY) = ((byte)r.ReadUe(), (byte)r.ReadUe());
        }
        else
        {
            p.BlockWidth = p.BlockHeight = index switch { 1 => 4, 2 => 12, 3 => 16, _ => 24 };
            p.StepX = p.StepY = 4 * (int)index;
        }
        if (p.BlockWidth % (1 << shiftX) != 0 || p.BlockHeight % (1 << shiftY) != 0 || p.BlockWidth == 0 || p.BlockHeight == 0)
            throw SharpFFException.InvalidData($"invalid x/y block length ({p.BlockWidth}/{p.BlockHeight})");
        if (p.StepX == 0 || p.StepY == 0 || p.StepX < p.BlockWidth / 2 || p.StepY < p.BlockHeight / 2) throw SharpFFException.InvalidData("Block separation too small");
        if (p.StepX > p.BlockWidth || p.StepY > p.BlockHeight) throw SharpFFException.InvalidData("Block separation greater than size");
        if (Math.Max(p.BlockWidth, p.BlockHeight) > Block) throw SharpFFException.NotSupported("Unsupported large block size");

        Precision = (byte)r.ReadUe();
        if (Precision > 3) throw SharpFFException.InvalidData("MV precision finer than eighth-pel");

        _useGlobal = r.ReadBit();
        if (_useGlobal)
        {
            Array.Clear(_global);
            for (int i = 0; i < references; i++) ReadGlobal(ref r, ref _global[i]);
        }

        if (r.ReadUe() != 0) throw SharpFFException.InvalidData("Unknown picture prediction mode");

        (_weightShift, _weight1, _weight2) = (1, 1, 1);
        if (!r.ReadBit()) return;
        uint shift = r.ReadUe();
        if (shift is < 1 or > 8) throw SharpFFException.InvalidData("weight_log2denom unsupported or invalid");
        _weightShift = (int)shift;
        _weight1 = (short)r.ReadSe();
        if (references == 2) _weight2 = (short)r.ReadSe();
    }

    private static void ReadGlobal(ref DiracBitReader r, ref GlobalMotion g)
    {
        if (r.ReadBit()) (g.PanX, g.PanY) = (r.ReadSe(), r.ReadSe());
        uint matrixShift = 0, perspectiveShift = 0;
        if (r.ReadBit())
        {
            matrixShift = r.ReadUe();
            (g.A00, g.A01, g.A10, g.A11) = (r.ReadSe(), r.ReadSe(), r.ReadSe(), r.ReadSe());
        }
        else g.A00 = g.A11 = 1;
        if (r.ReadBit())
        {
            perspectiveShift = r.ReadUe();
            (g.PerspectiveX, g.PerspectiveY) = (r.ReadSe(), r.ReadSe());
        }
        if (perspectiveShift + (ulong)matrixShift > 30) throw SharpFFException.InvalidData("invalid global motion");
        (g.MatrixShift, g.PerspectiveShift) = ((int)matrixShift, (int)perspectiveShift);
    }

    // ---- block data ----

    // Contexts of the block data (CTX_SB_F1 and so on).
    private const int SplitContext = DiracArith.Zp5, ModeContext1 = 0, ModeContext2 = 1, GlobalContext = 2, VectorContext = DiracArith.Zp2, DcContext = DiracArith.Zp5, DataContext = 0;

    /// <summary>dirac_unpack_block_motion_data. <paramref name="data"/> is the array that r reads from <paramref name="start"/> on.</summary>
    public void ReadBlocks(ref DiracBitReader r, byte[] data, int start, DiracPlane luma)
    {
        r.Align();
        _superWidth = (luma.Width + 4 * luma.StepX - 1) / (4 * luma.StepX);
        _superHeight = (luma.Height + 4 * luma.StepY - 1) / (4 * luma.StepY);
        (_blocksX, _blocksY) = (4 * _superWidth, 4 * _superHeight);
        int count = _superWidth * _superHeight;
        if (_split.Length < count) (_split, _blocks) = (new byte[count], new DiracBlock[16 * count]);

        ref var modes = ref _arith[0];
        modes.Init(data, start, ref r, (int)r.ReadUe());
        for (int y = 0, i = 0; y < _superHeight; y++)
            for (int x = 0; x < _superWidth; x++, i++)
            {
                uint split = modes.UInt(SplitContext, DataContext);
                if (split > 2) throw SharpFFException.InvalidData("invalid superblock split mode");
                _split[i] = (byte)((split + PredictSplit(x, y)) % 3);
            }

        modes.Init(data, start, ref r, (int)r.ReadUe());
        for (int i = 4; i < 4 + 2 * _references; i++) _arith[i].Init(data, start, ref r, (int)r.ReadUe());
        for (int i = 1; i < 4; i++) _arith[i].Init(data, start, ref r, (int)r.ReadUe());

        for (int y = 0, i = 0; y < _blocksY; y += 4)
            for (int x = 0; x < _blocksX; x += 4, i++)
            {
                int step = 4 >> _split[i];
                for (int by = y; by < y + 4; by += step)
                    for (int bx = x; bx < x + 4; bx += step)
                    {
                        ReadBlock(bx, by);
                        if (step == 1) continue;
                        int at = by * _blocksX + bx;
                        var block = _blocks[at];
                        for (int row = 0; row < step; row++) _blocks.AsSpan(at + row * _blocksX, step).Fill(block);
                    }
            }
        for (int i = 0; i < 4 + 2 * _references; i++) if (_arith[i].Error) throw SharpFFException.InvalidData("damaged motion data");
    }

    private int PredictSplit(int x, int y)
    {
        int i = y * _superWidth + x;
        if (y == 0) return x == 0 ? 0 : _split[i - 1];
        if (x == 0) return _split[i - _superWidth];
        return (_split[i - 1] + _split[i - _superWidth] + _split[i - _superWidth - 1]) switch { < 2 => 0, < 5 => 1, _ => 2 };
    }

    /// <summary>decode_block_params.</summary>
    private void ReadBlock(int x, int y)
    {
        int i = y * _blocksX + x;
        ref var block = ref _blocks[i];
        ref var modes = ref _arith[0];
        // The blocks to the left, above and in the corner.
        DiracBlock none = default, left = x > 0 ? _blocks[i - 1] : none, up = y > 0 ? _blocks[i - _blocksX] : none, corner = x > 0 && y > 0 ? _blocks[i - _blocksX - 1] : none;
        // The majority; at the border the only neighbour.
        int predicted = y == 0 ? left.Mode : x == 0 ? up.Mode : left.Mode & up.Mode | (left.Mode | up.Mode) & corner.Mode;

        int mode = predicted & DiracBlock.Reference1 ^ modes.Bit(ModeContext1);
        if (_references == 2) mode |= predicted & DiracBlock.Reference2 ^ modes.Bit(ModeContext2) << 1;
        if (mode == 0)
        {
            block.Mode = 0;
            bool useLeft = x > 0 && (left.Mode & 3) == 0, useUp = y > 0 && (up.Mode & 3) == 0, useCorner = x > 0 && y > 0 && (corner.Mode & 3) == 0;
            int count = (useLeft ? 1 : 0) + (useUp ? 1 : 0) + (useCorner ? 1 : 0);
            for (int c = 0; c < 3; c++)
            {
                int dc = (short)((useLeft ? left.Values[c] : 0) + (useUp ? up.Values[c] : 0) + (useCorner ? corner.Values[c] : 0));
                dc = count == 2 ? dc + 1 >> 1 : count == 3 ? Third(dc) : dc;
                block.Values[c] = (short)(dc + _arith[1 + c].Int(DcContext, DataContext));
            }
            return;
        }
        if (_useGlobal) mode |= predicted & DiracBlock.Global ^ modes.Bit(GlobalContext) << 2;
        block.Mode = (byte)mode;
        for (int reference = 0; reference < _references; reference++)
        {
            int bit = reference + 1, v = 2 * reference;
            if ((mode & bit) == 0) continue;
            if ((mode & DiracBlock.Global) != 0)
            {
                (block.Values[v], block.Values[v + 1]) = GlobalVector(in _global[reference], x, y);
                continue;
            }
            // Neighbours with a vector of their own for this reference. Their mode is not 0, so there is one at that place.
            int mask = bit | DiracBlock.Global;
            bool useLeft = (left.Mode & mask) == bit, useUp = (up.Mode & mask) == bit, useCorner = (corner.Mode & mask) == bit;
            for (int c = v; c < v + 2; c++)
            {
                int a = left.Values[c], b = up.Values[c], d = corner.Values[c];
                int p = (useLeft, useUp, useCorner) switch
                {
                    (true, true, true) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), d)),
                    (true, true, false) => a + b + 1 >> 1,
                    (true, false, true) => a + d + 1 >> 1,
                    (false, true, true) => b + d + 1 >> 1,
                    (true, false, false) => a,
                    (false, true, false) => b,
                    (false, false, true) => d,
                    _ => 0,
                };
                block.Values[c] = (short)(p + _arith[4 + c].Int(VectorContext, DataContext));
            }
        }
    }

    /// <summary>divide3: magic number division from schroedinger.</summary>
    public static int Third(int x) => (int)((uint)(x + 1) * 21845 + 10922) >> 16;

    /// <summary>global_mv.</summary>
    private static (short X, short Y) GlobalVector(in GlobalMotion g, int x, int y)
    {
        int shift = g.MatrixShift + g.PerspectiveShift;
        long m = (1 << g.PerspectiveShift) - (g.PerspectiveX * (long)x + g.PerspectiveY * (long)y);
        long mx = m * (g.A00 * (long)x + g.A01 * (long)y + (1L << g.MatrixShift) * g.PanX);
        long my = m * (g.A10 * (long)x + g.A11 * (long)y + (1L << g.MatrixShift) * g.PanY);
        return ((short)(mx + (1 << shift) >> shift), (short)(my + (1 << shift) >> shift));
    }

    // ---- prediction ----

    /// <summary>weight: the slope at both ends of a block, of 8.</summary>
    private static int Slope(int i, int length, int overlap)
    {
        if (i >= 2 * overlap)
        {
            if (i <= length - 1 - 2 * overlap) return 8;
            i = length - 1 - i;
        }
        return overlap == 1 ? i != 0 ? 5 : 3 : 1 + (6 * i + overlap - 1) / (2 * overlap - 1);
    }

    /// <summary>init_obmc_weights. The rows between the second and the last one share theirs.</summary>
    private void SetWeights(DiracPlane p, int row)
    {
        bool top = row == 0, bottom = row == _blocksY - 1;
        if (!top && !bottom && row != 1) return;
        Span<ushort> across = stackalloc ushort[Block];
        for (int k = 0; k < 3; k++)
        {
            var d = _weights[k].AsSpan();
            across.Clear();
            for (int x = 0; x < p.BlockWidth; x++)
                across[x] = k == 0 && x < p.BlockWidth >> 1 || x >= p.BlockWidth >> (k == 2 ? 1 : 0) ? (ushort)8 : (ushort)Slope(x, p.BlockWidth, p.OverlapX);
            for (int y = 0; y < p.BlockHeight; y++)
            {
                ushort down = top && y < p.BlockHeight >> 1 || y >= p.BlockHeight >> (bottom ? 1 : 0) ? (ushort)8 : (ushort)Slope(y, p.BlockHeight, p.OverlapY);
                (d[y], d[y + Block]) = (Vector256.Create<ushort>(across) * down, Vector256.Create<ushort>(across[16..]) * down);
            }
        }
    }

    /// <summary>
    /// Predicts a plane, row of blocks by row of blocks, and adds the residual, which comes from <paramref name="wavelet"/>.
    /// </summary>
    public void Predict(DiracPlane p, int plane, DiracPicture? first, DiracPicture? second, int shiftX, int shiftY, DiracWavelet wavelet, FramePlane target)
    {
        int stride = target.Stride, need = (p.Height + 5 * Block) * stride + 2 * Block;
        if (_sum.Length < need) _sum = new ushort[need];
        var sum = _sum.AsSpan();
        int rowSize = p.StepY * stride;
        sum[..(2 * p.OverlapY * stride)].Clear();
        var source = new Source(p, plane, shiftX, shiftY, stride, Precision);
        byte[] dst = target.Buffer!.Array;
        // Blocks are added in widths of 8, 16 and 32; their weights are 0 after the end.
        int width = p.BlockWidth > 16 ? 32 : p.BlockWidth > 8 ? 16 : 8;

        for (int row = 0, y = -p.OverlapY; row < _blocksY; row++, y += p.StepY)
        {
            SetWeights(p, row);
            int start = Math.Max(y, 0), rows = row == _blocksY - 1 || start + p.StepY > p.Height ? p.Height - start : p.StepY - (start - y);
            if (rows <= 0) break;
            var rowSum = sum[(row * rowSize)..];
            rowSum.Slice(2 * p.OverlapY * stride, rowSize).Clear();
            var blocks = _blocks.AsSpan(row * _blocksX, _blocksX);
            for (int i = 0, x = -p.OverlapX; i < blocks.Length; i++, x += p.StepX)
            {
                ReadOnlySpan<Vector256<ushort>> weights = _weights[i == 0 ? 0 : i < blocks.Length - 1 ? 1 : 2];
                ref var block = ref blocks[i];
                var area = rowSum[(i * p.StepX)..];
                if ((block.Mode & 3) == 0)
                {
                    DiracDsp.AddDc(area, stride, weights, (ushort)(block.Values[plane] + 128), width, p.BlockHeight);
                    continue;
                }
                PredictBlock(in source, ref block, x, y, width, first, second, new DiracDsp.Accumulate(area, stride, weights));
            }
            wavelet.Advance(start + rows);
            DiracDsp.AddResidual(dst.AsSpan(target.Offset + start * stride), stride, rowSum[((start - y) * stride + p.OverlapX)..],
                p.Coefficients.AsSpan(p.Origin + start * p.CoefficientStride), p.CoefficientStride, p.Width, rows);
        }
    }

    /// <summary>What all blocks of a plane have in common.</summary>
    private readonly struct Source(DiracPlane plane, int index, int shiftX, int shiftY, int stride, int precision)
    {
        public readonly DiracPlane Plane = plane;
        public readonly int Index = index, Stride = stride, Precision = precision;
        public readonly int ShiftX = index > 0 ? shiftX : 0, ShiftY = index > 0 ? shiftY : 0;
        /// <summary>The size with the border on the right and at the bottom.</summary>
        public readonly int EndX = plane.Width + DiracPicture.Edge, EndY = plane.Height + DiracPicture.Edge;
    }

    private bool HasWeights => _weightShift > 1 || _weight1 != 1 || _weight2 != 1;

    /// <summary>block_mc without the DC case.</summary>
    private void PredictBlock(in Source s, ref DiracBlock block, int x, int y, int width, DiracPicture? first, DiracPicture? second, scoped in DiracDsp.Accumulate output)
    {
        int mode = block.Mode & 3, h = s.Plane.BlockHeight;
        var picture = mode == 2 ? second! : first!;
        var (vectorX, vectorY) = mode == 2 ? (block.Values[2], block.Values[3]) : (block.Values[0], block.Values[1]);
        if (!HasWeights && mode != 3)
        {
            Interpolate(in s, picture, vectorX, vectorY, x, y, width, in output);
            return;
        }
        if (!HasWeights && TryWhole(in s, first!, block.Values[0], block.Values[1], x, y, out var a) && TryWhole(in s, second!, block.Values[2], block.Values[3], x, y, out var b))
        {
            DiracDsp.Mean2(in output, a, b, s.Stride, width, h);
            return;
        }
        Interpolate(in s, picture, vectorX, vectorY, x, y, width, new DiracDsp.Store(_prediction));
        if (!HasWeights)
        {
            Interpolate(in s, second!, block.Values[2], block.Values[3], x, y, width, new DiracDsp.AverageAccumulate(_prediction, output));
            return;
        }
        if (mode != 3) DiracDsp.Weight(_prediction, width, h, _weight1 + _weight2, _weightShift);
        else
        {
            var other = _prediction.AsSpan(Block * Block);
            Interpolate(in s, second!, block.Values[2], block.Values[3], x, y, width, new DiracDsp.Store(other));
            DiracDsp.Weight(_prediction, other, width, h, _weight1, _weight2, _weightShift);
        }
        DiracDsp.Copy(in output, new(_prediction, 0), Block, width, h);
    }

    /// <summary>A block that needs no interpolation and no border.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryWhole(in Source s, DiracPicture picture, int vectorX, int vectorY, int x, int y, out DiracDsp.Area area)
    {
        vectorX >>= s.ShiftX;
        vectorY >>= s.ShiftY;
        x += vectorX >> s.Precision;
        y += vectorY >> s.Precision;
        area = default;
        if (((vectorX | vectorY) & (1 << s.Precision) - 1) != 0 || x < 0 || y < 0 || x + s.Plane.BlockWidth > s.EndX || y + s.Plane.BlockHeight > s.EndY) return false;
        var (data, origin) = picture.Planes[s.Index][0];
        area = new(data, origin + y * s.Stride + x);
        return true;
    }

    /// <summary>
    /// mc_subpel and put/avg_dirac_pixels. The planes are F H / V C: the picture and its versions moved by half a sample to the right,
    /// down, and both. Quarter positions are the mean of two or four of them, eighths a weighted mean of four.
    /// </summary>
    private void Interpolate<T>(in Source s, DiracPicture picture, int vectorX, int vectorY, int x, int y, int width, scoped in T output)
        where T : struct, DiracDsp.IOutput, allows ref struct
    {
        vectorX >>= s.ShiftX;
        vectorY >>= s.ShiftY;
        int mask = (1 << s.Precision) - 1, mx = (vectorX & mask) << 3 - s.Precision, my = (vectorY & mask) << 3 - s.Precision;
        x += vectorX >> s.Precision;
        y += vectorY >> s.Precision;
        var p = s.Plane;
        int stride = s.Stride, offset = y * stride + x, h = p.BlockHeight;
        var planes = picture.Planes[s.Index];
        // To interpolate in the right or lower half, two planes start one sample later.
        int right = mx > 4 ? 1 : 0, down = my > 4 ? 1 : 0;
        x += right;
        y += down;
        bool inside = x >= 0 && y >= 0 && x + p.BlockWidth <= s.EndX && y + p.BlockHeight <= s.EndY;
        int step = inside ? stride : Block;

        if (((mx | my) & 3) == 0)
        {
            DiracDsp.Copy(in output, Locate(in s, planes[(my >> 2) * 2 + (mx >> 2)], offset, x, y, 0, inside), step, width, h);
            return;
        }
        int o0 = offset + right + down * stride, o1 = offset + down * stride, o2 = offset + right, o3 = offset;
        if (((mx | my) & 1) == 0 && ((mx & 3) == 0 || (my & 3) == 0))
        {
            var (i, oi, j, oj) = (mx & 3) == 0
                ? mx == 0 ? (0, o0, 2, o2) : (3, o3, 1, o1)
                : my == 0 ? (0, o0, 1, o1) : (2, o2, 3, o3);
            DiracDsp.Mean2(in output, Locate(in s, planes[i], oi, x, y, 0, inside), Locate(in s, planes[j], oj, x, y, 1, inside), step, width, h);
            return;
        }
        // Weights of the planes: the distance to the opposite one, on a square of 4 x 4 eighths. A half counts as 0 here, as in C.
        int wx = mx > 4 ? 8 - mx : mx & 3, wy = my > 4 ? 8 - my : my & 3;
        DiracDsp.Mean4(in output, Locate(in s, planes[0], o0, x, y, 0, inside), Locate(in s, planes[1], o1, x, y, 1, inside),
            Locate(in s, planes[2], o2, x, y, 2, inside), Locate(in s, planes[3], o3, x, y, 3, inside),
            (4 - wx) * (4 - wy), wx * (4 - wy), (4 - wx) * wy, wx * wy, step, width, h);
    }

    /// <summary>The block in the plane, or a copy with a repeated border if it is not completely in the picture and its border.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private DiracDsp.Area Locate(in Source s, (byte[] Data, int Origin) plane, int offset, int x, int y, int slot, bool inside) =>
        inside ? new(plane.Data, plane.Origin + offset) : LocateEdge(in s, plane, offset, x, y, slot);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private DiracDsp.Area LocateEdge(in Source s, (byte[] Data, int Origin) plane, int offset, int x, int y, int slot)
    {
        // The offset can differ from (x, y) by the sample that x and y are ahead; the border is that of the plane in C, too.
        int origin = plane.Origin + offset - y * s.Stride - x;
        EmulatedEdge.Copy(_edges, slot * Block * Block, Block, plane.Data, origin, s.Stride, s.Plane.BlockWidth, s.Plane.BlockHeight, x, y, s.EndX, s.EndY, 1);
        return new(_edges, slot * Block * Block);
    }
}
