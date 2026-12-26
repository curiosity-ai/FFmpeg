// Port of libavcodec/flacdsp.c, flacdsp_template.c and the output conventions of x86/flacdsp.asm (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Util;

namespace SharpFF.Codec.LosslessAudio;

internal static class FlacDsp
{
    /// <summary>flac_lpc_16: residual in decoded[order..] is replaced by samples; 32-bit wrapping sums. coeffs[0] belongs to the oldest sample.</summary>
    public static void Lpc16(Span<int> decoded, ReadOnlySpan<int> coeffs, int order, int qlevel)
    {
        coeffs = coeffs[..order];
        for (int i = order; i < decoded.Length; i++)
        {
            var h = decoded.Slice(i - order, coeffs.Length);
            int sum = 0;
            for (int j = 0; j < h.Length; j++) sum += coeffs[j] * h[j];
            decoded[i] += sum >> qlevel;
        }
    }

    /// <summary>flac_lpc_32: 64-bit sums.</summary>
    public static void Lpc32(Span<int> decoded, ReadOnlySpan<int> coeffs, int order, int qlevel)
    {
        coeffs = coeffs[..order];
        for (int i = order; i < decoded.Length; i++)
        {
            var h = decoded.Slice(i - order, coeffs.Length);
            long sum = 0;
            for (int j = 0; j < h.Length; j++) sum += (long)coeffs[j] * h[j];
            decoded[i] += (int)(sum >> qlevel);
        }
    }

    /// <summary>flac_lpc_33.</summary>
    public static void Lpc33(Span<long> decoded, ReadOnlySpan<int> residual, ReadOnlySpan<int> coeffs, int order, int qlevel)
    {
        coeffs = coeffs[..order];
        residual = residual[..decoded.Length];
        for (int i = order; i < decoded.Length; i++)
        {
            var h = decoded.Slice(i - order, coeffs.Length);
            long sum = 0;
            for (int j = 0; j < h.Length; j++) sum += coeffs[j] * h[j];
            decoded[i] = residual[i] + (sum >> qlevel);
        }
    }

    public static void Wasted32(Span<int> d, int wasted)
    {
        while (d.Length >= Vector256<int>.Count)
        {
            (Vector256.Create<int>(d) << wasted).CopyTo(d);
            d = d[Vector256<int>.Count..];
        }
        for (int i = 0; i < d.Length; i++) d[i] <<= wasted;
    }

    public static void Wasted33(Span<long> d, ReadOnlySpan<int> residual, int wasted)
    {
        for (int i = 0; i < d.Length; i++) d[i] = (long)residual[i] << wasted;
    }

    private interface IMode
    {
        static abstract void Apply(ref Vector256<int> a, ref Vector256<int> b);
        static abstract void Apply(ref int a, ref int b);
        /// <summary>The asm versions of the decorrelating modes saturate to 16 bits before shifting; plain stereo wraps.</summary>
        static abstract bool Saturate { get; }
    }

    private readonly struct Indep : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Apply(ref Vector256<int> a, ref Vector256<int> b) { }
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Apply(ref int a, ref int b) { }
        public static bool Saturate => false;
    }

    private readonly struct Left : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Apply(ref Vector256<int> a, ref Vector256<int> b) => b = a - b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Apply(ref int a, ref int b) => b = a - b;
        public static bool Saturate => true;
    }

    private readonly struct Right : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Apply(ref Vector256<int> a, ref Vector256<int> b) => a += b;
        [MethodImpl(MethodImplOptions.AggressiveInlining)] public static void Apply(ref int a, ref int b) => a += b;
        public static bool Saturate => true;
    }

    private readonly struct Mid : IMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Apply(ref Vector256<int> a, ref Vector256<int> b) { var t = a - (b >> 1); a = t + b; b = t; }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Apply(ref int a, ref int b) { int t = a - (b >> 1); a = t + b; b = t; }
        public static bool Saturate => true;
    }

    /// <summary>decorrelate[mode] for packed stereo output (s16 when is32 is false).</summary>
    public static void Stereo(int mode, Span<byte> dst, ReadOnlySpan<int> l, ReadOnlySpan<int> r, int shift, bool is32)
    {
        switch (mode)
        {
            case Flac.IndependentMode: if (is32) Stereo32<Indep>(dst, l, r, shift); else Stereo16<Indep>(dst, l, r, shift); break;
            case Flac.LeftSide: if (is32) Stereo32<Left>(dst, l, r, shift); else Stereo16<Left>(dst, l, r, shift); break;
            case Flac.RightSide: if (is32) Stereo32<Right>(dst, l, r, shift); else Stereo16<Right>(dst, l, r, shift); break;
            default: if (is32) Stereo32<Mid>(dst, l, r, shift); else Stereo16<Mid>(dst, l, r, shift); break;
        }
    }

    private static void Stereo16<T>(Span<byte> dst, ReadOnlySpan<int> l, ReadOnlySpan<int> r, int shift) where T : struct, IMode
    {
        r = r[..l.Length];
        dst = dst[..(l.Length * 4)];
        var low = Vector256.Create(0xFFFF);
        Vector256<int> min = Vector256.Create((int)short.MinValue), max = Vector256.Create((int)short.MaxValue);
        while (l.Length >= 8)
        {
            Vector256<int> a = Vector256.Create(l), b = Vector256.Create(r);
            T.Apply(ref a, ref b);
            if (T.Saturate) { a = Vector256.ClampNative(a, min, max); b = Vector256.ClampNative(b, min, max); }
            (((a << shift) & low) | (b << (shift + 16))).AsByte().CopyTo(dst);
            l = l[8..];
            r = r[8..];
            dst = dst[32..];
        }
        for (int i = 0; i < l.Length; i++)
        {
            int a = l[i], b = r[i];
            T.Apply(ref a, ref b);
            if (T.Saturate) { a = MathUtil.ClipInt16(a); b = MathUtil.ClipInt16(b); }
            BinaryPrimitives.WriteInt32LittleEndian(dst[(i * 4)..], (a << shift & 0xFFFF) | b << shift << 16);
        }
    }

    private static void Stereo32<T>(Span<byte> dst, ReadOnlySpan<int> l, ReadOnlySpan<int> r, int shift) where T : struct, IMode
    {
        r = r[..l.Length];
        dst = dst[..(l.Length * 8)];
        while (l.Length >= 8)
        {
            Vector256<int> a = Vector256.Create(l), b = Vector256.Create(r);
            T.Apply(ref a, ref b);
            Interleave(a << shift, b << shift, dst);
            l = l[8..];
            r = r[8..];
            dst = dst[64..];
        }
        for (int i = 0; i < l.Length; i++)
        {
            int a = l[i], b = r[i];
            T.Apply(ref a, ref b);
            BinaryPrimitives.WriteInt32LittleEndian(dst[(i * 8)..], a << shift);
            BinaryPrimitives.WriteInt32LittleEndian(dst[(i * 8 + 4)..], b << shift);
        }
    }

    /// <summary>Stores a0 b0 a1 b1 ... (64 bytes).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Interleave(Vector256<int> a, Vector256<int> b, Span<byte> dst)
    {
        (Vector256.WidenLower(a.AsUInt32()) | Vector256.WidenLower(b.AsUInt32()) << 32).AsByte().CopyTo(dst);
        (Vector256.WidenUpper(a.AsUInt32()) | Vector256.WidenUpper(b.AsUInt32()) << 32).AsByte().CopyTo(dst[32..]);
    }

    /// <summary>decorrelate_indep for any channel count, packed output.</summary>
    public static void Independent(Span<byte> dst, int[][] src, int channels, int len, int shift, bool is32)
    {
        bool sat = channels is 4 or 6 or 8; // these have asm versions using packssdw
        int bytes = is32 ? 4 : 2, step = channels * bytes;
        for (int c = 0; c < channels; c++)
        {
            var s = src[c].AsSpan(0, len);
            var d = dst.Slice(c * bytes, (len - 1) * step + bytes);
            if (is32)
                for (int i = 0; i < s.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(d[(i * step)..], s[i] << shift);
            else if (sat)
                for (int i = 0; i < s.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(d[(i * step)..], (short)(MathUtil.ClipInt16(s[i]) << shift));
            else
                for (int i = 0; i < s.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(d[(i * step)..], (short)(s[i] << shift));
        }
    }
}
