// Port of libavfilter/vf_dctdnoiz.c (LGPL-2.1-or-later).
using System.Runtime.Intrinsics;
using SharpFF.Util;
using V = System.Runtime.Intrinsics.Vector256<float>;

namespace SharpFF.Filter;

/// <summary>Denoising by thresholding the DCT coefficients of overlapped blocks. A block is stored as rows of one or two vectors.</summary>
public sealed class DctDenoiseFilter : VideoFilter
{
    private interface IFlag { static abstract bool Value { get; } }
    private readonly struct Yes : IFlag { public static bool Value => true; }
    private readonly struct No : IFlag { public static bool Value => false; }

    private int _size, _step, _w, _h, _stride, _threshold;
    private readonly float[][] _color = [[], [], []];
    private float[] _sum = [], _weights = [];
    private Expr? _expr;
    private readonly double[] _vars = new double[1];
    private readonly V[] _a = new V[32], _b = new V[32];

    protected internal override void ConfigureOutput(Link o)
    {
        _size = 1 << Options.I("n");
        int overlap = Options.I("overlap");
        if (overlap == -1) overlap = _size - 1;
        if (overlap > _size - 1) throw Invalid($"dctdnoiz: overlap value can not except {_size - 1} with a block size of {_size}x{_size}");
        _step = _size - overlap;
        _threshold = (int)(float)((float)Options.D("sigma") * 3.0);
        if (Options.Str("expr") is { Length: > 0 } e) _expr = Expr.Parse(e, ["c"]);
        if (In.Width < _size) throw Invalid($"dctdnoiz: the input width {In.Width} is smaller than the block size {_size}");
        (_w, _h) = (In.Width - (In.Width - _size) % _step, In.Height - (In.Height - _size) % _step);
        if (_h / ((_size - 1) * 2) == 0) throw Invalid("dctdnoiz: the input height is too small");
        _stride = (_w + 31) & ~31;
        for (int i = 0; i < 3; i++) _color[i] = new float[_stride * _h];
        _sum = new float[_stride * _h];
        _weights = new float[_stride * _h];
        var count = new int[_stride * _h];
        for (int y = 0; y < _h - _size + 1; y += _step)
            for (int x = 0; x < _w - _size + 1; x += _step)
                for (int by = 0; by < _size; by++) foreach (ref int c in count.AsSpan((y + by) * _stride + x, _size)) c++;
        for (int i = 0; i < count.Length; i++) _weights[i] = (float)(1.0 / count[i]);
    }

    private const float A = 0.5773502691896258f, B = 0.7071067811865475f, C = 0.4082482904638631f, D = 0.8164965809277261f;

    protected override void OnFrame(int pad, Frame f)
    {
        MakeWritable(f);
        bool planar = In.PixelFormat == PixelFormat.Gbrp;
        int step = planar ? 1 : 3, r = In.PixelFormat == PixelFormat.Bgr24 ? 2 : 0;
        for (int y = 0; y < _h; y++)
        {
            ReadOnlySpan<byte> sr = f.Row(planar ? 2 : 0, y, _w * step)[(planar ? 0 : r)..], sg = f.Row(0, y, _w * step)[(planar ? 0 : 1)..], sb = f.Row(planar ? 1 : 0, y, _w * step)[(planar ? 0 : 2 - r)..];
            Span<float> d0 = _color[0].AsSpan(y * _stride, _w), d1 = _color[1].AsSpan(y * _stride, _w), d2 = _color[2].AsSpan(y * _stride, _w);
            for (int x = 0, i = 0; x < d0.Length; x++, i += step)
            {
                int cr = sr[i], cg = sg[i], cb = sb[i];
                d0[x] = cr * A + cg * A + cb * A;
                d1[x] = cr * B + cb * -B;
                d2[x] = cr * C + cg * -D + cb * C;
            }
        }
        for (int i = 0; i < 3; i++) Plane(_color[i]);
        for (int y = 0; y < _h; y++)
        {
            Span<byte> dr = f.Row(planar ? 2 : 0, y, _w * step)[(planar ? 0 : r)..], dg = f.Row(0, y, _w * step)[(planar ? 0 : 1)..], db = f.Row(planar ? 1 : 0, y, _w * step)[(planar ? 0 : 2 - r)..];
            ReadOnlySpan<float> s0 = _color[0].AsSpan(y * _stride, _w), s1 = _color[1].AsSpan(y * _stride, _w), s2 = _color[2].AsSpan(y * _stride, _w);
            for (int x = 0, i = 0; x < s0.Length; x++, i += step)
            {
                dr[i] = (byte)Math.Clamp(ToInt32(s0[x] * A + s1[x] * B + s2[x] * C), 0, 255);
                dg[i] = (byte)Math.Clamp(ToInt32(s0[x] * A + s2[x] * -D), 0, 255);
                db[i] = (byte)Math.Clamp(ToInt32(s0[x] * A + s1[x] * -B + s2[x] * C), 0, 255);
            }
        }
        Send(0, f);
    }

    private void Plane(float[] p)
    {
        _sum.AsSpan().Clear();
        for (int y = 0; y < _h - _size + 1; y += _step)
            for (int x = 0; x < _w - _size + 1; x += _step)
                if (_size == 8) Block8(p, y * _stride + x);
                else Block16(p, y * _stride + x);
        System.Numerics.Tensors.TensorPrimitives.Multiply(_sum, _weights, p);
    }

    private void Shrink(Span<V> t)
    {
        if (_expr is null)
        {
            var limit = V.Zero + Vector256.Create((float)_threshold);
            foreach (ref var v in t) v = Vector256.AndNot(v, Vector256.LessThan(Vector256.Abs(v), limit));
            return;
        }
        foreach (ref var v in t)
            for (int i = 0; i < 8; i++)
            {
                float c = v[i];
                _vars[0] = MathF.Abs(c);
                v = v.WithElement(i, (float)(c * _expr.Eval(_vars)));
            }
    }

    private void Block8(float[] p, int at)
    {
        Span<V> a = _a.AsSpan(0, 8), b = _b.AsSpan(0, 8);
        for (int i = 0; i < 8; i++) a[i] = Vector256.Create(p.AsSpan(at + i * _stride, 8));
        Transpose(a, b, 0, 0, 1);
        Forward8(b, a, 1, 0);
        Transpose(a, b, 0, 0, 1);
        Forward8(b, a, 1, 0);
        Shrink(a);
        Transpose(a, b, 0, 0, 1);
        Inverse8<No>(b, a, 1, 0);
        Transpose(a, b, 0, 0, 1);
        for (int i = 0; i < 8; i++) a[i] = Vector256.Create(_sum.AsSpan(at + i * _stride, 8));
        Inverse8<Yes>(b, a, 1, 0);
        for (int i = 0; i < 8; i++) a[i].CopyTo(_sum.AsSpan(at + i * _stride, 8));
    }

    private void Block16(float[] p, int at)
    {
        Span<V> a = _a, b = _b;
        for (int i = 0; i < 32; i++) a[i] = Vector256.Create(p.AsSpan(at + (i >> 1) * _stride + (i & 1) * 8, 8));
        Transpose16(a, b);
        for (int h = 0; h < 2; h++) Forward16(b, a, 2, h);
        Transpose16(a, b);
        for (int h = 0; h < 2; h++) Forward16(b, a, 2, h);
        Shrink(a);
        Transpose16(a, b);
        for (int h = 0; h < 2; h++) Inverse16<No>(b, a, 2, h);
        Transpose16(a, b);
        for (int i = 0; i < 32; i++) a[i] = Vector256.Create(_sum.AsSpan(at + (i >> 1) * _stride + (i & 1) * 8, 8));
        for (int h = 0; h < 2; h++) Inverse16<Yes>(b, a, 2, h);
        for (int i = 0; i < 32; i++) a[i].CopyTo(_sum.AsSpan(at + (i >> 1) * _stride + (i & 1) * 8, 8));
    }

    private static void Transpose16(ReadOnlySpan<V> s, Span<V> d)
    {
        Transpose(s, d, 0, 0, 2);
        Transpose(s, d, 1, 16, 2);
        Transpose(s, d, 16, 1, 2);
        Transpose(s, d, 17, 17, 2);
    }

    /// <summary>Transposes the 8x8 values of the vectors s[si + i * k] to d[di + i * k].</summary>
    private static void Transpose(ReadOnlySpan<V> s, Span<V> d, int si, int di, int k)
    {
        s = s[si..];
        d = d[di..];
        var (a0, a1) = Zip(s[0], s[4 * k]);
        var (a2, a3) = Zip(s[k], s[5 * k]);
        var (a4, a5) = Zip(s[2 * k], s[6 * k]);
        var (a6, a7) = Zip(s[3 * k], s[7 * k]);
        var (b0, b1) = Zip(a0, a4);
        var (b2, b3) = Zip(a2, a6);
        var (b4, b5) = Zip(a1, a5);
        var (b6, b7) = Zip(a3, a7);
        (d[0], d[k]) = Zip(b0, b2);
        (d[2 * k], d[3 * k]) = Zip(b1, b3);
        (d[4 * k], d[5 * k]) = Zip(b4, b6);
        (d[6 * k], d[7 * k]) = Zip(b5, b7);

        static (V, V) Zip(V a, V b)
        {
            V l, h;
            if (System.Runtime.Intrinsics.X86.Avx.IsSupported) (l, h) = (System.Runtime.Intrinsics.X86.Avx.UnpackLow(a, b), System.Runtime.Intrinsics.X86.Avx.UnpackHigh(a, b));
            else
            {
                (l, h) = (Vector256.Create(a[0], b[0], a[1], b[1], a[4], b[4], a[5], b[5]), Vector256.Create(a[2], b[2], a[3], b[3], a[6], b[6], a[7], b[7]));
            }
            return (Vector256.Create(l.GetLower(), h.GetLower()), Vector256.Create(l.GetUpper(), h.GetUpper()));
        }
    }

    private static void Forward8(ReadOnlySpan<V> s, Span<V> d, int k, int h)
    {
        V x00 = s[0 * k + h] + s[7 * k + h];
        V x01 = s[1 * k + h] + s[6 * k + h];
        V x02 = s[2 * k + h] + s[5 * k + h];
        V x03 = s[3 * k + h] + s[4 * k + h];
        V x04 = s[0 * k + h] - s[7 * k + h];
        V x05 = s[1 * k + h] - s[6 * k + h];
        V x06 = s[2 * k + h] - s[5 * k + h];
        V x07 = s[3 * k + h] - s[4 * k + h];
        V x08 = x00 + x03;
        V x09 = x01 + x02;
        V x0a = x00 - x03;
        V x0b = x01 - x02;
        V x0c = 1.38703984532215f * x04 + 0.275899379282943f * x07;
        V x0d = 1.17587560241936f * x05 + 0.785694958387102f * x06;
        V x0e = -0.785694958387102f * x05 + 1.17587560241936f * x06;
        V x0f = 0.275899379282943f * x04 - 1.38703984532215f * x07;
        V x10 = 0.353553390593274f * (x0c - x0d);
        V x11 = 0.353553390593274f * (x0e - x0f);
        d[0 * k + h] = 0.353553390593274f * (x08 + x09);
        d[1 * k + h] = 0.353553390593274f * (x0c + x0d);
        d[2 * k + h] = 0.461939766255643f * x0a + 0.191341716182545f * x0b;
        d[3 * k + h] = 0.707106781186547f * (x10 - x11);
        d[4 * k + h] = 0.353553390593274f * (x08 - x09);
        d[5 * k + h] = 0.707106781186547f * (x10 + x11);
        d[6 * k + h] = 0.191341716182545f * x0a - 0.461939766255643f * x0b;
        d[7 * k + h] = 0.353553390593274f * (x0e + x0f);
    }

    private static void Inverse8<TAdd>(ReadOnlySpan<V> s, Span<V> d, int k, int h) where TAdd : struct, IFlag
    {
        V x00 = 1.4142135623731f * s[0 * k + h];
        V x01 = 1.38703984532215f * s[1 * k + h] + 0.275899379282943f * s[7 * k + h];
        V x02 = 1.30656296487638f * s[2 * k + h] + 0.541196100146197f * s[6 * k + h];
        V x03 = 1.17587560241936f * s[3 * k + h] + 0.785694958387102f * s[5 * k + h];
        V x04 = 1.4142135623731f * s[4 * k + h];
        V x05 = -0.785694958387102f * s[3 * k + h] + 1.17587560241936f * s[5 * k + h];
        V x06 = 0.541196100146197f * s[2 * k + h] - 1.30656296487638f * s[6 * k + h];
        V x07 = -0.275899379282943f * s[1 * k + h] + 1.38703984532215f * s[7 * k + h];
        V x09 = x00 + x04;
        V x0a = x01 + x03;
        V x0b = 1.4142135623731f * x02;
        V x0c = x00 - x04;
        V x0d = x01 - x03;
        V x0e = 0.353553390593274f * (x09 - x0b);
        V x0f = 0.353553390593274f * (x0c + x0d);
        V x10 = 0.353553390593274f * (x0c - x0d);
        V x11 = 1.4142135623731f * x06;
        V x12 = x05 + x07;
        V x13 = x05 - x07;
        V x14 = 0.353553390593274f * (x11 + x12);
        V x15 = 0.353553390593274f * (x11 - x12);
        V x16 = 0.5f * x13;
        d[0 * k + h] = (TAdd.Value ? d[0 * k + h] : V.Zero) + 0.25f * (x09 + x0b) + 0.353553390593274f * x0a;
        d[1 * k + h] = (TAdd.Value ? d[1 * k + h] : V.Zero) + 0.707106781186547f * (x0f + x15);
        d[2 * k + h] = (TAdd.Value ? d[2 * k + h] : V.Zero) + 0.707106781186547f * (x0f - x15);
        d[3 * k + h] = (TAdd.Value ? d[3 * k + h] : V.Zero) + 0.707106781186547f * (x0e + x16);
        d[4 * k + h] = (TAdd.Value ? d[4 * k + h] : V.Zero) + 0.707106781186547f * (x0e - x16);
        d[5 * k + h] = (TAdd.Value ? d[5 * k + h] : V.Zero) + 0.707106781186547f * (x10 - x14);
        d[6 * k + h] = (TAdd.Value ? d[6 * k + h] : V.Zero) + 0.707106781186547f * (x10 + x14);
        d[7 * k + h] = (TAdd.Value ? d[7 * k + h] : V.Zero) + 0.25f * (x09 + x0b) - 0.353553390593274f * x0a;
    }

    private static void Forward16(ReadOnlySpan<V> s, Span<V> d, int k, int h)
    {
        V x00 = s[0 * k + h] + s[15 * k + h];
        V x01 = s[1 * k + h] + s[14 * k + h];
        V x02 = s[2 * k + h] + s[13 * k + h];
        V x03 = s[3 * k + h] + s[12 * k + h];
        V x04 = s[4 * k + h] + s[11 * k + h];
        V x05 = s[5 * k + h] + s[10 * k + h];
        V x06 = s[6 * k + h] + s[9 * k + h];
        V x07 = s[7 * k + h] + s[8 * k + h];
        V x08 = s[0 * k + h] - s[15 * k + h];
        V x09 = s[1 * k + h] - s[14 * k + h];
        V x0a = s[2 * k + h] - s[13 * k + h];
        V x0b = s[3 * k + h] - s[12 * k + h];
        V x0c = s[4 * k + h] - s[11 * k + h];
        V x0d = s[5 * k + h] - s[10 * k + h];
        V x0e = s[6 * k + h] - s[9 * k + h];
        V x0f = s[7 * k + h] - s[8 * k + h];
        V x10 = x00 + x07;
        V x11 = x01 + x06;
        V x12 = x02 + x05;
        V x13 = x03 + x04;
        V x14 = x00 - x07;
        V x15 = x01 - x06;
        V x16 = x02 - x05;
        V x17 = x03 - x04;
        V x18 = x10 + x13;
        V x19 = x11 + x12;
        V x1a = x10 - x13;
        V x1b = x11 - x12;
        V x1c = 1.38703984532215f * x14 + 0.275899379282943f * x17;
        V x1d = 1.17587560241936f * x15 + 0.785694958387102f * x16;
        V x1e = -0.785694958387102f * x15 + 1.17587560241936f * x16;
        V x1f = 0.275899379282943f * x14 - 1.38703984532215f * x17;
        V x20 = 0.25f * (x1c - x1d);
        V x21 = 0.25f * (x1e - x1f);
        V x22 = 1.40740373752638f * x08 + 0.138617169199091f * x0f;
        V x23 = 1.35331800117435f * x09 + 0.410524527522357f * x0e;
        V x24 = 1.24722501298667f * x0a + 0.666655658477747f * x0d;
        V x25 = 1.09320186700176f * x0b + 0.897167586342636f * x0c;
        V x26 = -0.897167586342636f * x0b + 1.09320186700176f * x0c;
        V x27 = 0.666655658477747f * x0a - 1.24722501298667f * x0d;
        V x28 = -0.410524527522357f * x09 + 1.35331800117435f * x0e;
        V x29 = 0.138617169199091f * x08 - 1.40740373752638f * x0f;
        V x2a = x22 + x25;
        V x2b = x23 + x24;
        V x2c = x22 - x25;
        V x2d = x23 - x24;
        V x2e = 0.25f * (x2a - x2b);
        V x2f = 0.326640741219094f * x2c + 0.135299025036549f * x2d;
        V x30 = 0.135299025036549f * x2c - 0.326640741219094f * x2d;
        V x31 = x26 + x29;
        V x32 = x27 + x28;
        V x33 = x26 - x29;
        V x34 = x27 - x28;
        V x35 = 0.25f * (x31 - x32);
        V x36 = 0.326640741219094f * x33 + 0.135299025036549f * x34;
        V x37 = 0.135299025036549f * x33 - 0.326640741219094f * x34;
        d[0 * k + h] = 0.25f * (x18 + x19);
        d[1 * k + h] = 0.25f * (x2a + x2b);
        d[2 * k + h] = 0.25f * (x1c + x1d);
        d[3 * k + h] = 0.707106781186547f * (x2f - x37);
        d[4 * k + h] = 0.326640741219094f * x1a + 0.135299025036549f * x1b;
        d[5 * k + h] = 0.707106781186547f * (x2f + x37);
        d[6 * k + h] = 0.707106781186547f * (x20 - x21);
        d[7 * k + h] = 0.707106781186547f * (x2e + x35);
        d[8 * k + h] = 0.25f * (x18 - x19);
        d[9 * k + h] = 0.707106781186547f * (x2e - x35);
        d[10 * k + h] = 0.707106781186547f * (x20 + x21);
        d[11 * k + h] = 0.707106781186547f * (x30 - x36);
        d[12 * k + h] = 0.135299025036549f * x1a - 0.326640741219094f * x1b;
        d[13 * k + h] = 0.707106781186547f * (x30 + x36);
        d[14 * k + h] = 0.25f * (x1e + x1f);
        d[15 * k + h] = 0.25f * (x31 + x32);
    }

    private static void Inverse16<TAdd>(ReadOnlySpan<V> s, Span<V> d, int k, int h) where TAdd : struct, IFlag
    {
        V x00 = 1.4142135623731f * s[0 * k + h];
        V x01 = 1.40740373752638f * s[1 * k + h] + 0.138617169199091f * s[15 * k + h];
        V x02 = 1.38703984532215f * s[2 * k + h] + 0.275899379282943f * s[14 * k + h];
        V x03 = 1.35331800117435f * s[3 * k + h] + 0.410524527522357f * s[13 * k + h];
        V x04 = 1.30656296487638f * s[4 * k + h] + 0.541196100146197f * s[12 * k + h];
        V x05 = 1.24722501298667f * s[5 * k + h] + 0.666655658477747f * s[11 * k + h];
        V x06 = 1.17587560241936f * s[6 * k + h] + 0.785694958387102f * s[10 * k + h];
        V x07 = 1.09320186700176f * s[7 * k + h] + 0.897167586342636f * s[9 * k + h];
        V x08 = 1.4142135623731f * s[8 * k + h];
        V x09 = -0.897167586342636f * s[7 * k + h] + 1.09320186700176f * s[9 * k + h];
        V x0a = 0.785694958387102f * s[6 * k + h] - 1.17587560241936f * s[10 * k + h];
        V x0b = -0.666655658477747f * s[5 * k + h] + 1.24722501298667f * s[11 * k + h];
        V x0c = 0.541196100146197f * s[4 * k + h] - 1.30656296487638f * s[12 * k + h];
        V x0d = -0.410524527522357f * s[3 * k + h] + 1.35331800117435f * s[13 * k + h];
        V x0e = 0.275899379282943f * s[2 * k + h] - 1.38703984532215f * s[14 * k + h];
        V x0f = -0.138617169199091f * s[1 * k + h] + 1.40740373752638f * s[15 * k + h];
        V x12 = x00 + x08;
        V x13 = x01 + x07;
        V x14 = x02 + x06;
        V x15 = x03 + x05;
        V x16 = 1.4142135623731f * x04;
        V x17 = x00 - x08;
        V x18 = x01 - x07;
        V x19 = x02 - x06;
        V x1a = x03 - x05;
        V x1d = x12 + x16;
        V x1e = x13 + x15;
        V x1f = 1.4142135623731f * x14;
        V x20 = x12 - x16;
        V x21 = x13 - x15;
        V x22 = 0.25f * (x1d - x1f);
        V x23 = 0.25f * (x20 + x21);
        V x24 = 0.25f * (x20 - x21);
        V x25 = 1.4142135623731f * x17;
        V x26 = 1.30656296487638f * x18 + 0.541196100146197f * x1a;
        V x27 = 1.4142135623731f * x19;
        V x28 = -0.541196100146197f * x18 + 1.30656296487638f * x1a;
        V x29 = 0.176776695296637f * (x25 + x27) + 0.25f * x26;
        V x2a = 0.25f * (x25 - x27);
        V x2b = 0.176776695296637f * (x25 + x27) - 0.25f * x26;
        V x2c = 0.353553390593274f * x28;
        V x1b = 0.707106781186547f * (x2a - x2c);
        V x1c = 0.707106781186547f * (x2a + x2c);
        V x2d = 1.4142135623731f * x0c;
        V x2e = x0b + x0d;
        V x2f = x0a + x0e;
        V x30 = x09 + x0f;
        V x31 = x09 - x0f;
        V x32 = x0a - x0e;
        V x33 = x0b - x0d;
        V x37 = 1.4142135623731f * x2d;
        V x38 = 1.30656296487638f * x2e + 0.541196100146197f * x30;
        V x39 = 1.4142135623731f * x2f;
        V x3a = -0.541196100146197f * x2e + 1.30656296487638f * x30;
        V x3b = 0.176776695296637f * (x37 + x39) + 0.25f * x38;
        V x3c = 0.25f * (x37 - x39);
        V x3d = 0.176776695296637f * (x37 + x39) - 0.25f * x38;
        V x3e = 0.353553390593274f * x3a;
        V x34 = 0.707106781186547f * (x3c - x3e);
        V x35 = 0.707106781186547f * (x3c + x3e);
        V x3f = 1.4142135623731f * x32;
        V x40 = x31 + x33;
        V x41 = x31 - x33;
        V x42 = 0.25f * (x3f + x40);
        V x43 = 0.25f * (x3f - x40);
        V x44 = 0.353553390593274f * x41;
        d[0 * k + h] = (TAdd.Value ? d[0 * k + h] : V.Zero) + 0.176776695296637f * (x1d + x1f) + 0.25f * x1e;
        d[1 * k + h] = (TAdd.Value ? d[1 * k + h] : V.Zero) + 0.707106781186547f * (x29 + x3d);
        d[2 * k + h] = (TAdd.Value ? d[2 * k + h] : V.Zero) + 0.707106781186547f * (x29 - x3d);
        d[3 * k + h] = (TAdd.Value ? d[3 * k + h] : V.Zero) + 0.707106781186547f * (x23 - x43);
        d[4 * k + h] = (TAdd.Value ? d[4 * k + h] : V.Zero) + 0.707106781186547f * (x23 + x43);
        d[5 * k + h] = (TAdd.Value ? d[5 * k + h] : V.Zero) + 0.707106781186547f * (x1b - x35);
        d[6 * k + h] = (TAdd.Value ? d[6 * k + h] : V.Zero) + 0.707106781186547f * (x1b + x35);
        d[7 * k + h] = (TAdd.Value ? d[7 * k + h] : V.Zero) + 0.707106781186547f * (x22 + x44);
        d[8 * k + h] = (TAdd.Value ? d[8 * k + h] : V.Zero) + 0.707106781186547f * (x22 - x44);
        d[9 * k + h] = (TAdd.Value ? d[9 * k + h] : V.Zero) + 0.707106781186547f * (x1c + x34);
        d[10 * k + h] = (TAdd.Value ? d[10 * k + h] : V.Zero) + 0.707106781186547f * (x1c - x34);
        d[11 * k + h] = (TAdd.Value ? d[11 * k + h] : V.Zero) + 0.707106781186547f * (x24 + x42);
        d[12 * k + h] = (TAdd.Value ? d[12 * k + h] : V.Zero) + 0.707106781186547f * (x24 - x42);
        d[13 * k + h] = (TAdd.Value ? d[13 * k + h] : V.Zero) + 0.707106781186547f * (x2b - x3b);
        d[14 * k + h] = (TAdd.Value ? d[14 * k + h] : V.Zero) + 0.707106781186547f * (x2b + x3b);
        d[15 * k + h] = (TAdd.Value ? d[15 * k + h] : V.Zero) + 0.176776695296637f * (x1d + x1f) - 0.25f * x1e;
    }
}
