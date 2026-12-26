// Port of libavcodec/hevc/pred_template.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics.X86;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.Hevc;

internal sealed partial class HevcSlice
{
    // Reference samples of the intra predictor. Index IntraBase is position 0, IntraBase - 1 the corner.
    public const int IntraBase = 64;
    public readonly ushort[] IntraLeft = new ushort[192], IntraTop = new ushort[192];
    public readonly ushort[] FilteredLeft = new ushort[192], FilteredTop = new ushort[192], IntraRef = new ushort[192];

    /// <summary>IS_INTRA for a luma position.</summary>
    public bool IsIntraAt(int x, int y)
    {
        uint i = (uint)((y >> Sps.Log2MinPuSize) * Sps.MinPuWidth + (x >> Sps.Log2MinPuSize));
        return i < (uint)_mvInfo.Length && (_mvInfo[i] & 3) == 0;
    }
}

internal sealed partial class HevcDsp<T>
{
    private const int B = HevcSlice.IntraBase;

    private static void Extend(ushort[] a, int pos, int v, int len)
    {
        if (len > 0) a.AsSpan(B + pos, len).Fill((ushort)v);
    }

    private static void LoadColumn(byte[] src, int off, int stride, Span<ushort> dst)
    {
        for (int i = 0; i < dst.Length; i++, off += stride) dst[i] = (ushort)T.Get(src, off);
    }

    private static void LoadRow(byte[] src, int off, ushort[] dst, int d, int n)
    {
        if (Avx2.IsSupported) LoadRowSimd(src, off, dst, d, n);
        else for (int i = 0; i < n; i++, off += T.Size) dst[d + i] = (ushort)T.Get(src, off);
    }

    public override void IntraPred(HevcSlice s, int x0, int y0, int log2, int c)
    {
        var (sps, pps, cur) = (s.Sps, s.Pps, s.Cur);
        int hs = c == 0 ? 0 : sps.HShift, vs = c == 0 ? 0 : sps.VShift, size = 1 << log2;
        int lumaW = size << hs, lumaH = size << vs, tbW = lumaW >> sps.Log2MinTbSize, tbH = lumaH >> sps.Log2MinTbSize;
        int xTb = (x0 >> sps.Log2MinTbSize) & sps.TbMask, yTb = (y0 >> sps.Log2MinTbSize) & sps.TbMask;
        bool spin = c != 0 && tbH == 0 && (2 * y0 & 1 << sps.Log2MinTbSize) != 0;
        byte[] buf = cur.Buf[c];
        int stride = cur.Stride[c], src = cur.Off[c] + (y0 >> vs) * stride + (x0 >> hs) * T.Size;
        int mode = c != 0 ? s.IntraModeC : s.IntraMode;
        ushort[] left = s.IntraLeft, top = s.IntraTop;

        // availability in z-scan order
        int zStride = sps.TbMask + 2, z = (yTb + 1) * zStride + xTb + 1;
        int[] zs = pps.MinTbAddrZs;
        int curAddr = zs[z];
        bool bottomLeft = s.CandBottomLeft && curAddr > zs[(((yTb + tbH + (spin ? 1 : 0)) & sps.TbMask) + 1) * zStride + xTb];
        bool candLeft = s.CandLeft, upLeft = s.CandUpLeft, up = s.CandUp;
        bool upRight = s.CandUpRight && !spin && curAddr > zs[yTb * zStride + ((xTb + tbW) & sps.TbMask) + 1];
        int bottomLeftSize = (Math.Min(y0 + 2 * lumaH, sps.Height) - (y0 + lumaH)) >> vs;
        int topRightSize = (Math.Min(x0 + 2 * lumaW, sps.Width) - (x0 + lumaW)) >> hs;

        bool constrained = pps.ConstrainedIntraPred;
        if (constrained)
        {
            ConstrainedAvailability(s, x0, y0, lumaW, lumaH, ref bottomLeft, ref candLeft, ref upLeft, ref up, ref upRight);
            ushort init = T.Size == 1 ? (ushort)128 : (ushort)0x8080;
            left.AsSpan(B, 64).Fill(init);
            top.AsSpan(B, 64).Fill(init);
            top[B - 1] = 128;
        }

        if (upLeft) left[B - 1] = top[B - 1] = (ushort)T.Get(buf, src - stride - T.Size);
        if (up) LoadRow(buf, src - stride, top, B, size);
        if (upRight)
        {
            LoadRow(buf, src - stride + size * T.Size, top, B + size, Math.Min(size, topRightSize));
            if (topRightSize < size) Extend(top, size + topRightSize, T.Get(buf, src - stride + (size + topRightSize - 1) * T.Size), size - topRightSize);
        }
        if (candLeft) LoadColumn(buf, src - T.Size, stride, left.AsSpan(B, size));
        if (bottomLeft)
        {
            LoadColumn(buf, src - T.Size + size * stride, stride, left.AsSpan(B + size, Math.Min(size, bottomLeftSize)));
            if (bottomLeftSize < size)
                Extend(left, size + bottomLeftSize, T.Get(buf, src - T.Size + (size + bottomLeftSize - 1) * stride), size - bottomLeftSize);
        }
        if (constrained && (bottomLeft || candLeft || upLeft || up || upRight))
            Substitute(s, x0, y0, size, hs, vs, bottomLeft, candLeft, upLeft, upRight, bottomLeftSize, topRightSize);

        // Infer the unavailable samples
        if (!bottomLeft)
        {
            if (candLeft) Extend(left, size, left[B + size - 1], size);
            else if (upLeft)
            {
                Extend(left, 0, left[B - 1], 2 * size);
                candLeft = true;
            }
            else if (up)
            {
                Extend(left, -1, top[B], 2 * size + 1);
                upLeft = candLeft = true;
            }
            else if (upRight)
            {
                Extend(top, 0, top[B + size], size);
                Extend(left, -1, top[B + size], 2 * size + 1);
                up = upLeft = candLeft = true;
            }
            else
            {
                Extend(left, -1, 1 << (T.Depth - 1), 2 * size + 1);
                Extend(top, 0, 1 << (T.Depth - 1), 2 * size);
            }
        }
        if (!candLeft) Extend(left, 0, left[B + size], size);
        if (!upLeft) left[B - 1] = left[B];
        if (!up) Extend(top, 0, left[B - 1], size);
        if (!upRight) Extend(top, size, top[B + size - 1], size);
        top[B - 1] = left[B - 1];

        if (!sps.IntraSmoothingDisabled && (c == 0 || sps.ChromaFormatIdc == 3) && mode != 1 && size != 4)
        {
            int dist = Math.Min(Math.Abs(mode - 26), Math.Abs(mode - 10));
            if (dist > (log2 == 3 ? 7 : log2 == 4 ? 1 : 0))
            {
                int threshold = 1 << (T.Depth - 5);
                if (sps.StrongIntraSmoothing && c == 0 && log2 == 5 &&
                    Math.Abs(top[B - 1] + top[B + 63] - 2 * top[B + 31]) < threshold &&
                    Math.Abs(left[B - 1] + left[B + 63] - 2 * left[B + 31]) < threshold)
                {
                    FilterStrong(top, s.FilteredTop);
                    FilterStrong(left, s.FilteredLeft);
                }
                else
                {
                    Filter3Tap(top, s.FilteredTop, left[B], 2 * size);
                    Filter3Tap(left, s.FilteredLeft, top[B], 2 * size);
                }
                left = s.FilteredLeft;
                top = s.FilteredTop;
            }
        }

        if (mode == 0) PredPlanar(buf, src, stride, top, left, log2);
        else if (mode == 1) PredDc(buf, src, stride, top, left, log2, c == 0 && size < 32);
        else PredAngular(buf, src, stride, top, left, s.IntraRef, size, mode, c == 0 && size < 32);
    }

    /// <summary>With constrained_intra_pred only intra coded neighbours count.</summary>
    private static void ConstrainedAvailability(HevcSlice s, int x0, int y0, int lumaW, int lumaH, ref bool bottomLeft, ref bool left,
        ref bool upLeft, ref bool up, ref bool upRight)
    {
        var sps = s.Sps;
        int log2 = sps.Log2MinPuSize, puMask = (1 << log2) - 1;
        bool edgeX = (x0 & puMask) == 0, edgeY = (y0 & puMask) == 0;
        int rows = lumaH >> log2, cols = Math.Max(lumaW >> log2, 1);
        if (bottomLeft && edgeX) bottomLeft = AnyIntra(s, x0 - 1, y0 + lumaH, 0, 2 << log2, Math.Min(rows, sps.MinPuHeight - ((y0 + lumaH) >> log2)));
        if (left && edgeX) left = AnyIntra(s, x0 - 1, y0, 0, 2 << log2, Math.Min(rows, sps.MinPuHeight - (y0 >> log2)));
        if (upLeft) upLeft = s.IsIntraAt(x0 - 1, y0 - 1);
        if (up && edgeY) up = AnyIntra(s, x0, y0 - 1, 2 << log2, 0, Math.Min(cols, sps.MinPuWidth - (x0 >> log2)));
        if (upRight && edgeY) upRight = AnyIntra(s, x0 + lumaW, y0 - 1, 2 << log2, 0, Math.Min(cols, sps.MinPuWidth - ((x0 + lumaW) >> log2)));
    }

    private static bool AnyIntra(HevcSlice s, int x, int y, int dx, int dy, int units)
    {
        for (int i = 0; i < units; i += 2, x += dx, y += dy)
            if (s.IsIntraAt(x, y)) return true;
        return false;
    }

    /// <summary>The substitution process for constrained intra prediction.</summary>
    private static void Substitute(HevcSlice s, int x0, int y0, int size, int hs, int vs, bool bottomLeft, bool candLeft, bool upLeft, bool upRight,
        int bottomLeftSize, int topRightSize)
    {
        var sps = s.Sps;
        ushort[] left = s.IntraLeft, top = s.IntraTop;
        bool Intra(int x, int y) => s.IsIntraAt(x0 + x * (1 << hs), y0 + y * (1 << vs));

        int maxX = x0 + (2 * size << hs) < sps.Width ? 2 * size : (sps.Width - x0) >> hs;
        int maxY = y0 + (2 * size << vs) < sps.Height ? 2 * size : (sps.Height - y0) >> vs;
        int j = size + (bottomLeft ? bottomLeftSize : 0) - 1;
        if (!upRight) maxX = x0 + (size << hs) < sps.Width ? size : (sps.Width - x0) >> hs;
        if (!bottomLeft) maxY = y0 + (size << vs) < sps.Height ? size : (sps.Height - y0) >> vs;
        if (bottomLeft || candLeft || upLeft)
        {
            while (j > -1 && !Intra(-1, j)) j--;
            if (!Intra(-1, j))
            {
                j = 0;
                while (j < maxX && !Intra(j, -1)) j++;
                for (int i = j; i > -1; i--)
                    if (!Intra(i - 1, -1)) top[B + i - 1] = top[B + i];
                left[B - 1] = top[B - 1];
            }
        }
        else
        {
            j = 0;
            while (j < maxX && !Intra(j, -1)) j++;
            if (j > 0)
            {
                for (int i = j; i > 0; i--)
                    if (!Intra(i - 1, -1)) top[B + i - 1] = top[B + i];
                top[B - 1] = top[B];
            }
            left[B - 1] = top[B - 1];
        }
        left[B - 1] = top[B - 1];
        if (bottomLeft || candLeft)
        {
            ushort a = left[B - 1];
            for (int i = 0; i < maxY; i += 4)
                if (!Intra(-1, i)) left.AsSpan(B + i, 4).Fill(a);
                else a = left[B + i + 3];
        }
        if (!candLeft) Extend(left, 0, left[B - 1], size);
        if (!bottomLeft) Extend(left, size, left[B + size - 1], size);
        if (x0 != 0 && y0 != 0)
        {
            ExtendUp();
            if (!Intra(-1, -1)) left[B - 1] = left[B];
        }
        else if (x0 == 0) Extend(left, 0, 0, maxY);
        else ExtendUp();
        top[B - 1] = left[B - 1];
        if (y0 != 0)
        {
            ushort a = left[B - 1];
            for (int i = 0; i < maxX; i += 4)
                if (!Intra(i, -1)) top.AsSpan(B + i, 4).Fill(a);
                else a = top[B + i + 3];
        }
        if (bottomLeft && bottomLeftSize < size) Extend(left, size + bottomLeftSize, left[B + size + bottomLeftSize - 1], size - bottomLeftSize);
        if (upRight && topRightSize < size) Extend(top, size + topRightSize, top[B + size + topRightSize - 1], size - topRightSize);

        void ExtendUp()
        {
            ushort a = left[B + maxY - 1];
            for (int i = maxY - 1; i > -1; i -= 4)
                if (!Intra(-1, i - 3)) left.AsSpan(B + i - 3, 4).Fill(a);
                else a = left[B + i - 3];
        }
    }

    /// <summary>ref_filter_strong for one edge.</summary>
    private static void FilterStrong(ushort[] src, ushort[] dst)
    {
        int first = src[B - 1], last = src[B + 63];
        dst[B - 1] = (ushort)first;
        dst[B + 63] = (ushort)last;
        for (int i = 0; i < 63; i++) dst[B + i] = (ushort)(((63 - i) * first + (i + 1) * last + 32) >> 6);
    }

    /// <summary>ref_filter_3tap for one edge; <paramref name="other"/> is the first sample of the other one.</summary>
    private static void Filter3Tap(ushort[] src, ushort[] dst, int other, int n)
    {
        if (Avx2.IsSupported) Filter3TapSimd(src, dst, n);
        dst[B + n - 1] = src[B + n - 1];
        if (!Avx2.IsSupported)
            for (int i = n - 2; i >= 0; i--) dst[B + i] = (ushort)((src[B + i + 1] + 2 * src[B + i] + src[B + i - 1] + 2) >> 2);
        dst[B - 1] = (ushort)((src[B] + 2 * src[B - 1] + other + 2) >> 2);
    }

    private static void PredPlanar(byte[] dst, int off, int stride, ushort[] top, ushort[] left, int log2)
    {
        if (Avx2.IsSupported && T.Depth <= 10)
        {
            PlanarSimd(dst, off, stride, top, left, log2);
            return;
        }
        int size = 1 << log2, tr = top[B + size], bl = left[B + size];
        for (int y = 0; y < size; y++, off += stride)
            for (int x = 0; x < size; x++)
                T.Set(dst, off + x * T.Size, ((size - 1 - x) * left[B + y] + (x + 1) * tr + (size - 1 - y) * top[B + x] + (y + 1) * bl + size) >> (log2 + 1));
    }

    private static void PredDc(byte[] dst, int off, int stride, ushort[] top, ushort[] left, int log2, bool smooth)
    {
        int size = 1 << log2, dc = size;
        for (int i = 0; i < size; i++) dc += left[B + i] + top[B + i];
        dc >>= log2 + 1;
        if (Avx2.IsSupported) FillSimd(dst, off, stride, size, dc);
        else for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++) T.Set(dst, off + y * stride + x * T.Size, dc);
        if (!smooth) return;
        T.Set(dst, off, (left[B] + 2 * dc + top[B] + 2) >> 2);
        for (int x = 1; x < size; x++) T.Set(dst, off + x * T.Size, (top[B + x] + 3 * dc + 2) >> 2);
        for (int y = 1; y < size; y++) T.Set(dst, off + y * stride, (left[B + y] + 3 * dc + 2) >> 2);
    }

    private void PredAngular(byte[] dst, int off, int stride, ushort[] top, ushort[] left, ushort[] tmp, int size, int mode, bool smooth)
    {
        int angle = HevcTables.IntraPredAngle[mode - 2], last = (size * angle) >> 5;
        bool vertical = mode >= 18;
        ushort[] main = vertical ? top : left, side = vertical ? left : top;
        // position 0 of the reference is the corner
        ushort[] r = main;
        if (angle < 0 && last < -1)
        {
            main.AsSpan(B - 1, size + 4).CopyTo(tmp.AsSpan(B - 1));
            int inv = HevcTables.InvAngle[mode - 11];
            for (int x = last; x <= -1; x++) tmp[B - 1 + x] = side[B - 1 + ((x * inv + 128) >> 8)];
            r = tmp;
        }
        if (Avx2.IsSupported)
        {
            if (vertical) AngularVertical(dst, off, stride, r, size, angle);
            else AngularHorizontal(dst, off, stride, r, size, angle);
        }
        else for (int i = 0; i < size; i++)
        {
            int idx = ((i + 1) * angle) >> 5, fact = ((i + 1) * angle) & 31;
            for (int j = 0; j < size; j++)
            {
                int v = r[B + j + idx];
                if (fact != 0) v = ((32 - fact) * v + fact * r[B + j + idx + 1] + 16) >> 5;
                T.Set(dst, vertical ? off + i * stride + j * T.Size : off + j * stride + i * T.Size, v);
            }
        }
        if (!smooth || angle != 0) return;
        // purely horizontal or vertical: smooth the edge along the prediction direction
        for (int i = 0; i < size; i++)
            T.Set(dst, vertical ? off + i * stride : off + i * T.Size, Clip(main[B] + ((side[B + i] - side[B - 1]) >> 1)));
    }
}
