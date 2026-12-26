// Port of the VLC tables of libavcodec/mpeg12.c (LGPL-2.1-or-later).
using System.Runtime.CompilerServices;

namespace SharpFF.Codec.MpegVideo;

[Flags]
internal enum MbType
{
    Intra = 1, Mv16x16 = 1 << 3, Mv16x8 = 1 << 4, Interlaced = 1 << 7, ZeroMv = 1 << 9, Cbp = 1 << 10, Quant = 1 << 11,
    Forward = 1 << 12, Backward = 1 << 13, Bidir = Forward | Backward, Skip = 1 << 17,
}

/// <summary>MPEG-1/2 variable length code tables, shared by every decoder that uses them (mpeg1/2, mdec, ipu ...).</summary>
public static class Mpeg12Vlc
{
    /// <summary>First level index width of the run/level tables (TEX_VLC_BITS).</summary>
    internal const int TexBits = 9;
    /// <summary>Level values with a special meaning: 0 = escape, <see cref="Eob"/> = end of block.</summary>
    internal const int Eob = 127;

    /// <summary>
    /// Run/level tables. Entry: level &lt;&lt; 16 | run &lt;&lt; 8 | (byte)length. A negative length means: skip 9 bits and index the
    /// subtable at offset (level) with -length bits. Invalid codes have length 0 and run 65, which overflows the scan index.
    /// </summary>
    internal static readonly int[] Rl1 = InitRl(Mpeg12Data.Mpeg1Vlc), Rl2 = InitRl(Mpeg12Data.Mpeg2Vlc);

    internal static readonly Vlc DcLum = Vlc.Create(9, Mpeg12Data.DcLumBits, Widen(Mpeg12Data.DcLumCode));
    internal static readonly Vlc DcChroma = Vlc.Create(9, Mpeg12Data.DcChromaBits, Widen(Mpeg12Data.DcChromaCode));
    internal static readonly Vlc Mv = Pairs(8, Mpeg12Data.MbMotionVector);
    internal static readonly Vlc MbIncr = Pairs(9, Mpeg12Data.MbAddrIncr);
    internal static readonly Vlc MbPat = Pairs(9, Mpeg12Data.MbPat);

    internal static readonly Vlc MbPType = Pairs(6, [3, 5, 1, 2, 1, 3, 1, 1, 1, 6, 1, 5, 2, 5],
        MbType.Intra,
        MbType.Forward | MbType.Cbp | MbType.ZeroMv | MbType.Mv16x16,
        MbType.Forward,
        MbType.Forward | MbType.Cbp,
        MbType.Quant | MbType.Intra,
        MbType.Quant | MbType.Forward | MbType.Cbp | MbType.ZeroMv | MbType.Mv16x16,
        MbType.Quant | MbType.Forward | MbType.Cbp);

    internal static readonly Vlc MbBType = Pairs(6, [3, 5, 2, 3, 3, 3, 2, 4, 3, 4, 2, 2, 3, 2, 1, 6, 2, 6, 3, 6, 2, 5],
        MbType.Intra,
        MbType.Backward,
        MbType.Backward | MbType.Cbp,
        MbType.Forward,
        MbType.Forward | MbType.Cbp,
        MbType.Bidir,
        MbType.Bidir | MbType.Cbp,
        MbType.Quant | MbType.Intra,
        MbType.Quant | MbType.Backward | MbType.Cbp,
        MbType.Quant | MbType.Forward | MbType.Cbp,
        MbType.Quant | MbType.Bidir | MbType.Cbp);

    private static uint[] Widen(ReadOnlySpan<ushort> s)
    {
        var r = new uint[s.Length];
        for (int i = 0; i < r.Length; i++) r[i] = s[i];
        return r;
    }

    private static Vlc Pairs(int bits, ReadOnlySpan<byte> codeLen, params ReadOnlySpan<MbType> symbols)
    {
        int n = codeLen.Length / 2;
        var codes = new uint[n];
        var lens = new byte[n];
        var syms = new int[n];
        for (int i = 0; i < n; i++) (codes[i], lens[i], syms[i]) = (codeLen[2 * i], codeLen[2 * i + 1], symbols.IsEmpty ? i : (int)symbols[i]);
        return Vlc.Create(bits, lens, codes, syms);
    }

    /// <summary>ff_init_2d_vlc_rl.</summary>
    private static int[] InitRl(ReadOnlySpan<byte> table)
    {
        var t = (int[])Pairs(TexBits, table).Table.Clone();
        int n = Mpeg12Data.Run.Length;
        for (int i = 0; i < t.Length; i++)
        {
            int len = (sbyte)t[i], sym = t[i] >> 8, run, level;
            if (len == 0) (run, level) = (65, 64);
            else if (len < 0) (run, level) = (0, sym);
            else if (sym == n) (run, level) = (65, 0);
            else if (sym == n + 1) (run, level) = (0, Eob);
            else (run, level) = (Mpeg12Data.Run[sym] + 1, Mpeg12Data.Level[sym]);
            t[i] = level << 16 | run << 8 | (byte)len;
        }
        return t;
    }

    /// <summary>decode_dc: the DC differential.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ReadDc(ref BitReader br, int component)
    {
        int n = br.ReadVlc(component == 0 ? DcLum : DcChroma);
        if (n <= 0) return 0;
        int v = (int)br.Read(n);
        return (v >> (n - 1)) != 0 ? v : v - (1 << n) + 1;
    }

    /// <summary>
    /// ff_mpeg1_decode_block_intra. block must be zeroed; scan and matrix use the block's own coefficient order.
    /// index: 0-3 luma, 4 Cb, 5 Cr. Returns false for damaged data.
    /// </summary>
    public static bool DecodeMpeg1Intra(ref BitReader reader, ReadOnlySpan<ushort> matrix, ReadOnlySpan<byte> scan, Span<int> lastDc, Span<short> block, int index, int qscale)
    {
        block = block[..64];
        matrix = matrix[..64];
        scan = scan[..64];
        int component = index <= 3 ? 0 : index - 3;
        int dc = lastDc[component] += ReadDc(ref reader, component);
        block[0] = (short)(dc * matrix[0]);
        var br = reader;
        int[] rl = Rl1;
        int i = 0;
        ulong c = br.PeekCache();
        while (c >> 62 != 2)
        {
            int e = rl[(int)(c >> (64 - TexBits))], len = (sbyte)e;
            if (len < 0)
            {
                br.SkipUnchecked(TexBits);
                c <<= TexBits;
                e = rl[(e >> 16) + (int)(c >> (64 + len))];
                len = (sbyte)e;
            }
            int level = e >> 16, j;
            i += (byte)(e >> 8);
            if (level != 0)
            {
                if (i > 63) return false;
                c <<= len;
                int sign = (int)((long)c >> 63);
                br.SkipUnchecked(len + 1);
                j = scan[i];
                level = (level * qscale * matrix[j & 63]) >> 4;
                level = (((level - 1) | 1) ^ sign) - sign;
            }
            else
            {
                i -= 65;
                br.SkipUnchecked(len);
                level = ReadMpeg1Escape(ref br, ref i);
                if (i > 63) return false;
                j = scan[i];
                if (level < 0) level = -(((-level * qscale * matrix[j & 63]) >> 4) - 1 | 1);
                else level = ((level * qscale * matrix[j & 63]) >> 4) - 1 | 1;
            }
            block[j & 63] = (short)level;
            c = br.PeekCache();
        }
        br.SkipUnchecked(2);
        reader = br;
        return true;
    }

    /// <summary>MPEG-1 escape: 6 bits run, 8 or 16 bits level.</summary>
    internal static int ReadMpeg1Escape(ref BitReader br, ref int i)
    {
        i += (int)br.Read(6) + 1;
        int level = br.ReadSigned(8);
        if (level == -128) level = (int)br.Read(8) - 256;
        else if (level == 0) level = (int)br.Read(8);
        return level;
    }
}
