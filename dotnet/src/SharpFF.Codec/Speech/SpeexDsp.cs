// Port of libavcodec/speexdec.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.Speech;

/// <summary>Filters of the Speex decoder. The results are those of the C code to the last bit: vectors only hold operations that do not depend on each other.</summary>
internal static class SpeexDsp
{
    public const int Subframes = 4;

    /// <summary>x *= scale.</summary>
    public static void Scale(Span<float> x, float scale)
    {
        for (; x.Length >= 8; x = x[8..]) (Vector256.Create((ReadOnlySpan<float>)x) * scale).CopyTo(x);
        foreach (ref float v in x) v *= scale;
    }

    /// <summary>y += x.</summary>
    public static void Add(Span<float> y, ReadOnlySpan<float> x) => AddScaled(y, x, 1);

    /// <summary>y += x * scale.</summary>
    public static void AddScaled(Span<float> y, ReadOnlySpan<float> x, float scale)
    {
        x = x[..y.Length];
        for (; y.Length >= 8 && x.Length >= 8; y = y[8..], x = x[8..]) (Vector256.Create((ReadOnlySpan<float>)y) + Vector256.Create(x) * scale).CopyTo(y);
        for (int i = 0; i < y.Length && i < x.Length; i++) y[i] += x[i] * scale;
    }

    /// <summary>sanitize_values: limits the size, and clears what is no number or nearly nothing.</summary>
    public static void Sanitize(Span<float> x, float limit)
    {
        for (; x.Length >= 8; x = x[8..])
        {
            var v = Vector256.Create((ReadOnlySpan<float>)x);
            var size = Vector256.Abs(v);
            var ok = Vector256.GreaterThanOrEqual(size, Vector256.Create(1e-8f)) & Vector256.LessThanOrEqual(size, Vector256.Create(float.MaxValue));
            (Vector256.MinNative(Vector256.MaxNative(v, Vector256.Create(-limit)), Vector256.Create(limit)) & ok).CopyTo(x);
        }
    }

    /// <summary>compute_rms.</summary>
    public static float Rms(ReadOnlySpan<float> x)
    {
        float sum = 0;
        foreach (float v in x) sum += v * v;
        return MathF.Sqrt(.1f + sum / x.Length);
    }

    /// <summary>inner_prod: the parts of eight products are summed first.</summary>
    public static float Dot(ReadOnlySpan<float> x, ReadOnlySpan<float> y)
    {
        float sum = 0;
        for (; x.Length >= 8 && y.Length >= 8; x = x[8..], y = y[8..])
        {
            float part = x[0] * y[0];
            part += x[1] * y[1];
            part += x[2] * y[2];
            part += x[3] * y[3];
            part += x[4] * y[4];
            part += x[5] * y[5];
            part += x[6] * y[6];
            sum += part + x[7] * y[7];
        }
        return sum;
    }

    /// <summary>iir_mem: a recursive filter of order 8 or 10 (transposed direct form II) in place.</summary>
    public static void Synthesis(Span<float> x, ReadOnlySpan<float> filter, Span<float> memory)
    {
        var f = Vector256.Create(filter);
        var m = Vector256.Create((ReadOnlySpan<float>)memory);
        var next = Vector256.Create(1, 2, 3, 4, 5, 6, 7, 7);
        var last = Vector256.Create(0, 0, 0, 0, 0, 0, 0, -1).AsSingle();
        if (filter.Length == 8)
        {
            foreach (ref float v in x)
            {
                float y = v + m.ToScalar();
                m = Vector256.ConditionalSelect(last, Vector256.Create(-0f), Vector256.Shuffle(m, next)) + f * -y;
                v = y;
            }
            m.CopyTo(memory);
            return;
        }
        float f8 = filter[8], f9 = filter[9], m8 = memory[8], m9 = memory[9];
        foreach (ref float v in x)
        {
            float y = v + m.ToScalar();
            m = Vector256.ConditionalSelect(last, Vector256.Create(m8), Vector256.Shuffle(m, next)) + f * -y;
            m8 = m9 + f8 * -y;
            m9 = f9 * -y;
            v = y;
        }
        m.CopyTo(memory);
        (memory[8], memory[9]) = (m8, m9);
    }

    /// <summary>highpass for the narrow band.</summary>
    public static void HighPass(Span<float> x, ref (float A, float B) memory)
    {
        var (a, b) = memory;
        foreach (ref float v in x)
        {
            float y = 0.96446f * v + a;
            a = b + -1.92879f * v + 1.92683f * y;
            b = 0.96446f * v + -0.93071f * y;
            v = y;
        }
        memory = (a, b);
    }

    /// <summary>lsp_interpolate and lsp_to_lpc for the four subframes at once: filters[s] becomes the filter of subframe s.</summary>
    public static void MakeFilters(ReadOnlySpan<float> old, ReadOnlySpan<float> current, float margin, float[][] filters)
    {
        int order = current.Length;
        Span<float> lsp = stackalloc float[10];
        lsp = lsp[..order];
        // per line: twice the negative cosine for each subframe
        Span<Vector128<float>> x = stackalloc Vector128<float>[10];
        x = x[..order];
        for (int s = 0; s < Subframes; s++)
        {
            Interpolate(old, current, (1f + s) / Subframes, margin, lsp);
            for (int i = 0; i < lsp.Length; i++) x[i] = x[i].WithElement(s, 2f * -MathF.Cos(lsp[i]));
        }

        // Lower half: P(z), upper half: Q(z), as a cascade of sections 1 - 2xz^-1 + z^-2
        Span<(Vector256<float> X, Vector256<float> A, Vector256<float> B)> sections = stackalloc (Vector256<float>, Vector256<float>, Vector256<float>)[5];
        sections = sections[..(order / 2)];
        for (int i = 0; i < sections.Length; i++) sections[i].X = Vector256.Create(x[2 * i], x[2 * i + 1]);
        Vector256<float> end = default, v = Vector256<float>.One;
        for (int j = 0; j <= order; j++)
        {
            foreach (ref var n in sections)
            {
                var y = v + n.X * n.A + n.B;
                n.B = n.A;
                n.A = v;
                v = y;
            }
            var a = (v.GetLower() + end.GetLower() + (v.GetUpper() - end.GetUpper())) * 0.5f;
            end = v;
            v = default;
            if (j == 0) continue;
            for (int s = 0; s < Subframes; s++) filters[s][j - 1] = a.GetElement(s);
        }
    }

    private static void Interpolate(ReadOnlySpan<float> old, ReadOnlySpan<float> current, float position, float margin, Span<float> lsp)
    {
        float most = (float)(Math.PI - margin);
        for (int i = 0; i < lsp.Length; i++) lsp[i] = float.MinNative(float.MaxNative((1f - position) * old[i] + position * current[i], margin), most);
        for (int i = 1; i < lsp.Length - 1; i++)
        {
            float v = float.MaxNative(lsp[i], lsp[i - 1] + margin);
            if (v > lsp[i + 1] - margin) v = .5f * (v + lsp[i + 1] - margin);
            lsp[i] = v;
        }
    }

    /// <summary>
    /// qmf_synth: joins two bands. Even samples are the filtered difference of the bands, odd ones the filtered sum; both buffers start
    /// with the last <see cref="QmfHistory"/> values of the frame before and get those of this frame.
    /// </summary>
    public static void Join(Span<float> x, Span<float> differences, Span<float> sums)
    {
        int count = x.Length / 2;
        Span<float> d = differences[QmfHistory..], s = sums[QmfHistory..];
        for (int i = 0; i + 8 <= count; i += 8)
        {
            Vector256<float> low = Vector256.Create((ReadOnlySpan<float>)x[i..]), high = Vector256.Create((ReadOnlySpan<float>)x[(count + i)..]);
            (low - high).CopyTo(d[i..]);
            (low + high).CopyTo(s[i..]);
        }
        var filter = SpeexTables.Qmf;
        for (int i = 0; i + 16 <= count; i += 16)
        {
            Vector256<float> even0 = default, even1 = default, odd0 = default, odd1 = default;
            for (int k = 0; k < filter.Length / 2; k++)
            {
                int at = QmfHistory + i - k;
                ReadOnlySpan<float> a = differences.Slice(at, 16), b = sums.Slice(at, 16);
                Vector256<float> e = Vector256.Create(filter[2 * k]), o = Vector256.Create(filter[2 * k + 1]);
                even0 += e * Vector256.Create(a);
                even1 += e * Vector256.Create(a[8..]);
                odd0 += o * Vector256.Create(b);
                odd1 += o * Vector256.Create(b[8..]);
            }
            var y = x.Slice(2 * i, 32);
            Interleave(even0, odd0, y[..16]);
            Interleave(even1, odd1, y[16..]);
        }
        differences.Slice(count, QmfHistory).CopyTo(differences);
        sums.Slice(count, QmfHistory).CopyTo(sums);
    }

    public const int QmfHistory = 32;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Interleave(Vector256<float> even, Vector256<float> odd, Span<float> y)
    {
        even += even;
        odd += odd;
        var first = Vector256.Create(-1, 0, -1, 0, -1, 0, -1, 0).AsSingle();
        Vector256<int> low = Vector256.Create(0, 0, 1, 1, 2, 2, 3, 3), high = Vector256.Create(4, 4, 5, 5, 6, 6, 7, 7);
        Vector256.ConditionalSelect(first, Vector256.Shuffle(even, low), Vector256.Shuffle(odd, low)).CopyTo(y);
        Vector256.ConditionalSelect(first, Vector256.Shuffle(even, high), Vector256.Shuffle(odd, high)).CopyTo(y[8..]);
    }

    // ---------------------------------------------------------------- comb filter

    private const int CombLength = 80, Lags = 7, Middle = 3;

    /// <summary>multicomb: strengthens the pitch. excitation[at..] is filtered into y.</summary>
    public static void Comb(ReadOnlySpan<float> excitation, int at, Span<float> y, int pitch, float combGain)
    {
        const int MaxPitch = 40;
        Span<float> one = stackalloc float[CombLength], two = stackalloc float[CombLength];
        var x = excitation.Slice(at, CombLength);
        InterpolatePitch(excitation, at, one, pitch);
        InterpolatePitch(excitation, at, two, pitch > MaxPitch ? 2 * pitch : -pitch);

        float mag1 = MathF.Sqrt(1000f + Dot(one, one)), mag2 = MathF.Sqrt(1000f + Dot(two, two)), mag = MathF.Sqrt(1f + Dot(x, x));
        float corr1 = Dot(one, x), corr2 = Dot(two, x);
        float gain1 = corr1 > mag1 * mag ? 1f : corr1 / mag / mag1, gain2 = corr2 > mag2 * mag ? 1f : corr2 / mag / mag2;
        float c1 = 0, c2 = 0;
        if (combGain > 0)
        {
            c1 = .4f * combGain + .07f;
            c2 = .5f + 1.72f * (c1 - .07f);
        }
        float g1 = c1 / float.MaxNative(1f - c2 * gain1 * gain1, c1), g2 = c1 / float.MaxNative(1f - c2 * gain2 * gain2, c1);
        (float w1, float w2) = pitch > MaxPitch ? (.7f, .3f) : (.6f, .6f);
        x.CopyTo(y);
        AddScaled(y, one, w1 * g1 * (mag / mag1));
        AddScaled(y, two, w2 * g2 * (mag / mag2));

        float after = float.MaxNative(Rms(y), 1f), before = float.MinNative(float.MaxNative(Rms(x), 1f), after);
        Scale(y, before / after);
    }

    /// <summary>interp_pitch: the signal about one pitch period ago, where it resembles the current one most.</summary>
    private static void InterpolatePitch(ReadOnlySpan<float> excitation, int at, Span<float> y, int pitch)
    {
        // Correlation for 7 lags, with zeros on both sides
        Span<float> corr = stackalloc float[Middle + Lags + Middle + 3];
        corr.Clear();
        ReadOnlySpan<float> x = excitation.Slice(at, CombLength), past = excitation.Slice(at - pitch - Middle, CombLength + Lags);
        var sum = Vector256<float>.Zero;
        for (; x.Length >= 8 && past.Length >= 15; x = x[8..], past = past[8..])
        {
            var part = Vector256<float>.Zero;
            for (int i = 0; i < 8; i++) part += Vector256.Create(x[i]) * Vector256.Create(past.Slice(i, 8));
            sum += part;
        }
        sum.CopyTo(corr[Middle..]);
        corr[Middle + Lags] = 0;

        int fraction = 0, lag = 0;
        float most = corr[Middle];
        for (int f = 0; f < 4; f++)
        {
            var c = sum;
            if (f > 0)
            {
                c = default;
                var filter = SpeexTables.PitchShift.Slice(Lags * (f - 1), Lags);
                for (int k = 0; k < filter.Length; k++) c += Vector256.Create(filter[k]) * Vector256.Create((ReadOnlySpan<float>)corr.Slice(k, 8));
            }
            for (int j = 0; j < Lags; j++)
                if (c.GetElement(j) > most) (most, fraction, lag) = (c.GetElement(j), f, j);
        }

        past = excitation.Slice(at - (pitch - lag + Middle));
        if (fraction == 0)
        {
            past[..y.Length].CopyTo(y);
            return;
        }
        past = excitation.Slice(at - (pitch - lag + Middle) - Middle, CombLength + Lags);
        var shift = SpeexTables.PitchShift.Slice(Lags * (fraction - 1), Lags);
        for (int i = 0; i + 8 <= y.Length; i += 8)
        {
            var v = Vector256<float>.Zero;
            for (int k = 0; k < shift.Length; k++) v += Vector256.Create(past.Slice(i + k, 8)) * Vector256.Create(shift[k]);
            v.CopyTo(y.Slice(i, 8));
        }
    }
}
