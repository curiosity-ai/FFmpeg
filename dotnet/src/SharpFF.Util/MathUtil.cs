// Port of libavutil/mathematics.c and the arithmetic helpers of libavutil/common.h (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpFF.Util;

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
        if (a == 0) return b;
        if (b == 0) return a;
        ulong u = a < 0 ? 0 - (ulong)a : (ulong)a, v = b < 0 ? 0 - (ulong)b : (ulong)b;
        while (v != 0) (u, v) = (v, u % v);
        return (long)u;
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
        long t = last < a ? a : last > b ? b : last;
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
    private static ReadOnlySpan<byte> SqrtTab =>
    [
          0, 16, 23, 28, 32, 36, 40, 43, 46, 48, 51, 54, 56, 58, 60, 62, 64, 66, 68, 70, 72, 74, 76, 77, 79, 80, 82, 84, 85, 87, 88, 90,
         91, 92, 94, 95, 96, 98, 99,100,102,103,104,105,107,108,109,110,111,112,114,115,116,117,118,119,120,121,122,123,124,125,126,127,
        128,129,130,131,132,133,134,135,136,137,138,139,140,141,142,143,144,144,145,146,147,148,149,150,151,151,152,153,154,155,156,156,
        157,158,159,160,160,161,162,163,164,164,165,166,167,168,168,169,170,171,171,172,173,174,174,175,176,176,177,178,179,179,180,181,
        182,182,183,184,184,185,186,186,187,188,188,189,190,190,191,192,192,193,194,194,195,196,196,197,198,198,199,200,200,201,202,202,
        203,204,204,205,205,206,207,207,208,208,209,210,210,211,212,212,213,213,214,215,215,216,216,217,218,218,219,219,220,220,221,222,
        222,223,223,224,224,225,226,226,227,227,228,228,229,230,230,231,231,232,232,233,233,234,235,235,236,236,237,237,238,238,239,239,
        240,240,241,242,242,243,243,244,244,245,245,246,246,247,247,248,248,249,249,250,250,251,251,252,252,253,253,254,254,255,255,255
    ];
    /// <summary>ff_sqrt of libavcodec/mathops.h: the integer square root, with the rare deviations of the C code near 2^32.</summary>
    public static uint SqrtInt(uint a)
    {
        uint b;
        if (a < 255) return (uint)(SqrtTab[(int)a + 1] - 1) >> 4;
        if (a < 1 << 12) b = (uint)SqrtTab[(int)a >> 4] >> 2;
        else if (a < 1 << 14) b = (uint)SqrtTab[(int)a >> 6] >> 1;
        else if (a < 1 << 16) b = SqrtTab[(int)a >> 8];
        else
        {
            int s = BitOperations.Log2(a >> 16) >> 1;
            uint c = a >> (s + 2);
            b = SqrtTab[(int)(c >> (s + 8))];
            b = (uint)((ulong)c * ((0x100000000UL + b - 1) / b) >> 32) + (b << s);
        }
        return b - (a < b * b ? 1u : 0u);
    }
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
