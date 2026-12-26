// Port of libavcodec/speexdec.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.Speech;

/// <summary>Kind of the innovation, the part of the excitation that is not predicted. "5x64": pieces of 5 samples, each one of 64.</summary>
internal enum SpeexShape { None, Noise, Of20x32, Of10x16, Of10x32, Of8x128, Of5x64, Of5x256, High8x128, High10x32 }

internal static class SpeexInnovation
{
    /// <summary>innovation_unquant: adds the innovation for a subframe to x.</summary>
    public static void Read(ref BitReader br, SpeexShape shape, scoped Span<float> x, ref uint seed)
    {
        switch (shape)
        {
            case SpeexShape.Noise:
                foreach (ref float v in x) v = Random(1f, ref seed);
                break;
            case SpeexShape.Of20x32: Read(ref br, SpeexTables.Shape20x32, 20, 5, false, x); break;
            case SpeexShape.Of10x16: Read(ref br, SpeexTables.Shape10x16, 10, 4, false, x); break;
            case SpeexShape.Of10x32: Read(ref br, SpeexTables.Shape10x32, 10, 5, false, x); break;
            case SpeexShape.Of8x128: Read(ref br, SpeexTables.Shape8x128, 8, 7, false, x); break;
            case SpeexShape.Of5x64: Read(ref br, SpeexTables.Shape5x64, 5, 6, false, x); break;
            case SpeexShape.Of5x256: Read(ref br, SpeexTables.Shape5x256, 5, 8, false, x); break;
            case SpeexShape.High8x128: Read(ref br, SpeexTables.High8x128, 8, 7, true, x); break;
            case SpeexShape.High10x32: Read(ref br, SpeexTables.High10x32, 10, 5, false, x); break;
        }
    }

    private static void Read(ref BitReader br, ReadOnlySpan<sbyte> table, int length, int bits, bool signed, scoped Span<float> x)
    {
        for (; x.Length >= length; x = x[length..])
        {
            float scale = signed && br.ReadBit() ? -0.03125f : 0.03125f;
            var shape = table.Slice(length * (int)br.Read(bits), length);
            var y = x[..shape.Length];
            for (int i = 0; i < y.Length; i++) y[i] += scale * shape[i];
        }
    }

    /// <summary>speex_rand.</summary>
    public static float Random(float scale, ref uint seed)
    {
        seed = 1664525 * seed + 1013904223;
        return (BitConverter.UInt32BitsToSingle(0x3f800000 | seed & 0x7fffff) - 1.5f) * scale;
    }
}

/// <summary>The band up to 4 kHz (nb_decode).</summary>
internal sealed class SpeexNarrowBand
{
    private const int Order = 10, FrameSize = 160, SubframeSize = 40, MinPitch = 17, MaxPitch = 144;

    /// <summary>What a submode codes. PitchBits is 0 for one pitch per frame, GainBits is the size of the gain of each subframe.</summary>
    private readonly record struct Submode(bool FinePairs, bool FramePitch, bool ForcedGain, int GainBits, bool Twice, SpeexShape Shape, float CombGain);

    private static readonly Submode[] s_submodes =
    [
        default,
        new(false, true, true, 0, false, SpeexShape.Noise, -1f),
        new(false, true, false, 0, false, SpeexShape.Of10x16, .6f),
        new(false, false, false, 1, false, SpeexShape.Of10x32, .55f),
        new(false, false, false, 1, false, SpeexShape.Of8x128, .45f),
        new(true, false, false, 3, false, SpeexShape.Of5x64, .25f),
        new(true, false, false, 3, false, SpeexShape.Of5x256, .15f),
        new(true, false, false, 3, true, SpeexShape.Of5x64, .05f),
        new(false, true, true, 0, false, SpeexShape.Of20x32, .5f),
    ];

    private static readonly float[] s_gains = [.. Enumerable.Range(0, 32).Select(static i => MathF.Exp(i / 3.5f))];

    /// <summary>Start of the frame in the excitation, behind room for the longest pitch.</summary>
    private const int Start = 2 * MaxPitch + SubframeSize + 6;

    /// <summary>The excitation with the past; the comb filter looks at samples after the frame, which are zero, and vectors reach a bit further.</summary>
    private readonly float[] _excitation = new float[Start + FrameSize + 6 + 12];
    private readonly float[] _pairs = new float[Order], _memory = new float[Order], _filter = new float[Order];
    private readonly float[][] _filters = [new float[Order], new float[Order], new float[Order], new float[Order]];
    private (float, float) _highPass;
    private bool _first = true;
    private uint _seed = 1000;

    // The vocoder of submode 1
    private float _pulse, _noise, _mean;
    private int _pulseAt;

    /// <summary>Per subframe the response of the filter at 4 kHz and the level of the excitation, for the band above.</summary>
    public readonly float[] PiGain = new float[SpeexDsp.Subframes], Level = new float[SpeexDsp.Subframes];

    /// <summary>Finds the next narrow-band frame: carries out messages, skips frames of the high band.</summary>
    private static int ReadSubmode(ref BitReader br, SpeexDecoder decoder)
    {
        while (true)
        {
            Need(ref br, 5);
            if (br.ReadBit())
            {
                SkipHighBand(ref br);
                Need(ref br, 5);
                if (br.ReadBit())
                {
                    SkipHighBand(ref br);
                    if (br.ReadBit()) throw SharpFFException.InvalidData("more than two wideband layers found");
                }
            }
            Need(ref br, 4);
            int mode = (int)br.Read(4);
            if (mode <= 8) return mode;
            if (mode == 14) decoder.ReadMessage(ref br);
            else if (mode == 13) br.Skip(5 + 8 * (int)br.Read(4));
            else throw SharpFFException.InvalidData("invalid submode");
        }

        static void Need(ref BitReader br, int bits)
        {
            if (br.BitsLeft < bits) throw SharpFFException.InvalidData("frame is cut off");
        }

        static void SkipHighBand(ref BitReader br)
        {
            int size = SpeexTables.WideBits[(int)br.Read(3)] - 4;
            if (size < 0) throw SharpFFException.InvalidData("invalid submode of the high band");
            br.Skip(size);
        }
    }

    /// <param name="innovation">Gets the innovation, unless it is empty.</param>
    public void Decode(ref BitReader br, scoped Span<float> x, scoped Span<float> innovation, SpeexDecoder decoder)
    {
        x = x[..FrameSize];
        int number = ReadSubmode(ref br, decoder);
        var excitation = _excitation.AsSpan();
        excitation.Slice(FrameSize, Start + 6).CopyTo(excitation); // and the rest stays: FillUp measures the level of the frame before
        if (number == 0)
        {
            FillUp(x);
            return;
        }

        ref readonly var mode = ref s_submodes[number];
        Span<float> pairs = stackalloc float[Order];
        ReadPairs(ref br, mode.FinePairs, pairs);
        if (_first) pairs.CopyTo(_pairs);

        int framePitch = mode.FramePitch ? MinPitch + (int)br.Read(7) : 0;
        float frameGain = mode.ForcedGain ? 0.066667f * br.Read(4) : 0, gain = s_gains[(int)br.Read(5)];
        if (number == 1) br.Skip(4);

        var best = new BestPitch(40, 0);
        for (int s = 0; s < SpeexDsp.Subframes; s++)
        {
            int at = SubframeSize * s;
            var part = innovation.IsEmpty ? default : innovation.Slice(at, SubframeSize);
            ReadSubframe(ref br, mode, Start + at, framePitch, frameGain, gain, ref best, part);
        }

        if (mode.CombGain > 0)
        {
            SpeexDsp.Comb(excitation, Start - SubframeSize, x[..80], best.Pitch, mode.CombGain);
            SpeexDsp.Comb(excitation, Start + SubframeSize, x[80..], best.Pitch, mode.CombGain);
        }
        else excitation.Slice(Start - SubframeSize, FrameSize).CopyTo(x);

        SpeexDsp.MakeFilters(_pairs, pairs, 0.002f, _filters);
        pairs.CopyTo(_pairs);
        for (int s = 0; s < SpeexDsp.Subframes; s++)
        {
            float pi = 1f;
            var filter = _filters[s];
            for (int i = 0; i < Order; i += 2) pi += filter[i + 1] - filter[i];
            PiGain[s] = pi;
            Level[s] = SpeexDsp.Rms(excitation.Slice(Start + SubframeSize * s, SubframeSize));
            SpeexDsp.Synthesis(x.Slice(SubframeSize * s, SubframeSize), _filter, _memory);
            filter.CopyTo(_filter, 0);
        }
        SpeexDsp.HighPass(x, ref _highPass);
        _first = false;
    }

    /// <summary>A frame without data: noise of the last level through a flatter filter.</summary>
    private void FillUp(Span<float> x)
    {
        Span<float> filter = stackalloc float[Order];
        float scale = 0.93f;
        for (int i = 0; i < Order; i++)
        {
            filter[i] = scale * _filter[i];
            scale *= 0.93f;
        }
        var excitation = _excitation.AsSpan(Start, FrameSize);
        float level = SpeexDsp.Rms(excitation);
        foreach (ref float v in excitation) v = SpeexInnovation.Random(level, ref _seed);
        excitation.CopyTo(x);
        SpeexDsp.Synthesis(x, filter, _memory);
    }

    /// <summary>lsp_unquant_nb and lsp_unquant_lbr.</summary>
    private static void ReadPairs(ref BitReader br, bool fine, scoped Span<float> pairs)
    {
        for (int i = 0; i < pairs.Length; i++) pairs[i] = .25f * i + .25f;
        Add(ref br, SpeexTables.LspNarrow, pairs, 1 / 256f);
        Add(ref br, SpeexTables.LspLow1, pairs[..5], 1 / 512f);
        if (fine) Add(ref br, SpeexTables.LspLow2, pairs[..5], 1 / 1024f);
        Add(ref br, SpeexTables.LspHigh1, pairs[5..], 1 / 512f);
        if (fine) Add(ref br, SpeexTables.LspHigh2, pairs[5..], 1 / 1024f);
    }

    public static void Add(ref BitReader br, ReadOnlySpan<sbyte> table, scoped Span<float> pairs, float scale)
    {
        table = table.Slice((int)br.Read(6) * pairs.Length, pairs.Length);
        for (int i = 0; i < pairs.Length; i++) pairs[i] += scale * table[i];
    }

    private void ReadSubframe(ref BitReader br, in Submode mode, int at, int framePitch, float frameGain, float gain, ref BestPitch best, scoped Span<float> innovationOut)
    {
        var x = _excitation.AsSpan(at, SubframeSize);
        Span<float> predicted = stackalloc float[SubframeSize], innovation = stackalloc float[SubframeSize];
        x.Clear();
        predicted.Clear();
        if (mode.ForcedGain)
        {
            float g = MathF.Min(frameGain, .99f);
            for (int i = 0; i < SubframeSize; i++) x[i] = predicted[i] = _excitation[at + i - framePitch] * g;
            best.Add(framePitch, g);
        }
        else
        {
            int pitch = mode.FramePitch ? framePitch : MinPitch + (int)br.Read(7);
            var gains = mode.FinePairs ? SpeexTables.Gains.Slice(4 * (int)br.Read(7), 4) : SpeexTables.GainsLow.Slice(4 * (int)br.Read(5), 4);
            float g0 = 0.015625f * gains[0] + .5f, g1 = 0.015625f * gains[1] + .5f, g2 = 0.015625f * gains[2] + .5f;
            Predict(predicted, at, pitch + 1, pitch, g2);
            Predict(predicted, at, pitch, pitch, g1);
            Predict(predicted, at, pitch - 1, pitch, g0);
            best.Add(pitch, MathF.Abs(g1) + (g0 > 0f ? g0 : -.5f * g0) + (g2 > 0f ? g2 : -.5f * g2));
        }
        SpeexDsp.Sanitize(predicted, 32000);

        float energy = mode.GainBits switch
        {
            3 => SpeexTables.Gain8[(int)br.Read(3)] * gain,
            1 => SpeexTables.Gain2[(int)br.Read(1)] * gain,
            _ => gain,
        };
        innovation.Clear();
        SpeexInnovation.Read(ref br, mode.Shape, innovation, ref _seed);
        SpeexDsp.Scale(innovation, energy);
        if (mode.Twice) AddSecond(ref br, mode.Shape, innovation, 0.454545f * energy, ref _seed);

        predicted.CopyTo(x);
        SpeexDsp.Add(x, innovation);
        if (!innovationOut.IsEmpty) innovation.CopyTo(innovationOut);
        if (mode.Shape == SpeexShape.Noise) Vocode(x, innovation, framePitch, Math.Clamp(1.5f * (frameGain - .2f), 0f, 1f), gain);
    }

    /// <summary>The second codebook of a submode, scaled down.</summary>
    public static void AddSecond(ref BitReader br, SpeexShape shape, scoped Span<float> innovation, float scale, ref uint seed)
    {
        Span<float> second = stackalloc float[80];
        second = second[..innovation.Length];
        second.Clear();
        SpeexInnovation.Read(ref br, shape, second, ref seed);
        SpeexDsp.AddScaled(innovation, second, scale);
    }

    /// <summary>Adds the excitation from `lag` samples ago; where that is not yet known, what was one more pitch period before.</summary>
    private void Predict(Span<float> x, int at, int lag, int pitch, float gain)
    {
        int first = Math.Min(x.Length, lag), end = Math.Min(x.Length, lag + pitch);
        SpeexDsp.AddScaled(x[..first], _excitation.AsSpan(at - lag, first), gain);
        if (first < end) SpeexDsp.AddScaled(x[first..end], _excitation.AsSpan(at + first - lag - pitch, end - first), gain);
    }

    /// <summary>Submode 1: pulses and noise.</summary>
    private void Vocode(Span<float> x, ReadOnlySpan<float> innovation, int pitch, float voiced, float gain)
    {
        x.Clear();
        for (; _pulseAt < SubframeSize; _pulseAt += pitch)
            if (_pulseAt >= 0) x[_pulseAt] = MathF.Sqrt(2f * pitch) * (voiced * gain);
        _pulseAt -= SubframeSize;
        for (int i = 0; i < x.Length; i++)
        {
            float pulse = x[i], v = .7f * pulse + .3f * _pulse + (1f - .85f * voiced) * innovation[i] - .15f * voiced * _noise;
            (_pulse, _noise) = (pulse, innovation[i]);
            _mean = .8f * _mean + .2f * v;
            x[i] = v - _mean;
        }
    }

    /// <summary>The most convincing pitch of the subframes; prefers one that others are multiples of.</summary>
    private struct BestPitch(int pitch, float gain)
    {
        public int Pitch = pitch;
        private float _gain = gain;

        public void Add(int pitch, float gain)
        {
            bool above = Near(2 * Pitch, pitch, 3) || Near(3 * Pitch, pitch, 4) || Near(4 * Pitch, pitch, 5);
            bool below = Near(Pitch, 2 * pitch, 3) || Near(Pitch, 3 * pitch, 4) || Near(Pitch, 4 * pitch, 5);
            if (!(gain > _gain && !above || gain > .6f * _gain && below || .67f * gain > _gain && above)) return;
            Pitch = pitch;
            if (gain > _gain) _gain = gain;
        }

        private static bool Near(int a, int b, int distance) => Math.Abs(a - b) < distance;
    }
}

/// <summary>A band above another one of the same width (sb_decode): 4 to 8 kHz, or 8 to 16 kHz.</summary>
internal sealed class SpeexHighBand(int band)
{
    private const int Order = 8;

    /// <summary>Samples per frame, half of those of the output.</summary>
    private readonly int _size = 80 << band;
    private readonly float _foldingGain = band == 1 ? 0.9f : 0.7f;
    private readonly float[] _pairs = new float[Order], _memory = new float[Order], _filter = new float[Order];
    private readonly float[][] _filters = [new float[Order], new float[Order], new float[Order], new float[Order]];
    /// <summary>Of the last subframe: this band is a subframe late.</summary>
    private readonly float[] _excitation = new float[20 << band];
    private readonly float[] _differences = new float[SpeexDsp.QmfHistory + (80 << band)], _sums = new float[SpeexDsp.QmfHistory + (80 << band)];
    private bool _first = true;
    private uint _seed = 1000;

    public readonly float[] PiGain = new float[SpeexDsp.Subframes], Level = new float[SpeexDsp.Subframes];

    private static (SpeexShape Shape, bool Twice) Submode(int number) => number switch
    {
        2 => (SpeexShape.High10x32, false),
        3 => (SpeexShape.High8x128, false),
        4 => (SpeexShape.High8x128, true),
        _ => (SpeexShape.None, false),
    };

    /// <param name="x">First half: the band below; second half: its innovation. Becomes the output.</param>
    /// <param name="innovationOut">Gets the innovation for the band above, unless it is empty.</param>
    /// <param name="lowGain">PiGain of the band below.</param>
    /// <param name="lowLevel">Level of the band below.</param>
    public void Decode(ref BitReader br, scoped Span<float> x, scoped Span<float> innovationOut, ReadOnlySpan<float> lowGain, ReadOnlySpan<float> lowLevel)
    {
        var high = x.Slice(_size, _size);
        int number = 0;
        if (br.BitsLeft > 0 && br.Peek(1) != 0)
        {
            br.Skip(1);
            number = (int)br.Read(3);
            if (number > (band == 1 ? 4 : 1)) throw SharpFFException.InvalidData("invalid submode of a high band");
        }
        if (number == 0)
        {
            high.Fill(1e-15f);
            _first = true;
            SpeexDsp.Synthesis(high, _filter, _memory);
            SpeexDsp.Join(x, _differences, _sums);
            return;
        }

        Span<float> pairs = stackalloc float[Order];
        for (int i = 0; i < Order; i++) pairs[i] = .3125f * i + .75f;
        SpeexNarrowBand.Add(ref br, SpeexTables.LspWide1, pairs, 1 / 256f);
        SpeexNarrowBand.Add(ref br, SpeexTables.LspWide2, pairs, 1 / 512f);
        if (_first) pairs.CopyTo(_pairs);
        SpeexDsp.MakeFilters(_pairs, pairs, 0.05f, _filters);
        pairs.CopyTo(_pairs);

        var (shape, twice) = Submode(number);
        int length = _excitation.Length;
        Span<float> next = stackalloc float[80];
        next = next[..length];
        for (int s = 0; s < SpeexDsp.Subframes; s++)
        {
            var filter = _filters[s];
            // Response of the filter at both ends of the band
            float highEnd = 1f, lowEnd = 1f;
            for (int i = 0; i < Order; i += 2)
            {
                lowEnd += filter[i + 1] - filter[i];
                highEnd += filter[i] + filter[i + 1];
            }
            PiGain[s] = highEnd;
            float ratio = (lowGain[s] + .01f) / (lowEnd + .01f);
            var y = high.Slice(length * s, length);
            if (shape == SpeexShape.None)
            {
                float gain = MathF.Exp(.125f * ((int)br.Read(5) - 10)) / ratio;
                for (int i = 0; i + 1 < next.Length; i += 2)
                {
                    next[i] = _foldingGain * y[i] * gain;
                    next[i + 1] = -_foldingGain * y[i + 1] * gain;
                }
            }
            else
            {
                float gain = 0.87360f * SpeexTables.GainWide[(int)br.Read(4)], scale = gain * lowLevel[s] / ratio;
                next.Clear();
                SpeexInnovation.Read(ref br, shape, next, ref _seed);
                SpeexDsp.Scale(next, scale);
                if (twice) SpeexNarrowBand.AddSecond(ref br, shape, next, 0.4f * scale, ref _seed);
            }
            if (!innovationOut.IsEmpty)
            {
                var o = innovationOut.Slice(2 * length * s, 2 * length);
                o.Clear();
                for (int i = 0; i < next.Length; i++) o[2 * i] = next[i];
            }

            _excitation.CopyTo(y);
            SpeexDsp.Synthesis(y, _filter, _memory);
            next.CopyTo(_excitation);
            filter.CopyTo(_filter, 0);
            Level[s] = SpeexDsp.Rms(next);
        }
        SpeexDsp.Join(x, _differences, _sums);
        _first = false;
    }
}
