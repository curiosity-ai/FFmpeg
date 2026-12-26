// The perspective filter. Independent implementation (LGPL-2.1-or-later), not derived from the GPL file of FFmpeg.
// Sources: doc/filters.texi, P. Heckbert, "Fundamentals of Texture Mapping and Image Warping" (1989) for the mapping of a rectangle to a
// quadrilateral, R. Keys, "Cubic Convolution Interpolation for Digital Image Processing" (1981); precision, rounding, the cubic
// parameter (-0.6) and the treatment of edges and chroma were measured with the ffmpeg program.
using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Filter.Independent;

/// <summary>Maps a quadrilateral to the picture (sense=source) or the picture to a quadrilateral (sense=destination).</summary>
internal sealed class PerspectiveFilter : VideoFilter
{
    private static readonly string[] s_names = ["x0", "y0", "x1", "y1", "x2", "y2", "x3", "y3"];
    private static readonly string[] s_vars = ["W", "H", "in", "on"];
    private static readonly short[] s_cubic = CubicTable();

    private readonly Expr[] _expr = new Expr[8];
    private readonly double[] _vars = new double[4];
    private readonly double[] _m = new double[9];
    private bool _cubic, _inverse, _perFrame;
    private int[] _u = [], _v = [];

    protected internal override void Init()
    {
        for (int i = 0; i < 8; i++) _expr[i] = Expr.Parse(Options.Str(s_names[i]), s_vars);
        (_cubic, _inverse, _perFrame) = (Options.I("interpolation") == 1, Options.I("sense") == 1, Options.I("eval") == 1);
    }

    protected internal override void ConfigureInput(Link l)
    {
        (_u, _v) = (new int[l.Width], new int[l.Width]);
        if (!_perFrame) SetMapping();
    }

    /// <summary>Weights of the four samples around a position in 1/256 steps, in units of 1/2048 with ties towards zero.</summary>
    private static short[] CubicTable()
    {
        var t = new short[4 * 256];
        for (int i = 0; i < 256; i++)
            for (int tap = 0; tap < 4; tap++)
            {
                // five times the kernel times 256^3 is an integer
                long d = tap switch { 0 => 256 + i, 1 => i, 2 => 256 - i, _ => 512 - i }, one = 256;
                long k = d < 256 ? 5 * one * one * one - 12 * one * d * d + 7 * d * d * d : 12 * one * one * one - 24 * one * one * d + 15 * one * d * d - 3 * d * d * d;
                t[4 * i + tap] = (short)(Math.Sign(k) * ((2 * Math.Abs(k) + 40960 - 1) / 81920));
            }
        return t;
    }

    private void SetMapping()
    {
        double w = In.Width, h = In.Height;
        (_vars[0], _vars[1], _vars[2], _vars[3]) = (w, h, In.FrameCount + 1, Out.FrameCount + 1);
        Span<double> q = stackalloc double[8];
        for (int i = 0; i < 8; i++) q[i] = _expr[i].Eval(_vars);
        var (x0, y0, x1, y1, x2, y2, x3, y3) = (q[0], q[1], q[2], q[3], q[4], q[5], q[6], q[7]);
        // Heckbert's solution with x1 y1 at (1, 0), x2 y2 at (0, 1) and x3 y3 at (1, 1); all elements times the determinant
        double sx = x0 - x1 - x2 + x3, sy = y0 - y1 - y2 + y3;
        double dx1 = x1 - x3, dy1 = y1 - y3, dx2 = x2 - x3, dy2 = y2 - y3;
        double det = dx1 * dy2 - dx2 * dy1, g = sx * dy2 - dx2 * sy, k = dx1 * sy - sx * dy1;
        double a = (x1 - x0) * det + g * x1, b = (x2 - x0) * det + k * x2, c = x0 * det;
        double d = (y1 - y0) * det + g * y1, e = (y2 - y0) * det + k * y2, f = y0 * det;
        // from pixels of the picture instead of the unit square
        (a, d, g) = (a * h, d * h, g * h);
        (b, e, k) = (b * w, e * w, k * w);
        double wh = w * h;
        (c, f, det) = (c * wh, f * wh, det * wh);
        var m = _m;
        if (!_inverse) (m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8]) = (a, b, c, d, e, f, g, k, det);
        else
        {
            // the adjoint is the inverse up to a factor, which cancels
            (m[0], m[1], m[2]) = (e * det - f * k, c * k - b * det, b * f - c * e);
            (m[3], m[4], m[5]) = (f * g - d * det, a * det - c * g, c * d - a * f);
            (m[6], m[7], m[8]) = (d * k - e * g, b * g - a * k, a * e - b * d);
        }
        for (int i = 0; i < 9; i++) m[i] *= i < 6 ? 256 : 1;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (_perFrame) SetMapping();
        var o = NewLike(f);
        for (int p = 0; p < f.PlaneCount; p++)
        {
            int w = PlaneW(p), h = PlaneH(p), sx = p is 1 or 2 ? In.Desc.Log2ChromaW : 0, sy = p is 1 or 2 ? In.Desc.Log2ChromaH : 0;
            ReadOnlySpan<byte> s = f.Data(p);
            int stride = f.Stride(p);
            for (int y = 0; y < h; y++)
            {
                Positions(w, y << sy, sx, sy);
                var d = o.Row(p, y, w);
                if (_cubic) Cubic(d, s, stride, h);
                else Linear(d, s, stride, h);
            }
        }
        Graph.Recycle(f);
        Send(0, o);
    }

    /// <summary>Source positions of a row in 1/256 samples. They are rounded in the luma plane and then scaled down for chroma.</summary>
    private void Positions(int w, int line, int sx, int sy)
    {
        var m = _m;
        double u0 = m[1] * line + m[2], v0 = m[4] * line + m[5], d0 = m[7] * line + m[8];
        Span<int> us = _u.AsSpan(0, w), vs = _v.AsSpan(0, w);
        int x = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var step = Vector256.Create(0.0, 1, 2, 3) * (1 << sx);
            for (; x <= w - 4; x += 4)
            {
                var at = step + Vector256.Create((double)(x << sx));
                var scale = at * m[6] + Vector256.Create(d0);
                (Int(((at * m[0] + Vector256.Create(u0)) / scale)) >> sx).CopyTo(us[x..]);
                (Int(((at * m[3] + Vector256.Create(v0)) / scale)) >> sy).CopyTo(vs[x..]);
            }
        }
        for (; x < w; x++)
        {
            double at = x << sx, scale = at * m[6] + d0;
            us[x] = Round((at * m[0] + u0) / scale) >> sx;
            vs[x] = Round((at * m[3] + v0) / scale) >> sy;
        }

        static Vector128<int> Int(Vector256<double> v)
        {
            if (System.Runtime.Intrinsics.X86.Avx.IsSupported) return System.Runtime.Intrinsics.X86.Avx.ConvertToVector128Int32(v);
            return Vector128.Create(Round(v[0]), Round(v[1]), Round(v[2]), Round(v[3]));
        }
    }

    private void Linear(Span<byte> d, ReadOnlySpan<byte> s, int stride, int h)
    {
        ReadOnlySpan<int> us = _u.AsSpan(0, d.Length), vs = _v.AsSpan(0, d.Length);
        int w = d.Length;
        for (int x = 0; x < d.Length; x++)
        {
            int u = us[x], v = vs[x], iu = u >> 8, iv = v >> 8, fu = u & 255, fv = v & 255, top, bottom;
            if ((uint)iu < (uint)(w - 1) && (uint)iv < (uint)(h - 1))
            {
                int at = iv * stride + iu;
                uint a = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(at, 2)), b = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(at + stride, 2));
                (top, bottom) = ((int)((256 - fu) * (a & 255) + fu * (a >> 8)), (int)((256 - fu) * (b & 255) + fu * (b >> 8)));
            }
            else
            {
                int u0 = Math.Clamp(iu, 0, w - 1), u1 = Math.Clamp(iu + 1, 0, w - 1);
                int r0 = Math.Clamp(iv, 0, h - 1) * stride, r1 = Math.Clamp(iv + 1, 0, h - 1) * stride;
                (top, bottom) = ((256 - fu) * s[r0 + u0] + fu * s[r0 + u1], (256 - fu) * s[r1 + u0] + fu * s[r1 + u1]);
            }
            d[x] = (byte)((256 - fv) * top + fv * bottom + 32768 >> 16);
        }
    }

    private void Cubic(Span<byte> d, ReadOnlySpan<byte> s, int stride, int h)
    {
        ReadOnlySpan<int> us = _u.AsSpan(0, d.Length), vs = _v.AsSpan(0, d.Length);
        ReadOnlySpan<short> table = s_cubic;
        int w = d.Length;
        Span<byte> edge = stackalloc byte[16];
        for (int x = 0; x < d.Length; x++)
        {
            int u = us[x], v = vs[x], iu = (u >> 8) - 1, iv = (v >> 8) - 1;
            Vector128<byte> taps;
            if ((uint)iu < (uint)(w - 3) && (uint)iv < (uint)(h - 3) && w > 3 && h > 3)
            {
                var from = s.Slice(iv * stride + iu, 3 * stride + 4);
                taps = Vector128.Create(BinaryPrimitives.ReadUInt32LittleEndian(from), BinaryPrimitives.ReadUInt32LittleEndian(from[stride..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(from[(2 * stride)..]), BinaryPrimitives.ReadUInt32LittleEndian(from[(3 * stride)..])).AsByte();
            }
            else
            {
                for (int j = 0; j < 4; j++)
                    for (int i = 0; i < 4; i++) edge[4 * j + i] = s[Math.Clamp(iv + j, 0, h - 1) * stride + Math.Clamp(iu + i, 0, w - 1)];
                taps = Vector128.Create((ReadOnlySpan<byte>)edge);
            }
            ReadOnlySpan<short> cu = table.Slice(4 * (u & 255), 4), cv = table.Slice(4 * (v & 255), 4);
            var across = Vector128.Create(cu[0], cu[1], cu[2], cu[3], cu[0], cu[1], cu[2], cu[3]);
            var pairs = Pix.MulAdd(Pix16(taps), Vector256.Create(across, across));
            var (low, high) = (pairs.GetLower(), pairs.GetUpper());
            var rows = Vector128.Shuffle(low, Vector128.Create(0, 2, 0, 0)) + Vector128.Shuffle(low, Vector128.Create(1, 3, 0, 0));
            var rows2 = Vector128.Shuffle(high, Vector128.Create(0, 2, 0, 0)) + Vector128.Shuffle(high, Vector128.Create(1, 3, 0, 0));
            int sum = rows[0] * cv[0] + rows[1] * cv[1] + rows2[0] * cv[2] + rows2[1] * cv[3];
            d[x] = MathUtil.ClipUInt8(sum + (1 << 21) >> 22);
        }

        static Vector256<short> Pix16(Vector128<byte> v) => Vector256.WidenLower(v.ToVector256()).AsInt16();
    }
}
