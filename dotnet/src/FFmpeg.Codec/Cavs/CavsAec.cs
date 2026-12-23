// Port of libavcodec/cavs_aec.h, libavcodec/cavs_aec.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using FFmpeg.Codec.CPort;
using FFmpeg.Util;
using static FFmpeg.Codec.CPort.Lib;
using static FFmpeg.Codec.CPort.MpvConst;

namespace FFmpeg.Codec.Cavs;

internal static partial class Cavs
{
    /// <summary>Table 51 start index + ctxIdxInc, or AVERROR_INVALIDDATA/AVERROR_BUG.</summary>
    internal static int CavsAecCtxIdx(int start, int span, int inc)
    {
        if (span <= 0 || start < 0 || start > CAVS_AEC_NUM_CTX - span)
            return ErrBug;
        if ((uint)inc >= (uint)span)
            return ErrInvalidData;

        return start + inc;
    }

    /// <summary>Adapt one context model after a bin has been decoded, 8.4.4.3.5.</summary>
    internal static void CavsAecUpdateCtx(HPtr<CavsAecModel> m, int bin)
    {
        // cwr is 3..5, the leading entries only pad the table so it indexes
        int cwr = CavsAecUpdateCtxCwrTab[m.V.Cycno];

        if (bin != m.V.Mps)
            m.V.Cycno = (byte)Min(m.V.Cycno + 1, 3);
        else if (m.V.Cycno == 0)
            m.V.Cycno = 1;

        if (bin == m.V.Mps)
            m.V.LgPmps -= (ushort)((m.V.LgPmps >> cwr) + (m.V.LgPmps >> cwr + 2));
        else
        {
            m.V.LgPmps += (ushort)CavsAecUpdateCtxLpsIncTab[cwr];
            if (m.V.LgPmps > CAVS_AEC_LGPMPS_MAX)
            {
                m.V.LgPmps = (ushort)(CAVS_AEC_LGPMPS_REFLECT - m.V.LgPmps);
                m.V.Mps ^= 1;
            }
        }
    }

    /// <summary>Decode one bin (8.4.4.3.2); the caller supplies predMps and lgPmps.</summary>
    internal static int CavsAecDecodeBin(CavsAec aec, int predMps, int lgPmps)
    {
        BitCtx gb = aec.Gb;
        int lpsRange = lgPmps >> 2;
        int rs2 = 0, rt2 = 0;
        bool sFlag = false;
        int bin = 0;

        if (aec.Rt1 >= lpsRange)
        {
            rs2 = aec.Rs1;
            rt2 = aec.Rt1 - lpsRange;
            sFlag = false;
        }
        else
        {
            rs2 = aec.Rs1 + 1;
            rt2 = 256 + aec.Rt1 - lpsRange;
            sFlag = true;
        }

        if (rs2 > aec.Vs || (rs2 == aec.Vs && aec.Vt >= rt2))
        {
            int tRlps = sFlag ? aec.Rt1 + lpsRange : lpsRange;

            bin = predMps == 0 ? 1 : 0;
            if (rs2 == aec.Vs)
                aec.Vt -= rt2;
            else
                aec.Vt = (int)(256u + ((uint)aec.Vt * 2 + (uint)GetBits1(gb)) - (uint)rt2);
            while (tRlps < 256)
            {
                tRlps = tRlps << 1;
                aec.Vt = (int)((uint)aec.Vt * 2 + (uint)GetBits1(gb));
            }
            aec.Rt1 = tRlps & 255;
        }
        else
        {
            bin = predMps;
            aec.Rs1 = rs2;
            aec.Rt1 = rt2;
        }

        if (bin != predMps)
        {
            aec.Rs1 = 0;
            aec.Vs = 0;
            // the loop ends with the buffer, so truncated input terminates
            while (aec.Vt < 256 && GetBitsLeft(gb) > 0)
            {
                aec.Vs++;
                aec.Vt = (int)((uint)aec.Vt * 2 + (uint)GetBits1(gb));
            }
            aec.Vt &= 255;
        }

        return bin;
    }

    /// <summary>Decode a bin with one context model (8.4.4.3.2).</summary>
    internal static int CavsAecDecodeDecision(CavsAec aec, int ctxIdx)
    {
        HPtr<CavsAecModel> m = default;
        int bin = 0;

        m = aec.Ctx.H(ctxIdx);
        bin = CavsAecDecodeBin(aec, m.V.Mps, m.V.LgPmps);
        CavsAecUpdateCtx(m, bin);

        return bin;
    }

    /// <summary>Decode a bin with two weighted context models (8.4.4.3.2).</summary>
    internal static int CavsAecDecodeDecisionW(CavsAec aec, int ctxIdx, int ctxIdxW)
    {
        HPtr<CavsAecModel> m1 = default, m2 = default;
        int predMps = 0, lgPmps = 0, bin = 0;

        m1 = aec.Ctx.H(ctxIdx);
        m2 = aec.Ctx.H(ctxIdxW);

        if (m1.V.Mps == m2.V.Mps)
        {
            predMps = m1.V.Mps;
            lgPmps = (m1.V.LgPmps + m2.V.LgPmps) / 2;
        }
        else if (m1.V.LgPmps < m2.V.LgPmps)
        {
            predMps = m1.V.Mps;
            lgPmps = CAVS_AEC_LGPMPS_MAX - (m2.V.LgPmps - m1.V.LgPmps >> 1);
        }
        else
        {
            predMps = m2.V.Mps;
            lgPmps = CAVS_AEC_LGPMPS_MAX - (m1.V.LgPmps - m2.V.LgPmps >> 1);
        }

        bin = CavsAecDecodeBin(aec, predMps, lgPmps);
        CavsAecUpdateCtx(m1, bin);
        CavsAecUpdateCtx(m2, bin);

        return bin;
    }

    /// <summary>Decode a bypass bin, fixed lgPmps (8.4.4.3.3).</summary>
    internal static int CavsAecDecodeBypass(CavsAec aec)
    {
        return CavsAecDecodeBin(aec, 0, CAVS_AEC_LGPMPS_BYPASS);
    }

    /// <summary>Decode aec_mb_stuffing_bit, fixed lgPmps (8.4.4.3.4).</summary>
    internal static int CavsAecDecodeStuffingBit(CavsAec aec)
    {
        return CavsAecDecodeBin(aec, 0, CAVS_AEC_LGPMPS_STUFF);
    }

    internal static void CavsAecInit(CavsAec aec, BitCtx gb)
    {
        for (int i = 0; i < CAVS_AEC_NUM_CTX; i++)
        {
            aec.Ctx[i].Mps = 0;
            aec.Ctx[i].Cycno = 0;
            aec.Ctx[i].LgPmps = CAVS_AEC_LGPMPS_INIT;
        }

        aec.Gb = gb;
        aec.Rs1 = 0;
        aec.Rt1 = CAVS_AEC_RT1_INIT;
        aec.Vs = 0;
        aec.Vt = (int)GetBits(gb, 9);
        while ((aec.Vt >> 8 & 1) == 0 && GetBitsLeft(gb) > 0)
        {
            aec.Vt = (int)((uint)aec.Vt * 2 + (uint)GetBits1(gb));
            aec.Vs++;
        }
        aec.Vt &= 255;
    }
}
