// Port of libavcodec/vp9prob.c (LGPL-2.1-or-later).
namespace SharpFF.Codec.Vpx;

internal sealed partial class Vp9Decoder
{
    private static void Adapt(ref byte p, uint ct0, uint ct1, int maxCount, int factor)
    {
        uint ct = ct0 + ct1;
        if (ct == 0) return;
        factor = factor * (int)Math.Min(ct, (uint)maxCount) / maxCount;
        int p2 = Math.Clamp((int)((((long)ct0 << 8) + (ct >> 1)) / ct), 1, 255);
        p = (byte)(p + ((p2 - p) * factor + 128 >> 8));
    }

    private static void Adapt(ref byte p, uint ct0, uint ct1) => Adapt(ref p, ct0, ct1, 20, 128);

    /// <summary>A chain of decisions: each value against all the following ones.</summary>
    private static void AdaptChain(Span<byte> p, ReadOnlySpan<uint> c)
    {
        uint sum = 0;
        foreach (uint v in c) sum += v;
        for (int i = 0; i < p.Length; i++)
        {
            sum -= c[i];
            Adapt(ref p[i], c[i], sum);
        }
    }

    private void AdaptPairs(byte[] p, int pos, int count, int n)
    {
        for (int i = 0; i < n; i++) Adapt(ref p[pos + i], _counts[count + 2 * i], _counts[count + 2 * i + 1]);
    }

    /// <summary>ff_vp9_adapt_probs.</summary>
    private void AdaptProbs()
    {
        var h = _h;
        var p = _ctxProb[h.FrameCtxId];
        var coef = _ctxCoef[h.FrameCtxId].AsSpan();
        var cnt = _counts.AsSpan();
        int uf = _intraFrame || !h.LastKeyframe ? 112 : 128;
        for (int i = 0; i < 4 * 144; i++)
        {
            if (i % 36 is >= 3 and < 6) continue;
            var pp = coef.Slice(i * 3, 3);
            var e = cnt.Slice(Vp9Tables.CEob + i * 2, 2);
            var c = cnt.Slice(Vp9Tables.CCoef + i * 3, 3);
            Adapt(ref pp[0], e[0], e[1], 24, uf);
            Adapt(ref pp[1], c[0], c[1] + c[2], 24, uf);
            Adapt(ref pp[2], c[1], c[2], 24, uf);
        }
        if (_intraFrame)
        {
            // Tx32p, Tx16p, Tx8p and Skip are adjacent
            _prob.AsSpan(Vp9Tables.Tx32p, Vp9Tables.Skip + 3 - Vp9Tables.Tx32p).CopyTo(p.AsSpan(Vp9Tables.Tx32p));
            return;
        }
        AdaptPairs(p, Vp9Tables.Skip, Vp9Tables.CSkip, 3);
        AdaptPairs(p, Vp9Tables.Intra, Vp9Tables.CIntra, 4);
        if (h.CompPredMode == PredSwitchable) AdaptPairs(p, Vp9Tables.Comp, Vp9Tables.CComp, 5);
        if (h.CompPredMode != PredSingleRef) AdaptPairs(p, Vp9Tables.CompRef, Vp9Tables.CCompRef, 5);
        if (h.CompPredMode != PredCompRef) AdaptPairs(p, Vp9Tables.SingleRef, Vp9Tables.CSingleRef, 10);
        for (int i = 0; i < 16; i++) AdaptChain(p.AsSpan(Vp9Tables.Partition + 3 * i, 3), cnt.Slice(Vp9Tables.CPartition + 4 * i, 4));
        if (h.TxfmMode == TxSwitchable)
            for (int i = 0; i < 2; i++)
            {
                AdaptChain(p.AsSpan(Vp9Tables.Tx8p + i, 1), cnt.Slice(Vp9Tables.CTx8p + 2 * i, 2));
                AdaptChain(p.AsSpan(Vp9Tables.Tx16p + 2 * i, 2), cnt.Slice(Vp9Tables.CTx16p + 3 * i, 3));
                AdaptChain(p.AsSpan(Vp9Tables.Tx32p + 3 * i, 3), cnt.Slice(Vp9Tables.CTx32p + 4 * i, 4));
            }
        if (h.FilterMode == FilterSwitchable)
            for (int i = 0; i < 4; i++) AdaptChain(p.AsSpan(Vp9Tables.Filter + 2 * i, 2), cnt.Slice(Vp9Tables.CFilter + 3 * i, 3));
        for (int i = 0; i < 7; i++)
        {
            var c = cnt.Slice(Vp9Tables.CMvMode + 4 * i, 4);
            var pp = p.AsSpan(Vp9Tables.MvMode + 3 * i, 3);
            Adapt(ref pp[0], c[2], c[1] + c[0] + c[3]);
            Adapt(ref pp[1], c[0], c[1] + c[3]);
            Adapt(ref pp[2], c[1], c[3]);
        }
        AdaptChain(p.AsSpan(Vp9Tables.MvJoint, 3), cnt.Slice(Vp9Tables.CMvJoint, 4));
        for (int i = 0; i < 2; i++)
        {
            int o = i * Vp9Tables.MvCompSize, co = i * Vp9Tables.CMvCompSize;
            AdaptPairs(p, Vp9Tables.MvSign + o, Vp9Tables.CMvSign + co, 1);
            var pp = p.AsSpan(Vp9Tables.MvClasses + o, 10);
            var c = cnt.Slice(Vp9Tables.CMvClasses + co, 11);
            uint sum = 0;
            for (int j = 1; j < 11; j++) sum += c[j];
            Adapt(ref pp[0], c[0], sum);
            sum -= c[1];
            Adapt(ref pp[1], c[1], sum);
            sum -= c[2] + c[3];
            Adapt(ref pp[2], c[2] + c[3], sum);
            Adapt(ref pp[3], c[2], c[3]);
            sum -= c[4] + c[5];
            Adapt(ref pp[4], c[4] + c[5], sum);
            Adapt(ref pp[5], c[4], c[5]);
            sum -= c[6];
            Adapt(ref pp[6], c[6], sum);
            Adapt(ref pp[7], c[7] + c[8], c[9] + c[10]);
            Adapt(ref pp[8], c[7], c[8]);
            Adapt(ref pp[9], c[9], c[10]);
            AdaptPairs(p, Vp9Tables.MvClass0 + o, Vp9Tables.CMvClass0 + co, 1);
            AdaptPairs(p, Vp9Tables.MvBits + o, Vp9Tables.CMvBits + co, 10);
            for (int j = 0; j < 2; j++)
                AdaptChain(p.AsSpan(Vp9Tables.MvClass0Fp + o + 3 * j, 3), cnt.Slice(Vp9Tables.CMvClass0Fp + co + 4 * j, 4));
            AdaptChain(p.AsSpan(Vp9Tables.MvFp + o, 3), cnt.Slice(Vp9Tables.CMvFp + co, 4));
            if (!h.HighPrecisionMvs) continue;
            AdaptPairs(p, Vp9Tables.MvClass0Hp + o, Vp9Tables.CMvClass0Hp + co, 1);
            AdaptPairs(p, Vp9Tables.MvHp + o, Vp9Tables.CMvHp + co, 1);
        }
        for (int i = 0; i < 4; i++) AdaptIntraModes(p.AsSpan(Vp9Tables.YMode + 9 * i, 9), cnt.Slice(Vp9Tables.CYMode + 10 * i, 10));
        for (int i = 0; i < 10; i++) AdaptIntraModes(p.AsSpan(Vp9Tables.UvMode + 9 * i, 9), cnt.Slice(Vp9Tables.CUvMode + 10 * i, 10));
    }

    private static void AdaptIntraModes(Span<byte> p, ReadOnlySpan<uint> c)
    {
        uint sum = c[0] + c[1] + c[3] + c[4] + c[5] + c[6] + c[7] + c[8] + c[9];
        Adapt(ref p[0], c[Vp9Intra.Dc], sum);
        sum -= c[Vp9Intra.Tm];
        Adapt(ref p[1], c[Vp9Intra.Tm], sum);
        sum -= c[Vp9Intra.Vert];
        Adapt(ref p[2], c[Vp9Intra.Vert], sum);
        uint s2 = c[Vp9Intra.Hor] + c[Vp9Intra.DiagDownRight] + c[Vp9Intra.VertRight];
        sum -= s2;
        Adapt(ref p[3], s2, sum);
        Adapt(ref p[4], c[Vp9Intra.Hor], s2 - c[Vp9Intra.Hor]);
        Adapt(ref p[5], c[Vp9Intra.DiagDownRight], c[Vp9Intra.VertRight]);
        sum -= c[Vp9Intra.DiagDownLeft];
        Adapt(ref p[6], c[Vp9Intra.DiagDownLeft], sum);
        sum -= c[Vp9Intra.VertLeft];
        Adapt(ref p[7], c[Vp9Intra.VertLeft], sum);
        Adapt(ref p[8], c[Vp9Intra.HorDown], c[Vp9Intra.HorUp]);
    }
}
