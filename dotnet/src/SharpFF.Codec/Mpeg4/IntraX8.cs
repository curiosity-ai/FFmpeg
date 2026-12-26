// Port of libavcodec/intrax8.c and intrax8dsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.Mpeg4;

/// <summary>The spatially predicted intra pictures ("J-frames") of WMV2 and VC-1. Coefficients are stored column-major.</summary>
internal sealed class IntraX8
{
    // indices: [quant < 13][intra / inter][select], [quant < 13][select]
    private static readonly Vlc[] s_ac = Tables(9, 77, 32, Mpeg4Tables.X8Ac), s_dc = Tables(9, 34, 16, Mpeg4Tables.X8Dc),
        s_orientHigh = Tables(7, 12, 2, Mpeg4Tables.X8OrientHigh), s_orientLow = Tables(7, 12, 4, Mpeg4Tables.X8OrientLow);

    // offsets of the edge pixels in _edge, see intrax8dsp.c
    private const int Area1 = 0, Area2 = 8, Area3 = 16, Area4 = 17, Area5 = 25, Area6 = 33;

    private readonly int _mbWidth, _mbHeight;
    private readonly byte[] _prediction, _edge = new byte[42];
    private readonly byte[][] _scan = [new byte[64], new byte[64], new byte[64]];
    private readonly short[] _block = new short[64];
    private readonly Vlc?[] _acVlc = new Vlc?[4], _dcVlc = new Vlc?[3];
    private Vlc? _orientVlc;
    private readonly int[] _dest = new int[3], _stride = new int[3];
    private readonly byte[]?[] _buf = new byte[]?[3];

    private bool _quantMatrix, _loopFilter, _flatDc;
    private int _quant, _dquant, _qsum, _quantDcChroma, _divLuma, _divChroma;
    private int _edges, _predictedDc, _rawOrient, _chromaOrient, _orient, _estRun, _x, _y;

    public IntraX8(int mbWidth, int mbHeight)
    {
        (_mbWidth, _mbHeight) = (mbWidth, mbHeight);
        _prediction = new byte[mbWidth * 4];
        SimpleIdct.TransposeScan(Mpeg4Tables.Wmv1Scan[..64], _scan[0]);
        SimpleIdct.TransposeScan(Mpeg4Tables.Wmv1Scan.Slice(128, 64), _scan[1]);
        SimpleIdct.TransposeScan(Mpeg4Tables.Wmv1Scan.Slice(192, 64), _scan[2]);
    }

    private static Vlc[] Tables(int bits, int codes, int count, ReadOnlySpan<byte> t)
    {
        var r = new Vlc[count];
        var len = new sbyte[codes];
        var sym = new int[codes];
        for (int i = 0; i < count; i++, t = t[(2 * codes)..])
        {
            for (int j = 0; j < codes; j++) (sym[j], len[j]) = (t[2 * j], (sbyte)t[2 * j + 1]);
            r[i] = Vlc.FromLengths(bits, len, sym);
        }
        return r;
    }

    // ---------------------------------------------------------------- entropy decoding

    private Vlc AcVlc(ref BitReader gb, int mode) => _acVlc[mode] ??= s_ac[(_quant < 13 ? 16 : 0) + (mode >> 1) * 8 + (int)gb.Read(3)];

    /// <summary>ac_decode_table: extra bits, mask selecting the run, run and level offsets.</summary>
    private static ReadOnlySpan<byte> AcDecode =>
    [
        3, 255, 16, 0, 3, 255, 24, 0, 2, 255, 4, 1, 3, 255, 8, 1,
        5, 255, 32, 0, 4, 255, 16, 1,
        2, 0, 0, 4, 2, 0, 0, 8, 2, 0, 0, 12, 3, 0, 0, 16, 3, 0, 0, 24,
        2, 0, 1, 3, 3, 0, 1, 7,
        2, 255, 16, 0, 2, 255, 20, 0, 2, 255, 24, 0, 2, 255, 28, 0, 4, 255, 32, 0, 4, 255, 48, 0,
        2, 255, 4, 1, 3, 255, 8, 1, 4, 255, 16, 1,
        2, 0, 0, 4, 3, 0, 0, 8, 4, 0, 0, 16,
        2, 0, 1, 3, 3, 0, 1, 7,
    ];

    private static ReadOnlySpan<byte> CrazyMix =>
    [
        0x22, 0x32, 0x33, 0x53, 0x23, 0x42, 0x43, 0x63, 0x24, 0x52, 0x34, 0x73, 0x25, 0x62, 0x44, 0x83,
        0x26, 0x72, 0x35, 0x54, 0x27, 0x82, 0x45, 0x64, 0x28, 0x92, 0x36, 0x74, 0x29, 0xa2, 0x46, 0x84,
    ];

    /// <summary>x8_get_ac_rlf.</summary>
    private static bool ReadAc(ref BitReader gb, Vlc vlc, out int run, out int level)
    {
        int i = gb.ReadVlc(vlc);
        if (i < 46)
        {
            if (i < 0)
            {
                run = level = 64; // an error for the caller
                return true;
            }
            bool final = i > 22;
            if (final) i -= 23;
            level = 0xE50000 >> (i & 0x1E) & 3;
            run = i & 0x01030F >> (level << 3);
            return final;
        }
        if (i < 73)
        {
            i -= 46;
            var t = AcDecode.Slice(4 * i, 4);
            int e = (int)gb.Read(t[0]), mask = t[1];
            run = t[2] + (e & mask);
            level = t[3] + (e & ~mask);
            return i > 58 - 46;
        }
        if (i < 75)
        {
            int e = CrazyMix[(int)gb.Read(5)];
            run = e >> 4;
            level = e & 15;
            return (i & 1) == 0;
        }
        level = (int)gb.Read(7 - 3 * (i & 1));
        run = (int)gb.Read(6);
        return gb.ReadBit();
    }

    private static ReadOnlySpan<byte> DcIndexOffset => [0, 1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193];

    /// <summary>x8_get_dc_rlf; false for damaged codes.</summary>
    private bool ReadDc(ref BitReader gb, int mode, out int level, out bool final)
    {
        int i = gb.ReadVlc(_dcVlc[mode] ??= s_dc[(_quant < 13 ? 8 : 0) + (int)gb.Read(3)]);
        final = i > 16;
        if (final) i -= 17;
        level = 0;
        if (i <= 0) return i == 0;
        int c = (i + 1) >> 1;
        if (c > 1) c--;
        int e = (int)gb.Read(c);
        i = DcIndexOffset[i] + (e >> 1);
        level = (e & 1) != 0 ? -i : i;
        return true;
    }

    // ---------------------------------------------------------------- prediction

    private static ReadOnlySpan<byte> OrientTable => [0, 8, 4, 10, 11, 2, 6, 9, 1, 3, 5, 7, 4, 0, 8, 11, 10, 3, 5, 2, 6, 9, 1, 7, 8, 0, 4, 10, 11, 1, 7, 2, 6, 9, 3, 5];

    /// <summary>x8_setup_spatial_predictor.</summary>
    private bool SetupPredictor(ref BitReader gb, int plane)
    {
        CollectEdges(_buf[plane], _dest[plane], _stride[plane], out int range, out int sum);
        int quant = _quant;
        if (plane != 0)
        {
            _orient = _chromaOrient;
            quant = _quantDcChroma;
        }
        _flatDc = false;
        if (range < quant || range < 3)
        {
            _orient = 0;
            if (range < 3)
            {
                _flatDc = true;
                _predictedDc = (sum + 9) * 6899 >> 17;
            }
        }
        if (plane != 0) return true;
        if (range < 2 * _quant)
        {
            if ((_edges & 3) == 0) _orient = _orient switch { 1 => 11, 2 => 10, _ => _orient };
            else _orient = 0;
            _rawOrient = 0;
            return true;
        }
        if (_orientVlc is null)
        {
            bool low = _quant < 13;
            _orientVlc = (low ? s_orientLow : s_orientHigh)[(int)gb.Read(low ? 2 : 1)];
        }
        _rawOrient = gb.ReadVlc(_orientVlc);
        if (_rawOrient < 0) return false;
        _orient = OrientTable[12 * _orient + _rawOrient];
        return true;
    }

    private void SetEdges() => _edges = (_x == 0 ? 1 : 0) | (_y == 0 ? 2 : 0) | (_x >= 2 * _mbWidth - 1 ? 4 : 0);

    private void PredictChroma()
    {
        _edges = (_x >> 1 == 0 ? 1 : 0) | (_y >> 1 == 0 ? 2 : 0) | (_x >= 2 * _mbWidth - 1 ? 4 : 0);
        _rawOrient = 0;
        _chromaOrient = (_edges & 3) != 0 ? 4 << (0xCC >> _edges & 1) : (_prediction[2 * _x - 2] & 3) << 2;
    }

    /// <summary>x8_get_prediction.</summary>
    private void Predict()
    {
        SetEdges();
        byte[] t = _prediction;
        int odd = _y & 1, even = odd ^ 1;
        switch (_edges & 3)
        {
            case 1:
                _estRun = t[even] >> 2;
                _orient = 1;
                return;
            case 2:
                _estRun = t[2 * _x - 2] >> 2;
                _orient = 2;
                return;
            case 3:
                _estRun = 16;
                _orient = 0;
                return;
        }
        int b = t[2 * _x + even], a = t[2 * _x - 2 + odd], c = t[2 * _x - 2 + even];
        _estRun = Math.Min(b, a);
        if ((_x & _y) != 0) _estRun = Math.Min(c, _estRun);
        _estRun >>= 2;
        a &= 3;
        b &= 3;
        c &= 3;
        int i = (int)(0xFFEAF4C4u >> (2 * b + 8 * a)) & 3;
        _orient = i != 3 ? i : 0xFFEAD8 >> (2 * c + (_quant > 12 ? 8 : 0)) & 3;
    }

    /// <summary>x8_ac_compensation; the block is column-major.</summary>
    private void Compensate(int direction, int dc)
    {
        Span<short> b = _block.AsSpan(0, 64);
        int T(int x) => x * dc + 0x8000 >> 16;
        switch (direction)
        {
            case 0:
                int t = T(3811);
                b[8] -= (short)t;
                b[1] -= (short)t;
                t = T(487);
                b[16] -= (short)t;
                b[2] -= (short)t;
                t = T(506);
                b[24] -= (short)t;
                b[3] -= (short)t;
                t = T(135);
                b[32] -= (short)t;
                b[4] -= (short)t;
                b[17] += (short)t;
                b[10] += (short)t;
                b[25] += (short)t;
                b[11] += (short)t;
                t = T(173);
                b[40] -= (short)t;
                b[5] -= (short)t;
                t = T(61);
                b[48] -= (short)t;
                b[6] -= (short)t;
                b[41] += (short)t;
                b[13] += (short)t;
                t = T(42);
                b[56] -= (short)t;
                b[7] -= (short)t;
                b[33] += (short)t;
                b[12] += (short)t;
                b[36] += (short)t;
                b[9] += (short)T(1084);
                break;
            case 1:
                b[1] -= (short)T(6269);
                b[3] -= (short)T(708);
                b[5] -= (short)T(172);
                b[7] -= (short)T(73);
                break;
            case 2:
                b[8] -= (short)T(6269);
                b[24] -= (short)T(708);
                b[40] -= (short)T(172);
                b[56] -= (short)T(73);
                break;
        }
    }

    private static ReadOnlySpan<short> QuantTable =>
    [
        256, 256, 256, 256, 256, 256, 259, 262, 265, 269, 272, 275, 278, 282, 285, 288,
        292, 295, 299, 303, 306, 310, 314, 317, 321, 325, 329, 333, 337, 341, 345, 349,
        353, 358, 362, 366, 371, 375, 379, 384, 389, 393, 398, 403, 408, 413, 417, 422,
        428, 433, 438, 443, 448, 454, 459, 465, 470, 476, 482, 488, 493, 499, 505, 511,
    ];

    // ---------------------------------------------------------------- blocks

    /// <summary>x8_decode_intra_mb: one 8x8 block.</summary>
    private bool DecodeBlock(ref BitReader gb, int plane)
    {
        bool chroma = plane != 0;
        var block = _block.AsSpan(0, 64);
        block.Clear();
        if (!ReadDc(ref gb, chroma ? 2 : _estRun != 0 ? 1 : 0, out int dc, out bool final)) return false;
        int n = 0, quantDc = chroma ? _quantDcChroma : _quant, stride = _stride[plane];
        bool zerosOnly = false;
        var dst = _buf[plane].AsSpan(_dest[plane]);
        if (!final)
        {
            bool matrix = _quantMatrix;
            int mode = 1, estRun = 64;
            if (!chroma)
            {
                if (_rawOrient < 3) matrix = false;
                if (_rawOrient > 4) mode = 0;
                else if (_estRun > 1)
                {
                    mode = 2;
                    estRun = _estRun;
                }
                else mode = 3;
            }
            var vlc = AcVlc(ref gb, mode);
            ReadOnlySpan<byte> scan = _scan[0x928548 >> (2 * _orient) & 3].AsSpan(0, 64);
            int pos = 0;
            do
            {
                n++;
                if (n >= estRun) vlc = AcVlc(ref gb, 3);
                final = ReadAc(ref gb, vlc, out int run, out int level);
                pos += run + 1;
                if (pos > 63) return false;
                level = (level + 1) * _dquant + _qsum;
                if (gb.ReadBit()) level = -level;
                if (matrix) level = level * QuantTable[pos] >> 8;
                block[scan[pos] & 63] = (short)level;
            } while (!final);
        }
        else
        {
            if (_flatDc && (uint)(dc + 1) < 3)
            {
                dc += _predictedDc * (chroma ? _divChroma : _divLuma) + (1 << 12) >> 13;
                IdctDsp.FillBlock(dst, stride, 8, 8, MathUtil.ClipUInt8(dc * quantDc + 4 >> 3));
                goto placed;
            }
            zerosOnly = dc == 0;
        }
        block[0] = (short)(dc * quantDc);
        // edges of the picture have no gradient
        if ((uint)(dc + 1) >= 3 && (_edges & 3) != 3)
        {
            int direction = 0x6A017C >> (_orient * 2) & 3;
            if (direction != 3) Compensate(direction, block[0]);
        }
        if (_flatDc) IdctDsp.FillBlock(dst, stride, 8, 8, (byte)_predictedDc);
        else Spatial(_orient, _edge, dst, stride);
        if (!zerosOnly) Wmv2Dsp.Add(block, dst, stride);
        placed:
        if (!chroma) _prediction[_x * 2 + (_y & 1)] = (byte)((n << 2) + (_orient == 4 ? 1 : 0) + (_orient == 8 ? 2 : 0));
        if (_loopFilter)
        {
            if ((_edges & 2) == 0 && !(zerosOnly && (_orient | 4) == 4)) Filter(_buf[plane], _dest[plane], stride, 1, _quant);
            if ((_edges & 1) == 0 && !(zerosOnly && (_orient | 8) == 8)) Filter(_buf[plane], _dest[plane], 1, stride, _quant);
        }
        return true;
    }

    /// <summary>ff_intrax8_decode_picture; returns the 8x8 block position where decoding stopped.</summary>
    public (int X, int Y) DecodePicture(ref BitReader gb, scoped ReadOnlySpan<byte[]> planes, scoped ReadOnlySpan<int> origins, int stride, int uvStride, byte[] qscaleTable,
        int dquant, int quantOffset, bool loopFilter)
    {
        for (int i = 0; i < 3; i++) (_buf[i], _stride[i]) = (planes[i], i == 0 ? stride : uvStride);
        (_dquant, _quant, _qsum, _loopFilter) = (dquant, dquant >> 1, quantOffset, loopFilter);
        _quantMatrix = gb.ReadBit();
        _divLuma = ((1 << 16) + (_quant >> 1)) / _quant;
        _quantDcChroma = _quant < 5 ? _quant : _quant + (_quant + 3 >> 3);
        _divChroma = ((1 << 16) + (_quantDcChroma >> 1)) / _quantDcChroma;
        Array.Clear(_acVlc);
        Array.Clear(_dcVlc);
        _orientVlc = null;
        Run(ref gb, origins, qscaleTable);
        Array.Clear(_buf);
        return (_x, _y);
    }

    private void Run(ref BitReader gb, scoped ReadOnlySpan<int> origins, byte[] qscaleTable)
    {
        _x = 0;
        for (_y = 0; _y < _mbHeight * 2; _y++)
        {
            _dest[0] = origins[0] + _y * _stride[0] * 8;
            _dest[1] = origins[1] + (_y & ~1) * _stride[1] * 4;
            _dest[2] = origins[2] + (_y & ~1) * _stride[2] * 4;
            int mb = (_y >> 1) * (_mbWidth + 1);
            if (gb.BitsLeft < 1) return;
            for (_x = 0; _x < _mbWidth * 2; _x++)
            {
                Predict();
                if (!SetupPredictor(ref gb, 0) || !DecodeBlock(ref gb, 0)) return;
                if ((_x & _y & 1) != 0)
                {
                    PredictChroma();
                    SetupPredictor(ref gb, 1);
                    if (!DecodeBlock(ref gb, 1)) return;
                    SetupPredictor(ref gb, 2);
                    if (!DecodeBlock(ref gb, 2)) return;
                    _dest[1] += 8;
                    _dest[2] += 8;
                    qscaleTable[mb++] = (byte)_quant;
                }
                _dest[0] += 8;
            }
        }
    }

    // ---------------------------------------------------------------- dsp

    /// <summary>x8_setup_spatial_compensation.</summary>
    private void CollectEdges(byte[]? buf, int pos, int stride, out int range, out int sum)
    {
        var dst = _edge.AsSpan(0, 42);
        int edges = _edges;
        if ((edges & 3) == 3)
        {
            sum = 0x80 * (8 + 1 + 8 + 2);
            range = 0;
            dst[..41].Fill(0x80);
            return;
        }
        int min = 256, max = -1;
        sum = 0;
        if ((edges & 1) == 0)
        {
            var s = buf.AsSpan(pos - 2, 7 * stride + 2);
            for (int i = 7, o = 0; i >= 0; i--, o += stride)
            {
                dst[Area1 + i] = s[o];
                byte c = s[o + 1];
                sum += c;
                min = Math.Min(min, c);
                max = Math.Max(max, c);
                dst[Area2 + i] = c;
            }
        }
        if ((edges & 2) == 0)
        {
            var top = buf.AsSpan(pos - stride, (edges & 4) != 0 ? 8 : 16);
            foreach (byte c in top[..8])
            {
                sum += c;
                min = Math.Min(min, c);
                max = Math.Max(max, c);
            }
            top.CopyTo(dst[Area4..]);
            if ((edges & 4) != 0) dst.Slice(Area5, 8).Fill(top[7]);
            buf.AsSpan(pos - 2 * stride, 8).CopyTo(dst[Area6..]);
        }
        if ((edges & 3) != 0)
        {
            int avg = sum + 4 >> 3;
            if ((edges & 1) != 0) dst[..17].Fill((byte)avg);
            else dst.Slice(Area3, 25).Fill((byte)avg);
            sum += avg * 9;
        }
        else sum += dst[Area3] = buf![pos - 1 - stride];
        range = max - min;
        sum += dst[Area5] + dst[Area5 + 1];
    }

    private static ReadOnlySpan<ushort> ZeroWeights =>
    [
        640, 640, 669, 480, 708, 354, 748, 257, 792, 198, 760, 143, 808, 101, 772, 72,
        480, 669, 537, 537, 598, 416, 661, 316, 719, 250, 707, 185, 768, 134, 745, 97,
        354, 708, 416, 598, 488, 488, 564, 388, 634, 317, 642, 241, 716, 179, 706, 132,
        257, 748, 316, 661, 388, 564, 469, 469, 543, 395, 571, 311, 655, 238, 660, 180,
        198, 792, 250, 719, 317, 634, 395, 543, 469, 469, 507, 380, 597, 299, 616, 231,
        161, 855, 206, 788, 266, 710, 340, 623, 411, 548, 455, 455, 548, 366, 576, 288,
        122, 972, 159, 914, 211, 842, 276, 758, 341, 682, 389, 584, 483, 483, 520, 390,
        110, 1172, 144, 1107, 193, 1028, 254, 932, 317, 846, 366, 731, 458, 611, 499, 499,
    ];

    /// <summary>top_sum / left_sum of spatial_compensation_0 for one direction.</summary>
    private static void Weigh(ReadOnlySpan<byte> src, int step, int start, int extra, Span<uint> sums)
    {
        for (int j = 0; j < 8; j++)
        {
            int even = 0, odd = 0, count = j < 5 || extra == 0 ? 8 : j < 7 ? 10 : 12;
            for (int i = 0; i < count; i++)
            {
                int a = src[start + step * i] << 4, p = Math.Abs(i - j);
                if ((p & 1) == 0) even += a >> (p >> 1);
                else odd += a >> (p >> 1);
            }
            sums[j] = (uint)(even + (odd * 181 + 128 >> 8));
        }
    }

    private static void Spatial0(ReadOnlySpan<byte> src, Span<byte> dst, int stride)
    {
        Span<uint> left = stackalloc uint[8], top = stackalloc uint[8];
        Weigh(src, -1, Area2 + 7, 0, left);
        Weigh(src, 1, Area4, 4, top);
        var w = ZeroWeights;
        for (int y = 0; y < 8; y++, w = w[16..])
        {
            var d = dst.Slice(y * stride, 8);
            for (int x = 0; x < 8; x++) d[x] = (byte)(top[x] * w[2 * x] + left[y] * w[2 * x + 1] + 0x8000 >> 16);
        }
    }

    private static void Copy8(ReadOnlySpan<byte> src, int o, Span<byte> d) =>
        BinaryPrimitives.WriteUInt64LittleEndian(d, BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(o, 8)));

    /// <summary>spatial_compensation_*.</summary>
    private static void Spatial(int mode, ReadOnlySpan<byte> src, Span<byte> dst, int stride)
    {
        if (mode == 0)
        {
            Spatial0(src, dst, stride);
            return;
        }
        src = src[..42];
        for (int y = 0; y < 8; y++)
        {
            var d = dst.Slice(y * stride, 8);
            switch (mode)
            {
                case 1:
                    for (int x = 0; x < 8; x++) d[x] = src[Area4 + Math.Min(2 * y + x + 2, 15)];
                    break;
                case 2:
                    Copy8(src, Area4 + 1 + y, d);
                    break;
                case 3:
                    Copy8(src, Area4 + (y + 1 >> 1), d);
                    break;
                case 4:
                    for (int x = 0; x < 8; x++) d[x] = (byte)(src[Area4 + x] + src[Area6 + x] + 1 >> 1);
                    break;
                case 5:
                    for (int x = 0; x < 8; x++) d[x] = 2 * x - y < 0 ? src[Area2 + 9 + 2 * x - y] : src[Area4 + x - (y + 1 >> 1)];
                    break;
                case 6:
                    Copy8(src, Area3 - y, d);
                    break;
                case 7:
                    for (int x = 0; x < 8; x++)
                        d[x] = x - 2 * y > 0 ? (byte)(src[Area3 - 1 + x - 2 * y] + src[Area3 + x - 2 * y] + 1 >> 1) : src[Area2 + 8 - y + (x >> 1)];
                    break;
                case 8:
                    d.Fill((byte)(src[Area1 + 7 - y] + src[Area2 + 7 - y] + 1 >> 1));
                    break;
                case 9:
                    for (int x = 0; x < 8; x++) d[x] = src[Area2 + 6 - Math.Min(x + y, 6)];
                    break;
                case 10:
                    for (int x = 0; x < 8; x++) d[x] = (byte)(src[Area2 + 7 - y] * (8 - x) + src[Area4 + x] * x + 4 >> 3);
                    break;
                default:
                    for (int x = 0; x < 8; x++) d[x] = (byte)(src[Area2 + 7 - y] * y + src[Area4 + x] * (8 - y) + 4 >> 3);
                    break;
            }
        }
    }

    /// <summary>x8_loop_filter: 8 lines across the edge at pos; a steps across it, b along it.</summary>
    private static void Filter(byte[]? buf, int pos, int a, int b, int quant)
    {
        int ql = quant + 10 >> 3;
        var pix = buf.AsSpan(pos - 5 * a, 9 * a + 7 * b + 1);
        for (int i = 0; i < 8; i++)
        {
            var s = pix[(i * b)..];
            int p9 = s[9 * a], p8 = s[8 * a], p7 = s[7 * a], p6 = s[6 * a], p5 = s[5 * a], p4 = s[4 * a], p3 = s[3 * a], p2 = s[2 * a], p1 = s[a], p0 = s[0];
            int t = Near(p1, p2, ql) + Near(p2, p3, ql) + Near(p3, p4, ql) + Near(p4, p5, ql);
            if (t > 0)
            {
                t += Near(p5, p6, ql) + Near(p6, p7, ql) + Near(p7, p8, ql) + Near(p8, p9, ql) + Near(p0, p1, ql);
                if (t >= 6)
                {
                    int min = Math.Min(Math.Min(p1, p3), Math.Min(p5, p8)), max = Math.Max(Math.Max(p1, p3), Math.Max(p5, p8));
                    if (max - min < 2 * quant)
                    {
                        min = Math.Min(min, Math.Min(Math.Min(p2, p4), Math.Min(p6, p7)));
                        max = Math.Max(max, Math.Max(Math.Max(p2, p4), Math.Max(p6, p7)));
                        if (max - min < 2 * quant)
                        {
                            s[3 * a] = (byte)(4 * p2 + 3 * p3 + p7 + 4 >> 3);
                            s[4 * a] = (byte)(3 * p2 + 3 * p4 + 2 * p7 + 4 >> 3);
                            s[5 * a] = (byte)(2 * p2 + 3 * p5 + 3 * p7 + 4 >> 3);
                            s[6 * a] = (byte)(p2 + 3 * p6 + 4 * p7 + 4 >> 3);
                            continue;
                        }
                    }
                }
            }
            int x0 = 2 * p3 - 5 * p4 + 5 * p5 - 2 * p6 + 4 >> 3;
            if (Math.Abs(x0) >= quant) continue;
            int x1 = 2 * p1 - 5 * p2 + 5 * p3 - 2 * p4 + 4 >> 3, x2 = 2 * p5 - 5 * p6 + 5 * p7 - 2 * p8 + 4 >> 3;
            int x = Math.Abs(x0) - Math.Min(Math.Abs(x1), Math.Abs(x2)), m = p4 - p5;
            if (x <= 0 || (m ^ x0) >= 0) continue;
            x = Math.Min(5 * x >> 3, Math.Abs(m) >> 1);
            if (m < 0) x = -x;
            s[4 * a] = (byte)(p4 - x);
            s[5 * a] = (byte)(p5 + x);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Near(int a, int b, int limit) => Math.Abs(a - b) <= limit ? 1 : 0;
}
