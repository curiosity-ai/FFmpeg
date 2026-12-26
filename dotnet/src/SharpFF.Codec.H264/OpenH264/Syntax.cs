// Port of openh264 codec/encoder/core/src/{svc_set_mb_syn_cavlc,set_mb_syn_cavlc,svc_set_mb_syn_cabac}.cpp
// (BSD-2-Clause; Copyright (c) 2013, Cisco Systems). See licences/openh264.txt.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SharpFF.Codec.OpenH264;

/// <summary>macroblock_layer() with CAVLC.</summary>
internal static class CavlcSyntax
{
    private static ReadOnlySpan<byte> IntraCbp =>
    [
        3, 29, 30, 17, 31, 18, 37, 8, 32, 38, 19, 9, 20, 10, 11, 2, 16, 33, 34, 21, 35, 22, 39, 4, 36, 40, 23, 5, 24, 6, 7, 1,
        41, 42, 43, 25, 44, 26, 46, 12, 45, 47, 27, 13, 28, 14, 15, 0,
    ];

    private static ReadOnlySpan<byte> InterCbp =>
    [
        0, 2, 3, 7, 4, 8, 17, 13, 5, 18, 9, 14, 10, 15, 16, 11, 1, 32, 33, 36, 34, 37, 44, 40, 35, 45, 38, 41, 39, 42, 43, 19,
        6, 24, 25, 20, 26, 21, 46, 28, 27, 47, 22, 29, 23, 30, 31, 12,
    ];

    /// <summary>Writes a macroblock. False when a level is too large for the profile or the slice buffer is full.</summary>
    public static bool Write(Slice slice, Mb mb)
    {
        if (mb.Type == MbType.Skip)
        {
            mb.LumaQp = slice.LastQp;
            mb.ChromaQp = Tables.ChromaQp[mb.LumaQp];
            slice.SkipRun++;
            return true;
        }
        var bits = slice.Bits;
        if (!slice.IsIntra)
        {
            bits.PutUe(slice.SkipRun);
            slice.SkipRun = 0;
        }
        WritePrediction(ref bits, slice, mb);
        if (mb.Type == MbType.Intra4x4) bits.PutUe(IntraCbp[mb.Cbp]);
        else if (mb.Type != MbType.Intra16x16) bits.PutUe(InterCbp[mb.Cbp]);

        bool ok = true;
        if (mb.Cbp > 0 || mb.Type == MbType.Intra16x16)
        {
            bits.PutSe(mb.LumaQp - slice.LastQp);
            slice.LastQp = mb.LumaQp;
            ok = WriteResidual(ref bits, slice.Cache, mb);
        }
        else
        {
            mb.LumaQp = slice.LastQp;
            mb.ChromaQp = Tables.ChromaQp[mb.LumaQp];
        }
        slice.Bits = bits;
        return ok && slice.Capacity - bits.Position - 1 >= 800;
    }

    private static void WritePrediction(ref BitWriter bits, Slice slice, Mb mb)
    {
        var cache = slice.Cache;
        int intraOffset = slice.IsIntra ? 0 : 5;
        switch (mb.Type)
        {
            case MbType.Intra4x4:
                bits.PutUe(intraOffset);
                for (int i = 0; i < 16; i++)
                {
                    if (cache.ModePredicted[i]) bits.Put(1, 1);
                    else bits.Put(4, cache.ModeRemaining[i]);
                }
                bits.PutUe(Tables.MapChroma[cache.ChromaMode]);
                break;
            case MbType.Intra16x16:
                bits.PutUe(1 + intraOffset + Tables.MapI16[cache.LumaMode] + ((mb.Cbp >> 4) << 2) + ((mb.Cbp & 15) == 0 ? 0 : 12));
                bits.PutUe(Tables.MapChroma[cache.ChromaMode]);
                break;
            case MbType.Inter16x16:
                bits.PutUe(0);
                PutMvd(ref bits, mb.Mvs[0], cache.Mvps[0]);
                break;
            case MbType.Inter16x8:
                bits.PutUe(1);
                PutMvd(ref bits, mb.Mvs[0], cache.Mvps[0]);
                PutMvd(ref bits, mb.Mvs[8], cache.Mvps[1]);
                break;
            case MbType.Inter8x16:
                bits.PutUe(2);
                PutMvd(ref bits, mb.Mvs[0], cache.Mvps[0]);
                PutMvd(ref bits, mb.Mvs[2], cache.Mvps[1]);
                break;
            case MbType.Inter8x8:
                // P_8x8ref0 and four times P_L0_8x8, the only sub type the encoder tries.
                bits.PutUe(4);
                bits.Put(4, 15);
                PutMvd(ref bits, mb.Mvs[0], cache.Mvps[0]);
                PutMvd(ref bits, mb.Mvs[2], cache.Mvps[2]);
                PutMvd(ref bits, mb.Mvs[8], cache.Mvps[8]);
                PutMvd(ref bits, mb.Mvs[10], cache.Mvps[10]);
                break;
        }
    }

    private static void PutMvd(ref BitWriter bits, Mv mv, Mv predictor)
    {
        bits.PutSe((short)(mv.X - predictor.X));
        bits.PutSe((short)(mv.Y - predictor.Y));
    }

    /// <summary>nC from the counts of the left and upper blocks, -1 where there is none.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Context(ReadOnlySpan<sbyte> counts, int i)
    {
        int left = counts[i - 1], top = counts[i - 8];
        int sum = left + top;
        if (left >= 0 && top >= 0) return (sum + 1) >> 1;
        // One of them is -1: the other one counts; none: 0.
        return sum + 1 < 0 ? 0 : sum + 1;
    }

    private static bool WriteResidual(ref BitWriter bits, MbCache cache, Mb mb)
    {
        ReadOnlySpan<sbyte> counts = cache.Counts;
        ReadOnlySpan<short> levels = cache.Levels;
        int luma = mb.Cbp & 15, chroma = mb.Cbp >> 4;
        if (mb.Type == MbType.Intra16x16)
        {
            if (!WriteBlock(ref bits, cache.LumaDc, 15, true, Context(counts, 9))) return false;
            if (luma != 0)
            {
                for (int i = 0; i < 16; i++)
                {
                    int c = Tables.Cache48[i];
                    if (!WriteBlock(ref bits, levels.Slice(i * 16, 16), 14, counts[c] > 0, Context(counts, c))) return false;
                }
            }
        }
        else
        {
            for (int i = 0; i < 16; i++)
            {
                if ((luma >> (i >> 2) & 1) == 0)
                {
                    i += 3;
                    continue;
                }
                int c = Tables.Cache48[i];
                if (!WriteBlock(ref bits, levels.Slice(i * 16, 16), 15, counts[c] > 0, Context(counts, c))) return false;
            }
        }
        if (chroma == 0) return true;
        if (!WriteBlock(ref bits, cache.ChromaDc.AsSpan(0, 4), 3, true, 17)) return false;
        if (!WriteBlock(ref bits, cache.ChromaDc.AsSpan(4, 4), 3, true, 17)) return false;
        if ((chroma & 2) == 0) return true;
        for (int i = 16; i < 24; i++)
        {
            int c = i < 20 ? Tables.Cache48[i] : Tables.Cache48[i - 4] + 24;
            if (!WriteBlock(ref bits, levels.Slice(i * 16, 16), 14, counts[c] > 0, Context(counts, c))) return false;
        }
        return true;
    }

    /// <summary>
    /// Codes of the levels -64..63 for every state: the bits, from bit 16 their number, from bit 24 the next state.
    /// States are the suffix length, plus <see cref="FirstLevel"/> for the first level after fewer than three trailing ones.
    /// </summary>
    private static readonly uint[] Levels = MakeLevels();
    private const int FirstLevel = 7, LevelStates = 9;

    private static uint[] MakeLevels()
    {
        var levels = new uint[LevelStates * 128];
        for (int i = 0; i < levels.Length; i++)
        {
            int v = (i & 127) - 64;
            // The first level is not +-1 then, and no level is 0.
            if (Math.Abs(v) > (i >> 7 >= FirstLevel ? 1 : 0)) levels[i] = CodeLevel(v, i >> 7);
        }
        return levels;
    }

    /// <summary>An entry of <see cref="Levels"/>, 0 when the profiles do not allow the level.</summary>
    private static uint CodeLevel(int v, int state)
    {
        bool first = state >= FirstLevel;
        int suffixLength = first ? state - FirstLevel : state;
        int magnitude = Math.Abs(v);
        int code = 2 * magnitude - 2 + (v < 0 ? 1 : 0);
        if (first) code -= 2;
        int prefix = code >> suffixLength;
        int suffixSize = suffixLength;
        int suffix = code - (prefix << suffixLength);
        if (suffixLength == 0 && prefix is >= 14 and < 30)
        {
            prefix = 14;
            suffix = code - 14;
            suffixSize = 4;
        }
        else if (prefix >= 15)
        {
            prefix = 15;
            suffix = code - (15 << suffixLength);
            // Not level_prefix 16 and up.
            if (suffix >> 11 != 0) return 0;
            if (suffixLength == 0) suffix -= 15;
            suffixSize = 12;
        }
        if (suffixLength == 0) suffixLength = 1;
        if (magnitude > 3 << (suffixLength - 1) && suffixLength < 6) suffixLength++;
        return (uint)(suffixLength << 24 | (prefix + 1 + suffixSize) << 16 | 1 << suffixSize | suffix);
    }

    /// <summary>residual_block_cavlc() with <paramref name="last"/> + 1 coefficients. <paramref name="nc"/> 17 is chroma DC.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool WriteBlock(ref BitWriter writer, ReadOnlySpan<short> coefs, int last, bool coded, int nc)
    {
        var bits = writer;
        int tokens = Tables.NcClass[nc] * 17 * 4 * 2;
        uint mask = coded ? Coefs.NonZero(coefs) : 0;
        if (mask == 0)
        {
            bits.Put(Tables.CoeffToken[tokens + 1], Tables.CoeffToken[tokens]);
            writer = bits;
            return true;
        }

        // From the last coefficient to the first, as the syntax wants them.
        int total = BitOperations.PopCount(mask);
        int position = 31 - BitOperations.LeadingZeroCount(mask);
        int zeros = position + 1 - total;
        // Up to three levels of +-1 at the end only need their signs.
        uint rest = mask;
        int ones;
        uint signs;
        if (Bmi2.IsSupported && coefs.Length == 16)
        {
            var c = Vector256.Create(coefs);
            uint single = Vector256.Equals(Vector256.Abs(c), Vector256<short>.One).ExtractMostSignificantBits();
            // One bit per level, the last one on top.
            uint singles = Bmi2.ParallelBitExtract(single, mask) << (32 - total);
            ones = Math.Min(BitOperations.LeadingZeroCount(~singles), 3);
            uint negative = Bmi2.ParallelBitExtract(c.ExtractMostSignificantBits(), mask);
            signs = (negative >> (total - ones)) & ((1u << ones) - 1);
            // Leaves the levels before them.
            rest = Bmi2.ParallelBitDeposit((1u << (total - ones)) - 1, mask);
        }
        else
        {
            for (ones = 0, signs = 0; rest != 0 && ones < 3; ones++)
            {
                int i = 31 - BitOperations.LeadingZeroCount(rest);
                int v = coefs[i];
                if (v != 1 && v != -1) break;
                signs = (signs << 1) | (uint)v >> 31;
                rest ^= 1u << i;
            }
        }
        int token = tokens + (total * 4 + ones) * 2;
        bits.Put(Tables.CoeffToken[token + 1] + ones, ((uint)Tables.CoeffToken[token] << ones) + signs);

        int state = ones == 3 ? 0 : total > 10 ? FirstLevel + 1 : FirstLevel;
        while (rest != 0)
        {
            int i = 31 - BitOperations.LeadingZeroCount(rest);
            rest ^= 1u << i;
            int v = coefs[i];
            uint entry;
            if ((uint)(v + 64) < 128)
            {
                entry = Levels[state * 128 + v + 64];
            }
            else
            {
                entry = CodeLevel(v, state);
                if (entry == 0) return false;
            }
            bits.Put((int)(entry >> 16) & 31, entry & 0xffff);
            state = (int)(entry >> 24);
        }

        if (total <= last)
        {
            var table = last == 3 ? Tables.TotalZerosChromaDc : Tables.TotalZeros;
            int i = (total * (last == 3 ? 4 : 16) + zeros) * 2;
            bits.Put(table[i + 1], table[i]);
        }
        while (zeros > 0)
        {
            mask ^= 1u << position;
            if (mask == 0) break;
            int next = 31 - BitOperations.LeadingZeroCount(mask);
            int run = position - next - 1;
            int i = (Math.Min(zeros, 7) * 15 + run) * 2;
            bits.Put(Tables.RunBefore[i + 1], Tables.RunBefore[i]);
            zeros -= run;
            position = next;
        }
        writer = bits;
        return true;
    }
}

/// <summary>macroblock_layer() with CABAC, end_of_slice_flag of the macroblock before included.</summary>
internal static class CabacSyntax
{
    private const int LumaDc = 0, LumaAc = 1, Luma4x4 = 2, ChromaDc = 3, ChromaAc = 4;

    private static ReadOnlySpan<byte> SignificantOffset => [0, 15, 29, 44, 47];
    private static ReadOnlySpan<byte> LevelOffset => [0, 10, 20, 30, 39];

    /// <param name="mbs">All macroblocks of the picture.</param>
    /// <param name="mbWidth">Macroblocks per row.</param>
    public static void Write(Slice slice, Mb mb, Mb[] mbs, int mbWidth)
    {
        var c = slice.Cabac;
        var cache = slice.Cache;
        // Only looked at when Mb.Neighbours says that they are in the slice.
        var left = (mb.Neighbours & Neighbour.Left) != 0 ? mbs[mb.Index - 1] : null;
        var top = (mb.Neighbours & Neighbour.Top) != 0 ? mbs[mb.Index - mbWidth] : null;
        if (mb.Index > slice.FirstMb) c.PutNotEnd();
        if (!slice.IsIntra)
        {
            int context = 11;
            if (left != null && left.Type != MbType.Skip) context++;
            if (top != null && top.Type != MbType.Skip) context++;
            c.Put(context, mb.Type == MbType.Skip ? 1 : 0);
        }
        if (mb.Type == MbType.Skip)
        {
            mb.LumaQp = slice.LastQp;
            mb.ChromaQp = Tables.ChromaQp[mb.LumaQp];
            ((Span<Mv>)mb.Mvds).Clear();
            mb.Cbp = mb.CbpDc = 0;
            mb.ChromaMode = 0;
            slice.Cabac = c;
            return;
        }
        WriteType(ref c, slice, mb, left, top);
        if (mb.IsIntra)
        {
            if (mb.Type == MbType.Intra4x4) WriteModes(ref c, cache);
            WriteChromaMode(ref c, Tables.MapChroma[cache.ChromaMode], left, top);
            ((Span<Mv>)mb.Mvds).Clear();
        }
        else
        {
            WriteMotion(ref c, cache, mb, left, top);
            mb.ChromaMode = 0;
        }
        if (mb.Type != MbType.Intra16x16) WriteCbp(ref c, mb.Cbp, left, top);

        mb.CbpDc = 0;
        mb.LumaDeltaQp = 0;
        if (mb.Cbp > 0 || mb.Type == MbType.Intra16x16)
        {
            WriteDeltaQp(ref c, slice, mb, mb.Index == slice.FirstMb ? null : mbs[mb.Index - 1]);
            slice.LastQp = mb.LumaQp;
            WriteResidual(ref c, cache, mb, left, top);
        }
        else
        {
            mb.LumaQp = slice.LastQp;
            mb.ChromaQp = Tables.ChromaQp[mb.LumaQp];
        }
        slice.Cabac = c;
    }

    private static void WriteType(ref CabacWriter c, Slice slice, Mb mb, Mb? left, Mb? top)
    {
        // Contexts of the Intra16x16 bins: luma, chroma, chroma AC, two for the mode.
        ReadOnlySpan<byte> contexts;
        if (slice.IsIntra)
        {
            int context = 3;
            if (left != null && left.Type != MbType.Intra4x4) context++;
            if (top != null && top.Type != MbType.Intra4x4) context++;
            bool is16 = mb.Type == MbType.Intra16x16;
            c.Put(context, is16 ? 1 : 0);
            if (!is16) return;
            contexts = [6, 7, 8, 9, 10];
        }
        else
        {
            switch (mb.Type)
            {
                case MbType.Inter16x16:
                    c.Put(14, 0);
                    c.Put(15, 0);
                    c.Put(16, 0);
                    return;
                case MbType.Inter16x8:
                case MbType.Inter8x16:
                    c.Put(14, 0);
                    c.Put(15, 1);
                    c.Put(17, mb.Type == MbType.Inter16x8 ? 1 : 0);
                    return;
                case MbType.Inter8x8:
                    c.Put(14, 0);
                    c.Put(15, 0);
                    c.Put(16, 1);
                    // sub_mb_type: four times P_L0_8x8.
                    for (int i = 0; i < 4; i++) c.Put(21, 1);
                    return;
                case MbType.Intra4x4:
                    c.Put(14, 1);
                    c.Put(17, 0);
                    return;
            }
            c.Put(14, 1);
            c.Put(17, 1);
            contexts = [18, 19, 19, 20, 20];
        }
        int chroma = mb.Cbp >> 4;
        int mode = Tables.MapI16[slice.Cache.LumaMode];
        c.PutNotEnd();
        c.Put(contexts[0], (mb.Cbp & 15) != 0 ? 1 : 0);
        c.Put(contexts[1], chroma != 0 ? 1 : 0);
        if (chroma != 0) c.Put(contexts[2], chroma >> 1);
        c.Put(contexts[3], mode >> 1);
        c.Put(contexts[4], mode & 1);
    }

    private static void WriteModes(ref CabacWriter c, MbCache cache)
    {
        for (int i = 0; i < 16; i++)
        {
            if (cache.ModePredicted[i])
            {
                c.Put(68, 1);
                continue;
            }
            int mode = cache.ModeRemaining[i];
            c.Put(68, 0);
            c.Put(69, mode & 1);
            c.Put(69, (mode >> 1) & 1);
            c.Put(69, mode >> 2);
        }
    }

    private static void WriteChromaMode(ref CabacWriter c, int mode, Mb? left, Mb? top)
    {
        int context = 64;
        if (left != null && Tables.MapChroma[left.ChromaMode] != 0) context++;
        if (top != null && Tables.MapChroma[top.ChromaMode] != 0) context++;
        c.Put(context, mode != 0 ? 1 : 0);
        if (mode == 0) return;
        c.Put(67, mode > 1 ? 1 : 0);
        if (mode > 1) c.Put(67, mode - 2);
    }

    private static void WriteCbp(ref CabacWriter c, int cbp, Mb? left, Mb? top)
    {
        // Set bits: the block has no coefficients. Blocks outside the slice count as coded.
        int none = ~cbp;
        int noneLeft = left != null ? ~left.Cbp : 0, noneTop = top != null ? ~top.Cbp : 0;
        c.Put(73 + ((noneLeft >> 1) & 1) + ((noneTop >> 2) & 1) * 2, cbp & 1);
        c.Put(73 + (none & 1) + ((noneTop >> 3) & 1) * 2, (cbp >> 1) & 1);
        c.Put(73 + ((noneLeft >> 3) & 1) + (none & 1) * 2, (cbp >> 2) & 1);
        c.Put(73 + ((none >> 2) & 1) + ((none >> 1) & 1) * 2, (cbp >> 3) & 1);

        int chroma = cbp >> 4;
        int leftChroma = left != null ? left.Cbp >> 4 : 0, topChroma = top != null ? top.Cbp >> 4 : 0;
        c.Put(77 + (leftChroma != 0 ? 1 : 0) + (topChroma != 0 ? 2 : 0), chroma != 0 ? 1 : 0);
        if (chroma != 0) c.Put(81 + (leftChroma >> 1) + (topChroma >> 1) * 2, chroma >> 1);
    }

    private static void WriteDeltaQp(ref CabacWriter c, Slice slice, Mb mb, Mb? previous)
    {
        int context = 60;
        if (previous == null)
        {
            mb.LumaDeltaQp = mb.LumaQp - slice.LastQp;
        }
        else
        {
            mb.LumaDeltaQp = mb.LumaQp - previous.LumaQp;
            if (previous.Type != MbType.Skip && (previous.Type == MbType.Intra16x16 || previous.Cbp != 0) && previous.LumaDeltaQp != 0) context++;
        }
        int delta = mb.LumaDeltaQp;
        int value = delta > 0 ? 2 * delta - 1 : -2 * delta;
        c.Put(context, value != 0 ? 1 : 0);
        if (value == 0) return;
        c.Put(62, value > 1 ? 1 : 0);
        if (value == 1) return;
        for (int i = 2; i < value; i++) c.Put(63, 1);
        c.Put(63, 0);
    }

    private static void WriteMotion(ref CabacWriter c, MbCache cache, Mb mb, Mb? left, Mb? top)
    {
        Span<Mv> mvds = mb.Mvds;
        switch (mb.Type)
        {
            case MbType.Inter16x16:
                mvds.Fill(WriteMvd(ref c, mb, left, top, cache.Mvps[0], 0));
                break;
            case MbType.Inter16x8:
                mvds[..8].Fill(WriteMvd(ref c, mb, left, top, cache.Mvps[0], 0));
                mvds[8..].Fill(WriteMvd(ref c, mb, left, top, cache.Mvps[1], 8));
                break;
            case MbType.Inter8x16:
                for (int part = 0; part < 2; part++)
                {
                    var mvd = WriteMvd(ref c, mb, left, top, cache.Mvps[part], part * 2);
                    for (int i = part * 2; i < 16; i += 4) mvds[i] = mvds[i + 1] = mvd;
                }
                break;
            default:
                for (int part = 0; part < 4; part++)
                {
                    int i = (part & 1) * 2 + (part >> 1) * 8;
                    var mvd = WriteMvd(ref c, mb, left, top, cache.Mvps[i], i);
                    mvds[i] = mvds[i + 1] = mvds[i + 4] = mvds[i + 5] = mvd;
                }
                break;
        }
    }

    private static Mv WriteMvd(ref CabacWriter c, Mb mb, Mb? left, Mb? top, Mv predictor, int block)
    {
        var mvd = mb.Mvs[block] - predictor;
        Mv above = default, before = default;
        if (block >= 4) above = mb.Mvds[block - 4];
        else if (top != null) above = top.Mvds[block + 12];
        if ((block & 3) != 0) before = mb.Mvds[block - 1];
        else if (left != null) before = left.Mvds[block + 3];
        WriteMvd(ref c, mvd.X, 40, Math.Abs(before.X) + Math.Abs(above.X));
        WriteMvd(ref c, mvd.Y, 47, Math.Abs(before.Y) + Math.Abs(above.Y));
        return mvd;
    }

    private static void WriteMvd(ref CabacWriter c, int value, int context, int neighbours)
    {
        int magnitude = Math.Abs(value);
        c.Put(context + (neighbours > 32 ? 2 : neighbours > 2 ? 1 : 0), magnitude != 0 ? 1 : 0);
        if (magnitude == 0) return;
        int prefix = Math.Min(magnitude, 9);
        int increment = 3;
        for (int i = 1; i < prefix; i++)
        {
            c.Put(context + increment, 1);
            if (increment < 6) increment++;
        }
        if (prefix < 9) c.Put(context + increment, 0);
        else c.PutBypassUe(3, magnitude - 9);
        c.PutBypass(value < 0 ? 1 : 0);
    }

    private static void WriteResidual(ref CabacWriter c, MbCache cache, Mb mb, Mb? left, Mb? top)
    {
        ReadOnlySpan<sbyte> counts = cache.Counts;
        ReadOnlySpan<short> levels = cache.Levels;
        bool intra = mb.IsIntra;
        int luma = mb.Cbp & 15, chroma = mb.Cbp >> 4;
        if (mb.Type == MbType.Intra16x16)
        {
            uint mask = Coefs.NonZero(cache.LumaDc);
            c.Put(85 + DcContext(left, top, 0, intra), mask != 0 ? 1 : 0);
            if (mask != 0)
            {
                WriteBlock(ref c, LumaDc, cache.LumaDc, mask, 15);
                mb.CbpDc |= 1;
            }
            if (luma != 0)
            {
                for (int i = 0; i < 16; i++) WriteCounted(ref c, LumaAc, levels.Slice(i * 16, 16), counts, Tables.Cache48[i], intra, 14);
            }
        }
        else
        {
            for (int i = 0; i < 16; i++)
            {
                if ((luma >> (i >> 2) & 1) != 0) WriteCounted(ref c, Luma4x4, levels.Slice(i * 16, 16), counts, Tables.Cache48[i], intra, 15);
                else i += 3;
            }
        }
        if (chroma == 0) return;
        for (int plane = 0; plane < 2; plane++)
        {
            var dc = cache.ChromaDc.AsSpan(plane * 4, 4);
            uint mask = Coefs.NonZero(dc);
            c.Put(85 + 12 + DcContext(left, top, plane + 1, intra), mask != 0 ? 1 : 0);
            if (mask == 0) continue;
            WriteBlock(ref c, ChromaDc, dc, mask, 3);
            mb.CbpDc |= 2 << plane;
        }
        if ((chroma & 2) == 0) return;
        for (int i = 16; i < 24; i++)
        {
            int at = i < 20 ? Tables.Cache48[i] : Tables.Cache48[i - 4] + 24;
            WriteCounted(ref c, ChromaAc, levels.Slice(i * 16, 16), counts, at, intra, 14);
        }
    }

    /// <summary>Context increment of coded_block_flag for DC blocks; blocks outside the slice count as coded in intra macroblocks.</summary>
    private static int DcContext(Mb? left, Mb? top, int bit, bool intra)
    {
        int a = left == null ? intra ? 1 : 0 : (left.CbpDc >> bit) & 1;
        int b = top == null ? intra ? 1 : 0 : (top.CbpDc >> bit) & 1;
        return a + 2 * b;
    }

    private static void WriteCounted(ref CabacWriter c, int category, ReadOnlySpan<short> levels, ReadOnlySpan<sbyte> counts, int at, bool intra, int last)
    {
        int left = counts[at - 1], top = counts[at - 8];
        int context = 85 + category * 4;
        if (left > 0 || (left == -1 && intra)) context++;
        if (top > 0 || (top == -1 && intra)) context += 2;
        uint mask = counts[at] != 0 ? Coefs.NonZero(levels) : 0;
        c.Put(context, mask != 0 ? 1 : 0);
        if (mask != 0) WriteBlock(ref c, category, levels, mask, last);
    }

    /// <summary>Significance map and levels of residual_block_cabac().</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WriteBlock(ref CabacWriter writer, int category, ReadOnlySpan<short> levels, uint mask, int last)
    {
        var c = writer;
        int significant = 105 + SignificantOffset[category], lastContext = 166 + SignificantOffset[category];
        int end = 31 - BitOperations.LeadingZeroCount(mask);
        for (int i = 0; i < last; i++)
        {
            int bit = (int)(mask >> i) & 1;
            c.Put(significant + i, bit);
            if (bit == 0) continue;
            c.Put(lastContext + i, i == end ? 1 : 0);
            if (i == end) break;
        }

        int first = 227 + LevelOffset[category];
        int ones = first + 1, large = first + 5;
        int maxLarge = first + 9 - (category == ChromaDc ? 1 : 0);
        while (mask != 0)
        {
            int i = 31 - BitOperations.LeadingZeroCount(mask);
            mask ^= 1u << i;
            int v = levels[i & 15];
            int magnitude = Math.Abs(v);
            if (magnitude == 1)
            {
                c.Put(ones, 0);
                // Once a larger level was seen the context stays at the first one.
                if (large == first + 5 && ones < first + 4) ones++;
            }
            else
            {
                c.Put(ones, 1);
                ones = first;
                for (int k = 2; k < Math.Min(magnitude, 15); k++) c.Put(large, 1);
                if (magnitude < 15) c.Put(large, 0);
                else c.PutBypassUe(0, magnitude - 15);
                if (large < maxLarge) large++;
            }
            c.PutBypass((int)((uint)v >> 31));
        }
        writer = c;
    }
}
