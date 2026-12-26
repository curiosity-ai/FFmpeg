// Port of ivi_output_plane of libavcodec/ivi.c and of ff_ivi_recompose53 and ff_ivi_recompose_haar of ivi_dsp.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SharpFF.Codec.Dsp;
using SharpFF.Util;

namespace SharpFF.Codec.Indeo;

/// <summary>Makes pictures from the bands. Rows are written in steps of 16 pixels.</summary>
internal sealed class IviOutput
{
    /// <summary>Lines of the 5/3 wavelet after the vertical synthesis: low and high frequencies of two lines, with a sample before and after them.</summary>
    private int[] _low0 = [], _high0 = [], _low1 = [], _high1 = [];

    public static void CopyPlane(IviPlane plane, Frame frame, int index)
    {
        var band = plane.Bands[0];
        if (band.Current is not { } samples) return;
        var bias = Vector128.Create((byte)128);
        for (int y = 0; y < plane.Height; y++)
        {
            var from = samples.AsSpan(y * band.Pitch, band.Pitch);
            var to = frame.Row(index, y);
            for (int x = 0; x < plane.Width; x += 16)
            {
                var low = Vector128.Create<short>(from.Slice(x, 8));
                var high = x + 8 < from.Length ? Vector128.Create<short>(from.Slice(x + 8, 8)) : default;
                (Vector128.NarrowWithSaturation(low, high).AsByte() ^ bias).CopyTo(to.Slice(x, 16));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Load(ReadOnlySpan<short> s, int x)
    {
        var (low, high) = Vector128.Widen(Vector128.Create(s.Slice(x, 8)));
        return Vector256.Create(low, high);
    }

    /// <summary>Writes the pixels with even and odd numbers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Span<byte> to, int x, Vector256<int> even, Vector256<int> odd)
    {
        Vector128<short> a = Simd.PackSs(even.GetLower(), even.GetUpper()), b = Simd.PackSs(odd.GetLower(), odd.GetUpper());
        (Vector128.NarrowWithSaturation(Simd.ZipLow(a, b), Simd.ZipHigh(a, b)).AsByte() ^ Vector128.Create((byte)128)).CopyTo(to.Slice(x, 16));
    }

    public static void RecomposeHaar(IviPlane plane, Frame frame)
    {
        var bands = plane.Bands;
        int pitch = bands[0].Pitch, half = plane.Width + 1 >> 1;
        var two = Vector256.Create(2);
        for (int y = 0; y < plane.Height; y += 2)
        {
            int at = (y >> 1) * pitch;
            ReadOnlySpan<short> b0 = bands[0].Current.AsSpan(at, pitch), b1 = bands[1].Current.AsSpan(at, pitch);
            ReadOnlySpan<short> b2 = bands[2].Current.AsSpan(at, pitch), b3 = bands[3].Current.AsSpan(at, pitch);
            Span<byte> to0 = frame.Row(0, y), to1 = frame.Row(0, y + 1);
            for (int x = 0; x < half; x += 8)
            {
                Vector256<int> v0 = Load(b0, x) + two, v1 = Load(b1, x), v2 = Load(b2, x), v3 = Load(b3, x);
                Vector256<int> sum = v0 + v1, difference = v0 - v1, sum2 = v2 + v3, difference2 = v2 - v3;
                Store(to0, 2 * x, sum + sum2 >> 2, sum - sum2 >> 2);
                Store(to1, 2 * x, difference + difference2 >> 2, difference - difference2 >> 2);
            }
        }
    }

    public void Recompose53(IviPlane plane, Frame frame)
    {
        int half = plane.Width + 1 >> 1;
        if (_low0.Length < half + 16) (_low0, _high0, _low1, _high1) = (new int[half + 16], new int[half + 16], new int[half + 16], new int[half + 16]);
        for (int y = 0; y < plane.Height; y += 2)
        {
            SynthesizeColumns(plane, y >> 1, y == 0, y + 2 >= plane.Height, half);
            foreach (int[] line in (ReadOnlySpan<int[]>)[_low0, _high0, _low1, _high1]) (line[0], line[half + 1]) = (line[1], line[half]);
            SynthesizeRow(_low0, _high0, frame.Row(0, y), half, 4);
            SynthesizeRow(_low1, _high1, frame.Row(0, y + 1), half, 5);
        }
    }

    /// <summary>Two lines from one of each band and those above and below it.</summary>
    private void SynthesizeColumns(IviPlane plane, int line, bool first, bool last, int half)
    {
        var bands = plane.Bands;
        int pitch = bands[0].Pitch, at = line * pitch, above = first ? at : at - pitch, below = last ? at : at + pitch;
        ReadOnlySpan<short> b0 = bands[0].Current.AsSpan(at, pitch), b0Below = bands[0].Current.AsSpan(below, pitch);
        ReadOnlySpan<short> b1Above = bands[1].Current.AsSpan(above, pitch), b1 = bands[1].Current.AsSpan(at, pitch), b1Below = bands[1].Current.AsSpan(below, pitch);
        ReadOnlySpan<short> b2 = bands[2].Current.AsSpan(at, pitch), b2Below = bands[2].Current.AsSpan(below, pitch);
        ReadOnlySpan<short> b3Above = bands[3].Current.AsSpan(above, pitch), b3 = bands[3].Current.AsSpan(at, pitch), b3Below = bands[3].Current.AsSpan(below, pitch);
        Span<int> low0 = _low0.AsSpan(1), low1 = _low1.AsSpan(1), high0 = _high0.AsSpan(1), high1 = _high1.AsSpan(1);
        for (int x = 0; x < half; x += 8)
        {
            Synthesize(b0, b0Below, b1Above, b1, b1Below, low0, low1, x);
            Synthesize(b2, b2Below, b3Above, b3, b3Below, high0, high1, x);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Synthesize(ReadOnlySpan<short> low, ReadOnlySpan<short> lowBelow, ReadOnlySpan<short> highAbove, ReadOnlySpan<short> high, ReadOnlySpan<short> highBelow,
        Span<int> even, Span<int> odd, int x)
    {
        Vector256<int> l = Load(low, x), above = Load(highAbove, x), h = Load(high, x);
        (l + l + above + h).CopyTo(even.Slice(x, 8));
        var sum = l + Load(lowBelow, x);
        (sum + sum + above - h * 6 + Load(highBelow, x)).CopyTo(odd.Slice(x, 8));
    }

    /// <param name="shift">4 for even lines, 5 for the odd ones, which have twice the scale.</param>
    private static void SynthesizeRow(ReadOnlySpan<int> low, ReadOnlySpan<int> high, Span<byte> to, int half, int shift)
    {
        for (int x = 0; x < half; x += 8)
        {
            Vector256<int> l = Vector256.Create(low.Slice(x + 1, 8)), left = Vector256.Create(high.Slice(x, 8)), h = Vector256.Create(high.Slice(x + 1, 8));
            var even = l + l + left + h >> shift;
            var sum = l + Vector256.Create(low.Slice(x + 2, 8));
            Store(to, 2 * x, even, sum + sum + left - h * 6 + Vector256.Create(high.Slice(x + 2, 8)) >> shift + 1);
        }
    }
}
