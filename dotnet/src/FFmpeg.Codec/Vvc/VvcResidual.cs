// Port of residual_coding_subblock in libavcodec/vvc/cabac.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using FFmpeg.Codec.CPort;

namespace FFmpeg.Codec.Vvc;

internal static partial class Vvc
{
    /// <summary>What the first pass leaves for the others, indexed by scan position or in decoding order.</summary>
    private struct SubblockLevels
    {
        public InlineArray16<int> Level;
        /// <summary>Scan positions with a level, and whether the quantiser with odd multiples applies there.</summary>
        public InlineArray16<byte> Position, Dependent;
        public int Count;
        /// <summary>Bit n is set if abs_level_gtx_flag[n][1] is.</summary>
        public int Greater;
    }

    private static ReadOnlySpan<byte> NextQstate => [0, 2, 2, 0, 1, 3, 3, 1];

    private static void ResidualCodingSubblock(VvcLocal lc, ResidualCoding rc, int i)
    {
        TransformBlock tb = rc.Tb;
        int xs = rc.SbScanXOff[i], ys = rc.SbScanYOff[i];
        HPtr<byte> codedFlag = rc.SbCodedFlag.H(ys * rc.WidthInSbs + xs);
        bool inferDc = i < rc.LastSubBlock && i > 0;
        codedFlag[0] = inferDc ? (byte)SbCodedFlagDecode(lc, codedFlag, rc, xs, ys) : (byte)1;
        if (codedFlag[0] == 0) return;
        if ((xs > 3 || ys > 3) && tb.CIdx == 0) lc.Parse.MtsZeroOutSigCoeffFlag = 0;

        var rsh = lc.Sc.Sh.R;
        bool depQuant = rsh.ShDepQuantUsedFlag != 0;
        SubblockLevels s = default;
        int first = i == rc.LastSubBlock ? rc.LastScanPos : rc.NumSbCoeff - 1;
        int x0 = xs << rc.Log2SbW, y0 = ys << rc.Log2SbH;
        int next = tb.CIdx == 0 ? CodedLevels<LumaLevels>(lc, rc, ref s, first, x0, y0, i == rc.LastSubBlock, inferDc, depQuant)
            : CodedLevels<ChromaLevels>(lc, rc, ref s, first, x0, y0, i == rc.LastSubBlock, inferDc, depQuant);

        // remainders of the levels above 3, and the levels for which no context coded bins are left
        ReadOnlySpan<byte> scanX = rc.ScanXOff.Span(16), scanY = rc.ScanYOff.Span(16);
        for (int n = first; n >= 0; n--)
        {
            int xc = x0 + scanX[n], yc = y0 + scanY[n], level;
            if (n > next)
            {
                level = s.Level[n];
                if ((s.Greater >> n & 1) != 0)
                {
                    int remainder = AbsRemainderDecode(lc, rc, xc, yc);
                    EpUpdateHist(lc.Ep, rc, remainder, 2);
                    s.Level[n] = level += 2 * remainder;
                }
            }
            else
            {
                level = 0;
                EpUpdateHist(lc.Ep, rc, DecAbsLevelDecode(lc, rc, xc, yc, new Ptr<int>(ref level)), 0);
                s.Level[n] = level;
                if (level > 0)
                {
                    s.Position[s.Count] = (byte)n;
                    s.Dependent[s.Count++] = (byte)(rc.Qstate >> 1);
                }
                if (depQuant) rc.Qstate = NextQstate[(rc.Qstate * 2 + (level & 1)) & 7];
            }
            rc.AbsLevel[yc * tb.TbWidth + xc] = level;
        }
        StoreLevels(lc, tb, ref s, scanX, scanY, x0, y0, depQuant, rsh.ShSignDataHidingUsedFlag != 0);
    }

    private interface ILevelContexts
    {
        static abstract int Significant(int d, int qstate, int sum);
        static abstract int Greater(int d, int sum);
        static abstract int Last { get; }
    }

    private readonly struct LumaLevels : ILevelContexts
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Significant(int d, int qstate, int sum) => 12 * Math.Max(0, qstate - 1) + Math.Min(sum + 1 >> 1, 3) + (d < 2 ? 8 : d < 5 ? 4 : 0);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Greater(int d, int sum) => 1 + Math.Min(sum, 4) + (d == 0 ? 15 : d < 3 ? 10 : d < 10 ? 5 : 0);
        public static int Last => 0;
    }

    private readonly struct ChromaLevels : ILevelContexts
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Significant(int d, int qstate, int sum) => 36 + 8 * Math.Max(0, qstate - 1) + Math.Min(sum + 1 >> 1, 3) + (d < 2 ? 4 : 0);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Greater(int d, int sum) => 22 + Math.Min(sum, 4) + (d == 0 ? 5 : 0);
        public static int Last => 21;
    }

    /// <summary>The first pass: context coded bins, from scan position <paramref name="n"/> down. Returns the first position without them.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CodedLevels<T>(VvcLocal lc, ResidualCoding rc, ref SubblockLevels s, int n, int x0, int y0, bool last, bool inferDc, bool depQuant) where T : struct, ILevelContexts
    {
        VvcCabac c = lc.Ep.Cc;
        Span<VvcCabacState> states = lc.Ep.CabacState;
        Span<VvcCabacState> significant = states.Slice(SIG_COEFF_FLAG, 60), greater = states.Slice(ABS_LEVEL_GTX_FLAG, 64), odd = states.Slice(PAR_LEVEL_FLAG, 32);
        ReadOnlySpan<byte> scanX = rc.ScanXOff.Span(16), scanY = rc.ScanYOff.Span(16);
        int low = c.Low, range = c.Range, bins = rc.RemBinsPass1, qstate = rc.Qstate, stride = rc.Pass1Stride, count = 0, above3 = 0;
        // sums over the five neighbours to the right and below: levels in the low byte, levels - 1 in the high one
        var sums = rc.Pass1Context.AsSpan(y0 * stride + x0);
        for (; n >= 0 && bins >= 4; n--, last = false)
        {
            int x = scanX[n], y = scanY[n], d = x0 + y0 + x + y, level = 0;
            var sum = sums.Slice(y * stride + x, 2 * stride + 3);
            int around = sum[2 * stride + 2];
            if (!last && (n > 0 || !inferDc))
            {
                bins--;
                if (Bin(c, ref low, ref range, ref significant[T.Significant(d, qstate, around & 255)]) == 0) goto next;
                inferDc = false;
            }
            {
                int inc = last ? T.Last : T.Greater(d, around >> 8);
                level = 1;
                bins--;
                if (Bin(c, ref low, ref range, ref greater[inc]) != 0)
                {
                    int parity = Bin(c, ref low, ref range, ref odd[inc]), more = Bin(c, ref low, ref range, ref greater[inc + 32]);
                    level = 2 + parity + 2 * more;
                    above3 |= more << n;
                    bins -= 2;
                }
                s.Position[count & 15] = (byte)n;
                s.Dependent[count++ & 15] = (byte)(qstate >> 1);
                ushort add = (ushort)(level + (level - 1 << 8));
                sum[2 * stride + 1] += add;
                sum[2 * stride] += add;
                sum[stride + 2] += add;
                sum[stride + 1] += add;
                sum[2] += add;
            }
            next:
            s.Level[n & 15] = level;
            if (depQuant) qstate = NextQstate[(qstate * 2 + (level & 1)) & 7];
        }
        (c.Low, c.Range, rc.RemBinsPass1, rc.Qstate) = (low, range, bins, qstate);
        (s.Count, s.Greater) = (count, above3);
        return n;
    }

    /// <summary>Reads the signs and stores the coefficients.</summary>
    private static void StoreLevels(VvcLocal lc, TransformBlock tb, ref SubblockLevels s, ReadOnlySpan<byte> scanX, ReadOnlySpan<byte> scanY, int x0, int y0, bool depQuant, bool hideSigns)
    {
        int count = s.Count;
        if (count == 0) return;
        ReadOnlySpan<byte> positions = s.Position, dependent = s.Dependent;
        ReadOnlySpan<int> levels = s.Level;
        positions = positions[..count];
        VvcCabac c = lc.Ep.Cc;
        int low = c.Low, range = c.Range << 17, width = tb.TbWidth, maxX = 0, maxY = 0, sum = 0;
        int hidden = hideSigns && positions[0] - positions[count - 1] > 3 ? count - 1 : count;
        var coeffs = tb.Coeffs.Rest()[(y0 * width + x0)..];
        for (int j = 0; j < positions.Length; j++)
        {
            int n = positions[j] & 15, x = scanX[n], y = scanY[n], level = levels[n];
            sum += level;
            // a hidden sign follows from the parity of the sum of the levels
            int negative = j != hidden ? Bypass(c, ref low, range) : depQuant ? 0 : sum & 1;
            int v = depQuant ? 2 * level - dependent[j & 15] : level;
            coeffs[y * width + x] = negative != 0 ? -v : v;
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }
        c.Low = low;
        tb.MaxScanX = Math.Max(tb.MaxScanX, x0 + maxX);
        tb.MaxScanY = Math.Max(tb.MaxScanY, y0 + maxY);
    }
}
