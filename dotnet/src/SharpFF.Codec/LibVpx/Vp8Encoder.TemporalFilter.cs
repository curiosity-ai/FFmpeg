// Port of libvpx vp8/encoder/temporal_filter.c (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using static SharpFF.Codec.LibVpx.Vp8Const;

namespace SharpFF.Codec.LibVpx;

/// <summary>Makes the alternate reference picture from several source pictures.</summary>
internal sealed partial class Vp8Encoder
{
    private int _activeArnrFrames;
    private readonly VpxFrame[] _filterFrames = new VpxFrame[MaxLagBuffers];

    /// <summary>vp8_temporal_filter_prepare_c.</summary>
    private void FilterAltRef(int distance)
    {
        int most = _activeArnrFrames, ahead = _lookahead!.Count - (distance + 1), back = distance;
        switch (_oxcf.ArnrType)
        {
            case 1: (back, ahead) = (Math.Min(back, most - 1), 0); break;
            case 2: (back, ahead) = (0, Math.Min(ahead, most - 1)); break;
            default:
                back = ahead = Math.Min(back, ahead);
                ahead = Math.Min(ahead, (most - 1) / 2);
                back = Math.Min(back, most / 2);
                break;
        }
        int count = back + 1 + ahead;
        for (int i = 0; i < count; i++) _filterFrames[count - 1 - i] = _lookahead.PeekForward(distance + ahead - i)!.Image;
        X.FilterAltRef(_filterFrames.AsSpan(0, count), back, _oxcf.ArnrStrength, _altRefBuffer);
    }
}

internal sealed partial class Vp8BlockCoder
{
    private readonly int[] _filterSums = new int[384], _filterCounts = new int[384];
    private static readonly uint[] s_divide = MakeDivide();

    private static uint[] MakeDivide()
    {
        var d = new uint[512];
        for (uint i = 1; i < d.Length; i++) d[i] = 0x80000 / i;
        return d;
    }

    /// <summary>vp8_temporal_filter_iterate_c.</summary>
    public void FilterAltRef(ReadOnlySpan<VpxFrame> frames, int target, int strength, VpxFrame to)
    {
        var e = _enc;
        var source = frames[target];
        var (pre, py, pu, pv, perBit, sadPerBit) = (_pre, _preY, _preU, _preV, ErrorPerBit, SadPerBit16);
        // these searches do not count the cost of vectors
        ErrorPerBit = SadPerBit16 = 0;
        for (int row = 0; row < e.MbRows; row++)
            for (int col = 0; col < e.MbCols; col++)
            {
                int y = 16 * (row * source.YStride + col), uv = 8 * (row * source.UvStride + col);
                _limits = new MvLimits { ColMin = -(16 * col + 11), ColMax = 16 * (e.MbCols - 1 - col) + 11, RowMin = -(16 * row + 11), RowMax = 16 * (e.MbRows - 1 - row) + 11 };
                Vpx.Vp8Mc.Copy(Mb, 0, 16, source.Data, source.YOff + y, source.YStride, 16, 16);
                Array.Clear(_filterSums);
                Array.Clear(_filterCounts);
                for (int i = 0; i < frames.Length; i++)
                {
                    _pre = frames[i];
                    (_preY, _preU, _preV) = (_pre.YOff + y, _pre.UOff + uv, _pre.VOff + uv);
                    Mv mv = default;
                    int weight = 2;
                    if (i != target)
                    {
                        var block = new SearchBlock(0, _preY, 16, 16);
                        HexSearch(block, default, out mv, 0, default);
                        int distortion = 0;
                        uint sse = 0;
                        int error = RefineFraction(block, ref mv, default, ref distortion, ref sse);
                        weight = error < 10000 ? 2 : error < 20000 ? 1 : 0;
                    }
                    if (weight == 0) continue;
                    Interpolate(_pred, 0, 16, _preY, _pre.YStride, 16, 16, mv);
                    PredictChroma(_pred, 256, 320, 8, new Mv(mv.Row >> 1, mv.Col >> 1));
                    ApplyFilter(source.Data, source.YOff + y, source.YStride, 0, 16, strength, weight);
                    ApplyFilter(source.Data, source.UOff + uv, source.UvStride, 256, 8, strength, weight);
                    ApplyFilter(source.Data, source.VOff + uv, source.UvStride, 320, 8, strength, weight);
                }
                Normalize(to.Data, to.YOff + 16 * (row * to.YStride + col), to.YStride, 0, 16);
                uv = 8 * (row * to.UvStride + col);
                Normalize(to.Data, to.UOff + uv, to.UvStride, 256, 8);
                Normalize(to.Data, to.VOff + uv, to.UvStride, 320, 8);
            }
        (_pre, _preY, _preU, _preV, ErrorPerBit, SadPerBit16) = (pre, py, pu, pv, perBit, sadPerBit);
    }

    /// <summary>vp8_temporal_filter_apply_c.</summary>
    private void ApplyFilter(byte[] s, int o, int stride, int k, int size, int strength, int weight)
    {
        var round = Vector128.Create(strength > 0 ? 1 << strength - 1 : 0);
        var sixteen = Vector128.Create(16);
        var w = Vector128.Create(weight);
        for (int y = 0; y < size; y++, o += stride)
            for (int x = 0; x < size; x += 8, k += 8)
            {
                Vector128<short> p = Simd.Widen8(Simd.Load8(_pred, k)), d = Simd.Widen8(Simd.Load8(s, o + x)) - p;
                for (int half = 0; half < 2; half++)
                {
                    Vector128<int> e = half == 0 ? Vector128.WidenLower(d) : Vector128.WidenUpper(d), v = half == 0 ? Vector128.WidenLower(p) : Vector128.WidenUpper(p);
                    var m = (sixteen - Vector128.Min(e * e * 3 + round >> strength, sixteen)) * w;
                    var sums = _filterSums.AsSpan(k + 4 * half, 4);
                    var counts = _filterCounts.AsSpan(k + 4 * half, 4);
                    (Vector128.Create<int>(counts) + m).CopyTo(counts);
                    (Vector128.Create<int>(sums) + m * v).CopyTo(sums);
                }
            }
    }

    private void Normalize(byte[] d, int o, int stride, int k, int size)
    {
        for (int y = 0; y < size; y++, o += stride)
        {
            var row = d.AsSpan(o, size);
            for (int x = 0; x < row.Length; x++, k++)
            {
                int n = _filterCounts[k];
                row[x] = (byte)((uint)(_filterSums[k] + (n >> 1)) * s_divide[n & 511] >> 19);
            }
        }
    }
}
