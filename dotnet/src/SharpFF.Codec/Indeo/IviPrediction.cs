// Port of the motion compensation of libavcodec/ivi_dsp.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.Indeo;

/// <summary>Motion compensation of Indeo 4 and 5 for blocks of 4, 8 or 16 samples of 16 bits.</summary>
internal static class IviPrediction
{
    /// <summary>Copies a block, or adds it to what is there.</summary>
    /// <param name="half">Bit 0: between two columns; bit 1: between two rows.</param>
    public static void Predict(Span<short> to, ReadOnlySpan<short> from, int pitch, int size, int half, bool add)
    {
        if (add) Dispatch<Add>(to, from, pitch, size, half);
        else Dispatch<Put>(to, from, pitch, size, half);
    }

    /// <summary>The same with the average of two blocks. Their sum is cut to 16 bits first.</summary>
    public static void PredictBoth(Span<short> to, ReadOnlySpan<short> from1, ReadOnlySpan<short> from2, int pitch, int size, int half1, int half2, bool add)
    {
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int at = y * pitch + x, v = (short)(Sample(from1, at, pitch, half1) + Sample(from2, at, pitch, half2)) >> 1;
                to[at] = (short)(add ? to[at] + v : v);
            }
        }
    }

    private static int Sample(ReadOnlySpan<short> s, int at, int pitch, int half) => half switch
    {
        0 => s[at],
        1 => s[at] + s[at + 1] >> 1,
        2 => s[at] + s[at + pitch] >> 1,
        _ => s[at] + s[at + 1] + s[at + pitch] + s[at + pitch + 1] >> 2,
    };

    private interface IOperation
    {
        static abstract Vector128<short> Apply(Vector128<short> old, Vector128<short> v);
        static abstract bool Reads { get; }
    }

    private readonly struct Put : IOperation
    {
        public static bool Reads => false;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<short> Apply(Vector128<short> old, Vector128<short> v) => v;
    }

    private readonly struct Add : IOperation
    {
        public static bool Reads => true;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<short> Apply(Vector128<short> old, Vector128<short> v) => old + v;
    }

    private static void Dispatch<T>(Span<short> to, ReadOnlySpan<short> from, int pitch, int size, int half) where T : struct, IOperation
    {
        int x = 0;
        do
        {
            switch (half)
            {
                case 0: Whole<T>(to[x..], from[x..], pitch, size); break;
                case 1: Between<T>(to[x..], from[x..], pitch, size, 1); break;
                case 2: Between<T>(to[x..], from[x..], pitch, size, pitch); break;
                default: Middle<T>(to[x..], from[x..], pitch, size); break;
            }
            x += 8;
        }
        while (x < size);
    }

    /// <summary>Writes 8 samples, or the first 4 of them and leaves the others as they are.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store<T>(Span<short> to, int at, int size, Vector128<short> v) where T : struct, IOperation
    {
        to = to.Slice(at, 8);
        if (size == 4)
        {
            var old = Vector128.Create<short>(to);
            Vector128.ConditionalSelect(IviTransform.First4, T.Apply(old, v), old).CopyTo(to);
        }
        else T.Apply(T.Reads ? Vector128.Create<short>(to) : default, v).CopyTo(to);
    }

    private static void Whole<T>(Span<short> to, ReadOnlySpan<short> from, int pitch, int size) where T : struct, IOperation
    {
        for (int at = 0, end = size * pitch; at < end; at += pitch) Store<T>(to, at, size, Vector128.Create(from.Slice(at, 8)));
    }

    /// <summary>The average of each sample and of the one at some distance from it, rounded down.</summary>
    private static void Between<T>(Span<short> to, ReadOnlySpan<short> from, int pitch, int size, int distance) where T : struct, IOperation
    {
        for (int at = 0, end = size * pitch; at < end; at += pitch)
        {
            Vector128<short> a = Vector128.Create(from.Slice(at, 8)), b = Vector128.Create(from.Slice(at + distance, 8));
            Store<T>(to, at, size, (a & b) + ((a ^ b) >> 1));
        }
    }

    private static void Middle<T>(Span<short> to, ReadOnlySpan<short> from, int pitch, int size) where T : struct, IOperation
    {
        var (low, high) = Pairs(from, 0);
        for (int at = 0, end = size * pitch; at < end; at += pitch)
        {
            var (nextLow, nextHigh) = Pairs(from, at + pitch);
            Store<T>(to, at, size, Vector128.Narrow(low + nextLow >> 2, high + nextHigh >> 2));
            (low, high) = (nextLow, nextHigh);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector128<int>, Vector128<int>) Pairs(ReadOnlySpan<short> from, int at)
    {
        Vector128<short> a = Vector128.Create(from.Slice(at, 8)), b = Vector128.Create(from.Slice(at + 1, 8));
        return (Vector128.WidenLower(a) + Vector128.WidenLower(b), Vector128.WidenUpper(a) + Vector128.WidenUpper(b));
    }
}
