// Port of the 32-bit versions of libavfilter/vf_blend_init.h and blend_modes.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Filter;

/// <summary>The blend modes for float samples. Like in C some of them are computed in double precision.</summary>
internal sealed class FloatBlender(BlendMode mode, float opacity)
{
    /// <summary>A mode for eight samples; min and max have the operand order of FFMIN and FFMAX, which matters for NaN.</summary>
    private interface IOp { static abstract Vector256<float> V(Vector256<float> a, Vector256<float> b); }
    private interface IWideOp { static abstract Vector256<double> V(Vector256<double> a, Vector256<double> b); }

    private static Vector256<float> One => Vector256<float>.One;
    private static Vector256<float> Half => Vector256.Create(0.5f);
    private static Vector256<float> Two => Vector256.Create(2f);

    // FFMIN(a, b) is a > b ? b : a and FFMAX(a, b) is a > b ? a : b
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<float> Min(Vector256<float> a, Vector256<float> b) => Pick(Vector256.GreaterThan(a, b), b, a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<float> Max(Vector256<float> a, Vector256<float> b) => Pick(Vector256.GreaterThan(a, b), a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<float> Pick(Vector256<float> c, Vector256<float> a, Vector256<float> b) => Vector256.ConditionalSelect(c, a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<float> Abs(Vector256<float> a) => Vector256.Abs(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<double> Min(Vector256<double> a, Vector256<double> b) => Vector256.ConditionalSelect(Vector256.GreaterThan(a, b), b, a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<double> Max(Vector256<double> a, Vector256<double> b) => Vector256.ConditionalSelect(Vector256.GreaterThan(a, b), a, b);

    private struct Addition : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Min(One, a + b); }
    private struct GrainMerge : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => a + b - Half; }
    private struct Multiply128 : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => (a - Half) * b / Vector256.Create(0.125f) + Half; }
    private struct Negation : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => One - Abs(One - a - b); }
    private struct Extremity : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Abs(One - a - b); }
    private struct GrainExtract : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Half + a - b; }
    private struct HardMix : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Vector256.AndNot(One, Vector256.LessThan(a, One - b)); }
    private struct Heat : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Vector256.AndNot(One - Min((One - b) * (One - b) / a, One), Vector256.Equals(a, default)); }
    private struct Freeze : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Vector256.AndNot(One - Min((One - a) * (One - a) / b, One), Vector256.Equals(b, default)); }
    private struct Divide : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Pick(Vector256.Equals(b, default), One, a / b); }
    private struct SoftLight : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => a * a + Two * (b * (a * (One - a))); }
    private struct Exclusion : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => a + b - Two * a * b; }
    private struct PinLight : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Pick(Vector256.LessThan(b, Half), Min(a, Two * b), Max(a, Two * (b - Half))); }
    private struct Phoenix : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Min(a, b) - Max(a, b) + One; }
    private struct Reflect : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Pick(Vector256.Equals(b, One), b, Min(One, a * a / (One - b))); }
    private struct Glow : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Pick(Vector256.Equals(a, One), a, Min(One, b * b / (One - a))); }
    private struct LinearLight : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Pick(Vector256.LessThan(b, Half), b + Two * a - One, b + Two * (a - Half)); }
    private struct SoftDifference : IOp
    {
        public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Pick(Vector256.GreaterThan(a, b),
            Vector256.AndNot((a - b) / (One - b), Vector256.Equals(b, One)), Vector256.AndNot((b - a) / b, Vector256.Equals(b, default)));
    }
    private struct Bleach : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => One - b + (One - a) - One; }
    private struct Stain : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Two - a - b; }
    private struct HardOverlay : IOp
    {
        public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Pick(Vector256.Equals(a, One), One,
            Min(One, b / (Two - Two * a) * (Vector256.GreaterThan(a, Half) & One) + Two * a * b * (Vector256.LessThanOrEqual(a, Half) & One)));
    }
    private struct Average : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => (a + b) / Two; }
    private struct Subtract : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Max(default(Vector256<float>), a - b); }
    private struct Difference : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Abs(a - b); }
    private struct Darken : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Min(a, b); }
    private struct Lighten : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Max(a, b); }
    private struct And : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => a & b; }
    private struct Or : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => a | b; }
    private struct Xor : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => a ^ b; }
    private struct Geometric : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Vector256.Sqrt(Vector256.MaxNumber(a, default) * Vector256.MaxNumber(b, default)); }
    private struct Harmonic : IOp { public static Vector256<float> V(Vector256<float> a, Vector256<float> b) => Vector256.AndNot(Two * a * b / (a + b), Vector256.Equals(a, default) & Vector256.Equals(b, default)); }
    private struct Interpolate : IOp
    {
        public static Vector256<float> V(Vector256<float> a, Vector256<float> b)
        {
            Span<float> t = stackalloc float[8];
            for (int i = 0; i < 8; i++) t[i] = (2 - MathF.Cos((float)(a[i] * Math.PI)) - MathF.Cos((float)(b[i] * Math.PI))) * 0.25f;
            return Vector256.Create((ReadOnlySpan<float>)t);
        }
    }

    private static Vector256<double> One64 => Vector256<double>.One;
    private static Vector256<double> Two64 => Vector256.Create(2.0);
    private static Vector256<double> Half64 => Vector256.Create(0.5);
    // the products and differences of two float samples are rounded to float first
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<double> Round(Vector256<double> v) => Vector256.WidenLower(Vector256.Narrow(v, v));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<double> Mul(Vector256<double> a, Vector256<double> b) => Round(a * b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static Vector256<double> Scr(Vector256<double> a, Vector256<double> b) => (One64 - a) * (One64 - b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> BurnOf(Vector256<double> a, Vector256<double> b) => Vector256.ConditionalSelect(Vector256.LessThanOrEqual(a, default), a, Max(default(Vector256<double>), One64 - (One64 - b) / a));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> DodgeOf(Vector256<double> a, Vector256<double> b) => Vector256.ConditionalSelect(Vector256.GreaterThanOrEqual(a, One64), a, Min(One64, b / (One64 - a)));

    private struct Multiply : IWideOp { public static Vector256<double> V(Vector256<double> a, Vector256<double> b) => Mul(a, b); }
    private struct Screen : IWideOp { public static Vector256<double> V(Vector256<double> a, Vector256<double> b) => One64 - Scr(a, b); }
    private struct Overlay : IWideOp { public static Vector256<double> V(Vector256<double> a, Vector256<double> b) => Vector256.ConditionalSelect(Vector256.LessThan(a, Half64), Two64 * Mul(a, b), One64 - Two64 * Scr(a, b)); }
    private struct HardLight : IWideOp { public static Vector256<double> V(Vector256<double> a, Vector256<double> b) => Vector256.ConditionalSelect(Vector256.LessThan(b, Half64), Two64 * Mul(b, a), One64 - Two64 * Scr(b, a)); }
    private struct Burn : IWideOp { public static Vector256<double> V(Vector256<double> a, Vector256<double> b) => BurnOf(a, b); }
    private struct Dodge : IWideOp { public static Vector256<double> V(Vector256<double> a, Vector256<double> b) => DodgeOf(a, b); }
    private struct VividLight : IWideOp { public static Vector256<double> V(Vector256<double> a, Vector256<double> b) => Vector256.ConditionalSelect(Vector256.LessThan(a, Half64), BurnOf(Two64 * a, b), DodgeOf(Two64 * Round(a - Half64), b)); }

    public void Row(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d)
    {
        switch (mode)
        {
            case BlendMode.Addition: Run<Addition>(a, b, d); break;
            case BlendMode.And: Run<And>(a, b, d); break;
            case BlendMode.Average: Run<Average>(a, b, d); break;
            case BlendMode.Burn: RunWide<Burn>(a, b, d); break;
            case BlendMode.Darken: Run<Darken>(a, b, d); break;
            case BlendMode.Difference: Run<Difference>(a, b, d); break;
            case BlendMode.GrainExtract: Run<GrainExtract>(a, b, d); break;
            case BlendMode.Divide: Run<Divide>(a, b, d); break;
            case BlendMode.Dodge: RunWide<Dodge>(a, b, d); break;
            case BlendMode.Exclusion: Run<Exclusion>(a, b, d); break;
            case BlendMode.HardLight: RunWide<HardLight>(a, b, d); break;
            case BlendMode.Lighten: Run<Lighten>(a, b, d); break;
            case BlendMode.Multiply: RunWide<Multiply>(a, b, d); break;
            case BlendMode.Negation: Run<Negation>(a, b, d); break;
            case BlendMode.Or: Run<Or>(a, b, d); break;
            case BlendMode.Overlay: RunWide<Overlay>(a, b, d); break;
            case BlendMode.Phoenix: Run<Phoenix>(a, b, d); break;
            case BlendMode.PinLight: Run<PinLight>(a, b, d); break;
            case BlendMode.Reflect: Run<Reflect>(a, b, d); break;
            case BlendMode.Screen: RunWide<Screen>(a, b, d); break;
            case BlendMode.SoftLight: Run<SoftLight>(a, b, d); break;
            case BlendMode.Subtract: Run<Subtract>(a, b, d); break;
            case BlendMode.VividLight: RunWide<VividLight>(a, b, d); break;
            case BlendMode.Xor: Run<Xor>(a, b, d); break;
            case BlendMode.HardMix: Run<HardMix>(a, b, d); break;
            case BlendMode.LinearLight: Run<LinearLight>(a, b, d); break;
            case BlendMode.Glow: Run<Glow>(a, b, d); break;
            case BlendMode.GrainMerge: Run<GrainMerge>(a, b, d); break;
            case BlendMode.Multiply128: Run<Multiply128>(a, b, d); break;
            case BlendMode.Heat: Run<Heat>(a, b, d); break;
            case BlendMode.Freeze: Run<Freeze>(a, b, d); break;
            case BlendMode.Extremity: Run<Extremity>(a, b, d); break;
            case BlendMode.SoftDifference: Run<SoftDifference>(a, b, d); break;
            case BlendMode.Geometric: Run<Geometric>(a, b, d); break;
            case BlendMode.Harmonic: Run<Harmonic>(a, b, d); break;
            case BlendMode.Bleach: Run<Bleach>(a, b, d); break;
            case BlendMode.Stain: Run<Stain>(a, b, d); break;
            case BlendMode.Interpolate: Run<Interpolate>(a, b, d); break;
            case BlendMode.HardOverlay: Run<HardOverlay>(a, b, d); break;
            default: Normal(a, b, d); break;
        }
    }

    private void Normal(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d)
    {
        if (opacity == 1) { a.CopyTo(d); return; }
        if (opacity == 0) { b.CopyTo(d); return; }
        var (o, r) = (Vector256.Create(opacity), Vector256.Create(1f - opacity));
        for (; d.Length >= 32; d = d[32..], a = a[32..], b = b[32..]) (Vector256.Create(a).AsSingle() * o + Vector256.Create(b).AsSingle() * r).AsByte().CopyTo(d);
        for (; d.Length >= 4; d = d[4..], a = a[4..], b = b[4..])
            BinaryPrimitives.WriteSingleLittleEndian(d, BinaryPrimitives.ReadSingleLittleEndian(a) * opacity + BinaryPrimitives.ReadSingleLittleEndian(b) * (1f - opacity));
    }

    private void Run<T>(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d) where T : struct, IOp
    {
        var o = Vector256.Create(opacity);
        for (; d.Length >= 32; d = d[32..], a = a[32..], b = b[32..])
        {
            var va = Vector256.Create(a).AsSingle();
            (va + (T.V(va, Vector256.Create(b).AsSingle()) - va) * o).AsByte().CopyTo(d);
        }
        if (d.Length == 0) return;
        Span<byte> t = stackalloc byte[64];
        t.Clear();
        a[..d.Length].CopyTo(t);
        b[..d.Length].CopyTo(t[32..]);
        var last = Vector256.Create((ReadOnlySpan<byte>)t).AsSingle();
        (last + (T.V(last, Vector256.Create((ReadOnlySpan<byte>)t[32..]).AsSingle()) - last) * o).AsByte().CopyTo(t);
        t[..d.Length].CopyTo(d);
    }

    private void RunWide<T>(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> d) where T : struct, IWideOp
    {
        var o = Vector256.Create((double)opacity);
        for (; d.Length >= 32; d = d[32..], a = a[32..], b = b[32..]) Wide<T>(Vector256.Create(a).AsSingle(), Vector256.Create(b).AsSingle(), o).AsByte().CopyTo(d);
        if (d.Length == 0) return;
        Span<byte> t = stackalloc byte[64];
        t.Clear();
        a[..d.Length].CopyTo(t);
        b[..d.Length].CopyTo(t[32..]);
        Wide<T>(Vector256.Create((ReadOnlySpan<byte>)t).AsSingle(), Vector256.Create((ReadOnlySpan<byte>)t[32..]).AsSingle(), o).AsByte().CopyTo(t);
        t[..d.Length].CopyTo(d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Wide<T>(Vector256<float> a, Vector256<float> b, Vector256<double> o) where T : struct, IWideOp
    {
        var (al, ah) = Vector256.Widen(a);
        var (bl, bh) = Vector256.Widen(b);
        return Vector256.Narrow(al + (T.V(al, bl) - al) * o, ah + (T.V(ah, bh) - ah) * o);
    }
}
