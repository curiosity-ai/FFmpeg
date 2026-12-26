// Port of libavcodec/cavs_aec.h, libavcodec/cavs_aec.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.CPort;
using static SharpFF.Codec.CPort.Lib;

namespace SharpFF.Codec.Cavs;

/// <summary>The arithmetic decoder of the advanced entropy coding (8.4.4.3).</summary>
internal sealed class CavsAec
{
    // a context model: bits 0 to 9 lgPmps, bit 10 the most probable symbol, bits 12 and 13 the cycle number
    private const int MpsBit = 10, CycleShift = 12, LgMask = 1023;

    public BitCtx Gb = null!;
    private int _rs1, _rt1, _vs, _vt;
    private readonly ushort[] _ctx = new ushort[Cavs.CAVS_AEC_NUM_CTX];

    public void Init(BitCtx gb)
    {
        _ctx.AsSpan().Fill(Cavs.CAVS_AEC_LGPMPS_INIT);
        Gb = gb;
        _rs1 = 0;
        _rt1 = Cavs.CAVS_AEC_RT1_INIT;
        _vs = 0;
        _vt = (int)GetBits(gb, 9);
        while ((_vt >> 8 & 1) == 0 && GetBitsLeft(gb) > 0)
        {
            _vt = _vt * 2 + GetBits1(gb);
            _vs++;
        }
        _vt &= 255;
    }

    /// <summary>A context model after a bin has been decoded, 8.4.4.3.5.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort Update(int m, int bin)
    {
        int lg = m & LgMask, mps = m >> MpsBit & 1, cycle = m >> CycleShift, cwr = cycle <= 1 ? 3 : cycle + 2;
        if (bin == mps)
        {
            lg -= (lg >> cwr) + (lg >> cwr + 2);
            cycle = Math.Max(cycle, 1);
        }
        else
        {
            lg += cwr == 3 ? 197 : cwr == 4 ? 95 : 46;
            if (lg > Cavs.CAVS_AEC_LGPMPS_MAX)
            {
                lg = Cavs.CAVS_AEC_LGPMPS_REFLECT - lg;
                mps ^= 1;
            }
            cycle = Math.Min(cycle + 1, 3);
        }
        return (ushort)(lg | mps << MpsBit | cycle << CycleShift);
    }

    /// <summary>A bin with one context model (8.4.4.3.2).</summary>
    public int Decision(int ctx)
    {
        var models = _ctx;
        if ((uint)ctx >= (uint)models.Length) ThrowContext();
        int m = models[ctx], bin = Bin(m >> MpsBit & 1, m & LgMask);
        models[ctx] = Update(m, bin);
        return bin;
    }

    /// <summary>A bin with two weighted context models (8.4.4.3.2).</summary>
    public int DecisionW(int ctx, int ctxW)
    {
        int m = _ctx[ctx], w = _ctx[ctxW], lg = m & LgMask, lgW = w & LgMask, mps = m >> MpsBit & 1, mpsW = w >> MpsBit & 1;
        int p = mps == mpsW ? lg + lgW >> 1 : Cavs.CAVS_AEC_LGPMPS_MAX - (Math.Abs(lgW - lg) >> 1);
        int bin = Bin(mps == mpsW || lg < lgW ? mps : mpsW, p);
        _ctx[ctx] = Update(m, bin);
        _ctx[ctxW] = Update(_ctx[ctxW], bin);
        return bin;
    }

    /// <summary>A bypass bin, fixed lgPmps (8.4.4.3.3).</summary>
    public int Bypass() => Bin(0, Cavs.CAVS_AEC_LGPMPS_BYPASS);

    /// <summary>aec_mb_stuffing_bit, fixed lgPmps (8.4.4.3.4).</summary>
    public int StuffingBit() => Bin(0, Cavs.CAVS_AEC_LGPMPS_STUFF);

    private static void ThrowContext() => throw new IndexOutOfRangeException();

    /// <summary>Decodes one bin (8.4.4.3.2).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Bin(int mps, int lgPmps)
    {
        int lps = lgPmps >> 2, borrow = _rt1 < lps ? 1 : 0, rs2 = _rs1 + borrow, rt2 = _rt1 - lps + (borrow << 8);
        if (rs2 < _vs || (rs2 == _vs && _vt < rt2))
        {
            _rs1 = rs2;
            _rt1 = rt2;
            return mps;
        }
        LeastProbable(lps + (borrow != 0 ? _rt1 : 0), rs2, rt2);
        return mps ^ 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void LeastProbable(int range, int rs2, int rt2)
    {
        BitCtx gb = Gb;
        int vt = _vt, vs = 0, n = BitOperations.LeadingZeroCount((uint)range) - 23, index = gb.Index;
        if (index <= gb.SizeInBits - 64)
        {
            // up to 1 + 8 + 48 bits are used
            ulong c = gb.Cache64(index);
            if (rs2 == _vs) vt -= rt2;
            else
            {
                vt = 256 + vt * 2 + (int)(c >> 63) - rt2;
                c <<= 1;
                index++;
            }
            if (n > 0)
            {
                range <<= n;
                vt = vt << n | (int)(c >> (64 - n));
                c <<= n;
                index += n;
            }
            while ((uint)vt < 256 && vs < 48)
            {
                vt = vt * 2 + (int)(c >> 63);
                c <<= 1;
                index++;
                vs++;
            }
            gb.Index = index;
        }
        else
        {
            vt = rs2 == _vs ? vt - rt2 : 256 + vt * 2 + GetBits1(gb) - rt2;
            for (; range < 256; range <<= 1) vt = vt * 2 + GetBits1(gb);
        }
        // the loop ends with the buffer, so truncated input terminates
        while (vt < 256 && GetBitsLeft(gb) > 0)
        {
            vs++;
            vt = vt * 2 + GetBits1(gb);
        }
        _rt1 = range & 255;
        _rs1 = 0;
        _vs = vs;
        _vt = vt & 255;
    }
}
