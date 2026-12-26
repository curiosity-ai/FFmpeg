// Port of the reconstruction in libavcodec/jpeg2000dec.c and of jpeg2000dsp.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.Jpeg2000;

internal enum Transform { Irreversible97, Reversible53, Integer97 }

/// <summary>The samples of one component of a tile, from coefficients to pixels. Irreversible97 uses floats, the others integers.</summary>
internal sealed class ComponentSamples
{
    /// <summary>I_PRESHIFT: additional bits of the integer 9/7 transform.</summary>
    private const int PreShift = 8;

    private readonly InverseWavelet<float, Wavelet97> _wavelet97 = new();
    private readonly InverseWavelet<int, Wavelet97Integer> _wavelet97Integer = new();
    private readonly InverseWavelet<int, Wavelet53> _wavelet53 = new();
    private float[] _floats = [];
    private int[] _ints = [];
    private ushort[] _line = [];
    private int _size;

    public Transform Transform { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>Starts with a component of zeros.</summary>
    public void Reset(Transform transform, int width, int height)
    {
        (Transform, Width, Height, _size) = (transform, width, height, width * height);
        if (transform == Transform.Irreversible97) Clear(ref _floats, _size);
        else Clear(ref _ints, _size);

        static void Clear<T>(ref T[] a, int size)
        {
            if (a.Length < size) a = new T[size];
            else a.AsSpan(0, size).Clear();
        }
    }

    /// <summary>The ROI shift at the end of decode_cblk: coefficients outside the region of interest were scaled down.</summary>
    public static void ShiftRegionOfInterest(Span<int> block, int shift, int bitPlanes)
    {
        int mask = (int)(uint.MaxValue >> Math.Min(bitPlanes + 1, 31));
        if (bitPlanes >= 31) mask = 0;
        foreach (ref int v in block)
        {
            int magnitude = v & int.MaxValue;
            if ((magnitude & ~mask) == 0) v = magnitude << shift | v & int.MinValue;
        }
    }

    /// <summary>dequantization_*: puts a code block of signs and magnitudes in its place.</summary>
    public void SetBlock(ReadOnlySpan<int> block, int x, int y, int width, int height, int bitPlanes, float stepSize, int integerStepSize)
    {
        int down = 31 - bitPlanes;
        if (Transform == Transform.Irreversible97)
        {
            float scale = stepSize / (1L << down);
            for (int j = 0; j < height; j++) Scale(block.Slice(j * width, width), _floats.AsSpan((y + j) * Width + x, width), scale);
        }
        else if (Transform == Transform.Integer97)
        {
            float scale = stepSize / (1L << down) * (1 << PreScale) * (1 << 16 + PreShift);
            int factor = (int)(scale + 0.5);
            for (int j = 0; j < height; j++) Scale(block.Slice(j * width, width), _ints.AsSpan((y + j) * Width + x, width), factor);
        }
        else
        {
            for (int j = 0; j < height; j++)
            {
                var line = _ints.AsSpan((y + j) * Width + x, width);
                ShiftDown(block.Slice(j * width, width), line, Math.Min(down, 31));
                if (integerStepSize == 1 << 15) continue;
                foreach (ref int v in line) v = (int)(v * (long)integerStepSize / 65536);
            }
        }
    }

    /// <summary>At least 6 bits are required to pass the conformance tests of ISO/IEC 15444-4.</summary>
    private const int PreScale = 6;

    private static void Scale(ReadOnlySpan<int> source, Span<float> line, float scale)
    {
        int i = 0;
        line = line[..source.Length];
        for (; i <= source.Length - Vector256<int>.Count; i += Vector256<int>.Count)
            (Vector256.ConvertToSingle(FromSignMagnitude(Vector256.Create(source[i..]))) * Vector256.Create(scale)).CopyTo(line[i..]);
        for (; i < source.Length; i++) line[i] = FromSignMagnitude(source[i]) * scale;
    }

    private static void Scale(ReadOnlySpan<int> source, Span<int> line, int factor)
    {
        int i = 0;
        line = line[..source.Length];
        if (Avx2.IsSupported)
        {
            var f = Vector256.Create(factor);
            for (; i <= source.Length - 8; i += 8)
            {
                var v = FromSignMagnitude(Vector256.Create(source[i..]));
                v = (v >> PreScale) + (v >> PreScale - 1 & Vector256<int>.One); // rounds without overflow
                Vector256<long> even = Round(Avx2.Multiply(v, f)), odd = Round(Avx2.Multiply((v.AsUInt64() >> 32).AsInt32(), f));
                Vector256.ConditionalSelect(Vector256.Create(0xffffffffL), even >> 16, odd << 16).AsInt32().CopyTo(line[i..]);
            }
        }
        for (; i < source.Length; i++)
        {
            long v = (FromSignMagnitude(source[i]) + (1L << PreScale - 1) >> PreScale) * factor;
            line[i] = (int)(v + (1 << 15) + (v >> 63) >> 16);
        }

        // RSHIFT: halves are rounded away from 0
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<long> Round(Vector256<long> v) => v + Vector256.Create(1L << 15) + Vector256.LessThan(v, Vector256<long>.Zero);
    }

    private static void ShiftDown(ReadOnlySpan<int> source, Span<int> line, int shift)
    {
        int i = 0;
        line = line[..source.Length];
        for (; i <= source.Length - Vector256<int>.Count; i += Vector256<int>.Count)
        {
            Vector256<int> v = Vector256.Create(source[i..]), sign = v >> 31;
            (((v & Vector256.Create(int.MaxValue)) >> shift ^ sign) - sign).CopyTo(line[i..]);
        }
        for (; i < source.Length; i++)
        {
            int sign = source[i] >> 31;
            line[i] = ((source[i] & int.MaxValue) >> shift ^ sign) - sign;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FromSignMagnitude(int v) => ((v & int.MaxValue) ^ v >> 31) - (v >> 31);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> FromSignMagnitude(Vector256<int> v)
    {
        var sign = v >> 31;
        return (v & Vector256.Create(int.MaxValue) ^ sign) - sign;
    }

    /// <summary>The inverse wavelet transform.</summary>
    public void Synthesize(ReadOnlySpan<WaveletLevel> levels)
    {
        if (levels.IsEmpty) return;
        switch (Transform)
        {
            case Transform.Irreversible97: _wavelet97.Transform(_floats, Width, levels); break;
            case Transform.Reversible53: _wavelet53.Transform(_ints, Width, levels); break;
            default:
                _wavelet97Integer.Transform(_ints, Width, levels);
                var s = _ints.AsSpan(0, _size);
                int i = 0;
                for (; i <= s.Length - Vector256<int>.Count; i += Vector256<int>.Count)
                    (Vector256.Create<int>(s[i..]) + Vector256.Create(1 << PreShift - 1) >> PreShift).CopyTo(s[i..]);
                for (; i < s.Length; i++) s[i] = s[i] + (1 << PreShift - 1) >> PreShift;
                break;
        }
    }

    /// <summary>mct_decode: the inverse of the colour transform, for three components of the same size and transform.</summary>
    public static void ToRgb(ComponentSamples c0, ComponentSamples c1, ComponentSamples c2)
    {
        int n = c0._size;
        if (c0.Transform == Transform.Irreversible97) ToRgbFloat(c0._floats.AsSpan(0, n), c1._floats.AsSpan(0, n), c2._floats.AsSpan(0, n));
        else if (c0.Transform == Transform.Reversible53) ToRgbReversible(c0._ints.AsSpan(0, n), c1._ints.AsSpan(0, n), c2._ints.AsSpan(0, n));
        else ToRgbInteger(c0._ints.AsSpan(0, n), c1._ints.AsSpan(0, n), c2._ints.AsSpan(0, n));
    }

    /// <summary>ict_float; with fused operations where the assembler code has them.</summary>
    private static void ToRgbFloat(Span<float> y, Span<float> cb, Span<float> cr)
    {
        const float RedCr = 1.402f, GreenCb = 0.34413f, GreenCr = 0.71414f, BlueCb = 1.772f;
        cb = cb[..y.Length];
        cr = cr[..y.Length];
        int i = 0;
        for (; i <= y.Length - Vector256<float>.Count; i += Vector256<float>.Count)
        {
            Vector256<float> v0 = Vector256.Create<float>(y[i..]), v1 = Vector256.Create<float>(cb[i..]), v2 = Vector256.Create<float>(cr[i..]);
            Vector256<float> r, g, b;
            if (Fma.IsSupported)
            {
                r = Fma.MultiplyAdd(v2, Vector256.Create(RedCr), v0);
                g = Fma.MultiplyAddNegated(v2, Vector256.Create(GreenCr), Fma.MultiplyAddNegated(v1, Vector256.Create(GreenCb), v0));
                b = Fma.MultiplyAdd(v1, Vector256.Create(BlueCb), v0);
            }
            else
            {
                r = v0 + Vector256.Create(RedCr) * v2;
                g = v0 - Vector256.Create(GreenCb) * v1 - Vector256.Create(GreenCr) * v2;
                b = v0 + Vector256.Create(BlueCb) * v1;
            }
            r.CopyTo(y[i..]);
            g.CopyTo(cb[i..]);
            b.CopyTo(cr[i..]);
        }
        for (; i < y.Length; i++)
        {
            float v0 = y[i], v1 = cb[i], v2 = cr[i];
            if (Fma.IsSupported)
            {
                y[i] = MathF.FusedMultiplyAdd(v2, RedCr, v0);
                cb[i] = MathF.FusedMultiplyAdd(-v2, GreenCr, MathF.FusedMultiplyAdd(-v1, GreenCb, v0));
                cr[i] = MathF.FusedMultiplyAdd(v1, BlueCb, v0);
            }
            else (y[i], cb[i], cr[i]) = (v0 + RedCr * v2, v0 - GreenCb * v1 - GreenCr * v2, v0 + BlueCb * v1);
        }
    }

    /// <summary>rct_int.</summary>
    private static void ToRgbReversible(Span<int> y, Span<int> cb, Span<int> cr)
    {
        cb = cb[..y.Length];
        cr = cr[..y.Length];
        int i = 0;
        for (; i <= y.Length - Vector256<int>.Count; i += Vector256<int>.Count)
        {
            Vector256<int> v1 = Vector256.Create<int>(cb[i..]), v2 = Vector256.Create<int>(cr[i..]), green = Vector256.Create<int>(y[i..]) - (v1 + v2 >> 2);
            (green + v2).CopyTo(y[i..]);
            green.CopyTo(cb[i..]);
            (green + v1).CopyTo(cr[i..]);
        }
        for (; i < y.Length; i++)
        {
            int v1 = cb[i], v2 = cr[i], green = y[i] - (v1 + v2 >> 2);
            (y[i], cb[i], cr[i]) = (green + v2, green, green + v1);
        }
    }

    /// <summary>ict_int.</summary>
    private static void ToRgbInteger(Span<int> y, Span<int> cb, Span<int> cr)
    {
        const int GreenCb = 22553, GreenCr = 46802, RedCrLess1 = 26345, BlueCbLess2 = -14942, Half = 1 << 15;
        cb = cb[..y.Length];
        cr = cr[..y.Length];
        int i = 0;
        for (; i <= y.Length - Vector256<int>.Count; i += Vector256<int>.Count)
        {
            Vector256<int> v0 = Vector256.Create<int>(y[i..]), v1 = Vector256.Create<int>(cb[i..]), v2 = Vector256.Create<int>(cr[i..]), half = Vector256.Create(Half);
            (v0 + v2 + (v2 * RedCrLess1 + half >> 16)).CopyTo(y[i..]);
            (v0 - (v1 * GreenCb + half >> 16) - (v2 * GreenCr + half >> 16)).CopyTo(cb[i..]);
            (v0 + v1 + v1 + (v1 * BlueCbLess2 + half >> 16)).CopyTo(cr[i..]);
        }
        for (; i < y.Length; i++)
        {
            int v0 = y[i], v1 = cb[i], v2 = cr[i];
            y[i] = v0 + v2 + (v2 * RedCrLess1 + Half >> 16);
            cb[i] = v0 - (v1 * GreenCb + Half >> 16) - (v2 * GreenCr + Half >> 16);
            cr[i] = v0 + 2 * v1 + (v1 * BlueCbLess2 + Half >> 16);
        }
    }

    /// <summary>write_frame_8 and write_frame_16: undoes the level shift, clips, and scales to the depth of the picture.</summary>
    /// <param name="picture">From the first sample of the component in the tile.</param>
    /// <param name="stride">Bytes from line to line.</param>
    /// <param name="step">Samples from pixel to pixel.</param>
    /// <param name="depth">Of the picture; up to 8 bits are stored as bytes.</param>
    public void Write(Span<byte> picture, int stride, int step, int bits, int depth)
    {
        if (_line.Length < Width) _line = new ushort[Width];
        for (int y = 0; y < Height; y++)
        {
            var line = _line.AsSpan(0, Width);
            if (Transform != Transform.Irreversible97) ToPixels<int, Integers>(_ints.AsSpan(y * Width, Width), line, bits, depth - bits);
            else if (!ToPixels<float, Floats>(_floats.AsSpan(y * Width, Width), line, bits, depth - bits)) ToPixelsOutOfRange(_floats.AsSpan(y * Width, Width), line, bits, depth - bits);
            var to = picture[(y * stride)..];
            if (depth <= 8) Store8(line, to, step);
            else Store16(line, to, step);
        }
    }

    private interface ISamples<T> where T : unmanaged
    {
        static abstract int Round(T v);
        static abstract Vector256<int> Round(Vector256<T> v);
        /// <summary>Whether <see cref="Round(Vector256{T})"/> is right for all.</summary>
        static abstract bool InRange(ReadOnlySpan<T> v);
    }

    private readonly struct Integers : ISamples<int>
    {
        public static int Round(int v) => v;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<int> Round(Vector256<int> v) => v;
        public static bool InRange(ReadOnlySpan<int> v) => true;
    }

    private readonly struct Floats : ISamples<float>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Round(float v) => (int)MathF.Round(v);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<int> Round(Vector256<float> v) =>
            Avx.IsSupported ? Avx.ConvertToVector256Int32(v) : Vector256.ConvertToInt32(Vector256.Round(v));

        public static bool InRange(ReadOnlySpan<float> v)
        {
            int i = 0;
            var limit = Vector256.Create(2147483648f);
            var all = Vector256<float>.AllBitsSet;
            for (; i <= v.Length - Vector256<float>.Count; i += Vector256<float>.Count)
                all &= Vector256.LessThan(Vector256.Abs(Vector256.Create(v[i..])), limit);
            bool ok = Vector256.EqualsAll(all.AsInt32(), Vector256<int>.AllBitsSet);
            for (; i < v.Length; i++) ok &= Math.Abs(v[i]) < 2147483648f;
            return ok;
        }
    }

    private static bool ToPixels<T, TSamples>(ReadOnlySpan<T> source, Span<ushort> line, int bits, int up) where T : unmanaged where TSamples : struct, ISamples<T>
    {
        if (!TSamples.InRange(source)) return false;
        int middle = 1 << bits - 1, max = (1 << bits) - 1, i = 0;
        line = line[..source.Length];
        Vector256<int> offset = Vector256.Create(middle), limit = Vector256.Create(max);
        for (; i <= source.Length - 16; i += 16)
        {
            var a = Clip(TSamples.Round(Vector256.Create(source.Slice(i, 8))), offset, limit) << up;
            var b = Clip(TSamples.Round(Vector256.Create(source.Slice(i + 8, 8))), offset, limit) << up;
            Vector256.Narrow(a.AsUInt32(), b.AsUInt32()).CopyTo(line[i..]);
        }
        for (; i < source.Length; i++) line[i] = (ushort)(Math.Clamp(TSamples.Round(source[i]) + middle, 0, max) << up);
        return true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Clip(Vector256<int> v, Vector256<int> offset, Vector256<int> limit) => Vector256.Min(Vector256.Max(v + offset, Vector256<int>.Zero), limit);
    }

    /// <summary>Damaged pictures can have values that do not fit an int; C keeps the low half of a 64 bit value then.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ToPixelsOutOfRange(ReadOnlySpan<float> source, Span<ushort> line, int bits, int up)
    {
        for (int i = 0; i < source.Length; i++)
        {
            int v = Math.Abs(source[i]) < 9223372036854775808f ? (int)(long)MathF.Round(source[i]) : 0;
            line[i] = (ushort)(Math.Clamp(v + (1 << bits - 1), 0, (1 << bits) - 1) << up);
        }
    }

    private static void Store8(ReadOnlySpan<ushort> line, Span<byte> to, int step)
    {
        if (step == 1)
        {
            int i = 0;
            to = to[..line.Length];
            for (; i <= line.Length - 32; i += 32) Vector256.Narrow(Vector256.Create(line[i..]), Vector256.Create(line[(i + 16)..])).CopyTo(to[i..]);
            for (; i < line.Length; i++) to[i] = (byte)line[i];
            return;
        }
        to = to[..((line.Length - 1) * step + 1)];
        for (int i = 0, o = 0; i < line.Length; i++, o += step) to[o] = (byte)line[i];
    }

    private static void Store16(ReadOnlySpan<ushort> line, Span<byte> to, int step)
    {
        int i = 0;
        if (step == 1 && BitConverter.IsLittleEndian)
        {
            to = to[..(2 * line.Length)];
            for (; i <= line.Length - 16; i += 16) Vector256.Create(line[i..]).AsByte().CopyTo(to[(2 * i)..]);
        }
        for (; i < line.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(to[(2 * i * step)..], line[i]);
    }
}
