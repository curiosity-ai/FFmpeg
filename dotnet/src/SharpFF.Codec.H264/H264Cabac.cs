// Port of libavcodec/h264_cabac.c (LGPL-2.1-or-later).
using System.Numerics;
using System.Runtime.CompilerServices;
using SharpFF.Codec.Dsp;

namespace SharpFF.Codec.H264;

internal sealed partial class H264Slice
{
    private CabacReader _cabac;
    private int _cabacEnd, _cabacStart;
    /// <summary>Fetches of bypass bins behind the end, see <see cref="TailBypass"/>.</summary>
    private int _cabacStalls;
    private readonly byte[] _cs = new byte[1024];

    private bool InitCabacReader()
    {
        Gb.Pos = (Gb.Pos + 7) & ~7;
        _cabacEnd = (Gb.Pos >> 3) + ((Gb.Left + 7) >> 3);
        _cabacStalls = 0;
        return _cabac.Init(Gb.Buf, _cabacStart = Gb.Pos >> 3);
    }

    /// <summary>bytestream > bytestream_end + 4</summary>
    private bool CabacOverread => CabacPosition > _cabacEnd + 4;
    private int CabacPosition => _cabac.FetchPosition(_cabacStart) - 2 * _cabacStalls;

    /// <summary>
    /// get_cabac_bypass near the end of the data. Unlike all other functions of the reader, its x86 version does not move the read pointer
    /// once that has reached the end, so a damaged slice goes on a little longer. (There are zeros from there on.)
    /// </summary>
    private int TailBypass()
    {
        int fetch = _cabac.FetchPosition(_cabacStart), bin = _cabac.Bypass();
        if (_cabac.FetchPosition(_cabacStart) != fetch && fetch - 2 * _cabacStalls >= _cabacEnd) _cabacStalls++;
        return bin;
    }

    private void InitCabacStates()
    {
        int qp = Math.Clamp(Qscale - 6 * (_bitDepth - 8), 0, 51);
        var tab = SliceTypeNos == TypeI ? H264Tables.CabacInitI : H264Tables.CabacInitPB.Slice(CabacInitIdc * 2048, 2048);
        for (int i = 0; i < 1024; i++)
        {
            int pre = 2 * (((tab[2 * i] * qp) >> 4) + tab[2 * i + 1]) - 127;
            pre ^= pre >> 31;
            if (pre > 124) pre = 124 + (pre & 1);
            _cs[i] = (byte)pre;
        }
    }

    /// <summary>get_cabac_noinline.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int Bin(int ctx) => _cabac.Get(ref _cs[ctx]);

    private bool CabacFieldFlag()
    {
        int b = MbXy - 2 * _mbStride, ctx = 70;
        if (MbField && MbX != 0) ctx++;
        if ((_mbType[b] & Mb.Interlaced) != 0 && _sliceTab[b] == SliceNum) ctx++;
        return Bin(ctx) != 0;
    }

    private int CabacIntraMbType(int s, bool intraSlice)
    {
        int e = 0;
        if (intraSlice)
        {
            int ctx = s;
            if ((_leftType0 & (Mb.Intra16x16 | Mb.IntraPcm)) != 0) ctx++;
            if ((_topType & (Mb.Intra16x16 | Mb.IntraPcm)) != 0) ctx++;
            if (Bin(ctx) == 0) return 0;
            s += 2;
            e = 1;
        }
        else if (Bin(s) == 0) return 0;
        if (_cabac.Terminate()) return 25;
        int type = 1 + 12 * Bin(s + 1);
        if (Bin(s + 2) != 0) type += 4 + 4 * Bin(s + 2 + e);
        type += 2 * Bin(s + 3 + e);
        type += Bin(s + 3 + 2 * e);
        return type;
    }

    private bool CabacSkip<C>(int mbX, int mbY) where C : struct, IMbConfig
    {
        int a, b, ctx = 11, stride = _mbStride;
        if (C.Mbaff)
        {
            int xy = mbX + (mbY & ~1) * stride + _mbBias;
            a = xy - 1;
            if ((mbY & 1) != 0 && _sliceTab[a] == SliceNum && MbField == ((_mbType[a] & Mb.Interlaced) != 0)) a += stride;
            if (MbField)
            {
                b = xy - stride;
                if ((mbY & 1) == 0 && _sliceTab[b] == SliceNum && (_mbType[b] & Mb.Interlaced) != 0) b -= stride;
            }
            else b = mbX + (mbY - 1) * stride + _mbBias;
        }
        else
        {
            a = MbXy - 1;
            b = MbXy - (MbField ? 2 * stride : stride);
        }
        if (_sliceTab[a] == SliceNum && (_mbType[a] & Mb.Skip) == 0) ctx++;
        if (_sliceTab[b] == SliceNum && (_mbType[b] & Mb.Skip) == 0) ctx++;
        if (SliceTypeNos == TypeB) ctx += 13;
        return Bin(ctx) != 0;
    }

    /// <summary>decode_cabac_mb_intra4x4_pred_mode for all blocks of the macroblock; <paramref name="step"/> is 4 with the 8x8 transform.</summary>
    private void CabacIntra4x4Modes(int step)
    {
        var c = _cabac;
        var st = _cs.AsSpan(68, 2);
        var modes = _intraModeCache.AsSpan(0, 40);
        var scan = Scan8.Slice(0, 16);
        for (int i = 0; i < scan.Length; i += step)
        {
            int p = scan[i], mode = Math.Min(modes[p - 1], modes[p - 8]);
            if (mode < 0) mode = 2;
            if (c.Get(ref st[0]) == 0)
            {
                int m = c.Get(ref st[1]);
                m += 2 * c.Get(ref st[1]);
                m += 4 * c.Get(ref st[1]);
                mode = m + (m >= mode ? 1 : 0);
            }
            modes[p] = (sbyte)mode;
            if (step == 4) modes[p + 1] = modes[p + 8] = modes[p + 9] = (sbyte)mode;
        }
        _cabac.Update(c);
    }

    private int CabacChromaPredMode()
    {
        int ctx = 64;
        if (_leftType0 != 0 && _chromaModeTab[_leftXy0] != 0) ctx++;
        if (_topType != 0 && _chromaModeTab[_topMbXy] != 0) ctx++;
        if (Bin(ctx) == 0) return 0;
        if (Bin(67) == 0) return 1;
        return Bin(67) == 0 ? 2 : 3;
    }

    private int CabacCbpLuma()
    {
        int a = ~_leftCbp, b = ~_topCbp;
        var c = _cabac;
        var st = _cs.AsSpan(73, 4);
        int cbp = c.Get(ref st[((a >> 1) & 1) + ((b >> 1) & 2)]);
        cbp |= c.Get(ref st[(~cbp & 1) + ((b >> 2) & 2)]) << 1;
        cbp |= c.Get(ref st[((a >> 3) & 1) + 2 * (~cbp & 1)]) << 2;
        cbp |= c.Get(ref st[((~cbp >> 2) & 1) + (~cbp & 2)]) << 3;
        _cabac.Update(c);
        return cbp;
    }

    private int CabacCbpChroma()
    {
        int a = (_leftCbp >> 4) & 3, b = (_topCbp >> 4) & 3;
        if (Bin(77 + (a > 0 ? 1 : 0) + (b > 0 ? 2 : 0)) == 0) return 0;
        return 1 + Bin(81 + (a == 2 ? 1 : 0) + (b == 2 ? 2 : 0));
    }

    private int CabacSubTypeP()
    {
        if (Bin(21) != 0) return 0;
        if (Bin(22) == 0) return 1;
        return Bin(23) != 0 ? 2 : 3;
    }

    private int CabacSubTypeB()
    {
        if (Bin(36) == 0) return 0;
        if (Bin(37) == 0) return 1 + Bin(39);
        int type = 3;
        if (Bin(38) != 0)
        {
            if (Bin(39) != 0) return 11 + Bin(39);
            type += 4;
        }
        type += 2 * Bin(39);
        return type + Bin(39);
    }

    private int CabacRef(int list, int p)
    {
        int b = list * 40 + p, a = _refCache[b - 1], t = _refCache[b - 8], r = 0, ctx = 0;
        if (SliceTypeNos == TypeB)
        {
            if (a > 0 && (_directCache[p - 1] & (Mb.Direct2 >> 1)) == 0) ctx++;
            if (t > 0 && (_directCache[p - 8] & (Mb.Direct2 >> 1)) == 0) ctx += 2;
        }
        else
        {
            if (a > 0) ctx++;
            if (t > 0) ctx += 2;
        }
        while (Bin(54 + ctx) != 0)
        {
            r++;
            ctx = (ctx >> 2) + 4;
            if (r >= 32) return -1;
        }
        return r;
    }

    /// <summary>DECODE_CABAC_MB_MVD: adds the decoded difference to <paramref name="mv"/>; false on overflow.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool AddMvdCabac(int list, int p, ref int mv, out ushort mvda)
    {
        p += list * 40;
        int a = _mvdCache[p - 1], b = _mvdCache[p - 8], sum = (a & 0xFF) + (b & 0xFF), dx = 0, dy = 0, abs = 0;
        var c = _cabac;
        var states = _cs.AsSpan(40, 14);
        mvda = 0;
        for (int i = 0; i < 2; i++)
        {
            // decode_cabac_mb_mvd
            var st = states.Slice(7 * i, 7);
            int mvd = 0;
            if (c.Get(ref st[((sum - 3) >> 31) + ((sum - 33) >> 31) + 2]) != 0)
            {
                int k = 3;
                mvd = 1;
                while (mvd < 9 && c.Get(ref st[k]) != 0)
                {
                    if (mvd < 4) k++;
                    mvd++;
                }
                if (mvd >= 9)
                {
                    k = 3;
                    if (c.IsNear(_cabacEnd))
                    {
                        _cabac.Update(c);
                        while (TailBypass() != 0)
                        {
                            mvd += 1 << k;
                            if (++k > 24) return false;
                        }
                        while (k-- != 0) mvd += TailBypass() << k;
                        c = _cabac;
                    }
                    else
                    {
                        while (c.Bypass() != 0)
                        {
                            mvd += 1 << k;
                            if (++k > 24) return false;
                        }
                        while (k-- != 0) mvd += c.Bypass() << k;
                    }
                }
                abs |= Math.Min(mvd, 70) << (8 * i);
                mvd = c.BypassSign(-mvd);
            }
            if (i == 0) dx = mvd;
            else dy = mvd;
            sum = (a >> 8) + (b >> 8);
        }
        _cabac.Update(c);
        mvda = (ushort)abs;
        mv = Pack((short)mv + dx, (mv >> 16) + dy);
        return true;
    }

    // residuals

    private static ReadOnlySpan<byte> SigCoeffOffsetDc => [0, 0, 1, 1, 2, 2, 2, 0];

    /// <summary>
    /// coeff_abs_level1_ctx, coeff_abs_levelgt1_ctx (byte 1) and coeff_abs_level_transition (byte 2 if the level is 1, byte 3 if it is larger)
    /// for the eight states of the level decoder.
    /// </summary>
    private static ReadOnlySpan<uint> LevelStates => [0x04010501, 0x04020502, 0x04030503, 0x04030504, 0x05040600, 0x06050700, 0x07060800, 0x07070900];
    /// <summary>The same for the DC coefficients of 4:2:2 chroma.</summary>
    private static ReadOnlySpan<uint> LevelStates422 => [0x04010501, 0x04020502, 0x04030503, 0x04030504, 0x05040600, 0x06050700, 0x07060800, 0x07070800];

    private int CbfCtx(int cat, int n)
    {
        int s = Scan8[n & 63], ctx = H264Tables.CbfBaseCtx[cat];
        if (_nnzCache[s - 1] != 0) ctx++;
        if (_nnzCache[s - 8] != 0) ctx += 2;
        return ctx;
    }

    /// <summary>decode_cabac_residual_dc including the coded block flag; <paramref name="bit"/> is the cbp bit of the block.</summary>
    private void ResidualDc(Span<int> block, int cat, int n, int bit, ReadOnlySpan<byte> scan, int max)
    {
        int cbf = H264Tables.CbfBaseCtx[cat] + ((_leftCbp & bit) != 0 ? 1 : 0) + ((_topCbp & bit) != 0 ? 2 : 0);
        if (Bin(cbf) == 0)
        {
            _nnzCache[Scan8[n]] = 0;
            return;
        }
        var c = _cabac;
        int f = MbField ? 14 : 0, last;
        bool c422 = max == 8;
        var sig = _cs.AsSpan(H264Tables.SigCoeffOffset[f + cat], 16);
        var lst = _cs.AsSpan(H264Tables.LastCoeffOffset[f + cat], 16);
        uint map = 0;
        for (last = 0; last < max - 1; last++)
        {
            int o = c422 ? SigCoeffOffsetDc[last] : last;
            if (c.Get(ref sig[o]) == 0) continue;
            map |= 1u << last;
            if (c.Get(ref lst[o]) == 0) continue;
            last = max;
            break;
        }
        if (last == max - 1) map |= 1u << last;
        _cbpTab[MbXy] |= (ushort)bit;
        _nnzCache[Scan8[n]] = (byte)BitOperations.PopCount(map);
        var abs = _cs.AsSpan(H264Tables.AbsLevelOffset[cat], 16);
        var states = c422 ? LevelStates422 : LevelStates;
        uint state = states[0];
        bool hi = _bitDepth > 8;
        do
        {
            int i = BitOperations.Log2(map), v = 1, next = 16;
            map ^= 1u << i;
            if (c.Get(ref abs[(int)state & 15]) != 0)
            {
                int ctx = (int)(state >> 8) & 15;
                next = 24;
                v = 2;
                while (v < 15 && c.Get(ref abs[ctx]) != 0) v++;
                if (v >= 15) (c, v) = Escape(c);
            }
            state = states[(int)(state >> next) & 7];
            v = c.BypassSign(-v);
            block[scan[i]] = hi ? v : (short)v;
        } while (map != 0);
        _cabac.Update(c);
    }

    /// <summary>decode_cabac_residual_nondc with the coded block flag for the four 4x4 blocks from <paramref name="n"/> on.</summary>
    private void Residuals4x4(int cat, int n, int blk, byte[] scan, int first, int[] qmul, int qoff)
    {
        for (int i = 0; i < 4; i++, n++, blk += 16)
        {
            if (Bin(CbfCtx(cat, n)) == 0) _nnzCache[Scan8[n & 63]] = 0;
            else CodedResidual4x4(cat, n, blk, scan, first, qmul, qoff);
        }
    }

    /// <summary>A 4x4 block with coefficients.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CodedResidual4x4(int cat, int n, int blk, byte[] scanTable, int first, int[] qmul, int qoff)
    {
        var c = _cabac;
        byte[] cs = _cs;
        int f = MbField ? 14 : 0;
        uint map = 0; // the scan positions of the coefficients
        {
            // The significance map without a branch per flag, since those are hard to predict: one bin per iteration, and a significant
            // coefficient does not advance the position but switches to the contexts of the last flag.
            int sig = H264Tables.SigCoeffOffset[f + cat], last = H264Tables.LastCoeffOffset[f + cat], p = sig, end = sig + 15 - first, sigToLast = last - sig;
            int inLast = 0; // all ones when the bin is a last flag
            uint bit = 1;   // of the position; p is that of its context
            ulong e = CabacReader.Entry(cs[p]);
            int s = sig;
            do
            {
                int bin = -c.Get(e, out cs[p]);
                map |= bit & (uint)bin;
                int pLast = s + sigToLast;
                ulong eLast = CabacReader.Entry(cs[pLast]), eNext = CabacReader.Entry(cs[s + 1]);
                if ((bin & inLast) != 0) goto done;
                inLast = bin;
                s += 1 + bin;
                bit <<= 1 + bin;
                e = eNext ^ ((eNext ^ eLast) & (ulong)(long)bin);
                p = s + (sigToLast & bin);
            } while (s < end);
            map |= bit;
        done:;
        }
        _nnzCache[Scan8[n & 63]] = (byte)BitOperations.PopCount(map);
        var scan = scanTable.AsSpan(first, 16);
        var block = _mb.AsSpan(blk, 16);
        var q = qmul.AsSpan(qoff, 16);
        var abs = cs.AsSpan(H264Tables.AbsLevelOffset[cat], 16);
        uint state = LevelStates[0];
        bool hi = _bitDepth > 8;
        do
        {
            int k = BitOperations.Log2(map), v = 1, next = 16;
            map ^= 1U << k;
            int j = scan[k & 15] & 15;
            if (c.Get(ref abs[(int)state & 15]) != 0)
            {
                int ctx = (int)(state >> 8) & 15;
                next = 24;
                v = 2;
                while (v < 15 && c.Get(ref abs[ctx]) != 0) v++;
                if (v >= 15) (c, v) = Escape(c);
            }
            state = LevelStates[(int)(state >> next) & 7];
            v = (int)((uint)c.BypassSign(-v) * (uint)q[j] + 32) >> 6;
            block[j] = hi ? v : (short)v;
        } while (map != 0);
        _cabac.Update(c);
    }

    /// <summary>decode_cabac_residual_nondc for 8x8 blocks.</summary>
    private void Residual8x8(int cat, int n, byte[] scanTable, int[] qmul, int qoff)
    {
        if (_chromaIdc == 3 && Bin(CbfCtx(cat, n)) == 0)
        {
            int s8 = Scan8[n & 63];
            _nnzCache[s8] = _nnzCache[s8 + 1] = _nnzCache[s8 + 8] = _nnzCache[s8 + 9] = 0;
        }
        else CodedResidual8x8(cat, n, scanTable, qmul, qoff);
    }

    /// <summary>An 8x8 block with coefficients.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CodedResidual8x8(int cat, int n, byte[] scanTable, int[] qmul, int qoff)
    {
        int s8 = Scan8[n & 63], f = MbField ? 1 : 0, blk = n * 16;
        var c = _cabac;
        byte[] cs = _cs;
        var sigOff = H264Tables.SigCoeffOffset8x8.Slice(f * 63, 63);
        var lastOff = H264Tables.CabacTables.Slice(1280, 63);
        ulong map = 0;
        {
            // as in CodedResidual4x4
            int sig = H264Tables.SigCoeffOffset[f * 14 + cat], lst = H264Tables.LastCoeffOffset[f * 14 + cat], p = sig, i = 0;
            int inLast = 0;
            ulong e = CabacReader.Entry(cs[p]);
            while (true)
            {
                int bin = -c.Get(e, out cs[p]);
                map |= (ulong)(bin & 1) << i;
                int pLast = lst + lastOff[i], pNext = sig + (i + 1 < sigOff.Length ? sigOff[i + 1] : 0);
                ulong eLast = CabacReader.Entry(cs[pLast]), eNext = CabacReader.Entry(cs[pNext]);
                if ((bin & inLast) != 0) goto done;
                inLast = bin;
                i += 1 + bin;
                e = eNext ^ ((eNext ^ eLast) & (ulong)(long)bin);
                p = pNext ^ ((pNext ^ pLast) & bin);
                if ((uint)i >= (uint)lastOff.Length) break;
            }
            map |= 1UL << 63;
        done:;
        }
        _nnzCache[s8] = _nnzCache[s8 + 1] = _nnzCache[s8 + 8] = _nnzCache[s8 + 9] = (byte)BitOperations.PopCount(map);
        var scan = scanTable.AsSpan(0, 64);
        var block = _mb.AsSpan(blk, 64);
        var q = qmul.AsSpan(qoff, 64);
        var abs = cs.AsSpan(H264Tables.AbsLevelOffset[cat], 16);
        uint state = LevelStates[0];
        bool hi = _bitDepth > 8;
        do
        {
            int k = BitOperations.Log2(map), v = 1, next = 16;
            map ^= 1UL << k;
            int j = scan[k & 63] & 63;
            if (c.Get(ref abs[(int)state & 15]) != 0)
            {
                int ctx = (int)(state >> 8) & 15;
                next = 24;
                v = 2;
                while (v < 15 && c.Get(ref abs[ctx]) != 0) v++;
                if (v >= 15) (c, v) = Escape(c);
            }
            state = LevelStates[(int)(state >> next) & 7];
            v = (int)((uint)c.BypassSign(-v) * (uint)q[j] + 32) >> 6;
            block[j] = hi ? v : (short)v;
        } while (map != 0);
        _cabac.Update(c);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private (CabacReader, int) Escape(CabacReader c)
    {
        int j = 0, v = 1;
        if (c.IsNear(_cabacEnd))
        {
            _cabac.Update(c);
            while (TailBypass() != 0 && j < 16 + 7) j++;
            while (j-- != 0) v += v + TailBypass();
            return (_cabac, v + 14);
        }
        while (c.Bypass() != 0 && j < 16 + 7) j++;
        while (j-- != 0) v += v + c.Bypass();
        return (c, v + 14);
    }

    private void LumaResidualCabac(byte[] scan, byte[] scan8x8, int mbType, int cbp, int p)
    {
        ReadOnlySpan<byte> cats = [0, 6, 10, 0, 1, 7, 11, 0, 2, 8, 12, 0, 5, 9, 13, 0];
        int qp = p == 0 ? Qscale : p == 1 ? ChromaQp0 : ChromaQp1;
        if ((mbType & Mb.Intra16x16) != 0)
        {
            var dc = _mbLumaDc.AsSpan(p * 16, 16);
            dc.Clear();
            ResidualDc(dc, cats[p], LumaDcIndex + p, 0x100 << p, scan, 16);
            if ((cbp & 15) != 0)
            {
                for (int i = 0; i < 16; i += 4) Residuals4x4(cats[4 + p], 16 * p + i, 256 * p + 16 * i, scan, 1, _pps.Dequant4[p], qp * 16);
            }
            else ClearNnz(Scan8[16 * p]);
            return;
        }
        int cqm = ((mbType & Mb.Intra) != 0 ? 0 : 3) + p;
        for (int i8 = 0; i8 < 4; i8++)
        {
            int n = 16 * p + 4 * i8;
            if ((cbp & (1 << i8)) == 0)
            {
                int s = Scan8[n];
                _nnzCache[s] = _nnzCache[s + 1] = _nnzCache[s + 8] = _nnzCache[s + 9] = 0;
            }
            else if ((mbType & Mb.Dct8x8) != 0) Residual8x8(cats[12 + p], n, scan8x8, _pps.Dequant8[cqm], qp * 64);
            else Residuals4x4(cats[8 + p], n, 16 * n, scan, 0, _pps.Dequant4[cqm], qp * 16);
        }
    }

    /// <summary>decode_cabac_mb_dqp; false on error.</summary>
    private bool CabacDqp()
    {
        if (Bin(LastQscaleDiff != 0 ? 61 : 60) == 0)
        {
            LastQscaleDiff = 0;
            return true;
        }
        int val = 1, ctx = 62, maxQp = 51 + 6 * (_bitDepth - 8);
        while (Bin(ctx) != 0)
        {
            ctx = 63;
            if (++val > 2 * maxQp) return false;
        }
        val = (val & 1) != 0 ? (val + 1) >> 1 : -((val + 1) >> 1);
        LastQscaleDiff = val;
        Qscale += val;
        if ((uint)Qscale > (uint)maxQp) Qscale += Qscale < 0 ? maxQp + 1 : -(maxQp + 1);
        ChromaQp0 = ChromaQp(_pps, 0, Qscale);
        ChromaQp1 = ChromaQp(_pps, 1, Qscale);
        return true;
    }

    private bool ResidualsCabac(int mbType, int cbp)
    {
        if (!CabacDqp()) return false;
        bool raw = Qscale == 0 && _sps.TransformBypass, field = (mbType & Mb.Interlaced) != 0;
        byte[] scan8x8 = field ? raw ? H264Scans.Field8Raw : H264Scans.Field8 : raw ? H264Scans.Zigzag8Raw : H264Scans.Zigzag8;
        byte[] scan = field ? raw ? H264Scans.FieldRaw : H264Scans.Field : raw ? H264Scans.ZigzagRaw : H264Scans.Zigzag;
        LumaResidualCabac(scan, scan8x8, mbType, cbp, 0);
        if (_chromaIdc == 3)
        {
            LumaResidualCabac(scan, scan8x8, mbType, cbp, 1);
            LumaResidualCabac(scan, scan8x8, mbType, cbp, 2);
            return true;
        }
        int n = 4 * _chromaIdc;
        if (n == 0) return true;
        if ((cbp & 0x30) != 0)
            for (int c = 0; c < 2; c++)
                ResidualDc(_mb.AsSpan(256 + 256 * c, 128), 3, ChromaDcIndex + c, 0x40 << c, n == 8 ? H264Scans.Chroma422Dc : H264Scans.ChromaDc, n);
        if ((cbp & 0x20) != 0)
            for (int c = 0; c < 2; c++)
            {
                int[] q = _pps.Dequant4[c + 1 + ((mbType & Mb.Intra) != 0 ? 0 : 3)];
                int qp = c == 0 ? ChromaQp0 : ChromaQp1;
                for (int i = 0; i < n; i += 4) Residuals4x4(4, 16 + 16 * c + 2 * i, 256 * (1 + c) + 16 * i, scan, 1, q, qp * 16);
            }
        else
        {
            ClearNnz(Scan8[16]);
            ClearNnz(Scan8[32]);
        }
        return true;
    }

    /// <summary>Reads mb_type; false for an intra type, whose table index is then returned.</summary>
    private bool CabacInterType(out int mbType, out int partitions)
    {
        partitions = 0;
        int t;
        if (SliceTypeNos == TypeB)
        {
            int ctx = 27;
            if (((_leftType0 - 1) & Mb.Direct2) == 0) ctx++;
            if (((_topType - 1) & Mb.Direct2) == 0) ctx++;
            if (Bin(ctx) == 0) t = 0;
            else if (Bin(27 + 3) == 0) t = 1 + Bin(27 + 5);
            else
            {
                int bits = Bin(27 + 4) << 3;
                bits += Bin(27 + 5) << 2;
                bits += Bin(27 + 5) << 1;
                bits += Bin(27 + 5);
                if (bits < 8) t = bits + 3;
                else if (bits == 13)
                {
                    mbType = CabacIntraMbType(32, false);
                    return false;
                }
                else if (bits == 14) t = 11;
                else if (bits == 15) t = 22;
                else t = (bits << 1) + Bin(27 + 5) - 4;
            }
            mbType = H264Tables.BMbTypeInfo[2 * t];
            partitions = H264Tables.BMbTypeInfo[2 * t + 1];
            return true;
        }
        if (SliceTypeNos == TypeP)
        {
            if (Bin(14) != 0)
            {
                mbType = CabacIntraMbType(17, false);
                return false;
            }
            t = Bin(15) == 0 ? 3 * Bin(16) : 2 - Bin(17);
            mbType = H264Tables.PMbTypeInfo[2 * t];
            partitions = H264Tables.PMbTypeInfo[2 * t + 1];
            return true;
        }
        mbType = CabacIntraMbType(3, true);
        return false;
    }

    private bool DecodeMbCabac<C>() where C : struct, IMbConfig
    {
        int mbXy = MbXy = MbX + MbY * _mbStride + _mbBias, cbp = 0;
        bool dct8Allowed = _transform8x8, decodeChroma = _chromaIdc is 1 or 2;
        if (SliceTypeNos != TypeI)
        {
            bool skip = C.Mbaff && (MbY & 1) == 1 && _prevMbSkipped ? _nextMbSkipped : CabacSkip<C>(MbX, MbY);
            if (skip)
            {
                if (C.Mbaff && (MbY & 1) == 0)
                {
                    _mbType[mbXy] = Mb.Skip;
                    _nextMbSkipped = CabacSkip<C>(MbX, MbY + 1);
                    if (!_nextMbSkipped) MbField = CabacFieldFlag();
                }
                DecodeMbSkip<C>();
                _cbpTab[mbXy] = 0;
                _chromaModeTab[mbXy] = 0;
                LastQscaleDiff = 0;
                return true;
            }
        }
        if (C.Mbaff && (MbY & 1) == 0) MbField = CabacFieldFlag();
        _prevMbSkipped = false;
        FillDecodeNeighbors<C>(MbField ? Mb.Interlaced : 0);
        if (!CabacInterType(out int mbType, out int partitions)) ResolveIntraType(mbType, out mbType, out cbp);
        if (MbField) mbType |= Mb.Interlaced;
        _sliceTab[mbXy] = (ushort)SliceNum;
        if ((mbType & Mb.IntraPcm) != 0) return ReadPcmCabac(mbType);

        FillDecodeCaches<C>(mbType);
        if ((mbType & Mb.Intra) != 0)
        {
            if (!ReadIntraPredCabac(ref mbType, dct8Allowed, decodeChroma)) return false;
        }
        else if (partitions == 4)
        {
            if (!ReadSubMbCabac<C>(ref mbType, ref dct8Allowed)) return false;
        }
        else if ((mbType & Mb.Direct2) != 0)
        {
            PredDirectMotion(ref mbType);
            FillRect(_mvdCache, S0, 4, 4, 0);
            FillRect(_mvdCache, S0 + 40, 4, 4, 0);
            dct8Allowed &= _sps.Direct8x8Inference;
        }
        else if (!ReadPartitionsCabac<C>(mbType)) return false;
        if (Mb.IsInter(mbType))
        {
            _chromaModeTab[mbXy] = 0;
            WriteBackMotion<C>(mbType);
        }

        if ((mbType & Mb.Intra16x16) == 0)
        {
            cbp = CabacCbpLuma();
            if (decodeChroma) cbp |= CabacCbpChroma() << 4;
        }
        else if (!decodeChroma && cbp > 15) return false;
        _cbp = cbp;
        _cbpTab[mbXy] = (ushort)cbp;
        if (dct8Allowed && (cbp & 15) != 0 && (mbType & Mb.Intra) == 0 && Bin(399 + _neighborTransformSize) != 0) mbType |= Mb.Dct8x8;
        if (_chromaIdc == 3 && (mbType & Mb.Dct8x8) != 0) FixNnz444(mbType);
        _mbType[mbXy] = mbType;

        if (cbp != 0 || (mbType & Mb.Intra16x16) != 0)
        {
            if (!ResidualsCabac(mbType, cbp)) return false;
        }
        else
        {
            ClearNnz(Scan8[0]);
            ClearNnz(Scan8[16]);
            ClearNnz(Scan8[32]);
            LastQscaleDiff = 0;
        }
        _qscaleTab[mbXy] = (byte)Qscale;
        WriteBackNonZeroCount();
        return true;
    }

    private bool ReadPcmCabac(int mbType)
    {
        int size = PcmSamples(_chromaIdc) * _bitDepth >> 3, ptr = _cabac.Position;
        if (_cabacEnd - ptr < size) return false;
        _pcmBuf = Gb.Buf;
        _pcmPos = ptr * 8;
        _cabacStalls = 0;
        if (!_cabac.Init(Gb.Buf, _cabacStart = ptr + size)) return false;
        _cbpTab[MbXy] = 0xf7ef;
        _chromaModeTab[MbXy] = 0;
        _qscaleTab[MbXy] = 0;
        Simd.Fill(_nnzTab.AsSpan(MbXy * 48, 48), 16);
        _mbType[MbXy] = mbType;
        LastQscaleDiff = 0;
        return true;
    }

    /// <summary>Neighbours without 8x8 transform look uncoded (or fully coded) to a 4:4:4 8x8 transform macroblock.</summary>
    private void FixNnz444(int mbType)
    {
        var c = _nnzCache;
        bool old = (uint)_x264Build < 151u, intra = (mbType & Mb.Intra) != 0;
        for (int i = 0; i < 2; i++)
        {
            int t = i == 0 ? _leftType0 : _leftType1, p = 3 + 8 + 16 * i;
            if (t == 0 || (t & Mb.Dct8x8) != 0) continue;
            byte v = (byte)((old ? intra : (t & Mb.IntraPcm) != 0) ? 64 : 0);
            c[p] = c[p + 8] = c[p + 40] = c[p + 48] = c[p + 80] = c[p + 88] = v;
        }
        if (_topType == 0 || (_topType & Mb.Dct8x8) != 0) return;
        int e = (old ? intra : (_topType & Mb.IntraPcm) != 0) ? 0x40404040 : 0;
        Wr32(c, 4, e);
        Wr32(c, 4 + 8 * 5, e);
        Wr32(c, 4 + 8 * 10, e);
    }

    private bool ReadIntraPredCabac(ref int mbType, bool dct8Allowed, bool decodeChroma)
    {
        if ((mbType & Mb.Intra4x4) != 0)
        {
            int di = 1;
            if (dct8Allowed && Bin(399 + _neighborTransformSize) != 0)
            {
                mbType |= Mb.Dct8x8;
                di = 4;
            }
            CabacIntra4x4Modes(di);
            WriteBackIntraPredMode();
            if (!CheckIntra4x4PredMode()) return false;
        }
        else if ((_intra16x16PredMode = CheckIntraPredMode(_intra16x16PredMode, false)) < 0) return false;
        if (!decodeChroma)
        {
            _chromaPredMode = 6;
            return true;
        }
        int m = CabacChromaPredMode();
        _chromaModeTab[MbXy] = (byte)m;
        return (_chromaPredMode = CheckIntraPredMode(m, true)) >= 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ReadRefCabac(int list, int p, int count, out int r)
    {
        r = 0;
        if (count <= 1) return true;
        r = CabacRef(list, p);
        return (uint)r < (uint)count;
    }

    private bool ReadSubMbCabac<C>(ref int mbType, ref bool dct8Allowed) where C : struct, IMbConfig
    {
        var counts = new InlineArray4<int>();
        bool isB = SliceTypeNos == TypeB;
        int all = 0;
        for (int i = 0; i < 4; i++)
        {
            var info = isB ? H264Tables.BSubMbTypeInfo.Slice(CabacSubTypeB() * 2, 2) : H264Tables.PSubMbTypeInfo.Slice(CabacSubTypeP() * 2, 2);
            _subMbType[i] = (ushort)info[0];
            counts[i] = info[1];
            all |= info[0];
        }
        if (isB && (all & Mb.Direct2) != 0)
        {
            PrepareDirectSubMb(ref mbType);
            for (int i = 0; i < 4; i++)
            {
                int p = Scan8[4 * i];
                _directCache[p] = _directCache[p + 1] = _directCache[p + 8] = _directCache[p + 9] = (byte)(_subMbType[i] >> 1);
            }
        }
        for (int list = 0; list < ListCount; list++)
            for (int i = 0; i < 4; i++)
            {
                if ((_subMbType[i] & Mb.Direct2) != 0) continue;
                int r = -1, p = Scan8[4 * i];
                if (Mb.IsDir(_subMbType[i], 0, list) && !ReadRefCabac(list, p, RefCount[list] << (C.Mbaff && MbField ? 1 : 0), out r)) return false;
                p += list * 40;
                _refCache[p + 1] = _refCache[p + 8] = _refCache[p + 9] = (sbyte)r;
            }
        if (dct8Allowed) dct8Allowed = GetDct8x8Allowed();
        for (int list = 0; list < ListCount; list++)
        {
            int b = list * 40;
            for (int i = 0; i < 4; i++)
            {
                int p = b + Scan8[4 * i], sub = _subMbType[i];
                int r = _refCache[p] = _refCache[p + 1];
                if ((sub & Mb.Direct2) != 0 || !Mb.IsDir(sub, 0, list))
                {
                    _mvdCache[p] = _mvdCache[p + 1] = _mvdCache[p + 8] = _mvdCache[p + 9] = 0;
                    if ((sub & Mb.Direct2) == 0) _mvCache[p] = _mvCache[p + 1] = _mvCache[p + 8] = _mvCache[p + 9] = 0;
                    continue;
                }
                int width = (sub & (Mb.T16x16 | Mb.T16x8)) != 0 ? 2 : 1;
                for (int j = 0; j < counts[i]; j++)
                {
                    int idx = Scan8[4 * i + width * j];
                    int mv = PredMotion(idx, width, list, r);
                    if (!AddMvdCabac(list, idx, ref mv, out ushort mvd)) return false;
                    SetSubMv(_mvCache, b + idx, sub, mv);
                    int q = b + idx;
                    _mvdCache[q] = mvd;
                    if ((sub & Mb.T16x16) != 0) _mvdCache[q + 1] = _mvdCache[q + 8] = _mvdCache[q + 9] = mvd;
                    else if ((sub & Mb.T16x8) != 0) _mvdCache[q + 1] = mvd;
                    else if ((sub & Mb.T8x16) != 0) _mvdCache[q + 8] = mvd;
                }
            }
        }
        return true;
    }

    private bool ReadPartitionsCabac<C>(int mbType) where C : struct, IMbConfig
    {
        int fieldShift = C.Mbaff && MbField ? 1 : 0, mv;
        ushort mvd;
        if ((mbType & Mb.T16x16) != 0)
        {
            for (int list = 0; list < ListCount; list++)
                if (Mb.IsDir(mbType, 0, list))
                {
                    if (!ReadRefCabac(list, S0, RefCount[list] << fieldShift, out int r)) return false;
                    Fill4x4(_refCache, list * 40 + S0, r);
                }
            for (int list = 0; list < ListCount; list++)
                if (Mb.IsDir(mbType, 0, list))
                {
                    mv = PredMotion(S0, 4, list, _refCache[list * 40 + S0]);
                    if (!AddMvdCabac(list, S0, ref mv, out mvd)) return false;
                    FillRect(_mvdCache, list * 40 + S0, 4, 4, mvd);
                    Fill4x4(_mvCache, list * 40 + S0, mv);
                }
            return true;
        }
        bool wide = (mbType & Mb.T16x8) != 0;
        int step = wide ? 16 : 2, w = wide ? 4 : 2, h = wide ? 2 : 4;
        for (int list = 0; list < ListCount; list++)
            for (int i = 0; i < 2; i++)
            {
                int r = ListNotUsed;
                if (Mb.IsDir(mbType, i, list) && !ReadRefCabac(list, S0 + step * i, RefCount[list] << fieldShift, out r)) return false;
                FillRect(_refCache, list * 40 + S0 + step * i, w, h, (sbyte)r);
            }
        for (int list = 0; list < ListCount; list++)
            for (int i = 0; i < 2; i++)
            {
                int c = S0 + step * i, p = list * 40 + c;
                mv = 0;
                mvd = 0;
                if (Mb.IsDir(mbType, i, list))
                {
                    mv = wide ? Pred16x8Motion(i * 8, list, _refCache[p]) : Pred8x16Motion(i * 4, list, _refCache[p]);
                    if (!AddMvdCabac(list, c, ref mv, out mvd)) return false;
                }
                FillRect(_mvdCache, p, w, h, mvd);
                FillRect(_mvCache, p, w, h, mv);
            }
        return true;
    }
}
