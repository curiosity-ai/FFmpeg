// Port of the residual decoding of libavcodec/cavsdec.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.CPort;
using SharpFF.Codec.Dsp;
using static SharpFF.Codec.CPort.Lib;
using static SharpFF.Codec.CPort.MpvConst;

namespace SharpFF.Codec.Cavs;

internal static partial class Cavs
{
    /// <summary>Size of a 2D VLC table (dec_2dvlc): 59 x (level, run, step to the next table), 27 x level_add, golomb order, inc limit, max run.</summary>
    private const int VlcTableSize = 207;

    /// <summary>Decodes the coefficients of an 8x8 block and adds its residual to the picture.</summary>
    internal static int DecodeResidualBlock(CavsCtx h, BitCtx gb, HPtr<sbyte> r, int escGolombOrder, int qp, HPtr<byte> dst, int stride)
    {
        ReadOnlySpan<sbyte> tables = r.Rest(), t = tables[..VlcTableSize];
        short[] levels = h.LevelBuf;
        byte[] runs = h.RunBuf;
        // the position stays in a register; gb gets it for the rare long codes and at the end
        int i = 0, index = gb.Index, last = gb.SizeInBits - 64;
        for (; i < levels.Length && i < runs.Length; i++)
        {
            int code, level, run, order = t[204], z = 64;
            ulong c = 0;
            if (index <= last)
            {
                c = gb.Cache64(index);
                z = BitOperations.LeadingZeroCount(c);
            }
            if (z <= 12)
            {
                // get_ue_code, 9.2.3: an Exp-Golomb code of order 0 to 3 in at most 28 bits
                int n = 2 * z + 1 + order;
                index += n;
                code = (int)(c >> (64 - n)) - (1 << order);
            }
            else
            {
                gb.Index = index;
                code = GetUeCode(gb, order);
                index = gb.Index;
            }
            if ((uint)code < ESCAPE_CODE)
            {
                int e = code * 3;
                level = t[e];
                if (level == 0) break; // end of block
                run = t[e + 1];
                int step = t[e + 2];
                if (step != 0)
                {
                    tables = tables[(VlcTableSize * step)..];
                    t = tables[..VlcTableSize];
                }
            }
            else
            {
                run = (int)((uint)code - (uint)ESCAPE_CODE >> 1) + 1;
                if ((uint)run > 64) return ErrInvalidData;
                gb.Index = index;
                int esc = GetUeCode(gb, escGolombOrder);
                index = gb.Index;
                if ((uint)esc > 32767) return ErrInvalidData;
                level = esc + (run > t[206] ? 1 : t[177 + run]);
                while (t[205] >= 0 && level > t[205])
                {
                    tables = tables[VlcTableSize..];
                    t = tables[..VlcTableSize];
                }
                int mask = -(code & 1);
                level = (level ^ mask) - mask;
            }
            levels[i] = (short)level;
            runs[i] = (byte)run;
        }
        gb.Index = index;
        return AddResidual(h, i, qp, dst, stride);
    }

    /// <summary>Inverse scan and dequantization of n level/run pairs (last coefficient first), inverse transform.</summary>
    private static int AddResidual(CavsCtx h, int n, int qp, HPtr<byte> dst, int stride)
    {
        Span<short> block = h.Block;
        int mul = DequantMul[qp], shift = DequantShift[qp], ret = 0;
        long size;
        if (h.WeightingQuant != 0) size = DequantWeighted(h, block, n, mul, shift);
        else
        {
            size = 0;
            int round = 1 << (shift - 1), pos = -1;
            ReadOnlySpan<byte> scan = h.Scantable.Span(64);
            ReadOnlySpan<short> levels = h.LevelBuf.AsSpan(0, n);
            ReadOnlySpan<byte> runs = h.RunBuf.AsSpan(0, n);
            for (int i = levels.Length - 1; i >= 0 && (uint)i < (uint)runs.Length; i--)
            {
                pos += runs[i];
                if ((uint)pos >= (uint)scan.Length) { size = -1; break; }
                int v = (short)(levels[i] * mul + round >> shift);
                block[scan[pos] & 63] = (short)v;
                size += Math.Abs(v);
            }
        }
        if (size < 0) ret = ErrInvalidData;
        else CavsDsp.CavsIdct8Add(dst, block, stride, size);
        // the dequantization can write before it fails, so always clear the block
        Simd.ClearBlock(block);
        return ret;
    }

    /// <summary>With WeightingQuantMatrix8x8 (9.6.2); level * weight * mul exceeds 32 bits even for conformant coefficients.</summary>
    private static long DequantWeighted(CavsCtx h, Span<short> block, int n, int mul, int shift)
    {
        long size = 0;
        int round = 1 << (shift - 1), pos = -1;
        var scan = h.Scantable;
        while (--n >= 0)
        {
            pos += h.RunBuf[n];
            if (pos > 63) return -1;
            int k = scan[pos];
            long c = h.LevelBuf[n] * h.WqMatrix[k] >> 3;
            int v = (short)((c * mul >> 4) + round >> shift);
            block[k] = (short)v;
            size += Math.Abs(v);
        }
        return size;
    }

    /// <summary>decode_residual_block_aec, 8.4.4.2 and 9.5.3.</summary>
    internal static int DecodeResidualBlockAec(CavsCtx h, int chroma, int qp, HPtr<byte> dst, int stride)
    {
        CavsAec aec = h.Aec;
        BitCtx gb = h.Gb;
        short[] levels = h.LevelBuf;
        byte[] runs = h.RunBuf;
        int start = h.PicStructure != 0
            ? chroma != 0 ? AEC_COEFF_FRAME_CHROMA : AEC_COEFF_FRAME_LUMA
            : chroma != 0 ? AEC_COEFF_FIELD_CHROMA : AEC_COEFF_FIELD_LUMA;
        int lmax = 0, pos = 0, i = 0;
        for (; i < levels.Length && i < runs.Length; i++)
        {
            if (GetBitsLeft(gb) <= 0) return ErrInvalidData;
            int pri = lmax > 4 ? 4 : lmax > 2 ? 3 : lmax, ctx = start + pri * 3 - (pri != 0 ? 1 : 0), run = 1, level;
            // coeffLevel, table 44 unary; secIdx as in IEEE 1857-2023 table 36, whose lMax == 0 column has no secIdx 2
            if (lmax == 0)
            {
                level = 1; // clause 9.5.2 a)
                while (aec.Decision(ctx + (level > 1 ? 1 : 0)) == 0)
                    if (++level > CAVS_MAX_ABS_LEVEL) return ErrInvalidData;
            }
            else
            {
                if (aec.DecisionW(ctx, start + 14 + (pos >> 1)) != 0) break; // end of block
                level = 1;
                while (aec.Decision(ctx + (level > 1 ? 2 : 1)) == 0)
                    if (++level > CAVS_MAX_ABS_LEVEL) return ErrInvalidData;
            }
            int value = aec.Bypass() != 0 ? -level : level;
            if (value >= CAVS_MAX_ABS_LEVEL) return ErrInvalidData;
            levels[i] = (short)value;

            ctx = start + AEC_COEFF_RUN + pri * 4 + (level > 1 ? 2 : 0);
            while (aec.Decision(ctx + (run > 1 ? 1 : 0)) == 0)
                if (++run > 65) return ErrInvalidData;
            runs[i] = (byte)run; // scan positions consumed, 9.5.3 b)

            // lMax is updated with this coefficient before the next pair
            lmax = Math.Max(lmax, level);
            pos = Math.Min(pos + run, 63);
        }
        return AddResidual(h, i, qp, dst, stride);
    }
}
