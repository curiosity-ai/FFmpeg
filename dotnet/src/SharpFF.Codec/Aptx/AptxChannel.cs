// Port of libavcodec/aptx.c, aptxenc.c, aptxdec.c: quantization and prediction (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.Aptx;

/// <summary>The adaptive quantizer and predictor of one subband.</summary>
internal sealed class AptxBand(AptxTables tables)
{
    private const int HistorySize = 512;

    /// <summary>The code of the current sample, and the one that would change the parity.</summary>
    public int Quantized, ParityChange;
    /// <summary>Quantization error of the current sample.</summary>
    public int Error;
    public int Reconstructed;

    private readonly AptxTables _t = tables;
    private int _factor, _factorSelect;
    private int _sign0 = 1, _sign1 = 1, _pole0, _pole1, _predictedDifference, _predicted;
    // Weights of the past differences; _past[_pos] is the newest one. Both are padded to whole vectors, whose surplus weights stay 0.
    private readonly int[] _weights = new int[AptxTables.MaxOrder], _past = new int[HistorySize + AptxTables.MaxOrder + 8];
    private int _pos = HistorySize;

    private static readonly int[] s_quantizationFactors =
    [
        2048, 2093, 2139, 2186, 2233, 2282, 2332, 2383, 2435, 2489, 2543, 2599, 2656, 2714, 2774, 2834,
        2896, 2960, 3025, 3091, 3158, 3228, 3298, 3371, 3444, 3520, 3597, 3676, 3756, 3838, 3922, 4008,
    ];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Clip24(int v) => Math.Clamp(v, -(1 << 23), (1 << 23) - 1);
    /// <summary>rshift32: rounds halves to even.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Round(int v, int shift) => (v + (1 << (shift - 1)) >> shift) - ((v & (1 << (shift + 1)) - 1) == 1 << (shift - 1) ? 1 : 0);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Round(long v, int shift) => (v + (1L << (shift - 1)) >> shift) - ((v & (1L << (shift + 1)) - 1) == 1L << (shift - 1) ? 1 : 0);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RoundClip24(long v, int shift) => Clip24((int)Round(v, shift));

    /// <summary>aptx_bin_search: the last interval i with factor * intervals[i] &lt;= value * 2^24, found by division instead.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Search(int value)
    {
        // The exact quotient is at least 0.5 / factor away from the next integer. The factor is 0 only at the start; then all intervals match.
        double q = (value * (double)(1 << 24) + 0.5) / _factor;
        var limit = Vector256.Create(double.ConvertToIntegerNative<int>(q < int.MaxValue - 1 ? q : int.MaxValue - 1));
        int n = _t.Count, i = n > AptxTables.Block ? AptxTables.Block * CountUpTo(_t.Coarse, limit) : 0;
        i += CountUpTo(_t.Intervals.AsSpan(i + 1, AptxTables.Block), limit);
        return Math.Min(i, n - 1);
    }

    /// <summary>How many of 16 ascending values are at most the limit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CountUpTo(ReadOnlySpan<int> t, Vector256<int> limit) => BitOperations.PopCount(
        Vector256.LessThanOrEqual(Vector256.Create(t[..8]), limit).ExtractMostSignificantBits() |
        Vector256.LessThanOrEqual(Vector256.Create(t.Slice(8, 8)), limit).ExtractMostSignificantBits() << 8);

    /// <summary>aptx_quantize_difference.</summary>
    public void Quantize(int sample, int dither)
    {
        var t = _t;
        int difference = Clip24(sample - _predicted), negative = difference >> 31;
        int abs = Math.Min((difference ^ negative) - negative, (1 << 23) - 1);
        int i = Search(abs >> 4);
        int d = Clip24(Round((int)((long)dither * dither >> 32), 7)) - (1 << 23);
        d = (int)Round((long)d * t.Dither[i], 23);
        int lower = t.Intervals[i], upper = t.Intervals[i + 1];
        int mean = (upper + lower) / 2, interval = (upper - lower ^ negative) - negative;
        int dithered = RoundClip24((long)dither * interval + ((long)Clip24(mean + d) << 32), 32);
        long error = ((long)abs << 20) - (long)dithered * _factor;
        long rounded = Round(error, 23);
        Error = (int)Math.Abs(rounded);
        int below = (int)(error >> 63); // -1 for a negative error
        Quantized = i + below ^ negative;
        ParityChange = i - 1 - below ^ negative;
    }

    /// <summary>aptx_process_subband: what the decoder makes of <see cref="Quantized"/>, and the prediction of the next sample.</summary>
    public void Update(int dither)
    {
        var t = _t;
        // aptx_invert_quantization
        int code = Quantized, negative = code >> 31, i = (code ^ negative) + 1;
        int r = (t.Intervals[i] / 2 ^ negative) - negative;
        r = RoundClip24(((long)r << 32) + (long)dither * t.InvertDither[i], 32);
        int difference = (int)((long)_factor * r >> 19);
        int select = Math.Clamp(Round(32620 * _factorSelect + t.FactorOffset[i] * (1 << 15), 15), 0, t.FactorMax);
        _factorSelect = select;
        _factor = s_quantizationFactors[(select & 0xFF) >> 3] << 11 >> (t.FactorMax - select >> 8);

        int sign = (difference > -_predictedDifference ? 1 : 0) - (difference < -_predictedDifference ? 1 : 0);
        int same0 = sign * _sign0, same1 = sign * _sign1;
        (_sign0, _sign1) = (_sign1, sign | 1);
        const int range1 = 0x100000, range0 = 0x300000;
        int s = (Math.Clamp(Round(-same1 * _pole1, 1), -range1, range1) & ~0xF) * 16;
        _pole0 = Math.Clamp(Round(254 * _pole0 + 0x800000 * same0 + s, 8), -range0, range0);
        int range = 0x3C0000 - _pole0;
        _pole1 = ClampUnordered(Round(255 * _pole1 + 0xC00000 * same1, 8), -range, range);
        Predict(difference);
    }

    /// <summary>av_clip with a range that may be empty.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ClampUnordered(int v, int min, int max) => v < min ? min : v > max ? max : v;

    /// <summary>aptx_prediction_filtering.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Predict(int difference)
    {
        int sample = Clip24(difference + _predicted);
        int predictor = Clip24((int)((long)_pole0 * Reconstructed + (long)_pole1 * sample >> 22));
        Reconstructed = sample;

        int pos = _pos;
        if (pos == 0)
        {
            _past.AsSpan(0, AptxTables.MaxOrder + 8).CopyTo(_past.AsSpan(HistorySize));
            pos = HistorySize;
        }
        _pos = --pos;
        _past[pos] = difference;

        int order = _t.Order, length = order + 7 & ~7;
        ReadOnlySpan<int> past = _past.AsSpan(pos, length + 1);
        var weights = _weights.AsSpan(0, length);
        var step = Vector256.Create(Math.Sign(difference) * (1 << 23));
        var sum = Vector256<long>.Zero;
        for (int k = 0; k < weights.Length; k += 8)
        {
            // the weight moves towards the sign of the difference that the previous prediction multiplied with it
            var w = Vector256.Create(weights.Slice(k, 8));
            var negative = Vector256.Create(past.Slice(k + 1, 8)) >> 31;
            var v = w - ((step ^ negative) - negative);
            w -= (v + Vector256.Create(128) >> 8) + Vector256.Equals(v & Vector256.Create(511), Vector256.Create(128));
            if (order - k < 8) w &= Vector256.LessThan(Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7), Vector256.Create(order - k));
            w.CopyTo(weights.Slice(k, 8));
            var d = Vector256.Create(past.Slice(k, 8));
            if (Avx2.IsSupported) sum += Avx2.Multiply(d, w) + Avx2.Multiply((d.AsInt64() >>> 32).AsInt32(), (w.AsInt64() >>> 32).AsInt32());
            else sum += Vector256.WidenLower(d) * Vector256.WidenLower(w) + Vector256.WidenUpper(d) * Vector256.WidenUpper(w);
        }
        _predictedDifference = Clip24((int)(Vector256.Sum(sum) >> 22));
        _predicted = Clip24(predictor + _predictedDifference);
    }
}

/// <summary>One channel: four subbands, whose dither follows from the codes.</summary>
internal sealed class AptxChannel(AptxTables[] tables)
{
    public readonly AptxQmfTree Qmf = new();
    public readonly AptxBand Low = new(tables[0]), MidLow = new(tables[1]), MidHigh = new(tables[2]), High = new(tables[3]);
    private uint _dither;
    private int _history, _parity;

    /// <summary>ff_aptx_generate_dither.</summary>
    public void NextDither()
    {
        int code = (Low.Quantized & 3) + ((MidLow.Quantized & 2) << 1) + ((MidHigh.Quantized & 1) << 3);
        _history = (code << 8) + (_history << 4);
        long m = 5184443L * (_history >> 7);
        _dither = (uint)(int)(m * 4 + (m >> 22));
        _parity = (int)(_dither >> 25) & 1;
    }

    /// <summary>aptx_quantized_parity.</summary>
    public int Parity => (_parity ^ Low.Quantized ^ MidLow.Quantized ^ MidHigh.Quantized ^ High.Quantized) & 1;

    /// <summary>Quantizes sample n of the subbands.</summary>
    public void Quantize(int n)
    {
        NextDither();
        var bands = Qmf.Bands;
        Low.Quantize(bands[0][n], (int)(_dither << 23));
        MidLow.Quantize(bands[1][n], (int)(_dither << 18));
        MidHigh.Quantize(bands[2][n], (int)(_dither << 13));
        High.Quantize(bands[3][n], (int)(_dither << 8));
    }

    /// <summary>ff_aptx_invert_quantize_and_prediction.</summary>
    public void Update()
    {
        Low.Update((int)(_dither << 23));
        MidLow.Update((int)(_dither << 18));
        MidHigh.Update((int)(_dither << 13));
        High.Update((int)(_dither << 8));
    }

    /// <summary>aptx_pack_codeword, aptxhd_pack_codeword.</summary>
    public int Pack(bool hd) => hd
        ? (High.Quantized & 0x1E | Parity) << 19 | (MidHigh.Quantized & 0xF) << 15 | (MidLow.Quantized & 0x3F) << 9 | Low.Quantized & 0x1FF
        : (High.Quantized & 6 | Parity) << 13 | (MidHigh.Quantized & 3) << 11 | (MidLow.Quantized & 0xF) << 7 | Low.Quantized & 0x7F;

    /// <summary>aptx_unpack_codeword, aptxhd_unpack_codeword.</summary>
    public void Unpack(int code, bool hd)
    {
        if (hd) (Low.Quantized, MidLow.Quantized, MidHigh.Quantized, High.Quantized) = (code << 23 >> 23, code << 17 >> 26, code << 13 >> 28, code << 8 >> 27);
        else (Low.Quantized, MidLow.Quantized, MidHigh.Quantized, High.Quantized) = (code << 25 >> 25, code << 21 >> 28, code << 19 >> 30, code << 16 >> 29);
        High.Quantized = High.Quantized & ~1 | Parity;
    }
}
