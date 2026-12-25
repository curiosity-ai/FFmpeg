// Port of libavcodec/h264_cavlc.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

using FFmpeg.Codec.Dsp;

namespace FFmpeg.Codec.H264;

/// <summary>Lazily built CAVLC tables; entries are (value &lt;&lt; 8) | length as in <see cref="Vlc"/>.</summary>
internal static class CavlcTables
{
    private static int[] Build(int bits, ReadOnlySpan<byte> len, ReadOnlySpan<byte> codes)
    {
        var c = new uint[codes.Length];
        for (int i = 0; i < c.Length; i++) c[i] = codes[i];
        return Vlc.Create(bits, len, c).Table;
    }

    private static int[][] BuildAll(int count, int first, int bits, int stride, ReadOnlySpan<byte> len, ReadOnlySpan<byte> codes)
    {
        var r = new int[first + count][];
        for (int i = 0; i < first; i++) r[i] = [];
        for (int i = 0; i < count; i++) r[first + i] = Build(bits, len.Slice(i * stride, stride), codes.Slice(i * stride, stride));
        return r;
    }

    public static readonly int[] ChromaDcToken = Build(8, H264Tables.ChromaDcCoeffTokenLen, H264Tables.ChromaDcCoeffTokenBits);
    public static readonly int[] Chroma422DcToken = Build(13, H264Tables.Chroma422DcCoeffTokenLen, H264Tables.Chroma422DcCoeffTokenBits);
    private static readonly int[][] s_token = BuildAll(4, 0, 8, 68, H264Tables.CoeffTokenLen, H264Tables.CoeffTokenBits);
    /// <summary>Indexed by the predicted number of coefficients.</summary>
    public static readonly int[][] Token =
    [
        s_token[0], s_token[0], s_token[1], s_token[1], s_token[2], s_token[2], s_token[2], s_token[2],
        s_token[3], s_token[3], s_token[3], s_token[3], s_token[3], s_token[3], s_token[3], s_token[3],
        s_token[3], s_token[3], s_token[3], s_token[3], s_token[3], s_token[3], s_token[3], s_token[3],
        s_token[3], s_token[3], s_token[3], s_token[3], s_token[3], s_token[3], s_token[3], s_token[3],
    ];
    public static readonly int[][] TotalZeros = BuildAll(15, 1, 9, 16, H264Tables.TotalZerosLen, H264Tables.TotalZerosBits);
    public static readonly int[][] ChromaDcTotalZeros = BuildAll(3, 1, 3, 4, H264Tables.ChromaDcTotalZerosLen, H264Tables.ChromaDcTotalZerosBits);
    public static readonly int[][] Chroma422DcTotalZeros = BuildAll(7, 1, 5, 8, H264Tables.Chroma422DcTotalZerosLen, H264Tables.Chroma422DcTotalZerosBits);
    /// <summary>run_before for 1..6 zeros left with 3 bits, 7 and more with 6 bits and one subtable level.</summary>
    public static readonly int[][] Run = BuildRun();
    /// <summary>[min(zeros left, 7) * 64 + bits] = run_before | length &lt;&lt; 4; zero for longer and for invalid codes.</summary>
    public static readonly byte[] ShortRun = BuildFlat(8, 1, 6, z => z < 7 ? 3 : 6, Run);
    /// <summary>[coefficients * 512 + bits] = total_zeros | length &lt;&lt; 4; zero for invalid codes.</summary>
    public static readonly byte[] ShortTotalZeros = BuildFlat(16, 1, 9, _ => 9, TotalZeros);
    /// <summary>[suffix_length * 256 + bits] = level | length &lt;&lt; 16.</summary>
    public static readonly (sbyte Level, byte Len)[] Level = BuildLevel();

    private static int[][] BuildRun()
    {
        var r = new int[16][];
        r[0] = [];
        for (int i = 1; i < 7; i++) r[i] = Build(3, H264Tables.RunLen.Slice((i - 1) * 16, 7), H264Tables.RunBits.Slice((i - 1) * 16, 7));
        r[7] = Build(6, H264Tables.RunLen.Slice(6 * 16, 16), H264Tables.RunBits.Slice(6 * 16, 16));
        for (int i = 8; i < 16; i++) r[i] = r[7];
        return r;
    }

    /// <summary>Joins VLC tables: the symbols of all codes of at most <paramref name="bits"/> bits.</summary>
    private static byte[] BuildFlat(int count, int first, int bits, Func<int, int> tableBits, int[][] tables)
    {
        var t = new byte[count << bits];
        for (int i = first; i < count; i++)
            for (int k = 0; k < 1 << bits; k++)
            {
                int e = tables[i][k >> (bits - tableBits(i))], len = (sbyte)e;
                if (len > 0 && e >= 0) t[(i << bits) + k] = (byte)(e >> 8 | len << 4);
            }
        return t;
    }

    private static (sbyte, byte)[] BuildLevel()
    {
        var t = new (sbyte, byte)[8 * 256];
        for (int sl = 0; sl < 7; sl++)
            for (int i = 0; i < 256; i++)
            {
                int prefix = 8 - BitOperations.Log2((uint)(2 * i) | 1);
                if (prefix + 1 + sl <= 8)
                {
                    int code = (prefix << sl) + (i >> (BitOperations.Log2((uint)i | 1) - sl)) - (1 << sl);
                    int mask = -(code & 1);
                    code = (((2 + code) >> 1) ^ mask) - mask;
                    t[sl * 256 + i] = ((sbyte)code, (byte)(prefix + 1 + sl));
                }
                else if (prefix + 1 <= 8) t[sl * 256 + i] = ((sbyte)(prefix + 100), (byte)(prefix + 1));
                else t[sl * 256 + i] = (8 + 100, 8);
            }
        return t;
    }
}

/// <summary>Coefficient scans, transposed as in init_scan_tables; the Raw variants are used for lossless macroblocks.</summary>
internal static class H264Scans
{
    private static byte[] T4(ReadOnlySpan<byte> s)
    {
        // damaged 15 coefficient blocks reach one entry further, which in the C struct is the first entry of the next table: 0
        var r = new byte[17];
        for (int i = 0; i < 16; i++) r[i] = (byte)((s[i] >> 2) | ((s[i] << 2) & 0xF));
        return r;
    }

    private static byte[] T8(ReadOnlySpan<byte> s)
    {
        var r = new byte[64];
        for (int i = 0; i < 64; i++) r[i] = (byte)((s[i] >> 3) | ((s[i] & 7) << 3));
        return r;
    }

    public static readonly byte[] Zigzag = T4(H264Tables.ZigzagScan), Field = T4(H264Tables.FieldScan);
    public static readonly byte[] Zigzag8 = T8(H264Tables.ZigzagDirect), Field8 = T8(H264Tables.FieldScan8x8);
    public static readonly byte[] ZigzagRaw = [.. H264Tables.ZigzagScan[..16], 0], FieldRaw = [.. H264Tables.FieldScan[..16], 0];
    public static readonly byte[] Zigzag8Raw = H264Tables.ZigzagDirect[..64].ToArray(), Field8Raw = H264Tables.FieldScan8x8[..64].ToArray();
    public static readonly byte[] ChromaDc = [0, 16, 32, 48];
    public static readonly byte[] Chroma422Dc = [0 * 16, 2 * 16, 1 * 16, 4 * 16, 6 * 16, 3 * 16, 5 * 16, 7 * 16];

    /// <summary>Entries before a table that the runs of a damaged CAVLC block can reach.</summary>
    public const int Lead = 8;
    /// <summary>Offsets into <see cref="Cavlc"/>; <see cref="Q0"/> is added for a qscale of 0.</summary>
    public const int Zigzag4At = 16, Zigzag8At = 96, Field4At = 160, Field8At = 240, Q0 = 288;
    /// <summary>
    /// All scans in the order of the C struct, from scan_padding on: damaged blocks store coefficients at positions from the table before.
    /// The second one is for streams with lossless macroblocks.
    /// </summary>
    public static readonly byte[] Cavlc = Join(false), CavlcBypass = Join(true);
    public static readonly byte[] ChromaDcCavlc = [.. new byte[Lead], .. ChromaDc], Chroma422DcCavlc = [.. new byte[Lead], .. Chroma422Dc];

    private static byte[] Join(bool bypass)
    {
        byte[] normal = [.. Zigzag[..16], .. Zigzag8, .. T8(H264Tables.ZigzagScan8x8Cavlc), .. Field[..16], .. Field8, .. T8(H264Tables.FieldScan8x8Cavlc)];
        byte[] raw = [.. ZigzagRaw[..16], .. Zigzag8Raw, .. H264Tables.ZigzagScan8x8Cavlc[..64], .. FieldRaw[..16], .. Field8Raw, .. H264Tables.FieldScan8x8Cavlc[..64]];
        return [.. new byte[16], .. normal, .. bypass ? raw : normal, .. new byte[16]];
    }
}

internal sealed partial class H264Slice
{
    private const int LumaDcIndex = 48, ChromaDcIndex = 49;
    private int _pcmPos;
    private byte[] _pcmBuf = [];
    private readonly int[] _levels = new int[16];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Show32(byte[] buf, int pos) =>
        BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(pos >> 3, 4)) << (pos & 7);

    /// <summary>get_vlc2 with at most one subtable level; returns the symbol or a negative value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetVlc(byte[] buf, ref int pos, int[] table, int bits)
    {
        uint w = Show32(buf, pos);
        int e = table[(int)(w >> (32 - bits))];
        int len = (sbyte)e;
        if (len < 0)
        {
            pos += bits;
            e = table[(e >> 8) + (int)(w << bits >> (32 + len))];
            len = (sbyte)e;
        }
        pos += len;
        return e >> 8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int LevelPrefix(byte[] buf, ref int pos)
    {
        int log = 32 - BitOperations.Log2(Show32(buf, pos) | 1);
        pos += log;
        return log - 1;
    }

    /// <summary>
    /// decode_residual. <paramref name="qmul"/> is null for DC blocks, <paramref name="scan"/> starts <see cref="H264Scans.Lead"/> entries
    /// before the table. As in C, the coefficients of a block with too many zeros are stored: they are added to a later macroblock.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool DecodeResidual(ref H264Bits gb, int blk, int n, ReadOnlySpan<byte> scan, int[]? qmul, int qoff, int maxCoeff)
    {
        byte[] buf = gb.Buf;
        int pos = gb.Pos;
        if (pos > gb.End + 1400) return false; // stay inside the padding; the overread is reported after the macroblock
        int token, s8 = Scan8[n & 63];
        if (maxCoeff <= 8)
            token = maxCoeff == 4 ? GetVlc(buf, ref pos, CavlcTables.ChromaDcToken, 8) : GetVlc(buf, ref pos, CavlcTables.Chroma422DcToken, 13);
        else
        {
            int c8 = n >= LumaDcIndex ? Scan8[(n - LumaDcIndex) * 16] : s8;
            int i = _nnzCache[c8 - 1] + _nnzCache[c8 - 8];
            if (i < 64) i = (i + 1) >> 1;
            token = GetVlc(buf, ref pos, CavlcTables.Token[i & 31], 8);
        }
        int total = token >> 2;
        _nnzCache[s8] = (byte)total;
        if (total == 0)
        {
            gb.Pos = pos;
            return true;
        }
        if ((uint)total > (uint)maxCoeff) return false;

        Span<int> level = _levels;
        int t1 = token & 3;
        uint w = Show32(buf, pos);
        pos += t1;
        level[0] = 1 - (int)(w >> 31 << 1);
        level[1] = 1 - (int)((w >> 30 & 1) << 1);
        level[2] = 1 - (int)((w >> 29 & 1) << 1);
        if (t1 < total && (pos = DecodeLevels(buf, pos, level, t1, total)) < 0) return false;

        // the zeros and all runs of a block fit in the bits of one load
        int zerosLeft = 0;
        ulong bits = Show64(buf, pos);
        if (total != maxCoeff)
        {
            if (maxCoeff > 8)
            {
                int e = CavlcTables.ShortTotalZeros[(total << 9) + (int)(bits >> 55)];
                if (e != 0)
                {
                    zerosLeft = e & 15;
                    pos += e >> 4;
                    bits <<= e >> 4;
                }
                else
                {
                    zerosLeft = GetVlc(buf, ref pos, CavlcTables.TotalZeros[total], 9);
                    bits = Show64(buf, pos);
                }
            }
            else
            {
                zerosLeft = maxCoeff == 4 ? GetVlc(buf, ref pos, CavlcTables.ChromaDcTotalZeros[total], 3) : GetVlc(buf, ref pos, CavlcTables.Chroma422DcTotalZeros[total], 5);
                bits = Show64(buf, pos);
            }
        }
        int p = H264Scans.Lead + zerosLeft + total - 1;
        if ((uint)p >= (uint)scan.Length) return false;
        var mb = (n >= LumaDcIndex && maxCoeff == 16 ? _mbLumaDc : _mb).AsSpan(blk);
        bool hi = _bitDepth > 8;
        var q = qmul is null ? default : qmul.AsSpan(qoff);
        var runs = CavlcTables.ShortRun;
        for (int i = 0; ; )
        {
            int at = scan[p], v = level[i & 15];
            // an invalid total_zeros or run code leads to entries before the table, which can be outside of the block: an error in C, too
            if (qmul is not null)
            {
                if ((uint)at >= (uint)q.Length) return false;
                v = (int)((uint)v * (uint)q[at] + 32) >> 6;
            }
            if ((uint)at >= (uint)mb.Length) return false;
            mb[at] = hi ? v : (short)v;
            if (++i >= total) break;
            if (zerosLeft > 0)
            {
                int e = runs[(Math.Min(zerosLeft, 7) << 6) + (int)(bits >> 58)], run = e & 15;
                if (e != 0)
                {
                    pos += e >> 4;
                    bits <<= e >> 4;
                }
                else
                {
                    run = zerosLeft < 7 ? GetVlc(buf, ref pos, CavlcTables.Run[zerosLeft], 3) : GetVlc(buf, ref pos, CavlcTables.Run[7], 6);
                    bits = Show64(buf, pos);
                }
                zerosLeft -= run;
                p -= run;
            }
            if ((uint)--p >= (uint)scan.Length) return false;
        }
        gb.Pos = pos;
        return zerosLeft >= 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Show64(byte[] buf, int pos) => BinaryPrimitives.ReadUInt64BigEndian(new ReadOnlySpan<byte>(buf, pos >> 3, 8)) << (pos & 7);

    /// <summary>Reads the levels after the trailing ones; returns the new position, or -1.</summary>
    private static int DecodeLevels(byte[] buf, int pos, Span<int> level, int t1, int total)
    {
        ReadOnlySpan<int> limit = [0, 3, 6, 12, 24, 48, int.MaxValue, int.MaxValue];
        var tab = CavlcTables.Level;
        int suffix = total > 10 && t1 < 3 ? 1 : 0;
        uint w = Show32(buf, pos);
        var (lv, len) = tab[suffix * 256 + (int)(w >> 24)];
        int code = lv, prefix;
        pos += len;
        if (code >= 100)
        {
            prefix = code - 100;
            if (prefix == 8) prefix += LevelPrefix(buf, ref pos);
            if (prefix < 14) code = suffix != 0 ? (prefix << 1) + Bits(buf, ref pos, 1) : prefix;
            else if (prefix == 14) code = suffix != 0 ? (prefix << 1) + Bits(buf, ref pos, 1) : prefix + Bits(buf, ref pos, 4);
            else
            {
                code = 30;
                if (prefix >= 16)
                {
                    if (prefix > 25 + 3) return -1;
                    code += (1 << (prefix - 3)) - 4096;
                }
                code += Bits(buf, ref pos, prefix - 3);
            }
            if (t1 < 3) code += 2;
            suffix = 2;
            int mask = -(code & 1);
            level[t1] = (((2 + code) >> 1) ^ mask) - mask;
        }
        else
        {
            if (t1 < 3) code += (code >> 31) | 1;
            suffix = (uint)(code + 3) > 6u ? 2 : 1;
            level[t1] = code;
        }
        for (int i = t1 + 1; i < total; i++)
        {
            w = Show32(buf, pos);
            (lv, len) = tab[suffix * 256 + (int)(w >> 24)];
            code = lv;
            pos += len;
            if (code >= 100)
            {
                prefix = code - 100;
                if (prefix == 8) prefix += LevelPrefix(buf, ref pos);
                if (prefix < 15) code = (prefix << suffix) + Bits(buf, ref pos, suffix);
                else
                {
                    code = 15 << suffix;
                    if (prefix >= 16)
                    {
                        if (prefix > 25 + 3) return -1;
                        code += (1 << (prefix - 3)) - 4096;
                    }
                    code += Bits(buf, ref pos, prefix - 3);
                }
                int mask = -(code & 1);
                code = (((2 + code) >> 1) ^ mask) - mask;
            }
            level[i & 15] = code;
            int lim = limit[suffix & 7];
            if ((uint)(lim + code) > 2u * (uint)lim) suffix++;
        }
        return pos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Bits(byte[] buf, ref int pos, int n)
    {
        int v = (int)(Show32(buf, pos) >> (32 - n));
        pos += n;
        return v;
    }

    private void ClearNnz(int p)
    {
        Wr32(_nnzCache, p, 0);
        Wr32(_nnzCache, p + 8, 0);
        Wr32(_nnzCache, p + 16, 0);
        Wr32(_nnzCache, p + 24, 0);
    }

    /// <summary>decode_luma_residual; returns the new cbp or -1.</summary>
    private int DecodeLumaResidualCavlc(ref H264Bits gb, byte[] scans, int at4, int at8, int mbType, int cbp, int p)
    {
        int qp = p == 0 ? Qscale : p == 1 ? ChromaQp0 : ChromaQp1;
        var scan = scans.AsSpan(at4 - H264Scans.Lead, H264Scans.Lead + 17);
        if ((mbType & Mb.Intra16x16) != 0)
        {
            _mbLumaDc.AsSpan(p * 16, 16).Clear();
            if (!DecodeResidual(ref gb, p * 16, LumaDcIndex + p, scan, null, 0, 16)) return -1;
            if ((cbp & 15) == 0)
            {
                ClearNnz(Scan8[p * 16]);
                return 0;
            }
            for (int i = 0; i < 16; i++)
                if (!DecodeResidual(ref gb, 16 * (i + p * 16), i + p * 16, scan[1..], _pps.Dequant4[p], qp * 16, 15)) return -1;
            return 0xf;
        }
        int cqm = ((mbType & Mb.Intra) != 0 ? 0 : 3) + p, newCbp = 0;
        for (int i8 = 0; i8 < 4; i8++)
        {
            int nnz = Scan8[4 * i8 + p * 16];
            if ((cbp & (1 << i8)) == 0)
            {
                _nnzCache[nnz] = _nnzCache[nnz + 1] = _nnzCache[nnz + 8] = _nnzCache[nnz + 9] = 0;
                continue;
            }
            if ((mbType & Mb.Dct8x8) != 0)
            {
                for (int i4 = 0; i4 < 4; i4++)
                    if (!DecodeResidual(ref gb, 64 * i8 + 256 * p, i4 + 4 * i8 + p * 16, scans.AsSpan(at8 + 16 * i4 - H264Scans.Lead, H264Scans.Lead + 16), _pps.Dequant8[cqm], qp * 64, 16)) return -1;
                _nnzCache[nnz] += (byte)(_nnzCache[nnz + 1] + _nnzCache[nnz + 8] + _nnzCache[nnz + 9]);
                newCbp |= (_nnzCache[nnz] != 0 ? 1 : 0) << i8;
            }
            else
                for (int i4 = 0; i4 < 4; i4++)
                {
                    int index = i4 + 4 * i8 + p * 16;
                    if (!DecodeResidual(ref gb, 16 * index, index, scan, _pps.Dequant4[cqm], qp * 16, 16)) return -1;
                    newCbp |= _nnzCache[Scan8[index]] << i8;
                }
        }
        return newCbp;
    }

    /// <summary>ref_idx: te(v) for up to two references, ue(v) otherwise; -1 on overflow.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadRefCavlc(int refCount)
    {
        if (refCount == 1) return 0;
        if (refCount == 2) return Gb.Get1() ^ 1;
        int v = Gb.Ue31();
        return (uint)v >= (uint)refCount ? -1 : v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int AddMvdCavlc(int mv) => Gb.AddSe2(mv);

    private bool ApplyDquant(int dquant)
    {
        int maxQp = 51 + 6 * (_bitDepth - 8);
        Qscale += dquant;
        if ((uint)Qscale > (uint)maxQp)
        {
            if (Qscale < 0) Qscale += maxQp + 1;
            else Qscale -= maxQp + 1;
            if ((uint)Qscale > (uint)maxQp)
            {
                Qscale = maxQp;
                return false;
            }
        }
        ChromaQp0 = ChromaQp(_pps, 0, Qscale);
        ChromaQp1 = ChromaQp(_pps, 1, Qscale);
        return true;
    }

    /// <summary>Resolves mb_type to flags; the partition count of 0 means intra. False if out of range.</summary>
    private bool ResolveIntraType(int type, out int mbType, out int cbp)
    {
        mbType = cbp = 0;
        if ((uint)type > 25) return false;
        mbType = H264Tables.IMbTypeInfo[type * 3];
        _intra16x16PredMode = H264Tables.IMbTypeInfo[type * 3 + 1];
        cbp = H264Tables.IMbTypeInfo[type * 3 + 2];
        return true;
    }

    private bool DecodeMbCavlc<C>() where C : struct, IMbConfig
    {
        int mbXy = MbXy = MbX + MbY * _mbStride + _mbBias;
        bool dct8Allowed = _transform8x8, decodeChroma = _chromaIdc is 1 or 2;
        if (SliceTypeNos != TypeI)
        {
            if (_mbSkipRun == -1)
            {
                uint run = Gb.UeLong();
                if (run > (uint)(_mbWidth * _mbHeight)) return false;
                _mbSkipRun = (int)run;
            }
            if (_mbSkipRun-- != 0)
            {
                if (C.Mbaff && (MbY & 1) == 0 && _mbSkipRun == 0) MbField = Gb.Get1() != 0;
                DecodeMbSkip<C>();
                return true;
            }
        }
        if (C.Mbaff && (MbY & 1) == 0) MbField = Gb.Get1() != 0;
        _prevMbSkipped = false;

        int type = Gb.Ue(), partitions = 0, mbType, cbp = 0;
        if (SliceTypeNos == TypeB && (uint)type < 23)
        {
            partitions = H264Tables.BMbTypeInfo[type * 2 + 1];
            mbType = H264Tables.BMbTypeInfo[type * 2];
        }
        else if (SliceTypeNos == TypeP && (uint)type < 5)
        {
            partitions = H264Tables.PMbTypeInfo[type * 2 + 1];
            mbType = H264Tables.PMbTypeInfo[type * 2];
        }
        else
        {
            if (SliceTypeNos == TypeB) type -= 23;
            else if (SliceTypeNos == TypeP) type -= 5;
            else if (SliceType == 5 && type != 0) type--;
            if (!ResolveIntraType(type, out mbType, out cbp)) return false;
        }
        if (MbField) mbType |= Mb.Interlaced;
        _sliceTab[mbXy] = (ushort)SliceNum;

        if ((mbType & Mb.IntraPcm) != 0) return ReadPcmCavlc(mbType);

        FillDecodeNeighbors<C>(mbType);
        FillDecodeCaches<C>(mbType);
        if ((mbType & Mb.Intra) != 0)
        {
            if (!ReadIntraPredCavlc(ref mbType, dct8Allowed, decodeChroma)) return false;
        }
        else if (partitions == 4)
        {
            if (!ReadSubMbCavlc<C>(ref mbType, ref dct8Allowed)) return false;
        }
        else if ((mbType & Mb.Direct2) != 0)
        {
            PredDirectMotion(ref mbType);
            dct8Allowed &= _sps.Direct8x8Inference;
        }
        else if (!ReadPartitionsCavlc<C>(mbType)) return false;
        if (Mb.IsInter(mbType)) WriteBackMotion<C>(mbType);

        if ((mbType & Mb.Intra16x16) == 0)
        {
            cbp = Gb.Ue();
            bool i4 = (mbType & Mb.Intra4x4) != 0;
            if (decodeChroma)
            {
                if ((uint)cbp > 47) return false;
                cbp = i4 ? H264Tables.GolombToIntra4x4Cbp[cbp] : H264Tables.GolombToInterCbp[cbp];
            }
            else
            {
                if ((uint)cbp > 15) return false;
                cbp = i4 ? H264Tables.GolombToIntra4x4CbpGray[cbp] : H264Tables.GolombToInterCbpGray[cbp];
            }
        }
        else if (!decodeChroma && cbp > 15) return false;
        if (dct8Allowed && (cbp & 15) != 0 && (mbType & Mb.Intra) == 0 && Gb.Get1() != 0) mbType |= Mb.Dct8x8;
        _cbp = cbp;
        _cbpTab[mbXy] = (ushort)cbp;
        _mbType[mbXy] = mbType;

        if (cbp != 0 || (mbType & Mb.Intra16x16) != 0)
        {
            bool ok;
            if (!DataPartitioning) ok = DecodeResidualsCavlc(ref Gb, mbType, cbp);
            else if ((mbType & Mb.Intra) != 0) ok = DpbAvailable && DecodeResidualsCavlc(ref GbDpb, mbType, cbp);
            else ok = DpcAvailable && DecodeResidualsCavlc(ref GbDpc, mbType, cbp);
            if (!ok) return false;
        }
        else
        {
            ClearNnz(Scan8[0]);
            ClearNnz(Scan8[16]);
            ClearNnz(Scan8[32]);
        }
        _qscaleTab[mbXy] = (byte)Qscale;
        WriteBackNonZeroCount();
        return true;
    }

    private bool DecodeResidualsCavlc(ref H264Bits gb, int mbType, int cbp)
    {
        if (!ApplyDquant(Gb.Se())) return false;
        bool field = (mbType & Mb.Interlaced) != 0;
        byte[] scans = _sps.TransformBypass ? H264Scans.CavlcBypass : H264Scans.Cavlc;
        int q0 = Qscale == 0 ? H264Scans.Q0 : 0, at4 = q0 + (field ? H264Scans.Field4At : H264Scans.Zigzag4At), at8 = q0 + (field ? H264Scans.Field8At : H264Scans.Zigzag8At);
        int r = DecodeLumaResidualCavlc(ref gb, scans, at4, at8, mbType, cbp, 0);
        if (r < 0) return false;
        _cbpTab[MbXy] |= (ushort)(r << 12);
        if (_chromaIdc == 3)
            return DecodeLumaResidualCavlc(ref gb, scans, at4, at8, mbType, cbp, 1) >= 0 &&
                   DecodeLumaResidualCavlc(ref gb, scans, at4, at8, mbType, cbp, 2) >= 0;
        int n = _chromaIdc;
        if ((cbp & 0x30) != 0)
            for (int c = 0; c < 2; c++)
                if (!DecodeResidual(ref gb, 256 + 256 * c, ChromaDcIndex + c, n == 2 ? H264Scans.Chroma422DcCavlc : H264Scans.ChromaDcCavlc, null, 0, 4 * n)) return false;
        if ((cbp & 0x20) != 0)
        {
            for (int c = 0; c < 2; c++)
            {
                int[] qmul = _pps.Dequant4[c + 1 + ((mbType & Mb.Intra) != 0 ? 0 : 3)];
                int qp = c == 0 ? ChromaQp0 : ChromaQp1;
                for (int i = 0; i < 4 * n; i++)
                {
                    if (!DecodeResidual(ref gb, 256 * (1 + c) + 16 * i, 16 + 16 * c + i + (i & 4), scans.AsSpan(at4 + 1 - H264Scans.Lead, H264Scans.Lead + 16), qmul, qp * 16, 15)) return false;
                }
            }
        }
        else
        {
            ClearNnz(Scan8[16]);
            ClearNnz(Scan8[32]);
        }
        return true;
    }

    private bool ReadPcmCavlc(int mbType)
    {
        if (!DataPartitioning) return ReadPcm(ref Gb, mbType);
        return DpbAvailable && ReadPcm(ref GbDpb, mbType);
    }

    private static int PcmSamples(int chromaIdc) => chromaIdc switch { 0 => 256, 1 => 384, 2 => 512, _ => 768 };

    private bool ReadPcm(ref H264Bits gb, int mbType)
    {
        int bits = PcmSamples(_chromaIdc) * _bitDepth;
        gb.Pos = (gb.Pos + 7) & ~7;
        if (gb.Left < bits) return false;
        _pcmBuf = gb.Buf;
        _pcmPos = gb.Pos;
        gb.Pos += bits;
        _qscaleTab[MbXy] = 0;
        Simd.Fill(_nnzTab.AsSpan(MbXy * 48, 48), 16);
        _mbType[MbXy] = mbType;
        return true;
    }

    private bool ReadIntraPredCavlc(ref int mbType, bool dct8Allowed, bool decodeChroma)
    {
        if ((mbType & Mb.Intra4x4) != 0)
        {
            int di = 1;
            if (dct8Allowed && Gb.Get1() != 0)
            {
                mbType |= Mb.Dct8x8;
                di = 4;
            }
            for (int i = 0; i < 16; i += di)
            {
                int mode = PredIntraMode(i);
                if (Gb.Get1() == 0)
                {
                    int rem = Gb.Get(3);
                    mode = rem + (rem >= mode ? 1 : 0);
                }
                int p = Scan8[i];
                _intraModeCache[p] = (sbyte)mode;
                if (di == 4) _intraModeCache[p + 1] = _intraModeCache[p + 8] = _intraModeCache[p + 9] = (sbyte)mode;
            }
            WriteBackIntraPredMode();
            if (!CheckIntra4x4PredMode()) return false;
        }
        else if ((_intra16x16PredMode = CheckIntraPredMode(_intra16x16PredMode, false)) < 0) return false;
        if (!decodeChroma)
        {
            _chromaPredMode = 6;
            return true;
        }
        return (_chromaPredMode = CheckIntraPredMode(Gb.Ue31(), true)) >= 0;
    }

    /// <summary>ff_h264_check_intra4x4_pred_mode.</summary>
    private bool CheckIntra4x4PredMode()
    {
        ReadOnlySpan<sbyte> top = [-1, 0, 9, -1, -1, -1, -1, -1, 0, 0, 0, 0], left = [0, -1, 10, 0, -1, -1, -1, 0, -1, 11, 11, 11];
        sbyte[] c = _intraModeCache;
        if ((_topSamples & 0x8000) == 0)
            for (int i = 0; i < 4; i++)
            {
                int s = top[c[S0 + i]];
                if (s < 0) return false;
                if (s != 0) c[S0 + i] = (sbyte)s;
            }
        if ((_leftSamples & 0x8888) != 0x8888)
        {
            ReadOnlySpan<int> mask = [0x8000, 0x2000, 0x80, 0x20];
            for (int i = 0; i < 4; i++)
                if ((_leftSamples & mask[i]) == 0)
                {
                    int s = left[c[S0 + 8 * i]];
                    if (s < 0) return false;
                    if (s != 0) c[S0 + 8 * i] = (sbyte)s;
                }
        }
        return true;
    }

    /// <summary>ff_h264_check_intra_pred_mode.</summary>
    private int CheckIntraPredMode(int mode, bool chroma)
    {
        ReadOnlySpan<sbyte> top = [4, 1, -1, -1], left = [5, -1, 2, -1];
        if ((uint)mode > 3) return -1;
        if ((_topSamples & 0x8000) == 0 && (mode = top[mode]) < 0) return -1;
        if ((_leftSamples & 0x8080) != 0x8080)
        {
            if ((uint)mode > 3 && mode != 4) return -1;
            mode = mode == 4 ? 6 : left[mode];
            if (mode < 0) return -1;
            if (chroma && (_leftSamples & 0x8080) != 0)
                mode = 7 + ((_leftSamples & 0x8000) == 0 ? 1 : 0) + 2 * (mode == 6 ? 1 : 0);
        }
        return mode;
    }

    private bool ReadSubMbCavlc<C>(ref int mbType, ref bool dct8Allowed) where C : struct, IMbConfig
    {
        var counts = new InlineArray4<int>();
        var refs = new InlineArray8<int>();
        bool isB = SliceTypeNos == TypeB;
        int all = 0;
        for (int i = 0; i < 4; i++)
        {
            int t = Gb.Ue31();
            if ((uint)t >= (isB ? 13u : 4u)) return false;
            var info = (isB ? H264Tables.BSubMbTypeInfo : H264Tables.PSubMbTypeInfo).Slice(t * 2, 2);
            counts[i] = info[1];
            _subMbType[i] = (ushort)info[0];
            all |= info[0];
        }
        if (isB && (all & Mb.Direct2) != 0) PrepareDirectSubMb(ref mbType);
        for (int list = 0; list < ListCount; list++)
        {
            int rc = (mbType & Mb.Ref0) != 0 ? 1 : RefCount[list] << (C.Mbaff && MbField ? 1 : 0);
            for (int i = 0; i < 4; i++)
            {
                if ((_subMbType[i] & Mb.Direct2) != 0) continue;
                int v = ListNotUsed;
                if (Mb.IsDir(_subMbType[i], 0, list) && (v = ReadRefCavlc(rc)) < 0) return false;
                refs[list * 4 + i] = v;
            }
        }
        if (dct8Allowed) dct8Allowed = GetDct8x8Allowed();
        for (int list = 0; list < ListCount; list++)
        {
            int b = list * 40;
            for (int i = 0; i < 4; i++)
            {
                int p = b + Scan8[4 * i], sub = _subMbType[i];
                if ((sub & Mb.Direct2) != 0)
                {
                    _refCache[p] = _refCache[p + 1];
                    continue;
                }
                int r = refs[list * 4 + i];
                _refCache[p] = _refCache[p + 1] = _refCache[p + 8] = _refCache[p + 9] = (sbyte)r;
                if (!Mb.IsDir(sub, 0, list))
                {
                    _mvCache[p] = _mvCache[p + 1] = _mvCache[p + 8] = _mvCache[p + 9] = 0;
                    continue;
                }
                int width = (sub & (Mb.T16x16 | Mb.T16x8)) != 0 ? 2 : 1;
                for (int j = 0; j < counts[i]; j++)
                {
                    int idx = Scan8[4 * i + width * j];
                    int mv = AddMvdCavlc(PredMotion(idx, width, list, r));
                    SetSubMv(_mvCache, b + idx, sub, mv);
                }
            }
        }
        return true;
    }

    private void PrepareDirectSubMb(ref int mbType)
    {
        PredDirectMotion(ref mbType);
        _refCache[Scan8[4]] = _refCache[40 + Scan8[4]] = _refCache[Scan8[12]] = _refCache[40 + Scan8[12]] = PartNotAvailable;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetSubMv(int[] c, int q, int sub, int mv)
    {
        c[q] = mv;
        if ((sub & Mb.T16x16) != 0) c[q + 1] = c[q + 8] = c[q + 9] = mv;
        else if ((sub & Mb.T16x8) != 0) c[q + 1] = mv;
        else if ((sub & Mb.T8x16) != 0) c[q + 8] = mv;
    }

    private bool ReadPartitionsCavlc<C>(int mbType) where C : struct, IMbConfig
    {
        int fieldShift = C.Mbaff && MbField ? 1 : 0;
        if ((mbType & Mb.T16x16) != 0)
        {
            for (int list = 0; list < ListCount; list++)
                if (Mb.IsDir(mbType, 0, list))
                {
                    int r = ReadRefCavlc(RefCount[list] << fieldShift);
                    if (r < 0) return false;
                    FillRect(_refCache, list * 40 + S0, 4, 4, (sbyte)r);
                }
            for (int list = 0; list < ListCount; list++)
                if (Mb.IsDir(mbType, 0, list))
                    Fill4x4(_mvCache, list * 40 + S0, AddMvdCavlc(PredMotion(S0, 4, list, _refCache[list * 40 + S0])));
            return true;
        }
        bool wide = (mbType & Mb.T16x8) != 0;
        int step = wide ? 16 : 2, w = wide ? 4 : 2, h = wide ? 2 : 4;
        for (int list = 0; list < ListCount; list++)
            for (int i = 0; i < 2; i++)
            {
                int r = ListNotUsed;
                if (Mb.IsDir(mbType, i, list) && (r = ReadRefCavlc(RefCount[list] << fieldShift)) < 0) return false;
                FillRect(_refCache, list * 40 + S0 + step * i, w, h, (sbyte)r);
            }
        for (int list = 0; list < ListCount; list++)
            for (int i = 0; i < 2; i++)
            {
                int p = list * 40 + S0 + step * i, mv = 0;
                if (Mb.IsDir(mbType, i, list))
                    mv = AddMvdCavlc(wide ? Pred16x8Motion(i * 8, list, _refCache[p]) : Pred8x16Motion(i * 4, list, _refCache[p]));
                FillRect(_mvCache, p, w, h, mv);
            }
        return true;
    }
}
