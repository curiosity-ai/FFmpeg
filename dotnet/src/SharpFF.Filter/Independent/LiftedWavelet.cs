// The biorthogonal 9/7 wavelet transform of Cohen, Daubechies and Feauveau as lifting steps. Independent implementation (LGPL-2.1-or-later), not derived
// from a GPL file of FFmpeg.
// Sources: I. Daubechies and W. Sweldens, "Factoring wavelet transforms into lifting steps", J. Fourier Anal. Appl. 4 (1998), section 7.7, which gives the
// factors; ITU-T T.800 (JPEG 2000), annex F, has the same factors and the symmetric extension at the borders.
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Filter.Independent;

/// <summary>
/// One plane that is transformed in place. After each level the low band is in the top left corner of the area that was transformed.
/// The scale is that of an orthonormal transform: constants grow by the square root of 2 per level and dimension.
/// </summary>
internal sealed class LiftedWavelet(int width, int height)
{
    private const float Predict1 = -1.586134342059924f, Update1 = -0.052980118572961f, Predict2 = 0.882911075530934f, Update2 = 0.443506852043971f;
    private const double Scale = 1.230174104914001, Sqrt2 = 1.4142135623730951;
    /// <summary>Columns that are transformed together, so that they stay in the cache.</summary>
    private const int Strip = 128;

    private readonly float[] _data = new float[width * height], _line = new float[width], _strip = new float[Strip * height];

    public Span<float> Row(int y, int n) => _data.AsSpan(y * width, n);

    public static int Low(int n) => (n + 1) / 2;

    /// <summary>One level of analysis of the w x h samples in the top left corner.</summary>
    public void Forward(int w, int h)
    {
        int lw = Low(w), lh = Low(h);
        for (int y = 0; y < h; y++)
        {
            Span<float> row = Row(y, w), l = _line.AsSpan(0, lw), u = _line.AsSpan(lw, w - lw);
            Split(row, l, u);
            ToHigh(l, u, Predict1);
            ToLow(l, u, Update1);
            ToHigh(l, u, Predict2);
            ToLow(l, u, Update2);
            Multiply(l, (float)(Sqrt2 / Scale), row);
            Multiply(u, (float)(Scale / Sqrt2), row[lw..]);
        }
        for (int x = 0; x < w; x += Strip)
        {
            int n = Math.Min(Strip, w - x);
            for (int y = 0; y < h; y++) _data.AsSpan(y * width + x, n).CopyTo(StripRow((y & 1) * lh + y / 2, n));
            HighRows(lh, h, n, Predict1);
            LowRows(lh, h, n, Update1);
            HighRows(lh, h, n, Predict2);
            LowRows(lh, h, n, Update2);
            for (int y = 0; y < h; y++) Multiply(StripRow(y, n), (float)(y < lh ? Sqrt2 / Scale : Scale / Sqrt2), _data.AsSpan(y * width + x, n));
        }
    }

    /// <summary>One level of synthesis, the inverse of <see cref="Forward"/>.</summary>
    public void Inverse(int w, int h)
    {
        int lw = Low(w), lh = Low(h);
        for (int x = 0; x < w; x += Strip)
        {
            int n = Math.Min(Strip, w - x);
            for (int y = 0; y < h; y++) Multiply(_data.AsSpan(y * width + x, n), (float)(y < lh ? Scale / Sqrt2 : Sqrt2 / Scale), StripRow(y, n));
            LowRows(lh, h, n, -Update2);
            HighRows(lh, h, n, -Predict2);
            LowRows(lh, h, n, -Update1);
            HighRows(lh, h, n, -Predict1);
            for (int y = 0; y < h; y++) StripRow((y & 1) * lh + y / 2, n).CopyTo(_data.AsSpan(y * width + x, n));
        }
        for (int y = 0; y < h; y++)
        {
            Span<float> row = Row(y, w), l = _line.AsSpan(0, lw), u = _line.AsSpan(lw, w - lw);
            Multiply(row[..lw], (float)(Scale / Sqrt2), l);
            Multiply(row[lw..], (float)(Sqrt2 / Scale), u);
            ToLow(l, u, -Update2);
            ToHigh(l, u, -Predict2);
            ToLow(l, u, -Update1);
            ToHigh(l, u, -Predict1);
            Merge(l, u, row);
        }
    }

    private Span<float> StripRow(int y, int n) => _strip.AsSpan(y * Strip, n);

    private void HighRows(int low, int h, int n, float f)
    {
        for (int i = 0; i < h - low; i++) AddPair(StripRow(low + i, n), StripRow(i, n), StripRow(Math.Min(i + 1, low - 1), n), f);
    }

    private void LowRows(int low, int h, int n, float f)
    {
        for (int i = 0; i < low; i++) AddPair(StripRow(i, n), StripRow(low + Math.Max(i - 1, 0), n), StripRow(low + Math.Min(i, h - low - 1), n), f);
    }

    /// <summary>Every sample of the high band gets the two neighbours in the low band; at the end the signal is mirrored.</summary>
    private static void ToHigh(ReadOnlySpan<float> low, Span<float> high, float f)
    {
        int n = Math.Min(high.Length, low.Length - 1);
        AddPair(high[..n], low, low[1..], f);
        if (n < high.Length) high[n] += f * (low[^1] + low[^1]);
    }

    private static void ToLow(Span<float> low, ReadOnlySpan<float> high, float f)
    {
        low[0] += f * (high[0] + high[0]);
        int n = Math.Min(low.Length, high.Length) - 1;
        AddPair(low.Slice(1, n), high, high[1..], f);
        if (low.Length > high.Length) low[^1] += f * (high[^1] + high[^1]);
    }

    /// <summary>d += f (a + b)</summary>
    private static void AddPair(Span<float> d, ReadOnlySpan<float> a, ReadOnlySpan<float> b, float f)
    {
        a = a[..d.Length];
        b = b[..d.Length];
        int i = 0;
        var v = Vector256.Create(f);
        for (; i <= d.Length - 8; i += 8)
            (Vector256.Create((ReadOnlySpan<float>)d.Slice(i, 8)) + v * (Vector256.Create(a.Slice(i, 8)) + Vector256.Create(b.Slice(i, 8)))).CopyTo(d[i..]);
        for (; i < d.Length; i++) d[i] += f * (a[i] + b[i]);
    }

    private static void Multiply(ReadOnlySpan<float> s, float f, Span<float> d)
    {
        d = d[..s.Length];
        int i = 0;
        var v = Vector256.Create(f);
        for (; i <= s.Length - 8; i += 8) (Vector256.Create(s.Slice(i, 8)) * v).CopyTo(d[i..]);
        for (; i < s.Length; i++) d[i] = s[i] * f;
    }

    private static void Split(ReadOnlySpan<float> s, Span<float> even, Span<float> odd)
    {
        int i = 0;
        if (Avx2.IsSupported)
            for (; 2 * i <= s.Length - 16; i += 8)
            {
                var (a, b) = (Vector256.Create(s.Slice(2 * i, 8)), Vector256.Create(s.Slice(2 * i + 8, 8)));
                Avx2.Permute4x64(Avx.Shuffle(a, b, 0b10001000).AsDouble(), 0b11011000).AsSingle().CopyTo(even[i..]);
                Avx2.Permute4x64(Avx.Shuffle(a, b, 0b11011101).AsDouble(), 0b11011000).AsSingle().CopyTo(odd[i..]);
            }
        for (; i < even.Length; i++)
        {
            even[i] = s[2 * i];
            if (i < odd.Length) odd[i] = s[2 * i + 1];
        }
    }

    private static void Merge(ReadOnlySpan<float> even, ReadOnlySpan<float> odd, Span<float> d)
    {
        int i = 0;
        if (Avx.IsSupported)
            for (; 2 * i <= d.Length - 16; i += 8)
            {
                var (a, b) = (Vector256.Create(even.Slice(i, 8)), Vector256.Create(odd.Slice(i, 8)));
                var (l, u) = (Avx.UnpackLow(a, b), Avx.UnpackHigh(a, b));
                Avx.Permute2x128(l, u, 0x20).CopyTo(d[(2 * i)..]);
                Avx.Permute2x128(l, u, 0x31).CopyTo(d[(2 * i + 8)..]);
            }
        for (; i < even.Length; i++)
        {
            d[2 * i] = even[i];
            if (i < odd.Length) d[2 * i + 1] = odd[i];
        }
    }
}
