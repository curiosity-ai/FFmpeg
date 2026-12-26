// Port of openh264 codec/encoder/core/src/{svc_motion_estimate,md}.cpp (BSD-2-Clause; Copyright (c) 2013, Cisco Systems).
// See licences/openh264.txt.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.OpenH264;

/// <summary>A partition of the macroblock and what the search found for it.</summary>
internal sealed class Partition(int x, int y, int width, int height)
{
    /// <summary>Position in the macroblock.</summary>
    public readonly int X = x, Y = y;
    public readonly int Width = width, Height = height;
    public Mv Mv;
    public Mv Predictor;
    /// <summary>SAD and vector bits of the full pixel search.</summary>
    public int Cost;
}

/// <summary>Motion search in full pixels, then refinement to quarter pixels.</summary>
internal sealed class MotionSearch(MbCache cache)
{
    private const int Iterations = 16;

    /// <summary>Stride of the interpolated blocks.</summary>
    private const int Stride = 32;
    private const int BlockSize = Stride * 20;

    // Set per picture.
    private byte[] _ref = [];
    private int _refStride;

    // Set per macroblock: offset of its first pixel, weight of a bit, allowed full pixel vectors.
    private int _refAt;
    private int _lambda;
    private int _minX, _minY, _maxX, _maxY;

    /// <summary>Vectors to try, in quarter pixels.</summary>
    public readonly Mv[] Candidates = new Mv[5];

    private readonly byte[] _half = new byte[2 * BlockSize + Stride];
    private readonly short[] _sums = new short[17 * 32];

    public void StartPicture(Picture reference)
    {
        _ref = reference.Data;
        _refStride = reference.Stride;
    }

    public void StartMb(Mb mb, int refAt, int mbWidth, int mbHeight, int range)
    {
        _refAt = refAt;
        _minX = Math.Max(-(mb.X + 1) * 16 + 3, -range);
        _minY = Math.Max(-(mb.Y + 1) * 16 + 3, -range);
        _maxX = Math.Min((mbWidth - mb.X) * 16 - 3, range);
        _maxY = Math.Min((mbHeight - mb.Y) * 16 - 3, range);
    }

    /// <summary>QP dependent weight.</summary>
    public void SetLambda(int lambda) => _lambda = lambda;

    /// <summary>Cost of a vector difference: bits of se(v), one for zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int BitCost(int dx, int dy) =>
        _lambda * (2 * (64 - BitOperations.LeadingZeroCount((uint)Math.Abs(dx)) - BitOperations.LeadingZeroCount((uint)Math.Abs(dy))) + 2);

    /// <summary>The source of a partition without gaps between the rows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ReadOnlySpan<byte> Source(Partition p) => p.Width == 16
        ? cache.SourceY.AsSpan(p.Y * 16, p.Height * 16)
        : cache.SourceColumns.AsSpan(p.X * 16 + p.Y * 8, p.Height * 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Sad(ReadOnlySpan<byte> source, byte[] reference, int at, int stride, int width) =>
        width == 16 ? Pixels.Sad16(source, reference, at, stride) : Pixels.Sad8(source, reference, at, stride);

    private static int Clip(int v, int min, int max) => v < min ? min : v > max ? max : v;

    /// <summary>Full pixel search. The cost becomes the SAD plus the bits of the vector.</summary>
    /// <param name="enough">A start with a lower cost than this is taken as it is.</param>
    public void Search(Partition p, int candidates, int enough)
    {
        var source = Source(p);
        byte[] reference = _ref;
        int stride = _refStride, width = p.Width;
        int r = _refAt + p.Y * stride + p.X;
        int px = p.Predictor.X, py = p.Predictor.Y;

        int x = Clip((2 + px) >> 2, _minX, _maxX), y = Clip((2 + py) >> 2, _minY, _maxY);
        int best = Sad(source, reference, r + y * stride + x, stride, width) + BitCost(4 * x - px, 4 * y - py);
        for (int i = 0; i < candidates; i++)
        {
            var c = Candidates[i];
            int cx = Clip((2 + c.X) >> 2, _minX, _maxX), cy = Clip((2 + c.Y) >> 2, _minY, _maxY);
            if (cx == x && cy == y) continue;
            int cost = Sad(source, reference, r + cy * stride + cx, stride, width) + BitCost(4 * cx - px, 4 * cy - py);
            if (cost >= best) continue;
            best = cost;
            x = cx;
            y = cy;
        }

        // Small diamond.
        if (best >= enough)
        {
            for (int i = 0; i < Iterations; i++)
            {
                if (x < _minX || x >= _maxX || y < _minY || y >= _maxY) break;
                int at = r + y * stride + x;
                var sad = width == 16 ? Pixels.SadAround16(source, reference, at, stride) : Pixels.SadAround8(source, reference, at, stride);
                int dx = 4 * x - px, dy = 4 * y - py;
                int up = sad.GetElement(0) + BitCost(dx, dy - 4), down = sad.GetElement(1) + BitCost(dx, dy + 4);
                int left = sad.GetElement(2) + BitCost(dx - 4, dy), right = sad.GetElement(3) + BitCost(dx + 4, dy);
                int stepX = 0, stepY = 0;
                if (up < best)
                {
                    best = up;
                    stepY = -1;
                }
                if (down < best)
                {
                    best = down;
                    stepY = 1;
                }
                if (left < best)
                {
                    best = left;
                    stepY = 0;
                    stepX = -1;
                }
                if (right < best)
                {
                    best = right;
                    stepY = 0;
                    stepX = 1;
                }
                if ((stepX | stepY) == 0) break;
                x += stepX;
                y += stepY;
            }
        }
        p.Mv = new Mv(4 * x, 4 * y);
        p.Cost = best;
    }

    /// <summary>Refines the vector to half, then quarter pixels by SATD and writes the prediction to <paramref name="pred"/>, 16 bytes a row.</summary>
    public void Refine(Partition p, byte[] pred)
    {
        var source = Source(p);
        byte[] reference = _ref, half = _half;
        int stride = _refStride;
        int w = p.Width, h = p.Height;
        int r = _refAt + (p.Y + (p.Mv.Y >> 2)) * stride + p.X + (p.Mv.X >> 2);
        int dx = p.Mv.X - p.Predictor.X, dy = p.Mv.Y - p.Predictor.Y;
        const int vertical = 0, horizontal = BlockSize;

        int best = Pixels.Satd(source, reference, r, stride, w) + BitCost(dx, dy);
        int halfX = 0, halfY = 0;
        // Where the best block so far is: in the reference, or at an offset of the buffer.
        int bestAt = -1;

        Pixels.HalfVertical(half, vertical, Stride, reference, r - stride, stride, h + 1);
        int cost = Pixels.Satd(source, half, vertical, Stride, w) + BitCost(dx, dy - 2);
        if (cost < best)
        {
            best = cost;
            halfY = -2;
            bestAt = vertical;
        }
        cost = Pixels.Satd(source, half, vertical + Stride, Stride, w) + BitCost(dx, dy + 2);
        if (cost < best)
        {
            best = cost;
            halfY = 2;
            bestAt = vertical + Stride;
        }
        Pixels.HalfHorizontal(half, horizontal, Stride, reference, r - 1, stride, w, h);
        cost = Pixels.Satd(source, half, horizontal, Stride, w) + BitCost(dx - 2, dy);
        if (cost < best)
        {
            best = cost;
            halfX = -2;
            halfY = 0;
            bestAt = horizontal;
        }
        cost = Pixels.Satd(source, half, horizontal + 1, Stride, w) + BitCost(dx + 2, dy);
        if (cost < best)
        {
            best = cost;
            halfX = 2;
            halfY = 0;
            bestAt = horizontal + 1;
        }

        // Quarter positions are averages of two blocks: up, down, left, right of the best position.
        int up, down, left, right;
        byte[] upFrom = half, downFrom = half, leftFrom = half, rightFrom = half;
        int upAt, downAt, leftAt, rightAt;
        int upStride = Stride, leftStride = Stride;
        if (bestAt < 0)
        {
            up = vertical;
            down = vertical + Stride;
            left = horizontal;
            right = horizontal + 1;
            upFrom = downFrom = leftFrom = rightFrom = reference;
            upAt = downAt = leftAt = rightAt = r;
            upStride = leftStride = stride;
        }
        else
        {
            // The centre positions replace the half positions that lost.
            int centre = halfX != 0 ? vertical : horizontal;
            Pixels.HalfCentre(half, centre, Stride, reference, r - 1 - stride, stride, w, h + 1, _sums);
            up = down = left = right = bestAt;
            if (halfX != 0)
            {
                int side = halfX > 0 ? 1 : 0;
                upAt = centre + side;
                downAt = centre + side + Stride;
                leftFrom = rightFrom = reference;
                leftAt = r - 1 + side;
                rightAt = r + side;
                leftStride = stride;
            }
            else
            {
                int side = halfY > 0 ? 1 : 0;
                upFrom = downFrom = reference;
                upAt = r + (side - 1) * stride;
                downAt = r + side * stride;
                upStride = stride;
                leftAt = centre + side * Stride;
                rightAt = leftAt + 1;
            }
            dx += halfX;
            dy += halfY;
        }

        int stepX = 0, stepY = 0;
        cost = Pixels.Satd(source, half, up, Stride, upFrom, upAt, upStride, w) + BitCost(dx, dy - 1);
        if (cost < best)
        {
            best = cost;
            stepX = 0;
            stepY = -1;
        }
        cost = Pixels.Satd(source, half, down, Stride, downFrom, downAt, upStride, w) + BitCost(dx, dy + 1);
        if (cost < best)
        {
            best = cost;
            stepX = 0;
            stepY = 1;
        }
        cost = Pixels.Satd(source, half, left, Stride, leftFrom, leftAt, leftStride, w) + BitCost(dx - 1, dy);
        if (cost < best)
        {
            best = cost;
            stepX = -1;
            stepY = 0;
        }
        cost = Pixels.Satd(source, half, right, Stride, rightFrom, rightAt, leftStride, w) + BitCost(dx + 1, dy);
        if (cost < best)
        {
            best = cost;
            stepX = 1;
            stepY = 0;
        }

        p.Mv = new Mv(p.Mv.X + halfX + stepX, p.Mv.Y + halfY + stepY);
        int to = p.Y * 16 + p.X;
        if (stepY < 0) Pixels.Average(pred, to, half, up, Stride, upFrom, upAt, upStride, w, h);
        else if (stepY > 0) Pixels.Average(pred, to, half, down, Stride, downFrom, downAt, upStride, w, h);
        else if (stepX < 0) Pixels.Average(pred, to, half, left, Stride, leftFrom, leftAt, leftStride, w, h);
        else if (stepX > 0) Pixels.Average(pred, to, half, right, Stride, rightFrom, rightAt, leftStride, w, h);
        else if (bestAt < 0) Pixels.Copy(pred, to, 16, reference, r, stride, w, h);
        else Pixels.Copy(pred, to, 16, half, bestAt, Stride, w, h);
    }
}
