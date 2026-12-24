// Port of libswscale/bayer_template.c and the bayer wrappers of libswscale/swscale_unscaled.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Util;
using static FFmpeg.Util.PixelFormat;

namespace FFmpeg.SwScale;

/// <summary>Bilinear demosaicing to rgb24, rgb48 or yuv420p, two rows at a time.</summary>
internal sealed class Bayer
{
    private const int Pad = 32; // samples before each line, the lines have the same room behind them

    /// <summary>One output row before packing: the colour of its non-green sites, green, and the third colour.</summary>
    private sealed class Lines(int n)
    {
        public readonly ushort[] R = new ushort[n], G = new ushort[n], B = new ushort[n];
    }

    private readonly int _w, _h, _shift;
    private readonly bool _wide, _be, _greenFirst, _redFirst, _rgb48;
    private readonly Rgb2Yuv? _yuv;
    private readonly ushort[][] _src; // rows y-1, y, y+1, y+2
    private readonly Lines _l0, _l1;

    public Bayer(FmtInfo s, FmtInfo d, int w, int h, Rgb2Yuv m)
    {
        if (h < 2) throw FFmpegException.InvalidArgument("sws: bayer images need at least two rows");
        (_w, _h, _be) = (w, h, s.BE);
        _wide = s.Desc.Comp[0].Step == 2;
        _greenFirst = s.Fmt is Bayer_gbrg8 or Bayer_gbrg16le or Bayer_gbrg16be or Bayer_grbg8 or Bayer_grbg16le or Bayer_grbg16be;
        _redFirst = s.Fmt is Bayer_rggb8 or Bayer_rggb16le or Bayer_rggb16be or Bayer_grbg8 or Bayer_grbg16le or Bayer_grbg16be;
        _rgb48 = d.Fmt == Rgb48le;
        _yuv = d.Fmt == Yuv420p ? m : null;
        _shift = _wide && !_rgb48 ? 8 : 0;
        int n = w + 2 * Pad + 32;
        _src = [new ushort[n], new ushort[n], new ushort[n], new ushort[n]];
        _l0 = new Lines(n);
        _l1 = new Lines(n);
    }

    private void Load(Frame f, int y, ushort[] d)
    {
        var s = f.Data(0)[(y * f.Stride(0))..];
        var t = d.AsSpan(Pad);
        if (!_wide) Pixels.Widen(s, t, _w);
        else
        {
            int i = 0;
            if (Avx2.IsSupported)
                for (; i <= _w - 16; i += 16)
                {
                    var v = Vector256.Create(s.Slice(2 * i, 32));
                    (_be ? Avx2.Shuffle(v, Pixels.Swap16Mask256) : v).AsUInt16().CopyTo(t.Slice(i));
                }
            for (; i < _w; i++) t[i] = _be ? BinaryPrimitives.ReadUInt16BigEndian(s[(2 * i)..]) : BinaryPrimitives.ReadUInt16LittleEndian(s[(2 * i)..]);
        }
        if ((_w & 1) != 0) t[_w] = _w > 1 ? t[_w - 2] : t[0]; // C reads the padding here
    }

    public void Run(Frame src, Frame dst)
    {
        int h = _h;
        CopyPair(src, dst, 0, 1);
        Load(src, 1, _src[0]);
        Load(src, 2 < h ? 2 : 1, _src[1]);
        int i;
        for (i = 2; i < h - 2; i += 2)
        {
            Load(src, i + 1, _src[2]);
            Load(src, i + 2, _src[3]);
            Interpolate(_src[0], _src[1], _src[2], _l0, false);
            Interpolate(_src[1], _src[2], _src[3], _l1, true);
            Edges(_src[1], _src[2]);
            Emit(dst, i, i + 1, i >> 1);
            (_src[0], _src[1], _src[2], _src[3]) = (_src[2], _src[3], _src[0], _src[1]);
        }
        if (i + 1 == h) CopyPair(src, dst, h - 1, h - 2); // odd height: the last pair is taken upside down
        else if (i < h) CopyPair(src, dst, i, i + 1);
    }

    private void CopyPair(Frame src, Frame dst, int a, int b)
    {
        Load(src, a, _src[0]);
        Load(src, b, _src[1]);
        Copy(_src[0], _src[1], 0, _w);
        Emit(dst, a, b, a >> 1);
    }

    private void Edges(ushort[] s0, ushort[] s1)
    {
        Copy(s0, s1, 0, 2);
        if (_w > 2) Copy(s0, s1, (_w - 1) & ~1, _w);
    }

    /// <summary>BAYER_TO_RGB24_COPY / BAYER_TO_RGB48_COPY: every 2x2 block gets one red and one blue value.</summary>
    private void Copy(ushort[] s0, ushort[] s1, int from, int to)
    {
        int sh = _shift;
        for (int x = from; x < to; x += 2)
        {
            int p = x + Pad;
            uint a = s0[p], b = s0[p + 1], c = s1[p], d = s1[p + 1];
            uint first, last;
            if (_greenFirst)
            {
                (first, last) = (b, c);
                _l0.G[p] = (ushort)(a >> sh);
                _l1.G[p + 1] = (ushort)(d >> sh);
                _l0.G[p + 1] = _l1.G[p] = (ushort)((a + d) >> (1 + sh));
            }
            else
            {
                (first, last) = (a, d);
                _l0.G[p + 1] = (ushort)(b >> sh);
                _l1.G[p] = (ushort)(c >> sh);
                _l0.G[p] = _l1.G[p + 1] = (ushort)((b + c) >> (1 + sh));
            }
            // the first row holds blue unless the pattern starts with red
            var (r, bl) = _redFirst ? (first, last) : (last, first);
            _l0.R[p] = _l0.R[p + 1] = _l1.R[p] = _l1.R[p + 1] = (ushort)(r >> sh);
            _l0.B[p] = _l0.B[p + 1] = _l1.B[p] = _l1.B[p + 1] = (ushort)(bl >> sh);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Avg(Vector256<ushort> a, Vector256<ushort> b) => (a & b) + ((a ^ b) >>> 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Avg4(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> c, Vector256<ushort> d)
    {
        var three = Vector256.Create((ushort)3);
        return (a >>> 2) + (b >>> 2) + (c >>> 2) + (d >>> 2) + (((a & three) + (b & three) + (c & three) + (d & three)) >>> 2);
    }

    /// <summary>BAYER_TO_RGB24_INTERPOLATE / BAYER_TO_RGB48_INTERPOLATE for one row.</summary>
    private void Interpolate(ushort[] up, ushort[] cur, ushort[] down, Lines o, bool second)
    {
        bool redRow = _redFirst != second, greenEven = _greenFirst != second;
        var (own, other) = redRow ? (o.R, o.B) : (o.B, o.R);
        int x = Pad + 2, end = Pad + _w - 2, sh = _shift;
        if (Avx2.IsSupported)
        {
            var green = Vector256.Create(greenEven ? 0x0000ffff : unchecked((int)0xffff0000)).AsUInt16();
            for (; x < end; x += 16)
            {
                var c = Vector256.Create(cur.AsSpan(x, 16));
                var l = Vector256.Create(cur.AsSpan(x - 1, 16));
                var r = Vector256.Create(cur.AsSpan(x + 1, 16));
                var u = Vector256.Create(up.AsSpan(x, 16));
                var d = Vector256.Create(down.AsSpan(x, 16));
                var horiz = Avg(l, r);
                var vert = Avg(u, d);
                var cross = Avg4(l, r, u, d);
                var diag = Avg4(Vector256.Create(up.AsSpan(x - 1, 16)), Vector256.Create(up.AsSpan(x + 1, 16)),
                    Vector256.Create(down.AsSpan(x - 1, 16)), Vector256.Create(down.AsSpan(x + 1, 16)));
                var vo = Avx2.BlendVariable(c, horiz, green);
                var vg = Avx2.BlendVariable(cross, c, green);
                var vt = Avx2.BlendVariable(diag, vert, green);
                if (sh != 0) (vo, vg, vt) = (vo >>> 8, vg >>> 8, vt >>> 8);
                vo.CopyTo(own.AsSpan(x));
                vg.CopyTo(o.G.AsSpan(x));
                vt.CopyTo(other.AsSpan(x));
            }
            return;
        }
        for (; x < end; x++)
        {
            uint c = cur[x], l = cur[x - 1], r = cur[x + 1], u = up[x], d = down[x];
            if (((x & 1) == 0) == greenEven)
            {
                own[x] = (ushort)((l + r) >> (1 + sh));
                o.G[x] = (ushort)(c >> sh);
                other[x] = (ushort)((u + d) >> (1 + sh));
            }
            else
            {
                own[x] = (ushort)(c >> sh);
                o.G[x] = (ushort)((l + r + u + d) >> (2 + sh));
                other[x] = (ushort)(((uint)up[x - 1] + up[x + 1] + down[x - 1] + down[x + 1]) >> (2 + sh));
            }
        }
    }

    private void Emit(Frame dst, int y0, int y1, int cy)
    {
        if (_yuv is not null) { EmitYuv(dst, y0, y1, cy); return; }
        EmitRgb(_l0, dst.Row(0, y0, (_rgb48 ? 6 : 3) * _w));
        EmitRgb(_l1, dst.Row(0, y1, (_rgb48 ? 6 : 3) * _w));
    }

    private void EmitRgb(Lines l, Span<byte> d)
    {
        var r = l.R.AsSpan(Pad, _w);
        var g = l.G.AsSpan(Pad, _w);
        var b = l.B.AsSpan(Pad, _w);
        int i = 0;
        if (_rgb48)
        {
            if (Avx2.IsSupported) i = Pixels.Store48(r, g, b, d, false);
            for (; i < r.Length; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(d[(6 * i)..], r[i]);
                BinaryPrimitives.WriteUInt16LittleEndian(d[(6 * i + 2)..], g[i]);
                BinaryPrimitives.WriteUInt16LittleEndian(d[(6 * i + 4)..], b[i]);
            }
            return;
        }
        if (Avx2.IsSupported)
            for (; i <= _w - 16; i += 16)
                Rgb8Kernel.Store24(d.Slice(3 * i), Narrow(r.Slice(i, 16)), Narrow(g.Slice(i, 16)), Narrow(b.Slice(i, 16)), true);
        for (; i < _w; i++) (d[3 * i], d[3 * i + 1], d[3 * i + 2]) = ((byte)r[i], (byte)g[i], (byte)b[i]);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<byte> Narrow(ReadOnlySpan<ushort> s) =>
            Sse2.PackUnsignedSaturate(Vector128.Create(s).AsInt16(), Vector128.Create(s[8..]).AsInt16());
    }

    /// <summary>
    /// rgb24toyv12_2x2: C passes the R,G,B block to a function that expects B,G,R and swaps the chroma planes, so luma uses
    /// the blue weight for red and the red weight for blue.
    /// </summary>
    private void EmitYuv(Frame dst, int y0, int y1, int cy)
    {
        var m = _yuv!;
        int cw = (_w + 1) >> 1;
        Luma(m, _l0, dst.Row(0, y0, _w));
        Luma(m, _l1, dst.Row(0, y1, _w));
        var ud = dst.Row(1, cy, cw);
        var vd = dst.Row(2, cy, cw);
        int n = 2 * cw;
        ReadOnlySpan<ushort> r0 = _l0.R.AsSpan(Pad, n), r1 = _l1.R.AsSpan(Pad, n), g0 = _l0.G.AsSpan(Pad, n), g1 = _l1.G.AsSpan(Pad, n),
            b0 = _l0.B.AsSpan(Pad, n), b1 = _l1.B.AsSpan(Pad, n);
        int i = 0;
        if (Avx2.IsSupported)
        {
            var bias = Vector256.Create(128);
            for (; i <= cw - 8; i += 8)
            {
                var one = Vector256.Create((short)1);
                var r = Avx2.MultiplyAddAdjacent((Vector256.Create(r0.Slice(2 * i, 16)) + Vector256.Create(r1.Slice(2 * i, 16))).AsInt16(), one) >>> 2;
                var g = Avx2.MultiplyAddAdjacent((Vector256.Create(g0.Slice(2 * i, 16)) + Vector256.Create(g1.Slice(2 * i, 16))).AsInt16(), one) >>> 2;
                var b = Avx2.MultiplyAddAdjacent((Vector256.Create(b0.Slice(2 * i, 16)) + Vector256.Create(b1.Slice(2 * i, 16))).AsInt16(), one) >>> 2;
                Bytes(((b * m.RU + g * m.GU + r * m.BU) >> 15) + bias).CopyTo(vd.Slice(i));
                Bytes(((b * m.RV + g * m.GV + r * m.BV) >> 15) + bias).CopyTo(ud.Slice(i));
            }
        }
        for (; i < cw; i++)
        {
            int k = 2 * i;
            int r = (r0[k] + r0[k + 1] + r1[k] + r1[k + 1]) >> 2, g = (g0[k] + g0[k + 1] + g1[k] + g1[k + 1]) >> 2, b = (b0[k] + b0[k + 1] + b1[k] + b1[k + 1]) >> 2;
            vd[i] = (byte)(((m.RU * b + m.GU * g + m.BU * r) >> 15) + 128);
            ud[i] = (byte)(((m.RV * b + m.GV * g + m.BV * r) >> 15) + 128);
        }

        static void Luma(Rgb2Yuv m, Lines l, Span<byte> d)
        {
            int w = d.Length, i = 0;
            ReadOnlySpan<ushort> r = l.R.AsSpan(Pad, w), g = l.G.AsSpan(Pad, w), b = l.B.AsSpan(Pad, w);
            if (Avx2.IsSupported)
            {
                var bias = Vector256.Create(16);
                for (; i <= w - 8; i += 8)
                {
                    var y = Avx2.ConvertToVector256Int32(Vector128.Create(r.Slice(i, 8))) * m.BY + Avx2.ConvertToVector256Int32(Vector128.Create(g.Slice(i, 8))) * m.GY +
                        Avx2.ConvertToVector256Int32(Vector128.Create(b.Slice(i, 8))) * m.RY;
                    Bytes((y >> 15) + bias).CopyTo(d.Slice(i));
                }
            }
            for (; i < w; i++) d[i] = (byte)(((m.BY * r[i] + m.GY * g[i] + m.RY * b[i]) >> 15) + 16);
        }

        // the low byte of every element, without saturation
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector64<byte> Bytes(Vector256<int> v)
        {
            v &= Vector256.Create(0xff);
            var p = Sse2.PackSignedSaturate(v.GetLower(), v.GetUpper());
            return Sse2.PackUnsignedSaturate(p, p).GetLower();
        }
    }
}
