// Port of the models of libavcodec/mss12.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SharpFF.Codec.Mss;

/// <summary>Model: how often each symbol has come. The symbols are in the order of their frequency; the index 0 is not used.</summary>
internal sealed class ArithModel
{
    /// <summary>Weights are halved if their sum is larger than this for each symbol; for <see cref="Adaptive"/> it depends on the least weight.</summary>
    public const int Adaptive = -1, Low = 15, High = 50;
    private const int LargestSum = 0x3FFF;

    private readonly int _symbols, _threshold;
    private readonly bool _adaptive;
    /// <summary>The sum of the weights behind each index.</summary>
    private readonly short[] _sums;
    private readonly short[] _weights;
    private readonly byte[] _symbolOf;

    public ArithModel(int symbols, int threshold)
    {
        (_symbols, _threshold, _adaptive) = (symbols, symbols * threshold, threshold == Adaptive);
        _sums = new short[symbols + 1];
        _weights = new short[symbols + 1];
        _symbolOf = new byte[symbols + 1];
    }

    public ReadOnlySpan<short> Sums => _sums;

    public void Reset()
    {
        _weights.AsSpan().Fill(1);
        _weights[0] = 0;
        for (int i = 0; i <= _symbols; i++) _sums[i] = (short)(_symbols - i);
        for (int i = 0; i < _symbols; i++) _symbolOf[i + 1] = (byte)i;
    }

    /// <summary>The symbol of an index, and ff_mss12_model_update.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Count(int index)
    {
        var weights = _weights;
        int symbol = _symbolOf[index], weight = weights[index];
        if (weights[index - 1] == weight) index = MoveToFront(index);
        weights[index] = (short)(weight + 1);
        var sums = _sums.AsSpan(0, index);
        if (sums.Length >= Vector128<short>.Count) sums = CountMany(sums);
        for (int i = 0; i < sums.Length; i++) sums[i]++;
        int sum = _sums[0];
        if (_adaptive)
        {
            // (least / 2 + 4 * sum) / least < sum, without the division
            int least = 2 * weights[^1] - 1;
            if ((least >> 1) + 4 * sum < sum * least || sum > LargestSum) Halve(Math.Min(((least >> 1) + 4 * sum) / least, LargestSum));
        }
        else if (sum > _threshold) Halve(_threshold);
        return symbol;
    }

    /// <summary>Exchanges a symbol with the first one of the same weight, so that the order stays right.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int MoveToFront(int index)
    {
        int weight = _weights[index], first = index - 1;
        while (_weights[first - 1] == weight) first--;
        (_symbolOf[index], _symbolOf[first]) = (_symbolOf[first], _symbolOf[index]);
        return first;
    }

    /// <summary>Adds 1 to all but the last few, which are returned.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Span<short> CountMany(Span<short> sums)
    {
        for (; sums.Length >= Vector128<short>.Count; sums = sums[Vector128<short>.Count..]) (Vector128.Create<short>(sums) + Vector128<short>.One).CopyTo(sums);
        return sums;
    }

    /// <summary>model_rescale_weights.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Halve(int threshold)
    {
        var weights = _weights.AsSpan();
        var sums = _sums.AsSpan(0, weights.Length);
        while (sums[0] > threshold)
        {
            int sum = 0;
            for (int i = weights.Length - 1; i >= 0; i--)
            {
                sums[i] = (short)sum;
                int weight = weights[i] + 1 >> 1;
                weights[i] = (short)weight;
                sum += weight;
            }
        }
    }
}
