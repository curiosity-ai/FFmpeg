// Port of ff_hevc_hls_residual_coding in libavcodec/hevc/cabac.c (LGPL-2.1-or-later).
using System.Numerics;

namespace SharpFF.Codec.Hevc;

internal sealed partial class HevcSlice
{
    private static ReadOnlySpan<byte> LevelScale => [40, 45, 51, 57, 64, 72];

    /// <summary>Chroma QP of 4:2:0 for indices 30 to 43 (table 8-10).</summary>
    internal static ReadOnlySpan<byte> QpC => [29, 30, 31, 32, 33, 33, 34, 34, 35, 35, 36, 36, 37, 37];

    /// <summary>The QP including the bit depth offset used to scale the coefficients of a plane.</summary>
    private int DequantQp(int c)
    {
        var sps = Sps;
        if (c == 0) return _qpY + sps.QpBdOffset;
        int offset = c == 1 ? Pps.CbQpOffset + Sh.CbQpOffset + _cuQpOffsetCb : Pps.CrQpOffset + Sh.CrQpOffset + _cuQpOffsetCr;
        int qpi = Math.Clamp(_qpY + offset, -sps.QpBdOffset, 57);
        int qp = sps.ChromaFormatIdc != 1 ? Math.Min(qpi, 51) : qpi < 30 ? qpi : qpi > 43 ? qpi - 6 : QpC[qpi - 30];
        return qp + sps.QpBdOffset;
    }

    /// <summary>Positions of the coefficients of a group. A field, since methods with a stackalloc are compiled without a profile.</summary>
    private readonly byte[] _sigPos = new byte[32];

    private void ResidualCoding(int x0, int y0, int log2, int scanIdx, int c)
    {
        var (sps, pps) = (Sps, Pps);
        bool bypass = _transquantBypass, transformSkip = false, intra = _predMode == PredMode.Intra;
        int shift = 0, add = 0, scale = 0, dcScale = 16;
        ReadOnlySpan<byte> matrix = default;
        int predMode = c == 0 ? IntraMode : IntraModeC;

        // the engine and the contexts live in locals
        var cc = _cc;
        byte[] ctxArray = _ctx;
        var ctx = new Span<byte>(ctxArray, 0, 256);
        short[] coeffs = c == 0 ? _coeffsY : _coeffsC;

        if (!bypass)
        {
            if (pps.TransformSkip && log2 <= pps.Log2MaxTransformSkipSize)
                transformSkip = cc.Get(ref ctx[HevcTables.TransformSkipFlag + (c > 0 ? 1 : 0)]) != 0;
            var (div, rem) = Math.DivRem((uint)DequantQp(c), 6u);
            shift = sps.BitDepth + log2 - 5;
            add = 1 << (shift - 1);
            scale = LevelScale[(int)rem] << (int)div;
            if (sps.ScalingListEnabled && !(transformSkip && log2 > 2))
            {
                var list = pps.ScalingListPresent ? pps.ScalingList : sps.ScalingList;
                int id = (intra ? 0 : 3) + c;
                matrix = list.Get(log2 - 2, id);
                if (log2 >= 4) dcScale = list.Dc[(log2 - 4) * 6 + id];
            }
        }
        bool explicitRdpcm = false, explicitVertical = false;
        if (_predMode == PredMode.Inter && sps.ExplicitRdpcm && (transformSkip || bypass))
        {
            explicitRdpcm = cc.Get(ref ctx[HevcTables.ExplicitRdpcmFlag + (c > 0 ? 1 : 0)]) != 0;
            if (explicitRdpcm) explicitVertical = cc.Get(ref ctx[HevcTables.ExplicitRdpcmDirFlag + (c > 0 ? 1 : 0)]) != 0;
        }

        // last significant coefficient
        int lastX = 0, lastY = 0, max = (log2 << 1) - 1;
        {
            int off = c == 0 ? 3 * (log2 - 2) + ((log2 - 1) >> 2) : 15, sh = c == 0 ? (log2 + 1) >> 2 : log2 - 2;
            while (lastX < max && cc.Get(ref ctx[HevcTables.LastSignificantCoeffXPrefix + off + (lastX >> sh)]) != 0) lastX++;
            while (lastY < max && cc.Get(ref ctx[HevcTables.LastSignificantCoeffYPrefix + off + (lastY >> sh)]) != 0) lastY++;
            if (lastX > 3)
            {
                int n = (lastX >> 1) - 1;
                lastX = (1 << n) * (2 + (lastX & 1)) + cc.BypassBits(n);
            }
            if (lastY > 3)
            {
                int n = (lastY >> 1) - 1;
                lastY = (1 << n) * (2 + (lastY & 1)) + cc.BypassBits(n);
            }
        }
        if (scanIdx == 2) (lastX, lastY) = (lastY, lastX);
        int lastCg = (lastY >> 2) << 3 | lastX >> 2; // position of the group as bit number
        int numCoeff;
        ReadOnlySpan<byte> scanCg;
        if (scanIdx == 0)
        {
            numCoeff = HevcTables.Diag4Inv[(lastY & 3) * 4 + (lastX & 3)];
            int cx = lastX >> 2, cy = lastY >> 2;
            switch (log2)
            {
                case 2: scanCg = HevcTables.ScanCg[..1]; break;
                case 3: scanCg = HevcTables.ScanCg.Slice(1, 4); numCoeff += HevcTables.Diag2Inv[cy * 2 + cx] << 4; break;
                case 4: scanCg = HevcTables.ScanCg.Slice(13, 16); numCoeff += HevcTables.Diag4Inv[cy * 4 + cx] << 4; break;
                default: scanCg = HevcTables.ScanCg.Slice(29, 64); numCoeff += HevcTables.Diag8Inv[cy * 8 + cx] << 4; break;
            }
        }
        else if (scanIdx == 1)
        {
            scanCg = HevcTables.ScanCg.Slice(5, 4);
            numCoeff = HevcTables.HorizScan8x8Inv[lastY * 8 + lastX];
        }
        else
        {
            scanCg = HevcTables.ScanCg.Slice(9, 4);
            numCoeff = HevcTables.HorizScan8x8Inv[lastX * 8 + lastY];
        }
        var scanPos = HevcTables.ScanPos.Slice(scanIdx * 16, 16);
        int lastSubset = numCoeff >> 4, lastPos = numCoeff & 15;
        int maxXy = Math.Max(lastX, lastY), colLimit = lastX + lastY + 4;
        if (maxXy < 4) colLimit = Math.Min(4, colLimit);
        else if (maxXy < 8) colLimit = Math.Min(8, colLimit);
        else if (maxXy < 12) colLimit = Math.Min(24, colLimit);

        bool dst = intra && c == 0 && log2 == 2;
        if (bypass || transformSkip || dst || maxXy != 0) new Span<short>(coeffs, 0, 1 << (2 * log2)).Clear();

        // context selection for sig_coeff_flag
        bool skipContext = sps.TransformSkipContext && (transformSkip || bypass);
        int sigBase = HevcTables.SignificantCoeffFlag + (skipContext ? (c == 0 ? 40 : 41)
            : c != 0 ? 27 + (log2 == 2 ? 0 : log2 == 3 ? 9 : 12)
            : log2 == 2 ? 0 : log2 == 3 ? (scanIdx == 0 ? 9 : 15) : 21);
        int sigNotFirst = !skipContext && c == 0 && log2 != 2 ? 3 : 0;
        int sigDc = HevcTables.SignificantCoeffFlag + (skipContext ? (c == 0 ? 42 : 43) : c == 0 ? 0 : 27);
        var ctxMaps = HevcTables.CtxIdxMap.Slice(scanIdx * 80, 80);
        int g1Base = HevcTables.CoeffAbsLevelGreater1Flag + (c > 0 ? 16 : 0), g2Base = HevcTables.CoeffAbsLevelGreater2Flag + (c > 0 ? 4 : 0);
        int groupBase = HevcTables.SignificantCoeffGroupFlag + (c > 0 ? 2 : 0);
        bool persistentRice = sps.PersistentRice;
        int sbType = (c == 0 ? 2 : 0) + (transformSkip || bypass ? 1 : 0), riceMax = persistentRice ? 22 : 4;
        bool hideSigns = pps.SignDataHiding && !(bypass || explicitRdpcm ||
            (intra && sps.ImplicitRdpcm && transformSkip && predMode is (10 or 26)));

        ulong groups = 0;
        int greater1Ctx = 1;
        var sig = _sigPos.AsSpan(0, 32);
        for (int i = lastSubset; i >= 0; i--)
        {
            int cg = scanCg[i], xCg = cg & 15, yCg = cg >> 4, bit = yCg << 3 | xCg;
            int right = (int)((groups >> 1 & 0x7F7F7F7F7F7F7F7FUL) >> bit) & 1, below = (int)(groups >> 8 >> bit) & 1;
            bool infer = false, coded;
            if (i < lastSubset && i > 0)
            {
                coded = cc.Get(ref ctx[groupBase + (right | below)]) != 0;
                infer = true;
                if (!coded) continue;
            }
            else coded = bit == lastCg || bit == 0;
            if (coded) groups |= 1UL << bit;

            int count = 0, nEnd = 15;
            if (i == lastSubset)
            {
                sig[0] = (byte)lastPos;
                count = 1;
                nEnd = lastPos - 1;
            }
            if (nEnd >= 0)
            {
                int offset = sigBase + (bit != 0 ? sigNotFirst : 0);
                var map = ctxMaps.Slice(skipContext ? 64 : log2 == 2 ? 0 : (right + 2 * below + 1) << 4, 16);
                int before = count;
                for (int n = nEnd; n > 0; n--)
                {
                    int s = cc.Get(ref ctx[(byte)(map[n & 15] + offset)]);
                    sig[count & 31] = (byte)n;
                    count += s;
                }
                if (count != before) infer = false;
                sig[count & 31] = 0;
                if (infer) count++;
                else count += cc.Get(ref ctx[skipContext || i == 0 ? sigDc : offset + 2]);
            }
            if (count == 0) continue;

            int ctxSet = i > 0 && c == 0 ? 2 : 0, rice = 0;
            if (persistentRice) rice = _statCoeff[sbType] / 4;
            if (i != lastSubset && greater1Ctx == 0) ctxSet++;
            greater1Ctx = 1;

            int g1Mask = 0, g1Count = Math.Min(count, 8), g1Offset = g1Base + (ctxSet << 2);
            for (int m = 0; m < g1Count; m++)
            {
                int flag = cc.Get(ref ctx[(byte)(g1Offset + greater1Ctx)]);
                g1Mask |= flag << m;
                greater1Ctx = (greater1Ctx + ((uint)(greater1Ctx - 1) < 2 ? 1 : 0)) & (flag - 1);
            }
            int firstPos = sig[(count - 1) & 31];
            bool hidden = hideSigns && sig[0] - firstPos >= 4;
            int g2 = 0;
            if (g1Mask != 0) g2 = cc.Get(ref ctx[g2Base + ctxSet]);
            // levels with a remainder: all ones of the mask, except the first unless greater2 is set
            int remaining = g2 != 0 ? g1Mask : g1Mask & (g1Mask - 1);
            remaining |= 0xFFFF << 8;
            int signs = hidden ? count - 1 : count;
            uint signBits = (uint)cc.BypassBits(signs) << (32 - signs);

            bool riceInit = false;
            int sumAbs = 0;
            for (int m = 0; m < count; m++)
            {
                int n = sig[m & 31];
                long level = m < 8 ? 1 + (g1Mask >> m & 1) : 1;
                if ((remaining >> m & 1) != 0)
                {
                    if (g2 != 0 && m == BitOperations.TrailingZeroCount(g1Mask)) level = 3;
                    int rem = cc.CoeffRemaining(rice);
                    level += rem;
                    if (level > 3 << rice) rice = Math.Min(rice + 1, riceMax);
                    if (persistentRice && !riceInit)
                    {
                        UpdateStatCoeff(sbType, rem);
                        riceInit = true;
                    }
                }
                if (hidden)
                {
                    sumAbs += (int)level;
                    if (n == firstPos && (sumAbs & 1) != 0) level = -level;
                }
                long sign = (int)signBits >> 31;
                level = (level ^ sign) - sign;
                signBits <<= 1;
                int pos = scanPos[n & 15], x = (xCg << 2) + (pos & 15), y = (yCg << 2) + (pos >> 4);
                if (!bypass)
                {
                    int m1 = 16;
                    if (matrix.Length != 0)
                        m1 = (x | y) == 0 && log2 >= 4 ? dcScale
                            : matrix[log2 switch { 2 => (y << 2) + x, 3 => (y << 3) + x, 4 => (y >> 1 << 3) + (x >> 1), _ => (y >> 2 << 3) + (x >> 2) }];
                    level = Math.Clamp((level * scale * m1 + add) >> shift, short.MinValue, short.MaxValue);
                }
                coeffs[(y << log2) + x] = (short)level;
            }
        }
        _cc = cc;

        int depth = sps.BitDepth;
        if (bypass)
        {
            if (explicitRdpcm || (sps.ImplicitRdpcm && predMode is (10 or 26)))
                HevcTransform.Rdpcm(coeffs, log2, sps.ImplicitRdpcm ? predMode == 26 : explicitVertical);
        }
        else if (transformSkip)
        {
            if (sps.TransformSkipRotation && log2 == 2 && intra) coeffs.AsSpan(0, 16).Reverse();
            HevcTransform.Dequant(coeffs, log2, depth);
            if (explicitRdpcm || (sps.ImplicitRdpcm && intra && predMode is (10 or 26)))
                HevcTransform.Rdpcm(coeffs, log2, explicitRdpcm ? explicitVertical : predMode == 26);
        }
        else if (dst) HevcTransform.Dst4(coeffs, depth);
        else if (maxXy == 0 && !pps.CrossComponentPrediction)
        {
            int s = 14 - depth;
            Dsp.AddDc(Cur.Buf[c], SampleOffset(x0, y0, c), Cur.Stride[c], (((coeffs[0] + 1) >> 1) + (1 << (s - 1))) >> s, log2);
            return;
        }
        else if (maxXy == 0) HevcTransform.IdctDc(coeffs, log2, depth);
        else HevcTransform.Idct(coeffs, log2, colLimit, depth);

        if (_crossPf)
        {
            int n = 1 << (2 * log2);
            for (int i = 0; i < n; i++) coeffs[i] = (short)(coeffs[i] + ((_resScaleVal * _coeffsY[i]) >> 3));
        }
        Dsp.AddResidual(Cur.Buf[c], SampleOffset(x0, y0, c), Cur.Stride[c], coeffs, log2);
    }

    private void UpdateStatCoeff(int type, int rem)
    {
        ref byte s = ref _statCoeff[type];
        int p = s / 4;
        if (rem >= 3 << p) s++;
        else if (2 * rem < 1 << p && s > 0) s--;
    }
}
