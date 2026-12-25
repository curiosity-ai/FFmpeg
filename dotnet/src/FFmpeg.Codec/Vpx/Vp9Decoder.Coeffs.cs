// Port of decode_coeffs in libavcodec/vp9block.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;
using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.Vpx;

internal sealed partial class Vp9Decoder
{
    /// <summary>Marks an end of block value of a 10/12 bit block with large coefficients.</summary>
    private const int LargeFlag = 0x8000;

    /// <summary>Coefficients per plane, 16 for each 4x4 block; transform blocks follow each other without gaps.</summary>
    private readonly int[][] _coef = [new int[4096 + 16], new int[4096 + 16], new int[4096 + 16]];
    /// <summary>End of block positions, indexed by the first 4x4 block of a transform block.</summary>
    private readonly ushort[][] _eob = [new ushort[256], new ushort[256], new ushort[256]];
    private readonly byte[] _tokenCache = new byte[1024];

    private interface ITxClass { static abstract bool Is32 { get; } }
    private readonly struct TxNormal : ITxClass { public static bool Is32 => false; }
    private readonly struct Tx32 : ITxClass { public static bool Is32 => true; }

    /// <summary>6 * band of each coefficient in scan order: 4x4 and larger transforms.</summary>
    private static readonly byte[] Bands4 = MakeBands([1, 2, 3, 4, 3, 3], 16), Bands8 = MakeBands([1, 2, 3, 4, 11, 1003], 1024);

    private static byte[] MakeBands(ReadOnlySpan<int> counts, int n)
    {
        var t = new byte[n + 1];
        int p = 0;
        for (int b = 0; b < counts.Length; b++)
            for (int i = 0; i < counts[b]; i++) t[p++] = (byte)(6 * b);
        t[n] = 30;
        return t;
    }

    /// <summary>decode_coeffs_b_generic; returns the end of block position, with <see cref="LargeFlag"/>.</summary>
    /// <param name="set">Offset of the probabilities in units of 36 contexts: transform size, plane type, inter.</param>
    private int DecodeBlockCoeffs<P, T>(ref VpxRac rac, Span<int> coef, int set, int nnz, short[] scanTable, short[] nbTable, byte[] bandTable, int dc, int ac)
        where P : struct, IPixel where T : struct, ITxClass
    {
        var c = rac;
        int n = coef.Length;
        ReadOnlySpan<short> scan = scanTable.AsSpan(0, n), nb = nbTable.AsSpan(0, 2 * n);
        ReadOnlySpan<byte> bands = bandTable.AsSpan(0, n + 1);
        ReadOnlySpan<byte> probs = _coefProb.AsSpan(set * 396, 396);
        Span<uint> cnt = _counts.AsSpan(Vp9Tables.CCoef + set * 108, 108), eob = _counts.AsSpan(Vp9Tables.CEob + set * 72, 72);
        Span<byte> cache = new(_tokenCache, 0, 1024);
        int i = 0, q = dc, ctx = nnz;
        long sum = 0;
        do
        {
            var tp = probs.Slice(ctx * 11, 11);
            if (!c.GetBranchy(tp[0]))
            {
                eob[2 * ctx]++;
                break;
            }
            eob[2 * ctx + 1]++;
            int rc = scan[i];
            while (!c.GetBranchy(tp[1]))
            {
                cnt[3 * ctx]++;
                cache[rc & 1023] = 0;
                int zeros = 1 + cache[nb[2 * i] & 1023] + cache[nb[2 * i + 1] & 1023] >> 1;
                q = ac;
                if (++i == n) goto end; // invalid input, blocks should end with an EOB
                ctx = bands[i] + zeros;
                tp = probs.Slice(ctx * 11, 11);
                rc = scan[i];
            }
            int val;
            if (!c.GetBranchy(tp[2]))
            {
                cnt[3 * ctx + 1]++;
                val = 1;
                cache[rc & 1023] = 1;
            }
            else
            {
                cnt[3 * ctx + 2]++;
                if (!c.GetBranchy(tp[3]))
                {
                    if (!c.GetBranchy(tp[4])) cache[rc & 1023] = (byte)(val = 2);
                    else
                    {
                        val = 3 + c.Get(tp[5]);
                        cache[rc & 1023] = 3;
                    }
                }
                else if (!c.GetBranchy(tp[6]))
                {
                    cache[rc & 1023] = 4;
                    if (!c.GetBranchy(tp[7])) val = c.Get(159) + 5;
                    else
                    {
                        val = (c.Get(165) << 1) + 7;
                        val += c.Get(145);
                    }
                }
                else
                {
                    cache[rc & 1023] = 5;
                    val = LargeToken<P>(ref c, tp);
                }
            }
            int v = val * q;
            if (T.Is32) v = P.Depth == 8 ? v >> 1 : v / 2; // may have wrapped around in corrupt high bit depth streams
            if (P.Depth > 8) sum += Math.Abs((long)v);
            int sign = -c.Bit();
            v = (v ^ sign) - sign;
            coef[rc] = P.Depth == 8 ? (short)v : v;
            q = ac;
            ctx = bands[i + 1] + (1 + cache[nb[2 * i] & 1023] + cache[nb[2 * i + 1] & 1023] >> 1);
        }
        while (++i < n);
    end:
        rac = c;
        return P.Depth > 8 && sum >= Vp9Itxfm.SmallSum ? i | LargeFlag : i;
    }

    /// <summary>Categories 3 to 6.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LargeToken<P>(ref VpxRac rac, ReadOnlySpan<byte> tp) where P : struct, IPixel
    {
        var c = rac;
        int val;
        if (!c.GetBranchy(tp[8])) val = !c.GetBranchy(tp[9]) ? 11 + Extra(ref c, [173, 148, 140]) : 19 + Extra(ref c, [176, 155, 140, 135]);
        else if (!c.GetBranchy(tp[10])) val = 35 + Extra(ref c, [180, 157, 141, 134, 130]);
        else
        {
            ReadOnlySpan<byte> cat6 = [255, 255, 255, 255, 254, 254, 254, 252, 249, 243, 230, 196, 177, 153, 140, 133, 130, 129];
            val = 67 + Extra(ref c, cat6[(12 - P.Depth)..]);
        }
        rac = c;
        return val;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Extra(ref VpxRac c, ReadOnlySpan<byte> p)
    {
        int v = 0;
        foreach (byte b in p) v = v << 1 | c.Get(b);
        return v;
    }

    /// <summary>Replaces each run of <paramref name="step"/> flags by whether any of them is set, stored in the first one.</summary>
    private static void Merge(Span<byte> a, int end, int step)
    {
        for (int i = 0; i < end; i += step) a[i] = (byte)(a.Slice(i, step).ContainsAnyExcept((byte)0) ? 1 : 0);
    }

    /// <summary>The reverse of <see cref="Merge"/>, limited to blocks inside of the picture.</summary>
    private static void Splat(Span<byte> a, int end, int step)
    {
        for (int i = 0; i < end; i += step) Simd.Fill(a.Slice(i, Math.Min(step, end - i)), a[i]);
    }

    /// <summary>decode_coeffs; false when all blocks are empty.</summary>
    private bool DecodeCoeffs<P>(ref VpxRac c) where P : struct, IPixel
    {
        ref var seg = ref _h.Seg[_segId];
        int w = 2 * _w4, h = 2 * _h4, endX = Math.Min(2 * (_cols - _col), w), endY = Math.Min(2 * (_rows - _row), h);
        bool any = false;
        for (int plane = 0; plane < 3; plane++)
        {
            Span<byte> a, l;
            int tx, dc, ac;
            if (plane == 0)
            {
                a = _aboveYNnz.AsSpan(_col * 2);
                l = _leftYNnz.AsSpan((_row & 7) * 2);
                (tx, dc, ac) = (_tx, seg.YDc, seg.YAc);
            }
            else
            {
                if (plane == 1)
                {
                    endX >>= _h.SsH;
                    endY >>= _h.SsV;
                }
                a = _aboveUvNnz[plane - 1].AsSpan(_col << 1 - _h.SsH);
                l = _leftUvNnz[plane - 1].AsSpan((_row & 7) << 1 - _h.SsV);
                (tx, dc, ac) = (_uvTx, seg.UvDc, seg.UvAc);
            }
            int step = 1 << tx, set = tx * 4 + (plane == 0 ? 0 : 2) + (_isIntra ? 0 : 1), scanSet = plane == 0 && _h.Lossless ? 16 : tx * 4;
            var bands = tx == 0 ? Bands4 : Bands8;
            var coef = _coef[plane];
            var eobs = _eob[plane];
            int at = _coefBase[plane];
            if (step > 1)
            {
                Merge(l, endY, step);
                Merge(a, endX, step);
            }
            bool perBlock = plane == 0 && tx == 0 && _bs > Bs8x8;
            int type = plane == 0 ? Vp9Tables.IntraTxfmType[_mode[0]] : 0;
            for (int n = 0, y = 0; y < endY; y += step)
                for (int x = 0; x < endX; x += step, n += step * step)
                {
                    if (perBlock) type = Vp9Tables.IntraTxfmType[_mode[n & 3]];
                    var block = coef.AsSpan(at + 16 * n, 16 * step * step);
                    int e = tx == 3
                        ? DecodeBlockCoeffs<P, Tx32>(ref c, block, set, a[x] + l[y], Vp9Tables.Scans[scanSet + type], Vp9Tables.ScansNb[scanSet + type], bands, dc, ac)
                        : DecodeBlockCoeffs<P, TxNormal>(ref c, block, set, a[x] + l[y], Vp9Tables.Scans[scanSet + type], Vp9Tables.ScansNb[scanSet + type], bands, dc, ac);
                    a[x] = l[y] = (byte)(e != 0 ? 1 : 0);
                    any |= e != 0;
                    eobs[(at >> 4) + n] = (ushort)e;
                }
            if (step > 1)
            {
                Splat(a, endX, step);
                Splat(l, endY, step);
            }
        }
        return any;
    }
}
