// Port of libavcodec/vp8.c: coefficient decoding (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.Vpx;

internal sealed partial class Vp8Decoder
{
    /// <summary>16 luma, 4 U and 4 V blocks of 16 coefficients.</summary>
    private readonly short[] _block = new short[24 * 16];
    private readonly short[] _blockDc = new short[16];
    /// <summary>For each block 0 = empty, 1 = DC only, else more.</summary>
    private readonly byte[] _nnz = new byte[24];
    private byte[] _topNnz = [];
    private readonly byte[] _leftNnz = new byte[9];

    /// <summary>decode_block_coeffs_internal, entered after the first end-of-block decision. Returns the index behind the last coefficient.</summary>
    /// <param name="p">Offset of the current token probabilities in <paramref name="probs"/> (one block type).</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int DecodeCoeffs(ref VpxRac rac, Span<short> block, ReadOnlySpan<byte> probs, int i, int p, int dcQ, int acQ, ReadOnlySpan<byte> scan, bool vp7)
    {
        var c = rac;
        int q = i == 0 ? dcQ : acQ;
        while (true)
        {
            var t = probs.Slice(p, 11);
            // no end of block directly after a zero (except in VP7)
            while (!c.GetBranchy(t[1]))
            {
                if (++i == 16) goto done; // invalid: blocks end with an end of block token
                q = acQ;
                t = probs.Slice(i * 33, 11);
                if (vp7 && !c.GetBranchy(t[0])) goto done;
            }
            int coeff;
            if (!c.GetBranchy(t[2]))
            {
                coeff = 1;
                p = (i + 1) * 33 + 11;
            }
            else
            {
                if (!c.GetBranchy(t[3]))
                {
                    coeff = 2;
                    if (c.GetBranchy(t[4])) coeff = 3 + c.Get(t[5]);
                }
                else if (!c.GetBranchy(t[6]))
                {
                    if (!c.GetBranchy(t[7])) coeff = 5 + c.Get(159);
                    else
                    {
                        coeff = 7 + (c.Get(165) << 1);
                        coeff += c.Get(145);
                    }
                }
                else
                {
                    int a = c.Get(t[8]), cat = (a << 1) + c.Get(t[9 + a]), v = 0;
                    var cp = Vp8Tables.DctCatProb.Slice(cat * 16, 16);
                    for (int k = 0; cp[k] != 0; k++) v = v * 2 + c.Get(cp[k]);
                    coeff = 3 + (8 << cat) + v;
                }
                p = (i + 1) * 33 + 22;
            }
            int sign = -c.Get(128);
            block[scan[i & 15] & 15] = (short)(((coeff ^ sign) - sign) * q);
            q = acQ;
            if (++i == 16 || !c.GetBranchy(probs[p])) break;
        }
        done:
        rac.Update(c);
        return i;
    }

    /// <summary>inter_predict_dc of VP7.</summary>
    private int InterPredictDc(int reference)
    {
        ref int val = ref _interDcPred[(reference - 1) * 2];
        ref int count = ref _interDcPred[(reference - 1) * 2 + 1];
        int dc = _blockDc[0], ret = 0;
        if (count > 3)
        {
            dc = (short)(dc + val);
            ret = 1;
        }
        if (val == 0 | dc == 0 | (val ^ dc) < 0) count = 0;
        else if (val == dc) count = (ushort)(count + 1);
        val = dc;
        _blockDc[0] = (short)dc;
        return ret;
    }

    private void DecodeMbCoeffs(ref VpxRac rac, ref Macroblock mb, Span<byte> topNnz)
    {
        var c = rac; // in registers between the blocks with coefficients
        ref readonly var q = ref _qmat[mb.Segment];
        ReadOnlySpan<byte> token = _prob.Token, scan = _vp7 ? _prob.Scan : Zigzag;
        var left = _leftNnz.AsSpan(0, 9);
        topNnz = topNnz[..9];
        int lumaStart = 0, blockDc = 0, total = 0;
        var probs = token.Slice(3 * TokenStride, TokenStride);
        if (mb.Mode != ModeI4x4 && (_vp7 || mb.Mode != MvModeSplit))
        {
            probs = token.Slice(TokenStride, TokenStride);
            int p = (topNnz[8] + left[8]) * 11, nnz = 0;
            if (c.GetBranchy(probs[p]))
            {
                rac.Update(c);
                nnz = DecodeCoeffs(ref rac, _blockDc, probs, 0, p, q.Luma2Dc, q.Luma2Ac, Zigzag, _vp7);
                c = rac;
            }
            left[8] = topNnz[8] = nnz != 0 ? (byte)1 : (byte)0;
            if (_vp7 && mb.Mode > ModeI4x4) nnz |= InterPredictDc(mb.RefFrame);
            if (nnz != 0)
            {
                total += nnz;
                blockDc = 1;
                if (nnz == 1) Vp8Dsp.LumaDcWhtDc(_block, _blockDc, _vp7);
                else if (_vp7) Vp8Dsp.LumaDcWhtVp7(_block, _blockDc);
                else Vp8Dsp.LumaDcWht(_block, _blockDc);
            }
            lumaStart = 1;
            probs = token[..TokenStride];
        }
        var block = _block.AsSpan();
        var nz = _nnz.AsSpan(0, 24);
        for (int b = 0; b < 16; b++)
        {
            ref byte l = ref left[b >> 2];
            ref byte t = ref topNnz[b & 3];
            int p = lumaStart * 33 + (l + t) * 11, nnz = 0;
            if (c.GetBranchy(probs[p]))
            {
                rac.Update(c);
                nnz = DecodeCoeffs(ref rac, block.Slice(b * 16, 16), probs, lumaStart, p, q.LumaDc, q.LumaAc, scan, _vp7);
                c = rac;
            }
            nz[b] = (byte)(nnz + blockDc);
            l = t = nnz != 0 ? (byte)1 : (byte)0;
            total += nnz;
        }
        probs = token.Slice(2 * TokenStride, TokenStride);
        for (int b = 16; b < 24; b++)
        {
            int plane = 4 + (b - 16 >> 2);
            ref byte l = ref left[plane + (b & 2)];
            ref byte t = ref topNnz[plane + 2 * (b & 1)];
            int p = (l + t) * 11, nnz = 0;
            if (c.GetBranchy(probs[p]))
            {
                rac.Update(c);
                nnz = DecodeCoeffs(ref rac, block.Slice(b * 16, 16), probs, 0, p, q.ChromaDc, q.ChromaAc, scan, _vp7);
                c = rac;
            }
            nz[b] = (byte)nnz;
            l = t = nnz != 0 ? (byte)1 : (byte)0;
            total += nnz;
        }
        rac.Update(c);
        // skip is not used for prediction, so it can be set for macroblocks without coefficients: no inner loop filter and IDCT
        if (total == 0) mb.Skip = 1;
    }
}
