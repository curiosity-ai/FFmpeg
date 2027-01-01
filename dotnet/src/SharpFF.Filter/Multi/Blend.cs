// Port of libavfilter/vf_blend.c, vf_blend_init.h and blend_modes.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Filter;

internal enum BlendMode
{
    Normal, Addition, And, Average, Burn, Darken, Difference, GrainExtract, Divide, Dodge, Exclusion, HardLight, Lighten, Multiply, Negation, Or, Overlay, Phoenix, PinLight, Reflect, Screen,
    SoftLight, Subtract, VividLight, Xor, HardMix, LinearLight, Glow, GrainMerge, Multiply128, Heat, Freeze, Extremity, SoftDifference, Geometric, Harmonic, Bleach, Stain, Interpolate, HardOverlay,
}

/// <summary>One plane's blend function: rows of 8-bit samples or 16-bit samples of any depth.</summary>
internal sealed class Blender
{
    private readonly BlendMode _mode;
    private readonly float _opacity;
    private readonly int _depth;
    /// <summary>All results of modes without a vector version (8 bits), a &lt;&lt; 8 | b.</summary>
    private readonly byte[]? _table;
    private readonly FloatBlender? _float;

    public Blender(BlendMode mode, double opacity, int depth)
    {
        (_mode, _opacity, _depth) = (mode, (float)opacity, depth);
        if (opacity == 0 && mode != BlendMode.Normal) (_mode, _opacity) = (BlendMode.Normal, 1);
        if (depth == 32) { _float = new(_mode, _opacity); return; }
        if (depth != 8 || _mode == BlendMode.Normal || IsSimple(_mode)) return;
        _table = new byte[65536];
        for (int i = 0; i < 65536; i++) _table[i] = (byte)Mix(i >> 8, Value(_mode, i >> 8, i & 255, 8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Mix(int a, int v) => (int)(a + (v - a) * _opacity);

    private static int DivMul(int x, int a, int b, int max) => x * Quot(a * b, max);
    /// <summary>Products of 16-bit samples overflow in the C code; gcc relies on them being positive, so the quotient of the wrapped value is rounded down.</summary>
    private static int Quot(int product, int by)
    {
        int q = product / by;
        return q * by > product ? q - 1 : q;
    }
    private static int Scr(int x, int a, int b, int max) => max - x * Quot((max - a) * (max - b), max);
    private static int Burn(int a, int b, int max, int depth) => a == 0 ? a : Math.Max(0, max - (max - b << depth) / a);
    private static int Dodge(int a, int b, int max, int depth) => a == max ? a : Math.Min(max, (b << depth) / (max - a));

    /// <summary>The blend_modes.c expressions with C's int arithmetic (products of 16-bit samples wrap).</summary>
    private static int Value(BlendMode m, int a, int b, int depth)
    {
        int max = (1 << depth) - 1, half = 1 << depth - 1;
        int Clip(int x) => Math.Clamp(x, 0, max);
        unchecked
        {
            return m switch
            {
                BlendMode.Addition => Math.Min(max, a + b),
                BlendMode.GrainMerge => Clip(a + b - half),
                BlendMode.Multiply => DivMul(1, a, b, max),
                BlendMode.Multiply128 => Clip((int)((a - half) * b / (0.125f * (1 << depth)) + half)),
                BlendMode.Negation => max - Math.Abs(max - a - b),
                BlendMode.Extremity => Math.Abs(max - a - b),
                BlendMode.GrainExtract => Clip(half + a - b),
                BlendMode.Screen => Scr(1, a, b, max),
                BlendMode.Overlay => a < half ? DivMul(2, a, b, max) : Scr(2, a, b, max),
                BlendMode.HardLight => b < half ? DivMul(2, b, a, max) : Scr(2, b, a, max),
                BlendMode.HardMix => a < max - b ? 0 : max,
                BlendMode.Heat => a == 0 ? 0 : max - Math.Min((max - b) * (max - b) / a, max),
                BlendMode.Freeze => b == 0 ? 0 : max - Math.Min((max - a) * (max - a) / b, max),
                BlendMode.Divide => Math.Min(max, b == 0 ? max : max * a / b),
                BlendMode.Dodge => Dodge(a, b, max, depth),
                BlendMode.Burn => Burn(a, b, max, depth),
                BlendMode.SoftLight => Math.Min(max, Quot(a * a, max) + 2 * Quot(b * Quot(a * (max - a), max), max)),
                BlendMode.Exclusion => a + b - Quot(2 * a * b, max),
                BlendMode.PinLight => b < half ? Math.Min(a, 2 * b) : Math.Max(a, 2 * (b - half)),
                BlendMode.Phoenix => Math.Min(a, b) - Math.Max(a, b) + max,
                BlendMode.Reflect => b == max ? b : Math.Min(max, a * a / (max - b)),
                BlendMode.Glow => a == max ? a : Math.Min(max, b * b / (max - a)),
                BlendMode.VividLight => a < half ? Burn(2 * a, b, max, depth) : Dodge(2 * (a - half), b, max, depth),
                BlendMode.LinearLight => Clip(b < half ? b + 2 * a - max : b + 2 * (a - half)),
                BlendMode.SoftDifference => Clip(a > b ? b == max ? 0 : (a - b) * max / (max - b) : b == 0 ? 0 : (b - a) * max / b),
                BlendMode.Bleach => max - b + (max - a) - max,
                BlendMode.Stain => 2 * max - a - b,
                BlendMode.Interpolate => (int)MathF.Round(max * (2 - MathF.Cos((float)(a * Math.PI / max)) - MathF.Cos((float)(b * Math.PI / max))) * 0.25f, MidpointRounding.ToEven),
                BlendMode.HardOverlay => a == max ? max : Math.Min(max, max * b / (2 * max - 2 * a) * (a > half ? 1 : 0) + 2 * a * b / max * (a <= half ? 1 : 0)),
                BlendMode.Average => (a + b) / 2,
                BlendMode.Subtract => Math.Max(0, a - b),
                BlendMode.Difference => Math.Abs(a - b),
                BlendMode.Darken => Math.Min(a, b),
                BlendMode.Lighten => Math.Max(a, b),
                BlendMode.And => a & b,
                BlendMode.Or => a | b,
                BlendMode.Xor => a ^ b,
                BlendMode.Geometric => (int)MathF.Round(MathF.Sqrt((uint)a * (uint)b), MidpointRounding.ToEven),
                BlendMode.Harmonic => a == 0 && b == 0 ? 0 : (int)(2L * a * b / (a + b)),
                _ => b,
            };
        }
    }

    private interface IOp
    {
        static abstract BlendMode Mode { get; }
        static abstract Vector256<ushort> V(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> max, Vector256<ushort> half);
    }

    private static Vector256<ushort> Sat(Vector256<ushort> a, Vector256<ushort> b) => Vector256.SubtractSaturate(a, b);
    private static Vector256<ushort> Diff(Vector256<ushort> a, Vector256<ushort> b) => Vector256.Max(a, b) - Vector256.Min(a, b);
    private static Vector256<ushort> Div255(Vector256<ushort> x) => x + Vector256<ushort>.One + (x >>> 8) >>> 8;

    private readonly struct AddOp : IOp { public static BlendMode Mode => BlendMode.Addition; public static Vector256<ushort> V(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> m, Vector256<ushort> h) => Vector256.Min(Vector256.AddSaturate(a, b), m); }
    private readonly struct SubOp : IOp { public static BlendMode Mode => BlendMode.Subtract; public static Vector256<ushort> V(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> m, Vector256<ushort> h) => Sat(a, b); }
    private readonly struct AverageOp : IOp { public static BlendMode Mode => BlendMode.Average; public static Vector256<ushort> V(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> m, Vector256<ushort> h) => (a & b) + ((a ^ b) >>> 1); }
    private readonly struct DifferenceOp : IOp { public static BlendMode Mode => BlendMode.Difference; public static Vector256<ushort> V(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> m, Vector256<ushort> h) => Diff(a, b); }
    private readonly struct DarkenOp : IOp { public static BlendMode Mode => BlendMode.Darken; public static Vector256<ushort> V(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> m, Vector256<ushort> h) => Vector256.Min(a, b); }
    private readonly struct LightenOp : IOp { public static BlendMode Mode => BlendMode.Lighten; public static Vector256<ushort> V(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> m, Vector256<ushort> h) => Vector256.Max(a, b); }
    private readonly struct AndOp : IOp { public static BlendMode Mode => BlendMode.And; public static Vector256<ushort> V(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> m, Vector256<ushort> h) => a & b; }
    private readonly struct OrOp : IOp { public static BlendMode Mode => BlendMode.Or; public static Vector256<ushort> V(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> m, Vector256<ushort> h) => a | b; }
    private readonly struct XorOp : IOp { public static BlendMode Mode => BlendMode.Xor; public static Vector256<ushort> V(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> m, Vector256<ushort> h) => a ^ b; }
    private readonly struct MergeOp : IOp { public static BlendMode Mode => BlendMode.GrainMerge; public static Vector256<ushort> V(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> m, Vector256<ushort> h) => Vector256.Min(Sat(Vector256.AddSaturate(a, Sat(b, h)), Sat(h, b)), m); }
    private readonly struct ExtractOp : IOp { public static BlendMode Mode => BlendMode.GrainExtract; public static Vector256<ushort> V(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> m, Vector256<ushort> h) => Vector256.Min(Sat(Vector256.AddSaturate(h, Sat(a, b)), Sat(b, a)), m); }
    private readonly struct NegationOp : IOp { public static BlendMode Mode => BlendMode.Negation; public static Vector256<ushort> V(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> m, Vector256<ushort> h) => m - Diff(m - a, b); }
    private readonly struct ExtremityOp : IOp { public static BlendMode Mode => BlendMode.Extremity; public static Vector256<ushort> V(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> m, Vector256<ushort> h) => Diff(m - a, b); }
    private readonly struct PhoenixOp : IOp { public static BlendMode Mode => BlendMode.Phoenix; public static Vector256<ushort> V(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> m, Vector256<ushort> h) => m - Diff(a, b); }
    private readonly struct HardMixOp : IOp { public static BlendMode Mode => BlendMode.HardMix; public static Vector256<ushort> V(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> m, Vector256<ushort> h) => m & ~Vector256.LessThan(a, m - b); }
    private readonly struct MultiplyOp : IOp { public static BlendMode Mode => BlendMode.Multiply; public static Vector256<ushort> V(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> m, Vector256<ushort> h) => Div255(a * b); }
    private readonly struct ScreenOp : IOp { public static BlendMode Mode => BlendMode.Screen; public static Vector256<ushort> V(Vector256<ushort> a, Vector256<ushort> b, Vector256<ushort> m, Vector256<ushort> h) => m - Div255((m - a) * (m - b)); }

    private static bool IsSimple(BlendMode m) => m is BlendMode.Addition or BlendMode.Subtract or BlendMode.Average or BlendMode.Difference or BlendMode.Darken or BlendMode.Lighten or BlendMode.And or BlendMode.Or
        or BlendMode.Xor or BlendMode.GrainMerge or BlendMode.GrainExtract or BlendMode.Negation or BlendMode.Extremity or BlendMode.Phoenix or BlendMode.HardMix or BlendMode.Multiply or BlendMode.Screen;

    public void Row(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d)
    {
        a = a[..d.Length];
        b = b[..d.Length];
        if (_float is not null) { _float.Row(a, b, d); return; }
        if (_mode == BlendMode.Normal) { Normal(a, b, d); return; }
        if (_table is { } t)
        {
            ReadOnlySpan<byte> lut = t.AsSpan(0, 65536);
            for (int i = 0; i < d.Length; i++) d[i] = lut[a[i] << 8 | b[i]];
            return;
        }
        int done = 0;
        switch (_mode)
        {
            case BlendMode.Addition: done = Simple<AddOp>(a, b, d); break;
            case BlendMode.Subtract: done = Simple<SubOp>(a, b, d); break;
            case BlendMode.Average: done = Simple<AverageOp>(a, b, d); break;
            case BlendMode.Difference: done = Simple<DifferenceOp>(a, b, d); break;
            case BlendMode.Darken: done = Simple<DarkenOp>(a, b, d); break;
            case BlendMode.Lighten: done = Simple<LightenOp>(a, b, d); break;
            case BlendMode.And: done = Simple<AndOp>(a, b, d); break;
            case BlendMode.Or: done = Simple<OrOp>(a, b, d); break;
            case BlendMode.Xor: done = Simple<XorOp>(a, b, d); break;
            case BlendMode.GrainMerge: done = Simple<MergeOp>(a, b, d); break;
            case BlendMode.GrainExtract: done = Simple<ExtractOp>(a, b, d); break;
            case BlendMode.Negation: done = Simple<NegationOp>(a, b, d); break;
            case BlendMode.Extremity: done = Simple<ExtremityOp>(a, b, d); break;
            case BlendMode.Phoenix: done = Simple<PhoenixOp>(a, b, d); break;
            case BlendMode.HardMix: done = Simple<HardMixOp>(a, b, d); break;
            case BlendMode.Multiply when _depth == 8: done = Simple<MultiplyOp>(a, b, d); break;
            case BlendMode.Screen when _depth == 8: done = Simple<ScreenOp>(a, b, d); break;
        }
        if (_depth > 8 && done == 0) done = Integers(a, b, d);
        if (_depth == 8) for (int i = done; i < d.Length; i++) d[i] = (byte)Mix(a[i], Value(_mode, a[i], b[i], 8));
        else for (int i = done / 2; i < d.Length / 2; i++) U16.Put(d, i, Mix(U16.Get(a, i), Value(_mode, U16.Get(a, i), U16.Get(b, i), _depth)));
    }

    /// <summary>Whether <see cref="Value"/> can be calculated in vectors: C's products of 16-bit samples overflow, which matters where they are not divided by <see cref="Quot"/>.</summary>
    private static bool HasIntegers(BlendMode m, int depth) => m is BlendMode.Multiply or BlendMode.Screen or BlendMode.Overlay or BlendMode.HardLight or BlendMode.SoftLight or BlendMode.Exclusion
        or BlendMode.PinLight or BlendMode.LinearLight or BlendMode.Multiply128 or BlendMode.Bleach or BlendMode.Stain
        || depth <= 14 && m is BlendMode.Heat or BlendMode.Freeze or BlendMode.Divide or BlendMode.Dodge or BlendMode.Burn or BlendMode.Reflect or BlendMode.Glow or BlendMode.VividLight
        or BlendMode.SoftDifference or BlendMode.HardOverlay or BlendMode.Geometric or BlendMode.Harmonic;

    /// <summary>The start of a row with more than 8 bits for the modes that need 32 bits; returns the number of bytes done.</summary>
    private int Integers(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d)
    {
        if (!Vector256.IsHardwareAccelerated || !HasIntegers(_mode, _depth)) return 0;
        int i = 0;
        bool mix = _opacity != 1;
        var opacity = Vector256.Create(_opacity);
        var limit = Vector256.Create((1 << _depth) - 1);
        for (; i <= d.Length / 2 - 8; i += 8)
        {
            Vector256<int> va = U16.Load8(a, i), vb = U16.Load8(b, i);
            // samples with too many bits: C's integers may overflow
            if (Vector256.GreaterThanAny(va | vb, limit)) break;
            var v = Values(_mode, va, vb, _depth);
            if (mix) v = Vector256.ConvertToInt32Native(Vector256.ConvertToSingle(va) + Vector256.ConvertToSingle(v - va) * opacity);
            U16.Store8(d, i, v);
        }
        return 2 * i;
    }

    /// <summary>Quotients rounded down. The dividends are positive, except for wrapped products of 16-bit samples.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Quot(Vector256<int> product, Vector256<int> by, int depth)
    {
        // exact, as the dividends have no more than 24 bits
        if (depth <= 11) return Vector256.ConvertToInt32Native(Vector256.ConvertToSingle(product) / Vector256.ConvertToSingle(by));
        return Vector256.Create(Half(product.GetLower(), by.GetLower()), Half(product.GetUpper(), by.GetUpper()));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<int> Half(Vector128<int> product, Vector128<int> by)
        {
            if (!Avx.IsSupported) return Vector128.Create(Quot(product[0], by[0]), Quot(product[1], by[1]), Quot(product[2], by[2]), Quot(product[3], by[3]));
            return Avx.ConvertToVector128Int32WithTruncation(Vector256.Floor(Avx.ConvertToVector256Double(product) / Avx.ConvertToVector256Double(by)));
        }
    }

    /// <summary><see cref="Value"/> for eight samples.</summary>
    private static Vector256<int> Values(BlendMode m, Vector256<int> a, Vector256<int> b, int depth)
    {
        Vector256<int> max = Vector256.Create((1 << depth) - 1), half = Vector256.Create(1 << depth - 1), zero = Vector256<int>.Zero, one = Vector256<int>.One;
        Vector256<int> Clip(Vector256<int> x) => Vector256.Min(Vector256.Max(x, zero), max);
        Vector256<int> Mul(Vector256<int> x, Vector256<int> y) => Quot(x * y, max, depth);
        // the result is replaced where the divisor is 0
        Vector256<int> Burn(Vector256<int> x) => Vector256.ConditionalSelect(Vector256.Equals(x, zero), zero, Vector256.Max(max - Quot(max - b << depth, Vector256.Max(x, one), depth), zero));
        Vector256<int> Dodge(Vector256<int> x) => Vector256.ConditionalSelect(Vector256.Equals(x, max), max, Vector256.Min(Quot(b << depth, Vector256.Max(max - x, one), depth), max));
        Vector256<int> Reflect(Vector256<int> x, Vector256<int> y) => Vector256.ConditionalSelect(Vector256.Equals(y, max), max, Vector256.Min(Quot(x * x, Vector256.Max(max - y, one), depth), max));
        Vector256<int> Heat(Vector256<int> x, Vector256<int> y) => Vector256.ConditionalSelect(Vector256.Equals(x, zero), zero, max - Vector256.Min(Quot((max - y) * (max - y), Vector256.Max(x, one), depth), max));
        Vector256<int> Contrast(Vector256<int> low) => Vector256.ConditionalSelect(low, Mul(a, b) << 1, max - (Mul(max - a, max - b) << 1));
        switch (m)
        {
            case BlendMode.Multiply: return Mul(a, b);
            case BlendMode.Screen: return max - Mul(max - a, max - b);
            case BlendMode.Overlay: return Contrast(Vector256.LessThan(a, half));
            case BlendMode.HardLight: return Contrast(Vector256.LessThan(b, half));
            case BlendMode.SoftLight: return Vector256.Min(max, Mul(a, a) + (Mul(b, Mul(a, max - a)) << 1));
            case BlendMode.Exclusion: return a + b - Quot(a * b << 1, max, depth);
            case BlendMode.PinLight: return Vector256.ConditionalSelect(Vector256.LessThan(b, half), Vector256.Min(a, b << 1), Vector256.Max(a, b - half << 1));
            case BlendMode.LinearLight: return Clip(b + (a << 1) - max + (~Vector256.LessThan(b, half) & max - (half << 1)));
            case BlendMode.Multiply128: return Clip(Vector256.ConvertToInt32Native(Vector256.ConvertToSingle((a - half) * b) / Vector256.Create(0.125f * (1 << depth)) + Vector256.ConvertToSingle(half)));
            case BlendMode.Bleach: return max - b - a;
            case BlendMode.Stain: return (max << 1) - a - b;
            case BlendMode.Heat: return Heat(a, b);
            case BlendMode.Freeze: return Heat(b, a);
            case BlendMode.Divide: return Vector256.ConditionalSelect(Vector256.Equals(b, zero), max, Vector256.Min(Quot(max * a, Vector256.Max(b, one), depth), max));
            case BlendMode.Dodge: return Dodge(a);
            case BlendMode.Burn: return Burn(a);
            case BlendMode.Reflect: return Reflect(a, b);
            case BlendMode.Glow: return Reflect(b, a);
            case BlendMode.VividLight: return Vector256.ConditionalSelect(Vector256.LessThan(a, half), Burn(a << 1), Dodge(a - half << 1));
            case BlendMode.SoftDifference:
                var more = Vector256.GreaterThan(a, b);
                return Clip(Quot(Vector256.ConditionalSelect(more, a - b, b - a) * max, Vector256.Max(Vector256.ConditionalSelect(more, max - b, b), one), depth));
            case BlendMode.HardOverlay:
                var bright = Vector256.GreaterThan(a, half);
                return Vector256.ConditionalSelect(Vector256.Equals(a, max), max, Vector256.Min(max,
                    Quot(Vector256.ConditionalSelect(bright, max * b, a * b << 1), Vector256.ConditionalSelect(bright, Vector256.Max(max - a << 1, one), max), depth)));
            case BlendMode.Geometric: return Vector256.ConvertToInt32Native(Vector256.Round(Vector256.Sqrt(Vector256.ConvertToSingle(a * b)), MidpointRounding.ToEven));
            default: return Quot(a * b << 1, Vector256.Max(a + b, one), depth); // harmonic
        }
    }

    private int Simple<T>(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d) where T : struct, IOp
    {
        var (max, half, opacity) = (Vector256.Create((ushort)((1 << _depth) - 1)), Vector256.Create((ushort)(1 << _depth - 1)), Vector256.Create(_opacity));
        bool mix = _opacity != 1;
        int i = 0;
        if (_depth == 8)
        {
            for (; i <= d.Length - 32; i += 32)
            {
                var (al, ah) = Vector256.Widen(Vector256.Create(a.Slice(i, 32)));
                var (bl, bh) = Vector256.Widen(Vector256.Create(b.Slice(i, 32)));
                var (l, h) = (T.V(al, bl, max, half), T.V(ah, bh, max, half));
                if (mix) (l, h) = (MixRow(al, l, opacity), MixRow(ah, h, opacity));
                Vector256.Narrow(l, h).CopyTo(d[i..]);
            }
            return i;
        }
        for (; i <= d.Length - 32; i += 32)
        {
            var va = Vector256.Create(a.Slice(i, 32)).AsUInt16();
            var v = T.V(va, Vector256.Create(b.Slice(i, 32)).AsUInt16(), max, half);
            (mix ? MixRow(va, v, opacity) : v).AsByte().CopyTo(d[i..]);
        }
        return i;
    }

    private static Vector256<ushort> MixRow(Vector256<ushort> a, Vector256<ushort> v, Vector256<float> opacity)
    {
        var (al, ah) = Vector256.Widen(a);
        var (vl, vh) = Vector256.Widen(v);
        static Vector256<int> F(Vector256<int> a, Vector256<int> v, Vector256<float> o) => Vector256.ConvertToInt32Native(Vector256.ConvertToSingle(a) + Vector256.ConvertToSingle(v - a) * o);
        return Vector256.Narrow(F(al.AsInt32(), vl.AsInt32(), opacity).AsUInt32(), F(ah.AsInt32(), vh.AsInt32(), opacity).AsUInt32());
    }

    private void Normal(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d)
    {
        if (_opacity == 1) { a.CopyTo(d); return; }
        if (_opacity == 0) { b.CopyTo(d); return; }
        float o = _opacity, r = 1f - _opacity;
        var (vo, vr) = (Vector256.Create(o), Vector256.Create(r));
        int i = 0;
        static Vector256<uint> F(Vector256<uint> a, Vector256<uint> b, Vector256<float> o, Vector256<float> r) =>
            Vector256.ConvertToInt32Native(Vector256.ConvertToSingle(a.AsInt32()) * o + Vector256.ConvertToSingle(b.AsInt32()) * r).AsUInt32();
        static Vector256<ushort> W(Vector256<ushort> a, Vector256<ushort> b, Vector256<float> o, Vector256<float> r)
        {
            var (al, ah) = Vector256.Widen(a);
            var (bl, bh) = Vector256.Widen(b);
            return Vector256.Narrow(F(al, bl, o, r), F(ah, bh, o, r));
        }
        if (_depth > 8)
        {
            for (; i <= d.Length - 32; i += 32) W(Vector256.Create(a.Slice(i, 32)).AsUInt16(), Vector256.Create(b.Slice(i, 32)).AsUInt16(), vo, vr).AsByte().CopyTo(d[i..]);
            for (i /= 2; i < d.Length / 2; i++) U16.Put(d, i, (int)(U16.Get(a, i) * o + U16.Get(b, i) * r));
            return;
        }
        for (; i <= d.Length - 32; i += 32)
        {
            var (al, ah) = Vector256.Widen(Vector256.Create(a.Slice(i, 32)));
            var (bl, bh) = Vector256.Widen(Vector256.Create(b.Slice(i, 32)));
            Vector256.Narrow(W(al, bl, vo, vr), W(ah, bh, vo, vr)).CopyTo(d[i..]);
        }
        for (; i < d.Length; i++) d[i] = (byte)(int)(a[i] * o + b[i] * r);
    }
}

/// <summary>blend and tblend.</summary>
public sealed class BlendFilter : SyncFilter
{
    private readonly Blender[] _blend = new Blender[4];
    private readonly Expr?[] _expr = new Expr?[4];
    private Frame? _prev;
    private bool _temporal;
    private static readonly string[] s_vars = ["X", "Y", "W", "H", "SW", "SH", "T", "N", "A", "B", "TOP", "BOTTOM"];

    protected override bool UsesFrameSync => !_temporal;

    protected internal override void Init()
    {
        _temporal = Name == "tblend";
        SetInputs(_temporal ? 1 : 2);
        for (int i = 0; i < 4; i++) ParseExpression(i);
    }

    protected internal override void QueryFormats() => SetFormats(List("blend.pix_fmts"));

    protected internal override void ConfigureOutput(Link o)
    {
        for (int i = 0; i < 4; i++) SetBlend(i);
        if (_temporal) return;
        var b = Inputs[1]!;
        if (In.Width != b.Width || In.Height != b.Height) throw Invalid($"First input link top parameters (size {In.Width}x{In.Height}) do not match the corresponding second input link bottom parameters (size {b.Width}x{b.Height})");
        Sync.ConfigureDual(In, b, Options);
        o.TimeBase = Sync.TimeBase;
    }

    protected override void OnFrame(int pad, Frame f)
    {
        if (!_temporal) { base.OnFrame(pad, f); return; }
        if (_prev is { } p)
        {
            var o = Enabled ? Blend(f, p) : Clone(f);
            Graph.Recycle(p);
            _prev = f;
            Send(0, o);
            return;
        }
        _prev = f;
    }

    protected override void OnEof(int pad, long pts)
    {
        if (_temporal) SendEof(0, Rescale(pts, In.TimeBase, Out.TimeBase));
        else base.OnEof(pad, pts);
    }

    protected internal override bool Request() => _temporal ? In is { Eof: false, Closed: false } && In.Src.Request() : base.Request();

    protected override void OnEvent()
    {
        var a = DualGet(out var b);
        if (b is null) { Send(0, a); return; }
        var o = Blend(a, b);
        Graph.Recycle(a);
        Send(0, o);
    }

    private Frame Blend(Frame a, Frame b)
    {
        var o = NewLike(a);
        int size = Depth > 16 ? 4 : Depth > 8 ? 2 : 1;
        for (int p = 0; p < In.Desc.PlaneCount; p++)
        {
            int w = PlaneW(p), h = PlaneH(p);
            if (_expr[p] is { } e) { Evaluate(e, a, b, o, p, w, h); continue; }
            for (int y = 0; y < h; y++) _blend[p].Row(a.Row(p, y, w * size), b.Row(p, y, w * size), o.Row(p, y, w * size));
        }
        return o;
    }

    private void Evaluate(Expr e, Frame a, Frame b, Frame o, int p, int w, int h)
    {
        Span<double> v = stackalloc double[12];
        bool wide = Depth > 8, real = Depth > 16;
        int size = real ? 4 : wide ? 2 : 1, max = (1 << Depth) - 1;
        (v[2], v[3], v[4], v[5]) = (w, h, w / (double)o.Width, h / (double)o.Height);
        v[6] = o.Pts == FFConst.NoPts ? double.NaN : o.Pts * In.TimeBase.ToDouble();
        v[7] = In.FrameCount;
        for (int y = 0; y < h; y++)
        {
            ReadOnlySpan<byte> s = a.Row(p, y, w * size), t = b.Row(p, y, w * size);
            var d = o.Row(p, y, w * size);
            v[1] = y;
            for (int x = 0; x < w; x++)
            {
                v[0] = x;
                if (real)
                {
                    v[8] = v[10] = BinaryPrimitives.ReadSingleLittleEndian(s[(4 * x)..]);
                    v[9] = v[11] = BinaryPrimitives.ReadSingleLittleEndian(t[(4 * x)..]);
                    BinaryPrimitives.WriteSingleLittleEndian(d[(4 * x)..], (float)e.Eval(v));
                    continue;
                }
                v[8] = v[10] = wide ? U16.Get(s, x) : s[x];
                v[9] = v[11] = wide ? U16.Get(t, x) : t[x];
                double r = e.Eval(v);
                int i = r > 0 ? (int)Math.Min(r, max) : 0;
                if (wide) U16.Put(d, x, i);
                else d[x] = (byte)i;
            }
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        _prev?.Dispose();
    }

    /// <summary>The options for all planes overwrite those of each plane, but an expression only where there was none.</summary>
    private void ParseExpression(int i)
    {
        if (Options.Get($"c{i}_expr") is null && Options.Get("all_expr") is { } all) Options.Set(Name, $"c{i}_expr", all);
        _expr[i] = null;
        if (Options.Get($"c{i}_expr") is { } e) _expr[i] = Expr.Parse(e, s_vars);
    }

    private void SetBlend(int i)
    {
        int all = Options.I("all_mode");
        double opacity = Options.D("all_opacity");
        if (all >= 0) Options.SetValue($"c{i}_mode", all);
        if (opacity < 1) Options.SetValue($"c{i}_opacity", opacity);
        _blend[i] = new((BlendMode)Options.I($"c{i}_mode"), Options.D($"c{i}_opacity"), Depth);
    }

    /// <summary>Plane by plane as config_params: after a wrong expression that plane uses its mode and the next ones are as before.</summary>
    protected override void OnOptionsChanged()
    {
        for (int i = 0; i < 4; i++)
        {
            SetBlend(i);
            ParseExpression(i);
        }
    }
}
