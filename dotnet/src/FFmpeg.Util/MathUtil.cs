// Port of libavutil/mathematics.c and the arithmetic helpers of libavutil/common.h (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;

namespace FFmpeg.Util;

public static class FFConst
{
    public const int TimeBase = 1000000;
    public const long NoPts = long.MinValue;
    /// <summary>AV_INPUT_BUFFER_PADDING_SIZE: every packet/extradata buffer has this many readable zero bytes after its payload.</summary>
    public const int InputPadding = 64;
    /// <summary>Row alignment used by frame allocation.</summary>
    public const int StrideAlign = 64;
}

[Flags]
public enum Rounding { Zero = 0, Inf = 1, Down = 2, Up = 3, NearInf = 5, PassMinMax = 8192 }

public static class MathUtil
{
    /// <summary>av_sat_add64.</summary>
    public static long SatAdd(long a, long b)
    {
        long r = unchecked(a + b);
        return ((a ^ r) & (b ^ r)) >= 0 ? r : a < 0 ? long.MinValue : long.MaxValue;
    }

    /// <summary>av_sat_sub64.</summary>
    public static long SatSub(long a, long b)
    {
        long r = unchecked(a - b);
        return ((a ^ b) & (a ^ r)) >= 0 ? r : a < 0 ? long.MinValue : long.MaxValue;
    }

    public static long Gcd(long a, long b)
    {
        a = Math.Abs(a);
        b = Math.Abs(b);
        while (b != 0) (a, b) = (b, a % b);
        return a;
    }

    public static long Rescale(long a, long b, long c) => RescaleRnd(a, b, c, Rounding.NearInf);
    public static long RescaleQ(long a, Rational bq, Rational cq) => RescaleQRnd(a, bq, cq, Rounding.NearInf);

    public static long RescaleQRnd(long a, Rational bq, Rational cq, Rounding rnd) =>
        RescaleRnd(a, bq.Num * (long)cq.Den, cq.Num * (long)bq.Den, rnd);

    /// <summary>av_rescale_rnd (exact 128-bit intermediate). Returns long.MinValue on invalid input or overflow.</summary>
    public static long RescaleRnd(long a, long b, long c, Rounding rnd)
    {
        if (c <= 0 || b < 0) return long.MinValue;
        if ((rnd & Rounding.PassMinMax) != 0)
        {
            if (a is long.MinValue or long.MaxValue) return a;
            rnd &= ~Rounding.PassMinMax;
        }
        if (a < 0)
            return unchecked((long)(0UL - (ulong)RescaleRnd(-Math.Max(a, -long.MaxValue), b, c, rnd ^ (Rounding)((int)rnd >> 1 & 1))));

        long r = 0;
        if (rnd == Rounding.NearInf) r = c / 2;
        else if (((int)rnd & 1) != 0) r = c - 1;

        if (b <= int.MaxValue && c <= int.MaxValue && a <= int.MaxValue)
            return (a * b + r) / c;
        UInt128 q = ((UInt128)(ulong)a * (ulong)b + (ulong)r) / (ulong)c;
        return q > (UInt128)long.MaxValue ? long.MinValue : (long)q;
    }

    /// <summary>av_compare_ts.</summary>
    public static int CompareTs(long tsA, Rational tbA, long tsB, Rational tbB)
    {
        Int128 a = (Int128)tsA * tbA.Num * tbB.Den, b = (Int128)tsB * tbB.Num * tbA.Den;
        return a < b ? -1 : a > b ? 1 : 0;
    }

    /// <summary>av_rescale_delta: rescales a timestamp while preserving sample-accurate durations.</summary>
    public static long RescaleDelta(Rational inTb, long inTs, Rational fsTb, int duration, ref long last, Rational outTb)
    {
        if (last == FFConst.NoPts || duration == 0 || inTb.Num * (long)outTb.Den <= outTb.Num * (long)inTb.Den)
            return Simple(ref last);
        long a = RescaleQRnd(2 * inTs - 1, inTb, fsTb, Rounding.Down) >> 1;
        long b = (RescaleQRnd(2 * inTs + 1, inTb, fsTb, Rounding.Up) + 1) >> 1;
        if (last < 2 * a - b || last > 2 * b - a) return Simple(ref last);
        long t = Math.Clamp(last, a, b);
        last = t + duration;
        return RescaleQ(t, fsTb, outTb);

        long Simple(ref long l)
        {
            l = RescaleQ(inTs, inTb, fsTb) + duration;
            return RescaleQ(inTs, inTb, outTb);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte ClipUInt8(int a) => (a & ~0xFF) != 0 ? (byte)(~a >> 31) : (byte)a;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static sbyte ClipInt8(int a) => ((a + 0x80) & ~0xFF) != 0 ? (sbyte)((a >> 31) ^ 0x7F) : (sbyte)a;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort ClipUInt16(int a) => (a & ~0xFFFF) != 0 ? (ushort)(~a >> 31) : (ushort)a;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static short ClipInt16(int a) => ((a + 0x8000) & ~0xFFFF) != 0 ? (short)((a >> 31) ^ 0x7FFF) : (short)a;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ClipInt32(long a) => a != (int)a ? (int)((a >> 63) ^ 0x7FFFFFFF) : (int)a;
    /// <summary>av_clip_uintp2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ClipUIntP2(int a, int p) => (a & ~((1 << p) - 1)) != 0 ? (~a >> 31) & ((1 << p) - 1) : a;
    /// <summary>av_clip_intp2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ClipIntP2(int a, int p) =>
        (((uint)a + (1u << p)) & ~((2u << p) - 1)) != 0 ? (a >> 31) ^ ((1 << p) - 1) : a;
    /// <summary>av_log2 (returns 0 for 0).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Log2(uint v) => BitOperations.Log2(v);
    /// <summary>AV_CEIL_RSHIFT.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CeilRShift(int a, int b) => -((-a) >> b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Align(int x, int a) => (x + a - 1) & ~(a - 1);
    /// <summary>mid_pred: median of three.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int MidPred(int a, int b, int c) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SignExtend(int val, int bits) => (val << (32 - bits)) >> (32 - bits);
}
