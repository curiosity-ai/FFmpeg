// Port of libvpx vp9/encoder/vp9_tokenize.{c,h} (BSD-3-Clause; Copyright (c) 2010 The WebM project authors).
using System.Runtime.CompilerServices;
using static FFmpeg.Codec.LibVpx.Vp9EncTables;

namespace FFmpeg.Codec.LibVpx;

internal sealed partial class Vp9BlockCoder
{
    public const int EntropyTokens = 12, EobToken = 11, Category6 = 10, Cat6MinVal = 67;

    /// <summary>RD_COUNTS::coef_counts: [tx size][plane type][inter][band][context][token].</summary>
    public readonly uint[] CoefCounts = new uint[4 * Vp9FrameCounts.CoefTx * EntropyTokens];

    private readonly byte[] _tokenCache = new byte[1024];

    /// <summary>vp9_get_token.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int TokenOf(int v)
    {
        uint a = (uint)Math.Abs(v);
        return a < Cat6MinVal ? TokenOfAbs[(int)a] : Category6;
    }

    /// <summary>The class of a coefficient's token as a context: vp9_pt_energy_class[vp9_get_token(v)].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte EnergyOf(int v)
    {
        uint a = (uint)Math.Abs(v);
        return a < Cat6MinVal ? EnergyOfAbs[(int)a] : (byte)5;
    }

    private static ReadOnlySpan<byte> TokenBase => [0, 1, 2, 3, 4, 5, 7, 11, 19, 35, 67];

    /// <summary>full_to_model_counts: what the adaptation of the probabilities needs of the token counts.</summary>
    public void CollectCoefCounts(Vp9FrameCounts to)
    {
        ReadOnlySpan<uint> from = CoefCounts;
        for (Span<uint> o = to.Coef; o.Length != 0; o = o[4..], from = from[EntropyTokens..])
        {
            uint more = 0;
            for (int i = 2; i < EobToken; i++) more += from[i];
            (o[0], o[1], o[2], o[3]) = (from[0], from[1], more, from[EobToken]);
        }
    }

    private int TokenizeBlock(Vp9Plane p, int plane, int block, int row, int col, int planeBsize, int tx, Token[] tokens, int t)
    {
        int eob = p.Eobs[block], type = plane > 0 ? 1 : 0;
        int pt = EntropyContext(tx, p.Above[col..], p.Left[row..]);
        int first = ((tx * 2 + type) * 2 + (Mi.IsInter ? 1 : 0)) * 36;
        var counts = CoefCounts.AsSpan(first * EntropyTokens, 36 * EntropyTokens);
        var branch = Cm.Counts.EobBranch.AsSpan(first, 36);
        var band = Vp9Scan.Bands(tx);
        int size = 16 << (2 * tx);
        if (VTrace.On) { int h = 0; var sc = Vp9Scan.Get(tx, TxType(plane, tx, block)); for (int i = 0; i < eob; i++) h = h * 31 + p.QCoeff[block * 16 + sc.Order[i]]; VTrace.W($"tok p{plane} b{block} tx{tx} pt{pt} eob{eob} {h:x8}"); } // VTRACE
        if (eob == 0)
        {
            branch[pt]++;
            tokens[t++] = new Token(first + pt, EobToken, 0);
            counts[pt * EntropyTokens + EobToken]++;
        }
        else
        {
            var qcoeff = p.QCoeff.AsSpan(block * 16, size);
            var so = Vp9Scan.Get(tx, TxType(plane, tx, block));
            ReadOnlySpan<short> scan = so.Order, nb = so.Neighbors;
            var cache = _tokenCache.AsSpan();
            var o = tokens.AsSpan(t, eob + 1);
            bool afterZero = false;
            for (int c = 0; c < eob; c++)
            {
                int rc = scan[c], v = qcoeff[rc];
                if (c > 0) pt = Vp9Scan.Context(nb, cache, c);
                int ctx = band[c] * 6 + pt;
                if (!afterZero) branch[ctx]++;
                int a = Math.Abs(v), token = a < Cat6MinVal ? TokenOfAbs[a] : Category6;
                int extra = ((a - TokenBase[token]) << 1) + (int)((uint)v >> 31);
                o[c] = new Token(first + ctx, token, extra);
                counts[ctx * EntropyTokens + token]++;
                cache[rc] = PtEnergyClass[token];
                afterZero = v == 0;
            }
            t += eob;
            if (eob < size)
            {
                int ctx = band[eob] * 6 + Vp9Scan.Context(nb, cache, eob);
                branch[ctx]++;
                tokens[t++] = new Token(first + ctx, EobToken, 0);
                counts[ctx * EntropyTokens + EobToken]++;
            }
        }
        SetContexts(p, planeBsize, tx, eob > 0, col, row);
        return t;
    }

    /// <summary>vp9_tokenize_sb; returns the new number of tokens.</summary>
    public int TokenizeSb(Token[] tokens, int t, bool dryRun, bool segSkip, int bsize)
    {
        if (Mi.Skip != 0)
        {
            if (!dryRun && !segSkip) Cm.Counts.Skip[SkipContext * 2 + 1]++;
            ResetSkipContext(bsize);
            return t;
        }
        if (!dryRun) Cm.Counts.Skip[SkipContext * 2]++;
        for (int plane = 0; plane < 3; plane++)
        {
            var p = Planes[plane];
            int pb = p.BlockSize(bsize), tx = plane > 0 ? p.UvTxSize(Mi) : Mi.TxSize, step = 1 << tx;
            var b = VisibleBlocks(p, pb);
            int skipped = ((b.FullWide - b.Wide) >> tx) << (2 * tx);
            for (int row = 0, block = 0; row < b.High; row += step, block += skipped)
                for (int col = 0; col < b.Wide; col += step, block += step * step)
                {
                    if (dryRun) SetContexts(p, pb, tx, p.Eobs[block] > 0, col, row);
                    else t = TokenizeBlock(p, plane, block, row, col, pb, tx, tokens, t);
                }
        }
        return t;
    }

    /// <summary>vp9_is_skippable_in_plane.</summary>
    public bool IsSkippableInPlane(int bsize, int plane) => !AnyEobAbove(bsize, plane, 0);

    /// <summary>vp9_has_high_freq_in_plane.</summary>
    public bool HasHighFrequency(int bsize, int plane) => AnyEobAbove(bsize, plane, (plane > 0 ? Planes[plane].UvTxSize(Mi) : Mi.TxSize) == 0 ? 3 : 10);

    private bool AnyEobAbove(int bsize, int plane, int limit)
    {
        var p = Planes[plane];
        int pb = p.BlockSize(bsize), tx = plane > 0 ? p.UvTxSize(Mi) : Mi.TxSize, step = 1 << tx;
        var b = VisibleBlocks(p, pb);
        int skipped = ((b.FullWide - b.Wide) >> tx) << (2 * tx);
        for (int row = 0, block = 0; row < b.High; row += step, block += skipped)
            for (int col = 0; col < b.Wide; col += step, block += step * step)
                if (p.Eobs[block] > limit) return true;
        return false;
    }
}
