// Port of libavcodec/vp8.c: prediction, reconstruction and loop filtering (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.Vpx;

internal sealed partial class Vp8Decoder
{
    private struct FilterStrength
    {
        public byte Level, InnerLimit;
        public bool Inner;
    }

    private const int EmuStride = 32, EmuOrigin = 16; // vector loads start up to two samples early
    private readonly byte[] _emu = new byte[25 * EmuStride];
    private readonly Vp8Mc _mc = new();
    /// <summary>Unfiltered bottom rows of the macroblock row above: 16 luma, 8 U and 8 V samples per macroblock, one spare in front.</summary>
    private byte[] _topBorder = [];
    private FilterStrength[] _filterStrength = [];

    /// <summary>One plane of a picture: the whole buffer, the offset of its first sample and the stride.</summary>
    private struct Plane
    {
        public byte[] Buf;
        public int Origin, Stride;
    }

    private Plane _y, _u, _v;
    private readonly Plane[] _refPlanes = new Plane[12];

    private static Plane GetPlane(Frame f, int p)
    {
        ref var s = ref f.Planes[p];
        return new() { Buf = s.Buffer!.Array, Origin = s.Offset, Stride = s.Stride };
    }

    private void DecodeMacroblocks()
    {
        var f = _cur.Frame;
        (_y, _u, _v) = (GetPlane(f, 0), GetPlane(f, 1), GetPlane(f, 2));
        for (int r = 1; r < 4; r++)
            for (int p = 0; p < 3; p++) _refPlanes[r * 3 + p] = _keyframe ? default : GetPlane(_ref[r]!.Frame, p);
        Array.Clear(_topNnz);
        if (_keyframe) Simd.Fill(_predTop.AsSpan(), Vp8Pred.Dc);
        if (_vp7) DecodeAllModes();
        else
        {
            // zero row above the picture
            Array.Clear(_mbs, _mbStride, _mbStride);
            Array.Clear(_bmv, _mbStride * 16, _mbStride * 16);
        }
        for (int y = 0; y < _mbHeight; y++)
        {
            if (!DecodeRow(y))
            {
                if (_threaded) ClearFrom(y, _missingX);
                break;
            }
            if (_deblock) FilterRow(y);
            // the loop filter of the next row changes 3 lines, also of the chroma planes
            if (_threaded) _cur.Progress.Report(16 * (y + 1) - 8);
        }
        Array.Clear(_refPlanes);
        Array.Clear(_block); // a truncated picture may leave coefficients behind
        (_y, _u, _v) = (default, default, default);
    }

    private int _missingX;

    /// <summary>
    /// C leaves the rest of a truncated picture as it is in the frame buffer: zero in a new one, anything in a recycled one. Without
    /// threads the port does the same. With threads it depends on timing which buffer is recycled, so the rest is zero then.
    /// </summary>
    private void ClearFrom(int mbY, int mbX)
    {
        for (int p = 0; p < 3; p++)
        {
            ref readonly var d = ref (p == 0 ? ref _y : ref p == 1 ? ref _u : ref _v);
            int size = p == 0 ? 16 : 8, width = size * _mbWidth;
            for (int y = size * mbY; y < size * _mbHeight; y++)
            {
                int x = y < size * (mbY + 1) ? size * mbX : 0;
                d.Buf.AsSpan(d.Origin + y * d.Stride + x, width - x).Clear();
            }
        }
    }

    /// <summary>decode_mb_row_no_filter; false at the end of the data, <see cref="_missingX"/> is the first missing macroblock then.</summary>
    private bool DecodeRow(int mbY)
    {
        _missingX = 0;
        if (_c.IsEnd()) return false;
        int cur = RowIndex(mbY), top = _vp7 ? cur - _mbStride : RowIndex(mbY + 1);
        ref var part = ref _partitions[mbY & (_numPartitions - 1)];
        if (!_vp7) Simd.Fill(_predLeft.AsSpan(), Vp8Pred.Dc);
        if (!_vp7 || mbY == 0) Array.Clear(_leftNnz);
        SetMvRowBounds(mbY);
        int dy = _y.Origin + 16 * mbY * _y.Stride, du = _u.Origin + 8 * mbY * _u.Stride, dv = _v.Origin + 8 * mbY * _v.Stride;
        for (int x = 0; x < _mbWidth; x++, cur++, top++, dy += 16, du += 8, dv += 8)
        {
            _missingX = x;
            if (_c.IsEnd()) return false;
            ref var mb = ref _mbs[cur];
            if (!_vp7) DecodeMbMode(ref mb, cur, top, x, mbY, mbY * _mbWidth + x);
            var topNnz = _topNnz.AsSpan(x * 9, 9);
            if (mb.Skip == 0)
            {
                if (part.IsEnd()) return false;
                DecodeMbCoeffs(ref part, ref mb, topNnz);
            }
            if (mb.Mode <= ModeI4x4) IntraPredict(ref mb, cur, dy, du, dv, x, mbY);
            else InterPredict(ref mb, cur, dy, du, dv, x, mbY);
            if (mb.Skip == 0) IdctMb(mb.Mode, dy, du, dv);
            else
            {
                // the context of the second order block survives when this macroblock could not have one
                int n = mb.Mode != ModeI4x4 && mb.Mode != MvModeSplit ? 9 : 8;
                _leftNnz.AsSpan(0, n).Clear();
                topNnz[..n].Clear();
            }
            if (_deblock) SetFilterLevel(ref mb, ref _filterStrength[x]);
            _mvMinX -= 64;
            _mvMaxX -= 64;
        }
        return true;
    }

    /// <summary>xchg_mb_border: swaps the unfiltered samples above the macroblock in (and out again).</summary>
    private void SwapBorder(int dy, int du, int dv, int mbX, bool restore)
    {
        var tb = _topBorder.AsSpan(mbX * 32, 96); // left, own and right neighbour
        int y = dy - _y.Stride;
        if (mbX > 0) Swap8(tb[8..], _y.Buf, y - 8, restore);
        Swap8(tb[32..], _y.Buf, y, restore);
        Swap8(tb[40..], _y.Buf, y + 8, true);
        if (mbX < _mbWidth - 1) Swap8(tb[64..], _y.Buf, y + 16, true);
        if (_filterSimple) return;
        int u = du - _u.Stride, v = dv - _v.Stride;
        if (mbX > 0)
        {
            Swap8(tb[16..], _u.Buf, u - 8, restore);
            Swap8(tb[24..], _v.Buf, v - 8, restore);
        }
        Swap8(tb[48..], _u.Buf, u, true);
        Swap8(tb[56..], _v.Buf, v, true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Swap8(Span<byte> border, byte[] b, int o, bool swap)
    {
        var s = new Span<byte>(b, o, 8);
        ulong t = BinaryPrimitives.ReadUInt64LittleEndian(border);
        if (swap) BinaryPrimitives.WriteUInt64LittleEndian(border, BinaryPrimitives.ReadUInt64LittleEndian(s));
        BinaryPrimitives.WriteUInt64LittleEndian(s, t);
    }

    private void IntraPredict(ref Macroblock mb, int cur, int dy, int du, int dv, int mbX, int mbY)
    {
        bool swap = mbY > 0 && _deblock;
        if (swap) SwapBorder(dy, du, dv, mbX, true);
        if (mb.Mode < ModeI4x4) Vp8Pred.PredBlock(_y.Buf, dy, _y.Stride, 16, mb.Mode, mbX > 0, mbY > 0, _vp7);
        else Intra4x4(ref mb, cur, dy, mbX, mbY);
        Vp8Pred.PredBlock(_u.Buf, du, _u.Stride, 8, mb.ChromaPredMode, mbX > 0, mbY > 0, _vp7);
        Vp8Pred.PredBlock(_v.Buf, dv, _v.Stride, 8, mb.ChromaPredMode, mbX > 0, mbY > 0, _vp7);
        if (swap) SwapBorder(dy, du, dv, mbX, false);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Read4(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(b, o, 4));

    private void Intra4x4(ref Macroblock mb, int cur, int o, int mbX, int mbY)
    {
        byte[] b = _y.Buf;
        int stride = _y.Stride;
        uint lo = _vp7 ? 128u : 127u, hi = _vp7 ? 128u : 129u, lo4 = lo * 0x01010101;
        var modes = _i4x4.AsSpan(cur * 16, 16);
        // the right column always uses the samples below the macroblock above right
        uint trRight = mbY == 0 ? lo4 : mbX == _mbWidth - 1 ? b[o - stride + 15] * 0x01010101u : Read4(b, o - stride + 16);
        bool skip = mb.Skip != 0;
        for (int y = 0; y < 4; y++, o += 4 * stride)
        {
            uint top = mbY + y == 0 ? lo4 : Read4(b, o - stride);
            uint lt = mbY + y == 0 ? lo : mbX == 0 ? hi : b[o - stride - 1];
            uint left = mbX == 0 ? hi * 0x01010101 : (uint)(b[o - 1] | b[o + stride - 1] << 8 | b[o + 2 * stride - 1] << 16 | b[o + 3 * stride - 1] << 24);
            for (int x = 0; x < 4; x++)
            {
                int p = o + 4 * x;
                uint tr = x == 3 ? trRight : mbY + y == 0 ? lo4 : Read4(b, p + 4 - stride);
                Vp8Pred.Pred4x4(b, p, stride, modes[y * 4 + x], top, tr, left, lt);
                int n = y * 4 + x;
                if (!skip && _nnz[n] != 0) IdctBlock(b, p, stride, n);
                if (x == 3) break;
                lt = top >> 24;
                top = tr;
                left = (uint)(b[p + 3] | b[p + stride + 3] << 8 | b[p + 2 * stride + 3] << 16 | b[p + 3 * stride + 3] << 24);
            }
        }
    }

    /// <summary>idct_add or idct_dc_add of one block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void IdctBlock(byte[] b, int o, int stride, int n)
    {
        if (_nnz[n] == 1)
        {
            ref short dc = ref _block[n * 16];
            int v = _vp7 ? Vp8Dsp.Vp7Dc(dc) : (dc + 4) >> 3;
            dc = 0;
            Vp8Dsp.DcAdd(b, o, stride, v);
        }
        else if (_vp7) Vp8Dsp.IdctAddVp7(b, o, stride, _block, n * 16);
        else Vp8Dsp.IdctAdd(b, o, stride, _block, n * 16);
    }

    private void IdctMb(int mode, int dy, int du, int dv)
    {
        const uint dcOnly = 0x01010101;
        ReadOnlySpan<byte> nnz = _nnz;
        if (mode != ModeI4x4)
            for (int n = 0; n < 16; n += 4, dy += 4 * _y.Stride)
            {
                uint four = BinaryPrimitives.ReadUInt32LittleEndian(nnz.Slice(n));
                if (four == 0) continue;
                if ((four & ~dcOnly) == 0 && !_vp7) Vp8Dsp.DcAdd4(_y.Buf.AsSpan(dy), _y.Stride, _block.AsSpan(n * 16, 64));
                else
                {
                    IdctPair(_y.Buf, dy, _y.Stride, n);
                    IdctPair(_y.Buf, dy + 8, _y.Stride, n + 2);
                }
            }
        if (BinaryPrimitives.ReadUInt64LittleEndian(nnz.Slice(16)) == 0) return;
        IdctPair(_u.Buf, du, _u.Stride, 16);
        IdctPair(_u.Buf, du + 4 * _u.Stride, _u.Stride, 18);
        IdctPair(_v.Buf, dv, _v.Stride, 20);
        IdctPair(_v.Buf, dv + 4 * _v.Stride, _v.Stride, 22);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void IdctPair(byte[] b, int o, int stride, int n)
    {
        int a = _nnz[n], c = _nnz[n + 1];
        if ((a | c) == 0) return;
        if ((a | c) == 1 && !_vp7) Vp8Dsp.DcAdd2(b.AsSpan(o), stride, _block.AsSpan(n * 16, 32));
        else if (a != 0 && c != 0 && !_vp7) Vp8Dsp.IdctAdd2(b, o, stride, _block, n * 16);
        else
        {
            if (a != 0) IdctBlock(b, o, stride, n);
            if (c != 0) IdctBlock(b, o + 4, stride, n + 1);
        }
    }

    // samples needed left (= filter index) and right of a block for each eighth position
    private static ReadOnlySpan<byte> SubpelLeft => [0, 1, 2, 1, 2, 1, 2, 1];
    private static ReadOnlySpan<byte> SubpelRight => [0, 2, 3, 2, 3, 2, 3, 2];

    /// <summary>vp8_mc_luma / vp8_mc_chroma for one plane; <paramref name="mx"/> and <paramref name="my"/> are eighth sample fractions.</summary>
    private void McPlane(in Plane dst, int d, in Plane src, int x, int y, int w, int h, int width, int height, int mx, int my)
    {
        byte[] buf = src.Buf;
        int o = src.Origin + y * src.Stride + x, stride = src.Stride;
        int l = SubpelLeft[mx & 7], t = SubpelLeft[my & 7], r = SubpelRight[mx & 7], b = SubpelRight[my & 7];
        // C has no edge emulation for zero vectors, which always point into the picture
        // and the four tap filters here load two samples to the left like the six tap ones, which the buffer does not have before its first line
        if (x < (l + 1 & 2) || x >= width - w - r || y < t || y >= height - h - b)
        {
            if ((mx | my) != 0 || x < 0 || y < 0 || x > width - w || y > height - h)
            {
                EmulatedEdge.Copy(_emu, EmuOrigin, EmuStride, buf, src.Origin, stride, w + l + r, h + t + b, x - l, y - t, width, height, 1);
                (buf, o, stride) = (_emu, EmuOrigin + l + t * EmuStride, EmuStride);
            }
        }
        if (_profile == 0) _mc.Epel(dst.Buf, d, dst.Stride, buf, o, stride, w, h, mx, my);
        else _mc.Bilinear(dst.Buf, d, dst.Stride, buf, o, stride, w, h, mx, my);
    }

    private void AwaitReference(int r, int lines) => _ref[r]!.Progress.Await(Math.Clamp(lines, 1, 16 * _mbHeight));

    private void McLuma(int d, int r, int mv, int x, int y, int w, int h)
    {
        int mx = (short)mv, my = mv >> 16;
        if (_threaded) AwaitReference(r, y + (my >> 2) + h + 5);
        McPlane(_y, d, _refPlanes[r * 3], x + (mx >> 2), y + (my >> 2), w, h, 16 * _mbWidth, 16 * _mbHeight, mx * 2 & 7, my * 2 & 7);
    }

    private void McChroma(int du, int dv, int r, int mx, int my, int x, int y, int w, int h)
    {
        if (_profile == 3)
        {
            mx &= ~7;
            my &= ~7;
        }
        x += mx >> 3;
        y += my >> 3;
        if (_threaded) AwaitReference(r, 2 * (y + h + 5));
        McPlane(_u, du, _refPlanes[r * 3 + 1], x, y, w, h, 8 * _mbWidth, 8 * _mbHeight, mx & 7, my & 7);
        McPlane(_v, dv, _refPlanes[r * 3 + 2], x, y, w, h, 8 * _mbWidth, 8 * _mbHeight, mx & 7, my & 7);
    }

    private void McPart(int dy, int du, int dv, int r, int x, int y, int bx, int by, int w, int h, int mv)
    {
        McLuma(dy + by * _y.Stride + bx, r, mv, x + bx, y + by, w, h);
        int o = (by >> 1) * _u.Stride + (bx >> 1);
        McChroma(du + o, dv + o, r, (short)mv, mv >> 16, (x + bx) >> 1, (y + by) >> 1, w >> 1, h >> 1);
    }

    private void InterPredict(ref Macroblock mb, int cur, int dy, int du, int dv, int mbX, int mbY)
    {
        int x = mbX << 4, y = mbY << 4, r = mb.RefFrame;
        ReadOnlySpan<int> bmv = _bmv.AsSpan(cur * 16, 16);
        switch (mb.Partitioning)
        {
            case SplitNone: McPart(dy, du, dv, r, x, y, 0, 0, 16, 16, mb.Mv); break;
            case Split16x8:
                McPart(dy, du, dv, r, x, y, 0, 0, 16, 8, bmv[0]);
                McPart(dy, du, dv, r, x, y, 0, 8, 16, 8, bmv[1]);
                break;
            case Split8x16:
                McPart(dy, du, dv, r, x, y, 0, 0, 8, 16, bmv[0]);
                McPart(dy, du, dv, r, x, y, 8, 0, 8, 16, bmv[1]);
                break;
            case Split8x8:
                for (int i = 0; i < 4; i++) McPart(dy, du, dv, r, x, y, (i & 1) * 8, (i >> 1) * 8, 8, 8, bmv[i]);
                break;
            default:
                for (int i = 0; i < 16; i++) McLuma(dy + (i >> 2) * 4 * _y.Stride + (i & 3) * 4, r, bmv[i], x + (i & 3) * 4, y + (i >> 2) * 4, 4, 4);
                for (int i = 0; i < 4; i++)
                {
                    int bx = i & 1, by = i >> 1, k = by * 8 + bx * 2;
                    int a = bmv[k], b = bmv[k + 1], c = bmv[k + 4], d = bmv[k + 5];
                    // the sums wrap to 16 bits in C
                    int mx = (short)((short)a + (short)b + (short)c + (short)d), my = (short)((a >> 16) + (b >> 16) + (c >> 16) + (d >> 16));
                    mx = (mx + 2 + (mx >> 31)) >> 2;
                    my = (my + 2 + (my >> 31)) >> 2;
                    int o = by * 4 * _u.Stride + bx * 4;
                    McChroma(du + o, dv + o, r, mx, my, (x >> 1) + bx * 4, (y >> 1) + by * 4, 4, 4);
                }
                break;
        }
    }

    /// <summary>filter_level_for_mb.</summary>
    private void SetFilterLevel(ref Macroblock mb, ref FilterStrength f)
    {
        int level = _filterLevel;
        if (_segEnabled) level = _segFilter[mb.Segment] + (_segAbsolute ? 0 : level);
        if (_lfDeltaEnabled) level += _lfDeltaRef[mb.RefFrame] + _lfDeltaMode[mb.Mode & 7];
        level = MathUtil.ClipUIntP2(level, 6);
        int interior = level;
        if (_filterSharpness != 0) interior = Math.Min(interior >> ((_filterSharpness + 3) >> 2), 9 - _filterSharpness);
        f.Level = (byte)level;
        f.InnerLimit = (byte)Math.Max(interior, 1);
        f.Inner = _vp7 || mb.Skip == 0 || mb.Mode is ModeI4x4 or MvModeSplit;
    }

    private void FilterRow(int mbY)
    {
        int dy = _y.Origin + 16 * mbY * _y.Stride, du = _u.Origin + 8 * mbY * _u.Stride, dv = _v.Origin + 8 * mbY * _v.Stride;
        for (int x = 0; x < _mbWidth; x++, dy += 16, du += 8, dv += 8)
        {
            var border = _topBorder.AsSpan((x + 1) * 32, 32);
            _y.Buf.AsSpan(dy + 15 * _y.Stride, 16).CopyTo(border);
            if (_filterSimple)
            {
                FilterSimple(_filterStrength[x], dy, x, mbY);
                continue;
            }
            _u.Buf.AsSpan(du + 7 * _u.Stride, 8).CopyTo(border[16..]);
            _v.Buf.AsSpan(dv + 7 * _v.Stride, 8).CopyTo(border[24..]);
            FilterMb(_filterStrength[x], dy, du, dv, x, mbY);
        }
    }

    private void FilterMb(FilterStrength f, int dy, int du, int dv, int mbX, int mbY)
    {
        int level = f.Level, inner = f.InnerLimit;
        if (level == 0) return;
        bool vp7 = _vp7;
        int s = _y.Stride, us = _u.Stride, bedgeY, bedgeUv, mbedge;
        byte[] y = _y.Buf, u = _u.Buf, v = _v.Buf;
        if (vp7) (bedgeY, bedgeUv, mbedge) = (level, level * 2, level + 2);
        else (bedgeY, bedgeUv, mbedge) = (level * 2 + inner, level * 2 + inner, level * 2 + inner + 4);
        int hev = _keyframe ? (level >= 40 ? 2 : level >= 15 ? 1 : 0) : level >= 40 ? 3 : level >= 20 ? 2 : level >= 15 ? 1 : 0;
        if (mbX > 0)
        {
            Vp8LoopFilter.H16(y, dy, s, mbedge, inner, hev, false, vp7);
            Vp8LoopFilter.H8Uv(u, v, du, dv, us, mbedge, inner, hev, false, vp7);
        }
        if (!vp7 && f.Inner) InnerVerticalEdges(y, u, v, dy, du, dv, bedgeY, bedgeUv, inner, hev);
        if (mbY > 0)
        {
            Vp8LoopFilter.V16(y, dy, s, mbedge, inner, hev, false, vp7);
            Vp8LoopFilter.V8Uv(u, v, du, dv, us, mbedge, inner, hev, false, vp7);
        }
        if (f.Inner)
        {
            for (int i = 4; i < 16; i += 4) Vp8LoopFilter.V16(y, dy + i * s, s, bedgeY, inner, hev, true, vp7);
            Vp8LoopFilter.V8Uv(u, v, du + 4 * us, dv + 4 * us, us, bedgeUv, inner, hev, true, vp7);
            if (vp7) InnerVerticalEdges(y, u, v, dy, du, dv, bedgeY, bedgeUv, inner, hev);
        }
    }

    private void InnerVerticalEdges(byte[] y, byte[] u, byte[] v, int dy, int du, int dv, int bedgeY, int bedgeUv, int inner, int hev)
    {
        int s = _y.Stride;
        for (int i = 4; i < 16; i += 4) Vp8LoopFilter.H16(y, dy + i, s, bedgeY, inner, hev, true, _vp7);
        Vp8LoopFilter.H8Uv(u, v, du + 4, dv + 4, _u.Stride, bedgeUv, inner, hev, true, _vp7);
    }

    private void FilterSimple(FilterStrength f, int o, int mbX, int mbY)
    {
        if (f.Level == 0) return;
        int s = _y.Stride, bedge = 2 * f.Level + f.InnerLimit, mbedge = bedge + 4;
        byte[] y = _y.Buf;
        if (mbX > 0) Vp8LoopFilter.SimpleH(y, o, s, mbedge, _vp7);
        if (f.Inner)
            for (int i = 4; i < 16; i += 4) Vp8LoopFilter.SimpleH(y, o + i, s, bedge, _vp7);
        if (mbY > 0) Vp8LoopFilter.SimpleV(y, o, s, mbedge, _vp7);
        if (f.Inner)
            for (int i = 4; i < 16; i += 4) Vp8LoopFilter.SimpleV(y, o + i * s, s, bedge, _vp7);
    }
}
