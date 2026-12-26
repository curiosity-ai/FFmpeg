// Port of kvazaar src/cabac.c, src/cabac.h and src/context.c (BSD-3-Clause; Copyright (c) 2021, Tampere University, ITU/ISO/IEC,
// project contributors). See licences/kvazaar.txt.
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Kvazaar;

/// <summary>
/// The arithmetic coder with its context models. A struct, so that the search can try something on a copy. It either writes, or
/// (<see cref="OnlyCount"/>) only counts bits.
/// </summary>
internal struct Cabac
{
    [InlineArray(Ctx.Count)]
    internal struct ModelArray { private byte _first; }

    public ModelArray Models;
    private uint _low, _range, _bufferedByte;
    private int _bufferedBytes, _bitsLeft;
    /// <summary>Bytes are counted, not written.</summary>
    public bool OnlyCount;
    /// <summary>For <see cref="AddBits"/>: the search also updates the models.</summary>
    public bool Update;
    public BitStream Stream;

    public void Start()
    {
        (_low, _range, _bitsLeft, _bufferedBytes, _bufferedByte) = (0, 510, 23, 0, 0xff);
        (OnlyCount, Update) = (false, false);
    }

    public void InitModels(int qp, SliceType slice)
    {
        ReadOnlySpan<byte> values = Ctx.InitValues.Slice((int)slice * Ctx.Count, Ctx.Count);
        for (int i = 0; i < values.Length; i++)
        {
            int slope = (values[i] >> 4) * 5 - 45, offset = ((values[i] & 15) << 3) - 16;
            int state = Math.Min(Math.Max(1, (slope * qp >> 4) + offset), 126);
            Models[i] = (byte)(state >= 64 ? (state - 64 << 1) + 1 : 63 - state << 1);
        }
    }

    public void EncodeBin(int model, int bin)
    {
        ref byte state = ref Models[model];
        uint s = state;
        uint lps = LpsRange[(int)((s >> 1 & 63) * 4 + (_range >> 6 & 3))];
        uint range = _range - lps;
        state = NextState[(int)(s * 2 + (uint)bin & 255)];
        if ((uint)bin != (s & 1))
        {
            int shift = BitOperations.LeadingZeroCount(lps) - 23; // lps is at least 6: renorm_table[lps >> 3]
            _low = _low + range << shift;
            _range = lps << shift;
            _bitsLeft -= shift;
        }
        else
        {
            if (range >= 256) { _range = range; return; }
            _low <<= 1;
            _range = range << 1;
            _bitsLeft--;
        }
        if (_bitsLeft < 12) Write();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EncodeBin(int model, bool bin) => EncodeBin(model, bin ? 1 : 0);

    /// <summary>
    /// CABAC_FBITS_UPDATE: codes a bin, or adds its cost when counting. Then only the models change, as nothing else is of interest.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddBits(int model, int bin, ref double bits)
    {
        if (!OnlyCount)
        {
            EncodeBin(model, bin);
            return;
        }
        ref byte state = ref Models[model];
        int s = state;
        bits += EntropyBits[(s ^ bin) & 127];
        if (Update) state = NextState[(s * 2 + bin) & 255];
    }

    /// <summary>Codes bins given as 2 * model + bin.</summary>
    public void EncodeBins(ReadOnlySpan<ushort> bins)
    {
        uint low = _low, range = _range;
        int left = _bitsLeft;
        Span<byte> models = Models;
        foreach (ushort b in bins)
        {
            ref byte state = ref models[b >> 1];
            uint s = state, lps = LpsRange[(int)((s >> 1 & 63) * 4 + (range >> 6 & 3))];
            state = NextState[(int)(s * 2 + (b & 1u) & 255)];
            range -= lps;
            if (((b ^ s) & 1) != 0)
            {
                int shift = BitOperations.LeadingZeroCount(lps) - 23;
                low = low + range << shift;
                range = lps << shift;
                left -= shift;
            }
            else
            {
                // At most one bit: the range of the probable symbol is at least 128.
                int shift = (int)(range >> 8 ^ 1);
                low <<= shift;
                range <<= shift;
                left -= shift;
            }
            if (left >= 12) continue;
            (_low, _bitsLeft) = (low, left);
            Write();
            (low, left) = (_low, _bitsLeft);
        }
        (_low, _range, _bitsLeft) = (low, range, left);
    }

    /// <summary>The cost of bins given as 2 * model + bin, in 1/32768 bit.</summary>
    public int CountBins(ReadOnlySpan<ushort> bins)
    {
        Span<byte> models = Models;
        int sum = 0;
        if (!Update)
        {
            foreach (ushort b in bins) sum += FixedEntropyBits[(models[b >> 1] ^ b & 1) & 127];
            return sum;
        }
        foreach (ushort b in bins)
        {
            ref byte state = ref models[b >> 1];
            int s = state, bin = b & 1;
            sum += FixedEntropyBits[(s ^ bin) & 127];
            state = NextState[(s * 2 + bin) & 255];
        }
        return sum;
    }

    /// <summary>CTX_ENTROPY_FBITS.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly float Cost(int model, int bin) => EntropyBits[(Models[model] ^ bin) & 127];

    public void EncodeBinTerminate(bool bin)
    {
        _range -= 2;
        if (bin)
        {
            _low = _low + _range << 7;
            _range = 2 << 7;
            _bitsLeft -= 7;
        }
        else if (_range >= 256) return;
        else
        {
            _low <<= 1;
            _range <<= 1;
            _bitsLeft--;
        }
        if (_bitsLeft < 12) Write();
    }

    public void EncodeBypass(bool bin)
    {
        if (OnlyCount) return;
        _low <<= 1;
        if (bin) _low += _range;
        if (--_bitsLeft < 12) Write();
    }

    public void EncodeBypass(uint bins, int count)
    {
        if (OnlyCount) return;
        while (count > 8)
        {
            count -= 8;
            uint pattern = bins >> count;
            _low = (_low << 8) + _range * pattern;
            bins -= pattern << count;
            _bitsLeft -= 8;
            if (_bitsLeft < 12) Write();
        }
        _low = (_low << count) + _range * bins;
        _bitsLeft -= count;
        if (_bitsLeft < 12) Write();
    }

    private void Write()
    {
        uint lead = _low >> 24 - _bitsLeft;
        _bitsLeft += 8;
        _low &= 0xffffffffu >> _bitsLeft;
        if (lead == 0xff) { _bufferedBytes++; return; }
        if (_bufferedBytes == 0)
        {
            (_bufferedBytes, _bufferedByte) = (1, lead);
            return;
        }
        uint carry = lead >> 8;
        Stream.PutByte(_bufferedByte + carry & 0xff);
        _bufferedByte = lead & 0xff;
        for (; _bufferedBytes > 1; _bufferedBytes--) Stream.PutByte(0xff + carry & 0xff);
    }

    public void Finish()
    {
        if (_low >> 32 - _bitsLeft != 0)
        {
            Stream.PutByte(_bufferedByte + 1 & 0xff);
            for (; _bufferedBytes > 1; _bufferedBytes--) Stream.PutByte(0);
            _low -= 1u << 32 - _bitsLeft;
        }
        else
        {
            if (_bufferedBytes > 0) Stream.PutByte(_bufferedByte);
            for (; _bufferedBytes > 1; _bufferedBytes--) Stream.PutByte(0xff);
        }
        Stream.Put(_low >> 8, 24 - _bitsLeft);
    }

    /// <summary>coeff_abs_level_remaining; returns the number of bins.</summary>
    public int EncodeRemainingLevel(int level, int rice)
    {
        int length;
        if (level < 3 << rice)
        {
            length = level >> rice;
            EncodeBypass((1u << length + 1) - 2 << rice | (uint)(level & (1 << rice) - 1), length + 1 + rice);
            return length + 1 + rice;
        }
        length = rice;
        level -= 3 << rice;
        while (level >= 1 << length) level -= 1 << length++;
        int prefix = 3 + length + 1 - rice;
        EncodeBypass((1u << prefix) - 2, prefix);
        EncodeBypass((uint)level, length);
        return prefix + length;
    }

    /// <summary>kvz_cabac_write_unary_max_symbol.</summary>
    public void AddUnaryMax(int model, uint symbol, int offset, uint max, ref double bits)
    {
        if (max == 0) return;
        AddBits(model, symbol != 0 ? 1 : 0, ref bits);
        if (symbol == 0) return;
        for (uint i = symbol - 1; i > 0; i--) AddBits(model + offset, 1, ref bits);
        if (max > symbol) AddBits(model + offset, 0, ref bits);
    }

    /// <summary>kvz_cabac_write_ep_ex_golomb; returns the number of bins.</summary>
    public int EncodeExpGolomb(uint symbol, int order)
    {
        uint bins = 0;
        int count = 0;
        while (symbol >= 1u << order)
        {
            bins = 2 * bins + 1;
            count++;
            symbol -= 1u << order;
            order++;
        }
        bins = 2 * bins << order | symbol;
        count += 1 + order;
        EncodeBypass(bins, count);
        return count;
    }

    /// <summary>The next state of a model by 2 * state + bin; the lowest bit of a state is the probable symbol.</summary>
    private static ReadOnlySpan<byte> NextState =>
    [
        2, 1, 0, 3, 4, 0, 1, 5, 6, 2, 3, 7, 8, 4, 5, 9, 10, 4, 5, 11, 12, 8, 9, 13, 14, 8, 9, 15, 16, 10, 11, 17,
        18, 12, 13, 19, 20, 14, 15, 21, 22, 16, 17, 23, 24, 18, 19, 25, 26, 18, 19, 27, 28, 22, 23, 29, 30, 22, 23, 31, 32, 24, 25, 33,
        34, 26, 27, 35, 36, 26, 27, 37, 38, 30, 31, 39, 40, 30, 31, 41, 42, 32, 33, 43, 44, 32, 33, 45, 46, 36, 37, 47, 48, 36, 37, 49,
        50, 38, 39, 51, 52, 38, 39, 53, 54, 42, 43, 55, 56, 42, 43, 57, 58, 44, 45, 59, 60, 44, 45, 61, 62, 46, 47, 63, 64, 48, 49, 65,
        66, 48, 49, 67, 68, 50, 51, 69, 70, 52, 53, 71, 72, 52, 53, 73, 74, 54, 55, 75, 76, 54, 55, 77, 78, 56, 57, 79, 80, 58, 59, 81,
        82, 58, 59, 83, 84, 60, 61, 85, 86, 60, 61, 87, 88, 60, 61, 89, 90, 62, 63, 91, 92, 64, 65, 93, 94, 64, 65, 95, 96, 66, 67, 97,
        98, 66, 67, 99, 100, 66, 67, 101, 102, 68, 69, 103, 104, 68, 69, 105, 106, 70, 71, 107, 108, 70, 71, 109, 110, 70, 71, 111, 112, 72, 73, 113,
        114, 72, 73, 115, 116, 72, 73, 117, 118, 74, 75, 119, 120, 74, 75, 121, 122, 74, 75, 123, 124, 76, 77, 125, 124, 76, 77, 125, 126, 126, 127, 127,
    ];

    private static ReadOnlySpan<byte> LpsRange =>
    [
        128, 176, 208, 240, 128, 167, 197, 227, 128, 158, 187, 216, 123, 150, 178, 205, 116, 142, 169, 195, 111, 135, 160, 185, 105, 128, 152, 175, 100, 122, 144, 166,
        95, 116, 137, 158, 90, 110, 130, 150, 85, 104, 123, 142, 81, 99, 117, 135, 77, 94, 111, 128, 73, 89, 105, 122, 69, 85, 100, 116, 66, 80, 95, 110,
        62, 76, 90, 104, 59, 72, 86, 99, 56, 69, 81, 94, 53, 65, 77, 89, 51, 62, 73, 85, 48, 59, 69, 80, 46, 56, 66, 76, 43, 53, 63, 72,
        41, 50, 59, 69, 39, 48, 56, 65, 37, 45, 54, 62, 35, 43, 51, 59, 33, 41, 48, 56, 32, 39, 46, 53, 30, 37, 43, 50, 29, 35, 41, 48,
        27, 33, 39, 45, 26, 31, 37, 43, 24, 30, 35, 41, 23, 28, 33, 39, 22, 27, 32, 37, 21, 26, 30, 35, 20, 24, 29, 33, 19, 23, 27, 31,
        18, 22, 26, 30, 17, 21, 25, 28, 16, 20, 23, 27, 15, 19, 22, 25, 14, 18, 21, 24, 14, 17, 20, 23, 13, 16, 19, 22, 12, 15, 18, 21,
        12, 14, 17, 20, 11, 14, 16, 19, 11, 13, 15, 18, 10, 12, 15, 17, 10, 12, 14, 16, 9, 11, 13, 15, 9, 11, 12, 14, 8, 10, 12, 14,
        8, 9, 11, 13, 7, 9, 11, 12, 7, 9, 10, 12, 7, 8, 10, 11, 6, 8, 9, 11, 6, 7, 9, 10, 6, 7, 8, 9, 2, 2, 2, 2,
    ];

    /// <summary>The cost of a bin in 1/32768 bit, indexed by model state ^ bin.</summary>
    public static ReadOnlySpan<int> FixedEntropyBits =>
    [
        32768, 32768, 30426, 35232, 28306, 37696, 26378, 40159, 24617, 42623, 23005, 45087, 21523, 47551, 20159, 50015,
        18899, 52479, 17734, 54942, 16653, 57406, 15650, 59870, 14717, 62334, 13849, 64798, 13038, 67262, 12282, 69725,
        11575, 72189, 10914, 74653, 10294, 77117, 9714, 79581, 9169, 82044, 8658, 84508, 8178, 86972, 7727, 89436,
        7303, 91900, 6903, 94363, 6527, 96827, 6173, 99291, 5840, 101755, 5525, 104219, 5228, 106683, 4948, 109146,
        4684, 111610, 4435, 114074, 4199, 116538, 3977, 119002, 3767, 121465, 3568, 123929, 3380, 126393, 3202, 128857,
        3034, 131321, 2876, 133785, 2725, 136248, 2583, 138712, 2448, 141176, 2321, 143640, 2200, 146104, 2086, 148568,
        1978, 151031, 1875, 153495, 1778, 155959, 1686, 158423, 1599, 160887, 1517, 163351, 1439, 165814, 1364, 168278,
        1294, 170742, 1228, 173207, 1165, 175669, 1105, 178134, 1048, 180598, 994, 183061, 943, 185525, 895, 187989,
    ];

    /// <summary>kvz_f_entropy_bits: the cost of a bin in bits, indexed by model state ^ bin.</summary>
    public static ReadOnlySpan<float> EntropyBits =>
    [
        1.0f, 1.0f, 0.92852783203125f, 1.0751953125f, 0.86383056640625f, 1.150390625f, 0.80499267578125f, 1.225555419921875f,
        0.751251220703125f, 1.300750732421875f, 0.702056884765625f, 1.375946044921875f, 0.656829833984375f, 1.451141357421875f, 0.615203857421875f, 1.526336669921875f,
        0.576751708984375f, 1.601531982421875f, 0.54119873046875f, 1.67669677734375f, 0.508209228515625f, 1.75189208984375f, 0.47760009765625f, 1.82708740234375f,
        0.449127197265625f, 1.90228271484375f, 0.422637939453125f, 1.97747802734375f, 0.39788818359375f, 2.05267333984375f, 0.37481689453125f, 2.127838134765625f,
        0.353240966796875f, 2.203033447265625f, 0.33306884765625f, 2.278228759765625f, 0.31414794921875f, 2.353424072265625f, 0.29644775390625f, 2.428619384765625f,
        0.279815673828125f, 2.5037841796875f, 0.26422119140625f, 2.5789794921875f, 0.24957275390625f, 2.6541748046875f, 0.235809326171875f, 2.7293701171875f,
        0.222869873046875f, 2.8045654296875f, 0.210662841796875f, 2.879730224609375f, 0.199188232421875f, 2.954925537109375f, 0.188385009765625f, 3.030120849609375f,
        0.17822265625f, 3.105316162109375f, 0.168609619140625f, 3.180511474609375f, 0.1595458984375f, 3.255706787109375f, 0.1510009765625f, 3.33087158203125f,
        0.1429443359375f, 3.40606689453125f, 0.135345458984375f, 3.48126220703125f, 0.128143310546875f, 3.55645751953125f, 0.121368408203125f, 3.63165283203125f,
        0.114959716796875f, 3.706817626953125f, 0.10888671875f, 3.782012939453125f, 0.1031494140625f, 3.857208251953125f, 0.09771728515625f, 3.932403564453125f,
        0.09259033203125f, 4.007598876953125f, 0.0877685546875f, 4.082794189453125f, 0.083160400390625f, 4.157958984375f, 0.078826904296875f, 4.233154296875f,
        0.07470703125f, 4.308349609375f, 0.070831298828125f, 4.383544921875f, 0.067138671875f, 4.458740234375f, 0.06365966796875f, 4.533935546875f,
        0.06036376953125f, 4.609100341796875f, 0.057220458984375f, 4.684295654296875f, 0.05426025390625f, 4.759490966796875f, 0.05145263671875f, 4.834686279296875f,
        0.048797607421875f, 4.909881591796875f, 0.046295166015625f, 4.985076904296875f, 0.043914794921875f, 5.06024169921875f, 0.0416259765625f, 5.13543701171875f,
        0.03948974609375f, 5.21063232421875f, 0.0374755859375f, 5.285858154296875f, 0.035552978515625f, 5.360992431640625f, 0.033721923828125f, 5.43621826171875f,
        0.031982421875f, 5.51141357421875f, 0.03033447265625f, 5.586578369140625f, 0.028778076171875f, 5.661773681640625f, 0.027313232421875f, 5.736968994140625f,
    ];
}
