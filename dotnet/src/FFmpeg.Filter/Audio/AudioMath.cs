// Port of the sample loops of libavfilter/af_volume.c, x86/af_volume.asm, af_afade.c and libavutil/float_dsp.c (LGPL-2.1-or-later).
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using FFmpeg.Util;

namespace FFmpeg.Filter;

/// <summary>Reads and writes one sample type.</summary>
internal interface ISample
{
    static abstract int Size { get; }
    static abstract double Load(ReadOnlySpan<byte> s);
    static abstract void Store(Span<byte> d, double v);
}

internal readonly struct SampleS16 : ISample
{
    public static int Size => 2;
    public static double Load(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadInt16LittleEndian(s);
    public static void Store(Span<byte> d, double v) => BinaryPrimitives.WriteInt16LittleEndian(d, (short)(int)v);
}

internal readonly struct SampleS32 : ISample
{
    public static int Size => 4;
    public static double Load(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadInt32LittleEndian(s);
    public static void Store(Span<byte> d, double v) => BinaryPrimitives.WriteInt32LittleEndian(d, FilterUtil.ToInt(v));
}

internal readonly struct SampleFlt : ISample
{
    public static int Size => 4;
    public static double Load(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadSingleLittleEndian(s);
    public static void Store(Span<byte> d, double v) => BinaryPrimitives.WriteSingleLittleEndian(d, (float)v);
}

internal readonly struct SampleDbl : ISample
{
    public static int Size => 8;
    public static double Load(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadDoubleLittleEndian(s);
    public static void Store(Span<byte> d, double v) => BinaryPrimitives.WriteDoubleLittleEndian(d, v);
}

internal static class AudioMath
{
    /// <summary>vector_fmul_scalar on bytes.</summary>
    public static void MulFloat(Span<byte> dst, ReadOnlySpan<byte> src, float m)
    {
        dst = dst[..src.Length];
        var vm = Vector256.Create(m);
        while (src.Length >= 32)
        {
            (Vector256.Create(src).AsSingle() * vm).AsByte().CopyTo(dst);
            src = src[32..];
            dst = dst[32..];
        }
        for (; src.Length >= 4; src = src[4..], dst = dst[4..]) BinaryPrimitives.WriteSingleLittleEndian(dst, BinaryPrimitives.ReadSingleLittleEndian(src) * m);
    }

    public static void MulDouble(Span<byte> dst, ReadOnlySpan<byte> src, double m)
    {
        dst = dst[..src.Length];
        var vm = Vector256.Create(m);
        while (src.Length >= 32)
        {
            (Vector256.Create(src).AsDouble() * vm).AsByte().CopyTo(dst);
            src = src[32..];
            dst = dst[32..];
        }
        for (; src.Length >= 8; src = src[8..], dst = dst[8..]) BinaryPrimitives.WriteDoubleLittleEndian(dst, BinaryPrimitives.ReadDoubleLittleEndian(src) * m);
    }

    /// <summary>vector_fmac_scalar on bytes, fused like the FMA3 version.</summary>
    public static void MacFloat(Span<byte> dst, ReadOnlySpan<byte> src, float m)
    {
        dst = dst[..src.Length];
        var vm = Vector256.Create(m);
        while (src.Length >= 32)
        {
            Vector256.MultiplyAddEstimate(Vector256.Create(src).AsSingle(), vm, Vector256.Create((ReadOnlySpan<byte>)dst).AsSingle()).AsByte().CopyTo(dst);
            src = src[32..];
            dst = dst[32..];
        }
        for (; src.Length >= 4; src = src[4..], dst = dst[4..])
            BinaryPrimitives.WriteSingleLittleEndian(dst, float.MultiplyAddEstimate(BinaryPrimitives.ReadSingleLittleEndian(src), m, BinaryPrimitives.ReadSingleLittleEndian(dst)));
    }

    public static void MacDouble(Span<byte> dst, ReadOnlySpan<byte> src, double m)
    {
        dst = dst[..src.Length];
        var vm = Vector256.Create(m);
        while (src.Length >= 32)
        {
            Vector256.MultiplyAddEstimate(Vector256.Create(src).AsDouble(), vm, Vector256.Create((ReadOnlySpan<byte>)dst).AsDouble()).AsByte().CopyTo(dst);
            src = src[32..];
            dst = dst[32..];
        }
        for (; src.Length >= 8; src = src[8..], dst = dst[8..])
            BinaryPrimitives.WriteDoubleLittleEndian(dst, double.MultiplyAddEstimate(BinaryPrimitives.ReadDoubleLittleEndian(src), m, BinaryPrimitives.ReadDoubleLittleEndian(dst)));
    }

    /// <summary>scale_samples_u8.</summary>
    public static void ScaleU8(Span<byte> dst, ReadOnlySpan<byte> src, int volume)
    {
        Span<byte> t = stackalloc byte[256];
        for (int i = 0; i < 256; i++) t[i] = (byte)Math.Clamp(((i - 128L) * volume + 128 >> 8) + 128, 0, 255);
        dst = dst[..src.Length];
        for (int i = 0; i < src.Length; i++) dst[i] = t[src[i]];
    }

    /// <summary>scale_samples_s16.</summary>
    public static void ScaleS16(Span<byte> dst, ReadOnlySpan<byte> src, int volume)
    {
        dst = dst[..src.Length];
        if (volume < 0x10000)
        {
            var (v, r) = (Vector256.Create(volume), Vector256.Create(128));
            while (src.Length >= 32)
            {
                var (lo, hi) = Vector256.Widen(Vector256.Create(src).AsInt16());
                Vector256.NarrowWithSaturation(lo * v + r >> 8, hi * v + r >> 8).AsByte().CopyTo(dst);
                src = src[32..];
                dst = dst[32..];
            }
        }
        for (; src.Length >= 2; src = src[2..], dst = dst[2..])
            BinaryPrimitives.WriteInt16LittleEndian(dst, (short)Math.Clamp((long)BinaryPrimitives.ReadInt16LittleEndian(src) * volume + 128 >> 8, short.MinValue, short.MaxValue));
    }

    /// <summary>ff_scale_samples_s32_avx: works in double precision and rounds half to even, unlike the C loop.</summary>
    public static void ScaleS32(Span<byte> dst, ReadOnlySpan<byte> src, int volume)
    {
        dst = dst[..src.Length];
        double m = volume * (1.0 / 256);
        if (Avx.IsSupported)
        {
            var (vm, max) = (Vector256.Create(m), Vector256.Create((double)int.MaxValue));
            while (src.Length >= 16)
            {
                Avx.ConvertToVector128Int32(Avx.Min(Avx.ConvertToVector256Double(Vector128.Create(src).AsInt32()) * vm, max)).AsByte().CopyTo(dst);
                src = src[16..];
                dst = dst[16..];
            }
        }
        for (; src.Length >= 4; src = src[4..], dst = dst[4..])
            BinaryPrimitives.WriteInt32LittleEndian(dst, (int)Math.Round(Math.Clamp(BinaryPrimitives.ReadInt32LittleEndian(src) * m, int.MinValue, int.MaxValue), MidpointRounding.ToEven));
    }
}

/// <summary>AVAudioFifo.</summary>
internal sealed class AudioFifo(SampleFormat format, int channels) : IDisposable
{
    private readonly byte[]?[] _planes = new byte[format.IsPlanar ? channels : 1][];
    private readonly int _unit = format.BytesPerSample * (format.IsPlanar ? 1 : channels);
    private int _start;

    public int Count { get; private set; }

    public void Write(Frame f)
    {
        int n = f.SampleCount, need = (Count + n) * _unit;
        for (int p = 0; p < _planes.Length; p++)
        {
            var b = _planes[p] ?? [];
            var used = b.AsSpan(_start * _unit, Count * _unit);
            if (b.Length < need)
            {
                var g = ArrayPool<byte>.Shared.Rent(Math.Max(need, 2 * b.Length));
                used.CopyTo(g);
                if (b.Length > 0) ArrayPool<byte>.Shared.Return(b);
                _planes[p] = b = g;
            }
            else if (_start > 0) used.CopyTo(b);
            f.AudioData(p).CopyTo(b.AsSpan(Count * _unit));
        }
        _start = 0;
        Count += n;
    }

    /// <summary>The first samples of a plane.</summary>
    public ReadOnlySpan<byte> Peek(int plane, int samples) => _planes[plane].AsSpan(_start * _unit, samples * _unit);

    public void Skip(int samples)
    {
        _start += samples;
        Count -= samples;
        if (Count == 0) _start = 0;
    }

    public void Dispose()
    {
        for (int i = 0; i < _planes.Length; i++)
        {
            if (_planes[i] is { Length: > 0 } b) ArrayPool<byte>.Shared.Return(b);
            _planes[i] = null;
        }
        _start = Count = 0;
    }
}
