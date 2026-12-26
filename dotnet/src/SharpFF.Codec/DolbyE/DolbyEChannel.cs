// Port of libavcodec/dolby_e.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SharpFF.Util;

namespace SharpFF.Codec.DolbyE;

/// <summary>Coefficients of a channel in half a frame.</summary>
internal sealed class DolbyEChannel
{
    /// <summary>Empty if the channel is silent or damaged.</summary>
    public DolbyEBlock[] Blocks = [];
    public readonly float[] Mantissas = new float[DolbyETables.MaxMantissas + 8];

    /// <summary>Exponents that this channel leaves out at the end of each block.</summary>
    private int _cut;
    private bool _full;
    private readonly byte[] _exponents = new byte[DolbyETables.MaxExponents], _allocation = new byte[DolbyETables.MaxExponents], _gainModes = new byte[DolbyETables.MaxExponents];

    /// <summary>parse_channel: null if all is well, else the error.</summary>
    public string? Read(DolbyEReader reader, int half, bool lfe)
    {
        var br = new BitReader(reader.Words);
        int type = 3;
        (_cut, _full) = (29, lfe);
        if (!lfe)
        {
            type = (int)br.Read(2);
            _cut = (int)br.Read(3);
            if (type == 3) return "invalid block type";
        }
        Blocks = DolbyETables.Blocks[half][type];

        // Bit i: block i has exponents of its own
        uint fresh = ReadExponents(ref br);
        if (ReadAllocation(ref br, fresh, reader.FrameRate) is { } error) return error;
        if (!ReadGainModes(ref br)) return "invalid start index";
        return ReadMantissas(reader.Words, br.Position, reader.BitCount) > reader.BitCount ? "read past end of channel" : null;
    }

    private int CountExponents(DolbyEBlock b) => _full ? b.Exponents : b.Exponents - _cut;

    private uint ReadExponents(ref BitReader br)
    {
        uint fresh = 0;
        for (int i = 0; i < Blocks.Length; i++)
        {
            var b = Blocks[i];
            int count = CountExponents(b);
            var e = _exponents.AsSpan(b.FirstExponent, count);
            if (i > 0 && count == CountExponents(Blocks[i - 1]) && !br.ReadBit())
            {
                _exponents.AsSpan(Blocks[i - 1].FirstExponent, count).CopyTo(e);
                continue;
            }
            fresh |= 1u << i;
            int low = (int)br.Read(2) * 6, high = _full ? 0 : (int)br.Read(2) * 6;
            for (int k = 0; k < e.Length; k++) e[k] = (byte)((k < b.LowExponents ? low : high) + (int)br.Read(5));
        }
        return fresh;
    }

    /// <summary>parse_indices: what lets a part of the mantissas be larger than the rest.</summary>
    private bool ReadGainModes(ref BitReader br)
    {
        for (int i = 0; i < Blocks.Length; i++)
        {
            int count = CountExponents(Blocks[i]);
            var g = _gainModes.AsSpan(Blocks[i].FirstExponent, count);
            if (br.ReadBit())
            {
                int start = (int)br.Read(6);
                if (start > count) return false;
                g[..start].Clear();
                foreach (ref byte v in g[start..]) v = (byte)br.Read(2);
            }
            else if (i > 0 && count == CountExponents(Blocks[i - 1])) _gainModes.AsSpan(Blocks[i - 1].FirstExponent, count).CopyTo(g);
            else g.Clear();
        }
        return true;
    }

    // ---------------------------------------------------------------- bit allocation

    private string? ReadAllocation(ref BitReader br, uint fresh, int frameRate)
    {
        Span<(byte Spacing, byte FastGain, byte Masking)> parameters = stackalloc (byte, byte, byte)[8];
        for (int i = 0; i < Blocks.Length; i++)
        {
            if (i == 0 || br.ReadBit())
            {
                fresh |= 1u << i;
                parameters[i] = ((byte)br.Read(2), (byte)br.Read(3), (byte)br.Read(1));
            }
            else parameters[i] = parameters[i - 1];
        }
        if (br.ReadBit()) return "delta bit allocation is not supported";
        int snr = (int)br.Read(8);
        if (snr == 0)
        {
            Array.Clear(_allocation);
            return null;
        }
        for (int i = 0; i < Blocks.Length; i++)
        {
            var b = Blocks[i];
            int count = CountExponents(b);
            var a = _allocation.AsSpan(b.FirstExponent, count);
            if ((fresh >> i & 1) == 0) _allocation.AsSpan(Blocks[i - 1].FirstExponent, count).CopyTo(a);
            else Allocate(_exponents.AsSpan(b.FirstExponent, count), a, b.Size, frameRate, parameters[i].Spacing, parameters[i].FastGain, parameters[i].Masking, snr);
        }
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int LogAdd(int a, int b) => Math.Max(a, b) + DolbyETables.LogAdd[Math.Min(Math.Abs(a - b) >> 1, 211)];

    /// <summary>bit_allocate: what is masked by louder neighbours, below and above, gets few bits.</summary>
    private static void Allocate(ReadOnlySpan<byte> exponents, Span<byte> allocation, int size, int frameRate, int spacing, int fastGainIndex, int model, int snr)
    {
        Span<int> level = stackalloc int[50], mask = stackalloc int[50];
        level = level[..exponents.Length];
        mask = mask[..exponents.Length];
        int slowRate = frameRate > 3 ? 1 : 0, hearingRate = frameRate switch { <= 2 => 0, 3 => 1, _ => 2 };
        int gain = DolbyETables.FastGain[fastGainIndex], slowDecay = DolbyETables.SlowDecay[2 * slowRate + model], downDecay = DolbyETables.DownDecay[4 * size + 2 * slowRate + model];
        var slowGain = DolbyETables.SlowGain.Slice(100 * size + 50 * model, exponents.Length);
        var fastDecay = DolbyETables.FastDecay.Slice(200 * size + 100 * slowRate + 50 * model, exponents.Length);
        var fastAdjust = DolbyETables.FastGainAdjust.Slice(124 * size + 62 * slowRate + DolbyETables.BandOffset[4 * size + spacing], exponents.Length);
        var hearing = DolbyETables.Hearing.Slice(150 * size + 50 * hearingRate, exponents.Length);

        int fast = 0, slow = 0;
        for (int i = 0; i < level.Length; i++)
        {
            int p = (48 - exponents[i]) * 64;
            level[i] = p;
            fast = LogAdd(fast - fastDecay[i], p - gain + fastAdjust[i]);
            slow = LogAdd(slow - slowDecay, p - slowGain[i]);
            mask[i] = Math.Max(fast, slow);
        }
        fast = 0;
        for (int i = level.Length - 1; i > DolbyETables.BandLow[size]; i--)
        {
            fast = LogAdd(fast - downDecay, level[i] - gain);
            mask[i] = Math.Max(mask[i], fast);
        }
        for (int i = 0; i < mask.Length; i++) mask[i] = Math.Max(mask[i], hearing[i]);
        if (size == 0) AdjustLow(mask);
        snr = 16 * (snr - 64);
        for (int i = 0; i < level.Length; i++) allocation[i] = DolbyETables.Allocation[Math.Clamp(snr + level[i] - mask[i] >> 5, 0, 63)];
    }

    /// <summary>calc_lowcomp</summary>
    private static void AdjustLow(Span<int> mask)
    {
        Span<int> adjust = stackalloc int[17];
        adjust.Clear();
        for (int i = 0; i < 11; i++)
        {
            int loudest = 0, most = int.MinValue, threshold = 0;
            for (int j = Math.Max(i - 3, 0), k = 0; j <= i + 3; j++, k++)
            {
                int v = mask[j] + DolbyETables.LowGain[7 * i + k];
                if (v > most) (loudest, most) = (j, v);
                threshold = LogAdd(threshold, v);
            }
            if (mask[i] >= threshold) continue;
            for (int j = Math.Max(loudest - 3, 0), k = Math.Max(3 - loudest, 0); j <= loudest + 3; j++, k++) adjust[j] += DolbyETables.LowAdjust[k];
        }
        for (int i = 0; i < 16; i++) mask[i] = Math.Max(mask[i] + Math.Max(adjust[i], -512), 0);
    }

    // ---------------------------------------------------------------- mantissas

    /// <summary>
    /// [8 * size + first bit in its byte]: moves four numbers of that size, which follow each other in at most 9 bytes, each to the
    /// upper bytes of an int; then they have to be shifted to the left by s_shifts, for which s_factors is a replacement.
    /// </summary>
    private static readonly Vector128<byte>[] s_bytes = new Vector128<byte>[17 * 8];
    private static readonly Vector128<int>[] s_shifts = new Vector128<int>[17 * 8], s_factors = new Vector128<int>[17 * 8];

    static DolbyEChannel()
    {
        for (int i = 0; i < s_bytes.Length; i++)
            for (int k = 0; k < 4; k++)
            {
                int bit = (i & 7) + k * (i >> 3);
                for (int b = 0; b < 4; b++) s_bytes[i] = s_bytes[i].WithElement(4 * k + b, (byte)((bit >> 3) + 3 - b));
                s_shifts[i] = s_shifts[i].WithElement(k, bit & 7);
                s_factors[i] = s_factors[i].WithElement(k, 1 << (bit & 7));
            }
    }

    /// <summary>Four numbers of `size` bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Four(ReadOnlySpan<byte> words, int bit, int size)
    {
        int i = 8 * size + (bit & 7);
        var v = Vector128.ShuffleNative(Vector128.Create(words.Slice(bit >> 3, 16)), s_bytes[i]).AsInt32();
        v = Avx2.IsSupported ? Avx2.ShiftLeftLogicalVariable(v, s_shifts[i].AsUInt32()) : v * s_factors[i];
        return Vector128.ShiftRightArithmetic(v, 32 - size);
    }

    /// <summary>parse_mantissas. Vectors write up to three values too many, which the next ones replace. Returns the position behind them.</summary>
    private int ReadMantissas(ReadOnlySpan<byte> words, int bit, int end)
    {
        Span<byte> escapes = stackalloc byte[104];
        for (int n = 0; n < Blocks.Length; n++)
        {
            var b = Blocks[n];
            int at = b.FirstMantissa, j = 0, used = CountExponents(b);
            var counts = b.Counts;
            for (; j < used; j++)
            {
                int e = b.FirstExponent + j, mode = _gainModes[e], way = 4 * _allocation[e] + mode, size = DolbyETables.Size[way], count = counts[j];
                if (size == 0)
                {
                    Mantissas.AsSpan(at, count).Clear();
                    at += count;
                    continue;
                }
                if (mode == 0 && n == Blocks.Length - 1 && count * size > end - bit && end >= bit && at >= 800)
                {
                    Log.Warn($"Truncated mantissas @{at}, highest frequencies not recoverable");
                    break;
                }
                float exponent = DolbyETables.Exponent[_exponents[e]], scale = DolbyETables.Step[4 * size + mode] * exponent;
                var m = Mantissas.AsSpan(at, count + 3);
                int first = bit;
                bit += count * size;
                if (mode == 0)
                    for (int k = 0; k + 4 <= m.Length; k += 4) (Vector128.ConvertToSingle(Four(words, first + k * size, size)) * scale).CopyTo(m.Slice(k, 4));
                else
                {
                    // The smallest value announces a larger one, behind the others
                    int found = 0;
                    var escape = Vector128.Create(-(1 << size - 1));
                    for (int k = 0; k + 4 <= m.Length; k += 4)
                    {
                        var v = Four(words, first + k * size, size);
                        (Vector128.ConvertToSingle(v) * scale).CopyTo(m.Slice(k, 4));
                        for (uint mask = Vector128.Equals(v, escape).ExtractMostSignificantBits(); mask != 0; mask &= mask - 1) escapes[found++] = (byte)(k + BitOperations.TrailingZeroCount(mask));
                    }
                    bit = ReadLarge(words, bit, way, exponent, escapes[..found], m[..count]);
                }
                at += count;
            }
            for (; j < counts.Length && j < used + (_full ? 29 : _cut); j++)
            {
                Mantissas.AsSpan(at, counts[j]).Clear();
                at += counts[j];
            }
        }
        return bit;
    }

    private static int ReadLarge(ReadOnlySpan<byte> words, int bit, int way, float exponent, ReadOnlySpan<byte> positions, Span<float> m)
    {
        int size = DolbyETables.LargeSize[way], mode = way & 3;
        float step = DolbyETables.LargeStep[4 * size + mode], start = DolbyETables.LargeStart[4 * size + mode];
        foreach (byte k in positions)
        {
            if (k >= m.Length) break; // read ahead
            int v = Four(words, bit, size).ToScalar();
            bit += size;
            m[k] = v < 0 ? ((v + 1) * step - start) * exponent : (v * step + start) * exponent;
        }
        return bit;
    }
}
