// Port of libswresample/audioconvert.c and x86/audio_convert.asm (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.SwResample;

/// <summary>Converts <paramref name="src"/> to <paramref name="dst"/>. When <paramref name="asm"/> is set, out of range input saturates like the x86 assembly, else like the C expression.</summary>
internal delegate void ConvertFn<TIn, TOut>(ReadOnlySpan<TIn> src, Span<TOut> dst, bool asm);

/// <summary>Sample type conversions between typed spans, (de)interleaving, and typed to byte copies.</summary>
internal static class SampleConvert
{
    /// <summary>Elements converted per step; a multiple of 16 so that only the last step of a region has a vector tail.</summary>
    public const int Chunk = 1024;

    // ---- rounding ----

    /// <summary>lrintf: round half to even; out of range gives long.MinValue.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Lrintf(float x) => Sse.X64.IsSupported ? Sse.X64.ConvertToInt64(Vector128.CreateScalar(x))
        : x is >= -9223372036854775808f and < 9223372036854775808f ? (long)MathF.Round(x) : long.MinValue;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Lrint(double x) => Sse2.X64.IsSupported ? Sse2.X64.ConvertToInt64(Vector128.CreateScalar(x))
        : x is >= -9223372036854775808d and < 9223372036854775808d ? (long)Math.Round(x) : long.MinValue;

    // ---- typed <-> bytes ----

    public static void Load<T>(ReadOnlySpan<byte> src, Span<T> dst) where T : unmanaged
    {
        src = src[..(dst.Length * Unit<T>())];
        while (dst.Length >= Vector256<T>.Count)
        {
            Vector256.Create(src).As<byte, T>().CopyTo(dst);
            src = src[32..];
            dst = dst[Vector256<T>.Count..];
        }
        if (dst.IsEmpty) return;
        Span<byte> tail = stackalloc byte[32];
        Span<T> t = stackalloc T[Vector256<T>.Count];
        src.CopyTo(tail);
        Vector256.Create((ReadOnlySpan<byte>)tail).As<byte, T>().CopyTo(t);
        t[..dst.Length].CopyTo(dst);
    }

    public static void Store<T>(ReadOnlySpan<T> src, Span<byte> dst) where T : unmanaged
    {
        dst = dst[..(src.Length * Unit<T>())];
        while (src.Length >= Vector256<T>.Count)
        {
            Vector256.Create(src).As<T, byte>().CopyTo(dst);
            dst = dst[32..];
            src = src[Vector256<T>.Count..];
        }
        if (src.IsEmpty) return;
        Span<byte> tail = stackalloc byte[32];
        Span<T> t = stackalloc T[Vector256<T>.Count];
        src.CopyTo(t);
        Vector256.Create((ReadOnlySpan<T>)t).As<T, byte>().CopyTo(tail);
        tail[..dst.Length].CopyTo(dst);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Unit<T>() where T : unmanaged => 32 / Vector256<T>.Count;

    /// <summary>Loads contiguous samples of type TIn from bytes and converts them.</summary>
    public static void FromBytes<TIn, TOut>(ReadOnlySpan<byte> src, Span<TOut> dst, bool asm, ConvertFn<TIn, TOut> f) where TIn : unmanaged
    {
        Span<TIn> tmp = stackalloc TIn[Math.Min(dst.Length, Chunk)];
        while (dst.Length > 0)
        {
            int n = Math.Min(dst.Length, Chunk);
            Load(src, tmp[..n]);
            f(tmp[..n], dst[..n], asm);
            src = src[(n * Unit<TIn>())..];
            dst = dst[n..];
        }
    }

    /// <summary>Converts samples and stores them contiguously as TOut bytes.</summary>
    public static void ToBytes<TIn, TOut>(ReadOnlySpan<TIn> src, Span<byte> dst, bool asm, ConvertFn<TIn, TOut> f) where TOut : unmanaged
    {
        Span<TOut> tmp = stackalloc TOut[Math.Min(src.Length, Chunk)];
        while (src.Length > 0)
        {
            int n = Math.Min(src.Length, Chunk);
            f(src[..n], tmp[..n], asm);
            Store<TOut>(tmp[..n], dst);
            dst = dst[(n * Unit<TOut>())..];
            src = src[n..];
        }
    }

    // ---- interleaving ----

    /// <summary>packed[i * channels + ch] = plane[i].</summary>
    public static void InterleaveChannel<T>(ReadOnlySpan<T> plane, Span<T> packed, int ch, int channels)
    {
        int o = ch;
        foreach (T v in plane)
        {
            packed[o] = v;
            o += channels;
        }
    }

    public static void DeinterleaveChannel<T>(ReadOnlySpan<T> packed, Span<T> plane, int ch, int channels)
    {
        int o = ch;
        for (int i = 0; i < plane.Length; i++)
        {
            plane[i] = packed[o];
            o += channels;
        }
    }

    public static void Interleave2<T>(ReadOnlySpan<T> a, ReadOnlySpan<T> b, Span<T> d) where T : unmanaged
    {
        b = b[..a.Length];
        d = d[..(2 * a.Length)];
        if (Avx2.IsSupported && Unit<T>() is 2 or 4)
        {
            while (a.Length >= Vector256<T>.Count)
            {
                Vector256<T> x = Vector256.Create(a), y = Vector256.Create(b), lo, hi;
                if (Unit<T>() == 2)
                {
                    lo = Avx2.UnpackLow(x.AsInt16(), y.AsInt16()).As<short, T>();
                    hi = Avx2.UnpackHigh(x.AsInt16(), y.AsInt16()).As<short, T>();
                }
                else
                {
                    lo = Avx2.UnpackLow(x.AsInt32(), y.AsInt32()).As<int, T>();
                    hi = Avx2.UnpackHigh(x.AsInt32(), y.AsInt32()).As<int, T>();
                }
                Avx2.Permute2x128(lo.AsInt32(), hi.AsInt32(), 0x20).As<int, T>().CopyTo(d);
                Avx2.Permute2x128(lo.AsInt32(), hi.AsInt32(), 0x31).As<int, T>().CopyTo(d[Vector256<T>.Count..]);
                a = a[Vector256<T>.Count..];
                b = b[Vector256<T>.Count..];
                d = d[(2 * Vector256<T>.Count)..];
            }
        }
        b = b[..a.Length];
        for (int i = 0; i < a.Length; i++)
        {
            d[2 * i] = a[i];
            d[2 * i + 1] = b[i];
        }
    }

    public static void Deinterleave2<T>(ReadOnlySpan<T> s, Span<T> a, Span<T> b) where T : unmanaged
    {
        s = s[..(2 * a.Length)];
        b = b[..a.Length];
        if (Avx2.IsSupported && Unit<T>() is 2 or 4)
        {
            var sh = Vector256.Create((byte)0, 1, 4, 5, 8, 9, 12, 13, 2, 3, 6, 7, 10, 11, 14, 15, 0, 1, 4, 5, 8, 9, 12, 13, 2, 3, 6, 7, 10, 11, 14, 15);
            while (a.Length >= Vector256<T>.Count)
            {
                Vector256<T> x = Vector256.Create(s), y = Vector256.Create(s[Vector256<T>.Count..]);
                Vector256<long> p, q;
                if (Unit<T>() == 2) (p, q) = (Avx2.Shuffle(x.AsByte(), sh).AsInt64(), Avx2.Shuffle(y.AsByte(), sh).AsInt64());
                else (p, q) = (Avx2.Shuffle(x.AsInt32(), 0xD8).AsInt64(), Avx2.Shuffle(y.AsInt32(), 0xD8).AsInt64());
                Avx2.Permute4x64(Avx2.UnpackLow(p, q), 0xD8).As<long, T>().CopyTo(a);
                Avx2.Permute4x64(Avx2.UnpackHigh(p, q), 0xD8).As<long, T>().CopyTo(b);
                a = a[Vector256<T>.Count..];
                b = b[Vector256<T>.Count..];
                s = s[(2 * Vector256<T>.Count)..];
            }
        }
        s = s[..(2 * a.Length)];
        b = b[..a.Length];
        for (int i = 0; i < a.Length; i++)
        {
            a[i] = s[2 * i];
            b[i] = s[2 * i + 1];
        }
    }

    // ---- conversions; the scalar expressions are the CONV_FUNC list ----

    public static void Same<T>(ReadOnlySpan<T> s, Span<T> d, bool asm) => s.CopyTo(d);

    public static void Conv(ReadOnlySpan<byte> s, Span<short> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = (short)((s[i] - 0x80) << 8); }
    public static void Conv(ReadOnlySpan<byte> s, Span<int> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = (s[i] - 0x80) << 24; }
    public static void Conv(ReadOnlySpan<byte> s, Span<long> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = (long)(s[i] - 0x80) << 56; }
    public static void Conv(ReadOnlySpan<byte> s, Span<float> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = (s[i] - 0x80) * (1.0f / (1 << 7)); }
    public static void Conv(ReadOnlySpan<byte> s, Span<double> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = (s[i] - 0x80) * (1.0 / (1 << 7)); }

    public static void Conv(ReadOnlySpan<short> s, Span<byte> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = (byte)((s[i] >> 8) + 0x80); }

    public static void Conv(ReadOnlySpan<short> s, Span<int> d, bool asm)
    {
        d = d[..s.Length];
        while (s.Length >= 16)
        {
            var (lo, hi) = Vector256.Widen(Vector256.Create(s));
            (lo << 16).CopyTo(d);
            (hi << 16).CopyTo(d[8..]);
            s = s[16..];
            d = d[16..];
        }
        d = d[..s.Length];
        for (int i = 0; i < s.Length; i++) d[i] = s[i] << 16;
    }

    public static void Conv(ReadOnlySpan<short> s, Span<long> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = (long)s[i] << 48; }

    public static void Conv(ReadOnlySpan<short> s, Span<float> d, bool asm)
    {
        const float k = 1.0f / (1 << 15);
        d = d[..s.Length];
        while (s.Length >= 16)
        {
            var (lo, hi) = Vector256.Widen(Vector256.Create(s));
            (Vector256.ConvertToSingle(lo) * k).CopyTo(d);
            (Vector256.ConvertToSingle(hi) * k).CopyTo(d[8..]);
            s = s[16..];
            d = d[16..];
        }
        d = d[..s.Length];
        for (int i = 0; i < s.Length; i++) d[i] = s[i] * k;
    }

    public static void Conv(ReadOnlySpan<short> s, Span<double> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = s[i] * (1.0 / (1 << 15)); }

    public static void Conv(ReadOnlySpan<int> s, Span<byte> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = (byte)((s[i] >> 24) + 0x80); }

    public static void Conv(ReadOnlySpan<int> s, Span<short> d, bool asm)
    {
        d = d[..s.Length];
        while (s.Length >= 16)
        {
            Vector256.Narrow(Vector256.Create(s) >> 16, Vector256.Create(s[8..]) >> 16).CopyTo(d);
            s = s[16..];
            d = d[16..];
        }
        d = d[..s.Length];
        for (int i = 0; i < s.Length; i++) d[i] = (short)(s[i] >> 16);
    }

    public static void Conv(ReadOnlySpan<int> s, Span<long> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = (long)s[i] << 32; }

    public static void Conv(ReadOnlySpan<int> s, Span<float> d, bool asm)
    {
        const float k = 1.0f / (1U << 31);
        d = d[..s.Length];
        while (s.Length >= 8)
        {
            (Vector256.ConvertToSingle(Vector256.Create(s)) * k).CopyTo(d);
            s = s[8..];
            d = d[8..];
        }
        d = d[..s.Length];
        for (int i = 0; i < s.Length; i++) d[i] = s[i] * k;
    }

    public static void Conv(ReadOnlySpan<int> s, Span<double> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = s[i] * (1.0 / (1U << 31)); }

    public static void Conv(ReadOnlySpan<long> s, Span<byte> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = (byte)((s[i] >> 56) + 0x80); }
    public static void Conv(ReadOnlySpan<long> s, Span<short> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = (short)(s[i] >> 48); }
    public static void Conv(ReadOnlySpan<long> s, Span<int> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = (int)(s[i] >> 32); }
    public static void Conv(ReadOnlySpan<long> s, Span<float> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = s[i] * (1.0f / (1UL << 63)); }
    public static void Conv(ReadOnlySpan<long> s, Span<double> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = s[i] * (1.0 / (1UL << 63)); }

    public static void Conv(ReadOnlySpan<float> s, Span<byte> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = MathUtil.ClipUInt8((int)(Lrintf(s[i] * (1 << 7)) + 0x80)); }

    public static void Conv(ReadOnlySpan<float> s, Span<short> d, bool asm)
    {
        d = d[..s.Length];
        if (Avx2.IsSupported)
        {
            var k = Vector256.Create(32768f);
            var limit = Vector256.Create(2147483648f);
            while (s.Length >= 16)
            {
                var a = Vector256.Create(s) * k;
                var b = Vector256.Create(s[8..]) * k;
                // the assembly saturates through the "integer indefinite" value 0x80000000; the C code goes through 64 bits
                if (!asm && !Vector256.LessThanAll(Vector256.Max(Vector256.Abs(a), Vector256.Abs(b)), limit)) ScalarS16(s[..16], d);
                else Avx2.Permute4x64(Avx2.PackSignedSaturate(Avx.ConvertToVector256Int32(a), Avx.ConvertToVector256Int32(b)).AsInt64(), 0xD8).AsInt16().CopyTo(d);
                s = s[16..];
                d = d[16..];
            }
        }
        ScalarS16(s, d);
    }

    private static void ScalarS16(ReadOnlySpan<float> s, Span<short> d)
    {
        d = d[..s.Length];
        for (int i = 0; i < s.Length; i++) d[i] = MathUtil.ClipInt16((int)Lrintf(s[i] * (1 << 15)));
    }

    public static void Conv(ReadOnlySpan<float> s, Span<int> d, bool asm)
    {
        d = d[..s.Length];
        if (Avx2.IsSupported)
        {
            var k = Vector256.Create(2147483648f);
            while (s.Length >= 8)
            {
                var v = Vector256.Create(s) * k;
                if (!asm && Vector256.GreaterThanOrEqualAny(Vector256.Abs(v), Vector256.Create(9.2233720e18f)) || !asm && !Vector256.EqualsAll(v, v)) ScalarS32(s[..8], d);
                else (Avx.ConvertToVector256Int32(v) + Avx.CompareNotLessThan(v, k).AsInt32()).CopyTo(d);
                s = s[8..];
                d = d[8..];
            }
        }
        ScalarS32(s, d);
    }

    private static void ScalarS32(ReadOnlySpan<float> s, Span<int> d)
    {
        d = d[..s.Length];
        for (int i = 0; i < s.Length; i++) d[i] = MathUtil.ClipInt32(Lrintf(s[i] * (1U << 31)));
    }

    public static void Conv(ReadOnlySpan<float> s, Span<long> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = Lrintf(s[i] * (1UL << 63)); }

    public static void Conv(ReadOnlySpan<float> s, Span<double> d, bool asm)
    {
        d = d[..s.Length];
        while (s.Length >= 8)
        {
            var (lo, hi) = Vector256.Widen(Vector256.Create(s));
            lo.CopyTo(d);
            hi.CopyTo(d[4..]);
            s = s[8..];
            d = d[8..];
        }
        d = d[..s.Length];
        for (int i = 0; i < s.Length; i++) d[i] = s[i];
    }

    public static void Conv(ReadOnlySpan<double> s, Span<byte> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = MathUtil.ClipUInt8((int)(Lrint(s[i] * (1 << 7)) + 0x80)); }
    public static void Conv(ReadOnlySpan<double> s, Span<short> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = MathUtil.ClipInt16((int)Lrint(s[i] * (1 << 15))); }
    public static void Conv(ReadOnlySpan<double> s, Span<int> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = MathUtil.ClipInt32(Lrint(s[i] * (1U << 31))); }
    public static void Conv(ReadOnlySpan<double> s, Span<long> d, bool asm) { d = d[..s.Length]; for (int i = 0; i < s.Length; i++) d[i] = Lrint(s[i] * (1UL << 63)); }

    public static void Conv(ReadOnlySpan<double> s, Span<float> d, bool asm)
    {
        d = d[..s.Length];
        while (s.Length >= 8)
        {
            Vector256.Narrow(Vector256.Create(s), Vector256.Create(s[4..])).CopyTo(d);
            s = s[8..];
            d = d[8..];
        }
        d = d[..s.Length];
        for (int i = 0; i < s.Length; i++) d[i] = (float)s[i];
    }

    /// <summary>True when the x86 build has an assembly routine for this conversion (which then handles len &amp; ~15 frames).</summary>
    public static bool HasAsm(SampleFormat o, SampleFormat i, int channels)
    {
        if (i.ToPacked() != SampleFormat.Flt || o.ToPacked() is not (SampleFormat.S16 or SampleFormat.S32)) return false; // others are identical in C and asm
        if (channels == 1 || i.IsPlanar == o.IsPlanar || channels == 2) return true;
        return o.ToPacked() == SampleFormat.S32 && (channels == 6 || channels == 8 && i.IsPlanar);
    }
}
