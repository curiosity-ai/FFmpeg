// Port of the s64 conversions of libswresample/audioconvert.c (LGPL-2.1-or-later).
using SharpFF.Util;
using static SharpFF.SwResample.SampleConvert;

namespace SharpFF.SwResample;

/// <summary>s64 can only be converted: like C there is no mixing or resampling in this type.</summary>
internal readonly struct Int64Ops : ISampleOps<long>
{
    public static void Read(SampleFormat f, ReadOnlySpan<byte> s, Span<long> d, bool asm)
    {
        switch (f)
        {
            case SampleFormat.U8: FromBytes<byte, long>(s, d, asm, Conv); break;
            case SampleFormat.S16: FromBytes<short, long>(s, d, asm, Conv); break;
            case SampleFormat.S32: FromBytes<int, long>(s, d, asm, Conv); break;
            case SampleFormat.S64: Load(s, d); break;
            case SampleFormat.Flt: FromBytes<float, long>(s, d, asm, Conv); break;
            default: FromBytes<double, long>(s, d, asm, Conv); break;
        }
    }

    public static void Write(SampleFormat f, ReadOnlySpan<long> s, Span<byte> d, bool asm)
    {
        switch (f)
        {
            case SampleFormat.U8: ToBytes<long, byte>(s, d, asm, Conv); break;
            case SampleFormat.S16: ToBytes<long, short>(s, d, asm, Conv); break;
            case SampleFormat.S32: ToBytes<long, int>(s, d, asm, Conv); break;
            case SampleFormat.S64: Store(s, d); break;
            case SampleFormat.Flt: ToBytes<long, float>(s, d, asm, Conv); break;
            default: ToBytes<long, double>(s, d, asm, Conv); break;
        }
    }

    private static SharpFFException No() => SharpFFException.InvalidArgument("s64p can not be mixed or resampled internally");
    public static long Coefficient(double v, double norm) => throw No();
    public static int ResampleCommon<TOps>(FilterBank<long, TOps> c, Span<long> dst, ReadOnlySpan<long> src, bool update) where TOps : ISampleOps<long> => throw No();
    public static int ResampleLinear<TOps>(FilterBank<long, TOps> c, Span<long> dst, ReadOnlySpan<long> src, bool update) where TOps : ISampleOps<long> => throw No();
    public static void Mix1(Span<long> o, ReadOnlySpan<long> a, Rematrix m, int ia) => throw No();
    public static void Mix2(Span<long> o, ReadOnlySpan<long> a, ReadOnlySpan<long> b, Rematrix m, int ia, int ib) => throw No();
    public static void MixN(Span<long> o, Channel<long>[] inputs, Rematrix m, int outCh) => throw No();
    public static void MixToStereo(Span<long> l, Span<long> r, Channel<long>[] inputs, Rematrix m) => throw No();
    public static long FromDouble(double v) => (long)v;
    public static double ToDouble(long v) => v;
    public static void AddNoise(Span<long> s, ReadOnlySpan<long> noise) => throw No();
}
