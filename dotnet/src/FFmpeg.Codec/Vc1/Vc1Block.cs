// Port of libavcodec/vc1_block.c (LGPL-2.1-or-later).
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using FFmpeg.Codec.CPort;
using FFmpeg.Util;
using static FFmpeg.Codec.CPort.Lib;
using static FFmpeg.Codec.CPort.MpvConst;
using static FFmpeg.Codec.Vc1.Vc1Tables;

namespace FFmpeg.Codec.Vc1;

internal static partial class Vc1Dec
{
    internal static void InitBlockIndex(VC1Context v)
    {
        MpvCtx s = v.S;
        MpvInitBlockIndex(s);
        if (v.FieldMode != 0 && (v.SecondField ^ v.Tff) == 0)
        {
            s.Dest[0] += s.CurPic.Ptr.F.Linesize[0];
            s.Dest[1] += s.CurPic.Ptr.F.Linesize[1];
            s.Dest[2] += s.CurPic.Ptr.F.Linesize[2];
        }
    }

    internal static void UpdateBlockIndex(MpvCtx s)
    {
        // VC1 is always 420 except when using AV_CODEC_FLAG_GRAY (or a HWAccel). Shall we inline this value?
        MpvUpdateBlockIndex(s, 8, 0, s.ChromaXShift);
    }

    internal static void Vc1PutBlocksClamped(VC1Context v, int putSigned)
    {
        MpvCtx s = v.S;
        HPtr<byte> dest = default;
        int blockCount = false ? 4 : 6;
        int fieldtx = 0;
        int i = 0;
        // The put pixels loop is one MB row and one MB column behind the decoding loop because we can only put pixels when overlap filtering
        // is done. For interlaced frame pictures, however, the put pixels loop is only one column behind the decoding loop as interlaced
        // frame pictures only need horizontal overlap filtering.
        if (s.FirstSliceLine == 0 && v.Fcm != ILACE_FRAME)
        {
            if (s.MbX != 0)
            {
                for (i = 0; i < blockCount; i++)
                {
                    if (i > 3 ? v.MbType[s.BlockIndex[i] - s.BlockWrap[i] - 1] != 0 : v.MbType[s.BlockIndex[i] - 2 * s.BlockWrap[i] - 2] != 0)
                    {
                        dest = s.Dest[0] + (((i & 2) - 4) * 4 * s.Linesize + ((i & 1) - 2) * 8);
                        if (putSigned != 0)
                            Lib.PutSignedPixelsClamped(v.Block + (v.TopleftBlkIdx * 384 + BlockMap[i] * 64), (i > 3 ? s.Dest[i - 3] + (-(8 * s.Uvlinesize) - 8) : dest), i > 3 ? s.Uvlinesize : s.Linesize);
                        else
                            Lib.PutPixelsClamped(v.Block + (v.TopleftBlkIdx * 384 + BlockMap[i] * 64), (i > 3 ? s.Dest[i - 3] + (-(8 * s.Uvlinesize) - 8) : dest), i > 3 ? s.Uvlinesize : s.Linesize);
                    }
                }
            }
            if (s.MbX == v.EndMbX - 1)
            {
                for (i = 0; i < blockCount; i++)
                {
                    if (i > 3 ? v.MbType[s.BlockIndex[i] - s.BlockWrap[i]] != 0 : v.MbType[s.BlockIndex[i] - 2 * s.BlockWrap[i]] != 0)
                    {
                        dest = s.Dest[0] + (((i & 2) - 4) * 4 * s.Linesize + (i & 1) * 8);
                        if (putSigned != 0)
                            Lib.PutSignedPixelsClamped(v.Block + (v.TopBlkIdx * 384 + BlockMap[i] * 64), (i > 3 ? s.Dest[i - 3] + -(8 * s.Uvlinesize) : dest), i > 3 ? s.Uvlinesize : s.Linesize);
                        else
                            Lib.PutPixelsClamped(v.Block + (v.TopBlkIdx * 384 + BlockMap[i] * 64), (i > 3 ? s.Dest[i - 3] + -(8 * s.Uvlinesize) : dest), i > 3 ? s.Uvlinesize : s.Linesize);
                    }
                }
            }
        }
        if (s.MbY == s.EndMbY - 1 || v.Fcm == ILACE_FRAME)
        {
            if (s.MbX != 0)
            {
                if (v.Fcm == ILACE_FRAME)
                    fieldtx = v.FieldtxPlane[s.MbY * s.MbStride + s.MbX - 1];
                for (i = 0; i < blockCount; i++)
                {
                    if (i > 3 ? v.MbType[s.BlockIndex[i] - 1] != 0 : v.MbType[s.BlockIndex[i] - 2] != 0)
                    {
                        if (fieldtx != 0)
                            dest = s.Dest[0] + (((i & 2) >> 1) * s.Linesize + ((i & 1) - 2) * 8);
                        else
                            dest = s.Dest[0] + ((i & 2) * 4 * s.Linesize + ((i & 1) - 2) * 8);
                        if (putSigned != 0)
                            Lib.PutSignedPixelsClamped(v.Block + (v.LeftBlkIdx * 384 + BlockMap[i] * 64), (i > 3 ? s.Dest[i - 3] - 8 : dest), i > 3 ? s.Uvlinesize : s.Linesize << fieldtx);
                        else
                            Lib.PutPixelsClamped(v.Block + (v.LeftBlkIdx * 384 + BlockMap[i] * 64), (i > 3 ? s.Dest[i - 3] - 8 : dest), i > 3 ? s.Uvlinesize : s.Linesize << fieldtx);
                    }
                }
            }
            if (s.MbX == v.EndMbX - 1)
            {
                if (v.Fcm == ILACE_FRAME)
                    fieldtx = v.FieldtxPlane[s.MbY * s.MbStride + s.MbX];
                for (i = 0; i < blockCount; i++)
                {
                    if (v.MbType[s.BlockIndex[i]] != 0)
                    {
                        if (fieldtx != 0)
                            dest = s.Dest[0] + (((i & 2) >> 1) * s.Linesize + (i & 1) * 8);
                        else
                            dest = s.Dest[0] + ((i & 2) * 4 * s.Linesize + (i & 1) * 8);
                        if (putSigned != 0)
                            Lib.PutSignedPixelsClamped(v.Block + (v.CurBlkIdx * 384 + BlockMap[i] * 64), (i > 3 ? s.Dest[i - 3] : dest), i > 3 ? s.Uvlinesize : s.Linesize << fieldtx);
                        else
                            Lib.PutPixelsClamped(v.Block + (v.CurBlkIdx * 384 + BlockMap[i] * 64), (i > 3 ? s.Dest[i - 3] : dest), i > 3 ? s.Uvlinesize : s.Linesize << fieldtx);
                    }
                }
            }
        }
    }

    internal static void GetMvdataInterlaced(VC1Context v, Ptr<int> dmvX, Ptr<int> dmvY, Ptr<int> predFlag)
    {
        int index = 0, index1 = 0;
        int extendX = 0, extendY = 0;
        BitCtx gb = v.Gb;
        int bits = 0, esc = 0;
        int val = 0, sign = 0;

        if (v.Numref != 0)
        {
            bits = 9;
            esc = 125;
        }
        else
        {
            bits = 9;
            esc = 71;
        }
        extendX = v.Dmvrange & 1;
        extendY = v.Dmvrange >> 1 & 1;
        index = GetVlc2(gb, v.ImvVlc, bits, 3);
        if (index == esc)
        {
            dmvX[0] = (int)GetBits(gb, v.KX);
            dmvY[0] = (int)GetBits(gb, v.KY);
            if (v.Numref != 0)
            {
                if (!predFlag.IsNull)
                    predFlag[0] = dmvY[0] & 1;
                dmvY[0] = dmvY[0] + (dmvY[0] & 1) >> 1;
            }
        }
        else
        {
            index1 = (index + 1) % 9;
            if (index1 != 0)
            {
                val = (int)GetBits(gb, index1 + extendX);
                sign = 0 - (val & 1);
                dmvX[0] = (sign ^ (val >> 1) + OffsetTable[extendX * 9 + index1]) - sign;
            }
            else
                dmvX[0] = 0;
            index1 = (index + 1) / 9;
            if (index1 > v.Numref)
            {
                val = (int)GetBits(gb, (index1 >> v.Numref) + extendY);
                sign = 0 - (val & 1);
                dmvY[0] = (sign ^ (val >> 1) + OffsetTable[extendY * 9 + (index1 >> v.Numref)]) - sign;
            }
            else
                dmvY[0] = 0;
            if (v.Numref != 0 && !predFlag.IsNull)
                predFlag[0] = index1 & 1;
        }
    }

    /// <summary>Reconstruct motion vector for B-frame and do motion compensation</summary>
    internal static void Vc1BMc(VC1Context v, Ptr<int> dmvX, Ptr<int> dmvY, int direct, int mode)
    {
        if (direct != 0)
        {
            Vc1Mc1mv(v, 0);
            Vc1InterpMc(v);
            return;
        }
        if (mode == BMV_TYPE_INTERPOLATED)
        {
            Vc1Mc1mv(v, 0);
            Vc1InterpMc(v);
            return;
        }

        Vc1Mc1mv(v, mode == BMV_TYPE_BACKWARD ? 1 : 0);
    }

    /// <summary>
    /// Get predicted DC value for I-frames only prediction dir: left=0, top=1 @param s MpegEncContext @param overlap flag indicating
    /// that overlap filtering is used @param pq integer part of picture quantizer @param[in] n block index in the current MB @param
    /// dc_val_ptr Pointer to DC predictor @param dir_ptr Prediction direction for use in AC prediction
    /// </summary>
    internal static int Vc1IPredDc(MpvCtx s, int overlap, int pq, int n, Ptr<HPtr<short>> dcValPtr, Ptr<int> dirPtr)
    {
        int a = 0, b = 0, c = 0, wrap = 0, pred = 0, scale = 0;
        HPtr<short> dcVal = default;

        // find prediction - wmv3_dc_scale always used here in fact
        scale = s.YDcScale;

        wrap = s.BlockWrap[n];
        dcVal = s.DcVal + s.BlockIndex[n];
        // B A C X
        c = dcVal[-1];
        b = dcVal[-1 - wrap];
        a = dcVal[-wrap];

        if (pq < 9 || overlap == 0)
        {
            // Set outer values
            if (s.FirstSliceLine != 0 && n != 2 && n != 3)
                b = a = Vc1IPredDcDcpred[scale];
            if (s.MbX == 0 && n != 1 && n != 3)
                b = c = Vc1IPredDcDcpred[scale];
        }
        else
        {
            // Set outer values
            if (s.FirstSliceLine != 0 && n != 2 && n != 3)
                b = a = 0;
            if (s.MbX == 0 && n != 1 && n != 3)
                b = c = 0;
        }

        if (Abs(a - b) <= Abs(b - c))
        {
            pred = c;
            dirPtr[0] = 1;    // left
        }
        else
        {
            pred = a;
            dirPtr[0] = 0;    // top
        }

        // update predictor
        dcValPtr[0] = dcVal;
        return pred;
    }

    /// <summary>
    /// Get predicted DC value prediction dir: left=0, top=1 @param s MpegEncContext @param overlap flag indicating that overlap
    /// filtering is used @param pq integer part of picture quantizer @param[in] n block index in the current MB @param a_avail flag
    /// indicating top block availability @param c_avail flag indicating left block availability @param dc_val_ptr Pointer to DC
    /// predictor @param dir_ptr Prediction direction for use in AC prediction
    /// </summary>
    internal static int Vc1PredDc(MpvCtx s, int overlap, int pq, int n, int aAvail, int cAvail, Ptr<HPtr<short>> dcValPtr, Ptr<int> dirPtr)
    {
        int a = 0, b = 0, c = 0, wrap = 0, pred = 0;
        HPtr<short> dcVal = default;
        int mbPos = s.MbX + s.MbY * s.MbStride;
        int q1 = 0, q2 = 0;
        int dqscaleIndex = 0;

        // scale predictors if needed
        q1 = Abs(s.CurPic.QscaleTable[mbPos]);
        dqscaleIndex = Wmv3DcScaleTable[q1] - 1;
        if (dqscaleIndex < 0)
            return 0;

        wrap = s.BlockWrap[n];
        dcVal = s.DcVal + s.BlockIndex[n];
        // B A C X
        c = dcVal[-1];
        b = dcVal[-1 - wrap];
        a = dcVal[-wrap];

        if (cAvail != 0 && n != 1 && n != 3)
        {
            q2 = Abs(s.CurPic.QscaleTable[mbPos - 1]);
            if (q2 != 0 && q2 != q1)
                c = (int)((uint)c * (uint)Wmv3DcScaleTable[q2] * (uint)Vc1Dqscale[dqscaleIndex] + 131072u) >> 18;
        }
        if (aAvail != 0 && n != 2 && n != 3)
        {
            q2 = Abs(s.CurPic.QscaleTable[mbPos - s.MbStride]);
            if (q2 != 0 && q2 != q1)
                a = (int)((uint)a * (uint)Wmv3DcScaleTable[q2] * (uint)Vc1Dqscale[dqscaleIndex] + 131072u) >> 18;
        }
        if (aAvail != 0 && cAvail != 0 && n != 3)
        {
            int off = mbPos;
            if (n != 1)
                off--;
            if (n != 2)
                off -= s.MbStride;
            q2 = Abs(s.CurPic.QscaleTable[off]);
            if (q2 != 0 && q2 != q1)
                b = (int)((uint)b * (uint)Wmv3DcScaleTable[q2] * (uint)Vc1Dqscale[dqscaleIndex] + 131072u) >> 18;
        }

        if (cAvail != 0 && (aAvail == 0 || Abs(a - b) <= Abs(b - c)))
        {
            pred = c;
            dirPtr[0] = 1;    // left
        }
        else if (aAvail != 0)
        {
            pred = a;
            dirPtr[0] = 0;    // top
        }
        else
        {
            pred = 0;
            dirPtr[0] = 1;    // left
        }

        // update predictor
        dcValPtr[0] = dcVal;
        return pred;
    }

    internal static int Vc1CodedBlockPred(MpvCtx s, int n, int diff)
    {
        int xy = 0, wrap = 0, pred = 0, a = 0, b = 0, c = 0;

        xy = s.BlockIndex[n];
        wrap = s.B8Stride;
        // B C A X
        a = s.CodedBlock[xy - 1];
        b = s.CodedBlock[xy - 1 - wrap];
        c = s.CodedBlock[xy - wrap];

        if (b == c)
            pred = a;
        else
            pred = c;

        // store value
        s.CodedBlock[xy] = (byte)(pred ^ diff);

        return pred ^ diff;
    }

    /// <summary>
    /// Decode one AC coefficient @param v The VC1 context @param last Last coefficient @param skip How much zero coefficients to skip
    /// @param value Decoded AC coefficient value @param codingset set of VLC to decode data @see 8.1.3.4
    /// </summary>
    /// <summary>
    /// What the symbols of ac_coeff_table stand for: run | level &lt;&lt; 8 | last &lt;&lt; 16, or -1 for the escape code.
    /// </summary>
    private static readonly int[][] s_acSymbols = [.. Enumerable.Range(0, 8).Select(static c =>
    {
        var r = new int[Vc1AcSizes[c]];
        for (int i = 0; i < r.Length - 1; i++)
            r[i] = Vc1IndexDecodeTable[c * 370 + i * 2] | Vc1IndexDecodeTable[c * 370 + i * 2 + 1] << 8 | (i >= Vc1LastDecodeTable[c] ? 1 << 16 : 0);
        r[^1] = -1;
        return r;
    })];

    /// <summary>The last step of block decoding: every coefficient but the first times scale, and away from zero by quant.</summary>
    private static void ScaleAc(Span<short> block, int scale, int quant)
    {
        short dc = block[0];
        var s = Vector256.Create((short)scale);
        var q = Vector256.Create((short)quant);
        for (var b = block; b.Length >= 16; b = b[16..])
        {
            var x = Vector256.Create<short>(b);
            var p = x * s;
            var sign = p >> 15;
            (p + Vector256.AndNot((q ^ sign) - sign, Vector256.Equals(x, Vector256<short>.Zero))).CopyTo(b);
        }
        block[0] = dc;
    }

    /// <summary>
    /// The VLC tables with the meaning of the symbols: length | run &lt;&lt; 8 | level &lt;&lt; 16 | last &lt;&lt; 24. Negative lengths point to further tables
    /// as in <see cref="Vlc"/>; other negative values are the escape code or invalid.
    /// </summary>
    private static readonly int[][] s_acRuns = [.. Enumerable.Range(0, 8).Select(static c =>
    {
        int[] t = [.. Vc1AcCoeffTable[c].Table];
        for (int i = 0; i < t.Length; i++)
        {
            if ((sbyte)t[i] < 0) continue;
            int symbol = t[i] >> 8 < 0 ? -1 : s_acSymbols[c][t[i] >> 8];
            t[i] = symbol < 0 ? int.MinValue : symbol << 8 | t[i] & 255;
        }
        return t;
    })];

    /// <summary>
    /// Reads coefficients until the last one or the end of the scan and stores them times scale, and away from zero by step. Returns the
    /// scan position after the last coefficient, or a negative error code.
    /// </summary>
    private static int DecodeAcRun(VC1Context v, Span<short> block, ReadOnlySpan<byte> scan, int i, int codingset, int scale, int step)
    {
        BitCtx gb = v.Gb;
        int[] table = s_acRuns[codingset];
        ReadOnlySpan<byte> buf = gb.Buf;
        int at = gb.Index, start = gb.Start, end = gb.SizeInBits, valid = 0, last, run, value;
        ulong cache = 0;
        do
        {
            // code and sign have less than 25 bits
            if (valid < 32)
            {
                cache = BinaryPrimitives.ReadUInt64BigEndian(buf.Slice(start + (at >> 3), 8)) << (at & 7);
                valid = 57;
            }
            int e = table[(int)(cache >> (64 - AC_VLC_BITS))], len = (sbyte)e;
            if (len < 0)
            {
                int used = AC_VLC_BITS;
                do
                {
                    int bits = -len;
                    e = table[(e >> 8) + (int)(cache << used >> (64 - bits))];
                    len = (sbyte)e;
                    if (len < 0) used += bits;
                } while (len < 0);
                len += used;
            }
            if (e >= 0)
            {
                cache <<= len;
                int sign = (int)((long)cache >> 63);
                cache <<= 1;
                valid -= len + 1;
                at += len + 1;
                last = e >> 24 | (at - 1 > end ? 1 : 0);
                run = e >> 8 & 255;
                value = (e >> 16 & 255 ^ sign) - sign;
            }
            else
            {
                gb.Index = at;
                long r = AcEscape(v, codingset);
                if (r < 0) return (int)r;
                (at, valid) = (gb.Index, 0);
                last = (int)(r >> 48);
                run = (int)(r >> 32) & 0xFFFF;
                value = (int)r;
            }
            i += run;
            if ((uint)i >= (uint)scan.Length) break;
            value = (short)(value * scale);
            block[scan[i++]] = (short)(value + (value >> 31 ^ step) - (value >> 31));
        } while (last == 0);
        gb.Advance(at);
        return i;
    }

    /// <summary>One coefficient: value | run &lt;&lt; 32 | last &lt;&lt; 48, or a negative error code.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long AcEscape(VC1Context v, int codingset)
    {
        int last = 0, run = 0, value = 0, r = Vc1DecodeAcCoeff(v, ref last, ref run, ref value, codingset);
        return r < 0 ? r : (long)last << 48 | (long)run << 32 | (uint)value;
    }

    internal static int Vc1DecodeAcCoeff(VC1Context v, ref int last, ref int skip, ref int value, int codingset)
    {
        BitCtx gb = v.Gb;
        int index = 0, run = 0, level = 0, lst = 0, sign = 0;

        var vlc = Vc1AcCoeffTable[codingset];
        ReadOnlySpan<int> table = vlc.Table;
        int at = gb.Index, used = 0, bits = vlc.Bits;
        uint cache = gb.Cache(at);
        int e = table[(int)(cache >> (32 - bits))], len = (sbyte)e;
        while (len < 0)
        {
            used += bits;
            bits = -len;
            e = table[(e >> 8) + (int)(cache << used >> (32 - bits))];
            len = (sbyte)e;
        }
        used += len;
        index = e >> 8;
        if (index < 0)
        {
            gb.Advance(at + used);
            return index;
        }
        int symbol = s_acSymbols[codingset][index];
        if (symbol >= 0)
        {
            // code and sign have less than 25 bits
            sign = (int)(cache << used) >> 31;
            gb.Advance(at + used + 1);
            last = symbol >> 16 | (at + used > gb.SizeInBits ? 1 : 0);
            skip = symbol & 255;
            value = (symbol >> 8 & 255 ^ sign) - sign;
            return 0;
        }
        gb.Advance(at + used);
        {
            int escape = Decode210(gb);
            if (escape != 2)
            {
                index = GetVlc2(gb, Vc1AcCoeffTable[codingset], AC_VLC_BITS, 3);
                if ((uint)index >= (uint)Vc1AcSizes[codingset] - 1u)
                    return ErrInvalidData;
                run = Vc1IndexDecodeTable[codingset * 370 + index * 2];
                level = Vc1IndexDecodeTable[codingset * 370 + index * 2 + 1];
                lst = index >= Vc1LastDecodeTable[codingset] ? 1 : 0;
                if (escape == 0)
                {
                    if (lst != 0)
                        level += Vc1LastDeltaLevelTable[codingset * 44 + run];
                    else
                        level += Vc1DeltaLevelTable[codingset * 31 + run];
                }
                else
                {
                    if (lst != 0)
                        run += Vc1LastDeltaRunTable[codingset * 10 + level] + 1;
                    else
                        run += Vc1DeltaRunTable[codingset * 57 + level] + 1;
                }
                sign = (int)GetBits1(gb);
            }
            else
            {
                lst = (int)GetBits1(gb);
                if (v.Esc3LevelLength == 0)
                {
                    if (v.Pq < 8 || v.Dquantfrm != 0)    // table 59
                    {
                        v.Esc3LevelLength = (int)GetBits(gb, 3);
                        if (v.Esc3LevelLength == 0)
                            v.Esc3LevelLength = (int)(GetBits(gb, 2) + 8u);
                    }
                    else
                        v.Esc3LevelLength = GetUnary(gb, 1, 6) + 2;
                    v.Esc3RunLength = (int)(3u + GetBits(gb, 2));
                }
                run = (int)GetBits(gb, v.Esc3RunLength);
                sign = (int)GetBits1(gb);
                level = (int)GetBits(gb, v.Esc3LevelLength);
            }
        }

        last = lst;
        skip = run;
        value = (level ^ -sign) + sign;

        return 0;
    }

    /// <summary>
    /// Decode intra block in intra frames - should be faster than decode_intra_block @param v VC1Context @param block block to decode
    /// @param[in] n subblock index @param coded are AC coeffs present or not @param codingset set of VLC to decode data
    /// </summary>
    internal static int Vc1DecodeIBlock(VC1Context v, HPtr<short> block, int n, int coded, int codingset)
    {
        var bl = block.Span(64);
        BitCtx gb = v.Gb;
        MpvCtx s = v.S;
        int dcPredDir = 0;    // Direction of the DC prediction used
        HPtr<short> dcVal = default;
        HPtr<short> acVal = default, acVal2 = default;
        int dcdiff = 0, scale = 0;

        // Get DC differential
        dcdiff = GetVlc2(gb, Msmp4DcVlc[v.DcTableIndex * 2 + (n >= 4 ? 1 : 0)], 9, 3);
        if (dcdiff != 0)
        {
            int m = v.Pq == 1 || v.Pq == 2 ? 3 - v.Pq : 0;
            if (dcdiff == 119)    // ESC index value
                dcdiff = (int)GetBits(gb, 8 + m);
            else
            {
                if (m != 0)
                    dcdiff = (int)((uint)(dcdiff << m) + GetBits(gb, m) - (uint)((1 << m) - 1));
            }
            if (GetBits1(gb) != 0)
                dcdiff = -dcdiff;
        }

        // Prediction
        dcdiff += Vc1IPredDc(v.S, v.Overlap, v.Pq, n, new Ptr<HPtr<short>>(ref dcVal), new Ptr<int>(ref dcPredDir));
        dcVal[0] = (short)dcdiff;

        // Store the quantized DC coeff, used for prediction
        bl[0] = (short)(dcdiff * s.YDcScale);

        acVal = s.AcVal + s.BlockIndex[n] * 16;
        acVal2 = acVal;
        if (dcPredDir != 0)    // left
            acVal -= 16;
        else
            acVal -= 16 * s.BlockWrap[n];

        scale = v.Pq * 2 + v.Halfpq;

        // AC Decoding
        if (coded != 0)
        {
            HPtr<byte> zzTable = default;
            int k = 0;

            if (v.S.AcPred != 0)
            {
                if (dcPredDir == 0)
                    zzTable = v.Zz8x8.H(128);
                else
                    zzTable = v.Zz8x8.H(192);
            }
            else
                zzTable = v.Zz8x8.H(64);

            int ret = DecodeAcRun(v, bl, zzTable.Span(64), 1, codingset, 1, 0);
            if (ret < 0)
                return ret;

            // apply AC prediction if needed
            if (s.AcPred != 0)
            {
                int sh = 0;
                if (dcPredDir != 0)    // left
                    sh = v.LeftBlkSh;
                else
                {
                    sh = v.TopBlkSh;
                    acVal += 8;
                }
                for (k = 1; k < 8; k++)
                    bl[(k << sh)] += (short)acVal[k];
            }
            // save AC coeffs for further prediction
            var saved = acVal2.Span(16);
            int left = v.LeftBlkSh, top = v.TopBlkSh;
            for (k = 1; k < 8; k++) (saved[k], saved[k + 8]) = (bl[k << left], bl[k << top]);

            // scale AC coeffs
            ScaleAc(bl, scale, v.Pquantizer == 0 ? v.Pq : 0);
        }
        else
        {
            int k = 0;

            acVal2.Clear(16);

            // apply AC prediction if needed
            if (s.AcPred != 0)
            {
                int sh = 0;
                if (dcPredDir != 0)    // left
                    sh = v.LeftBlkSh;
                else
                {
                    sh = v.TopBlkSh;
                    acVal += 8;
                    acVal2 += 8;
                }
                acVal2.CopyFrom(acVal, 8);
                for (k = 1; k < 8; k++)
                {
                    bl[(k << sh)] = (short)(acVal[k] * scale);
                    if (v.Pquantizer == 0 && bl[(k << sh)] != 0)
                        bl[(k << sh)] += (short)(bl[(k << sh)] < 0 ? -v.Pq : v.Pq);
                }
            }
        }

        return 0;
    }

    /// <summary>
    /// Decode intra block in intra frames - should be faster than decode_intra_block @param v VC1Context @param block block to decode
    /// @param[in] n subblock number @param coded are AC coeffs present or not @param codingset set of VLC to decode data @param
    /// mquant quantizer value for this macroblock
    /// </summary>
    internal static int Vc1DecodeIBlockAdv(VC1Context v, HPtr<short> block, int n, int coded, int codingset, int mquant)
    {
        var bl = block.Span(64);
        BitCtx gb = v.Gb;
        MpvCtx s = v.S;
        int dcPredDir = 0;    // Direction of the DC prediction used
        HPtr<short> dcVal = default;
        HPtr<short> acVal = default, acVal2 = default;
        int dcdiff = 0;
        int aAvail = v.AAvail, cAvail = v.CAvail;
        int usePred = s.AcPred;
        int scale = 0;
        int q1 = 0, q2 = 0;
        int mbPos = s.MbX + s.MbY * s.MbStride;
        int quant = Abs(mquant);

        // Get DC differential
        dcdiff = GetVlc2(gb, Msmp4DcVlc[v.DcTableIndex * 2 + (n >= 4 ? 1 : 0)], 9, 3);
        if (dcdiff != 0)
        {
            int m = quant == 1 || quant == 2 ? 3 - quant : 0;
            if (dcdiff == 119)    // ESC index value
                dcdiff = (int)GetBits(gb, 8 + m);
            else
            {
                if (m != 0)
                    dcdiff = (int)((uint)(dcdiff << m) + GetBits(gb, m) - (uint)((1 << m) - 1));
            }
            if (GetBits1(gb) != 0)
                dcdiff = -dcdiff;
        }

        // Prediction
        dcdiff += Vc1PredDc(v.S, v.Overlap, quant, n, v.AAvail, v.CAvail, new Ptr<HPtr<short>>(ref dcVal), new Ptr<int>(ref dcPredDir));
        dcVal[0] = (short)dcdiff;

        // Store the quantized DC coeff, used for prediction
        bl[0] = (short)(dcdiff * s.YDcScale);

        // check if AC is needed at all
        if (aAvail == 0 && cAvail == 0)
            usePred = 0;

        scale = quant * 2 + (mquant < 0 ? 0 : v.Halfpq);

        acVal = s.AcVal + s.BlockIndex[n] * 16;
        acVal2 = acVal;
        if (dcPredDir != 0)    // left
            acVal -= 16;
        else
            acVal -= 16 * s.BlockWrap[n];

        q1 = s.CurPic.QscaleTable[mbPos];
        if (n == 3)
            q2 = q1;
        else if (dcPredDir != 0)
        {
            if (n == 1)
                q2 = q1;
            else if (cAvail != 0 && mbPos != 0)
                q2 = s.CurPic.QscaleTable[mbPos - 1];
        }
        else
        {
            if (n == 2)
                q2 = q1;
            else if (aAvail != 0 && mbPos >= s.MbStride)
                q2 = s.CurPic.QscaleTable[mbPos - s.MbStride];
        }

        // AC Decoding
        if (coded != 0)
        {
            HPtr<byte> zzTable = default;
            int k = 0;

            if (v.S.AcPred != 0)
            {
                if (usePred == 0 && v.Fcm == ILACE_FRAME)
                    zzTable = v.Zzi8x8.H();
                else
                {
                    if (dcPredDir == 0)    // top
                        zzTable = v.Zz8x8.H(128);
                    else
                        zzTable = v.Zz8x8.H(192);
                }
            }
            else
            {
                if (v.Fcm != ILACE_FRAME)
                    zzTable = v.Zz8x8.H(64);
                else
                    zzTable = v.Zzi8x8.H();
            }

            int ret = DecodeAcRun(v, bl, zzTable.Span(64), 1, codingset, 1, 0);
            if (ret < 0)
                return ret;

            // apply AC prediction if needed
            if (usePred != 0)
            {
                int sh = 0;
                if (dcPredDir != 0)    // left
                    sh = v.LeftBlkSh;
                else
                {
                    sh = v.TopBlkSh;
                    acVal += 8;
                }
                // scale predictors if needed
                q1 = Abs(q1) * 2 + (q1 < 0 ? 0 : v.Halfpq) - 1;
                if (q1 < 1)
                    return ErrInvalidData;
                if (q2 != 0)
                    q2 = Abs(q2) * 2 + (q2 < 0 ? 0 : v.Halfpq) - 1;
                if (q2 != 0 && q1 != q2)
                {
                    for (k = 1; k < 8; k++)
                        bl[(k << sh)] += (short)((int)((uint)acVal[k] * (uint)q2 * (uint)Vc1Dqscale[q1 - 1] + 131072u) >> 18);
                }
                else
                {
                    for (k = 1; k < 8; k++)
                        bl[(k << sh)] += (short)acVal[k];
                }
            }
            // save AC coeffs for further prediction
            var saved = acVal2.Span(16);
            int left = v.LeftBlkSh, top = v.TopBlkSh;
            for (k = 1; k < 8; k++) (saved[k], saved[k + 8]) = (bl[k << left], bl[k << top]);

            // scale AC coeffs
            ScaleAc(bl, scale, v.Pquantizer == 0 ? quant : 0);
        }
        else
        {
            int k = 0;

            acVal2.Clear(16);

            // apply AC prediction if needed
            if (usePred != 0)
            {
                int sh = 0;
                if (dcPredDir != 0)    // left
                    sh = v.LeftBlkSh;
                else
                {
                    sh = v.TopBlkSh;
                    acVal += 8;
                    acVal2 += 8;
                }
                acVal2.CopyFrom(acVal, 8);
                q1 = Abs(q1) * 2 + (q1 < 0 ? 0 : v.Halfpq) - 1;
                if (q1 < 1)
                    return ErrInvalidData;
                if (q2 != 0)
                    q2 = Abs(q2) * 2 + (q2 < 0 ? 0 : v.Halfpq) - 1;
                if (q2 != 0 && q1 != q2)
                {
                    for (k = 1; k < 8; k++)
                        acVal2[k] = (short)((int)((uint)(acVal2[k] * q2) * (uint)Vc1Dqscale[q1 - 1] + 131072u) >> 18);
                }
                for (k = 1; k < 8; k++)
                {
                    bl[(k << sh)] = (short)(acVal2[k] * scale);
                    if (v.Pquantizer == 0 && bl[(k << sh)] != 0)
                        bl[(k << sh)] += (short)(bl[(k << sh)] < 0 ? -quant : quant);
                }
            }
        }

        return 0;
    }

    /// <summary>
    /// Decode intra block in inter frames - more generic version than vc1_decode_i_block @param v VC1Context @param block block to
    /// decode @param[in] n subblock index @param coded are AC coeffs present or not @param mquant block quantizer @param codingset
    /// set of VLC to decode data
    /// </summary>
    internal static int Vc1DecodeIntraBlock(VC1Context v, HPtr<short> block, int n, int coded, int mquant, int codingset)
    {
        BitCtx gb = v.Gb;
        MpvCtx s = v.S;
        int dcPredDir = 0;    // Direction of the DC prediction used
        HPtr<short> dcVal = default;
        HPtr<short> acVal = default, acVal2 = default;
        int dcdiff = 0;
        int mbPos = s.MbX + s.MbY * s.MbStride;
        int aAvail = v.AAvail, cAvail = v.CAvail;
        int usePred = s.AcPred;
        int scale = 0;
        int q1 = 0, q2 = 0;
        int quant = Abs(mquant);

        var bl = block.Span(64);
        bl.Clear();

        // XXX: Guard against dumb values of mquant
        quant = (int)ClipUIntP2(quant, 5);

        // Set DC scale - y and c use the same so we only set y
        s.YDcScale = Wmv3DcScaleTable[quant];

        // Get DC differential
        dcdiff = GetVlc2(gb, Msmp4DcVlc[v.DcTableIndex * 2 + (n >= 4 ? 1 : 0)], 9, 3);
        if (dcdiff != 0)
        {
            int m = quant == 1 || quant == 2 ? 3 - quant : 0;
            if (dcdiff == 119)    // ESC index value
                dcdiff = (int)GetBits(gb, 8 + m);
            else
            {
                if (m != 0)
                    dcdiff = (int)((uint)(dcdiff << m) + GetBits(gb, m) - (uint)((1 << m) - 1));
            }
            if (GetBits1(gb) != 0)
                dcdiff = -dcdiff;
        }

        // Prediction
        dcdiff += Vc1PredDc(v.S, v.Overlap, quant, n, aAvail, cAvail, new Ptr<HPtr<short>>(ref dcVal), new Ptr<int>(ref dcPredDir));
        dcVal[0] = (short)dcdiff;

        // Store the quantized DC coeff, used for prediction
        bl[0] = (short)(dcdiff * s.YDcScale);

        // AC Decoding
        // check if AC is needed at all and adjust direction if needed
        if (aAvail == 0)
            dcPredDir = 1;
        if (cAvail == 0)
            dcPredDir = 0;
        if (aAvail == 0 && cAvail == 0)
            usePred = 0;
        acVal = s.AcVal + s.BlockIndex[n] * 16;
        acVal2 = acVal;

        scale = quant * 2 + (mquant < 0 ? 0 : v.Halfpq);

        if (dcPredDir != 0)    // left
            acVal -= 16;
        else
            acVal -= 16 * s.BlockWrap[n];

        q1 = s.CurPic.QscaleTable[mbPos];
        if (dcPredDir != 0 && cAvail != 0 && mbPos != 0)
            q2 = s.CurPic.QscaleTable[mbPos - 1];
        if (dcPredDir == 0 && aAvail != 0 && mbPos >= s.MbStride)
            q2 = s.CurPic.QscaleTable[mbPos - s.MbStride];
        if (dcPredDir != 0 && n == 1)
            q2 = q1;
        if (dcPredDir == 0 && n == 2)
            q2 = q1;
        if (n == 3)
            q2 = q1;

        if (coded != 0)
        {
            int k = 0;

            var scan = v.Fcm == PROGRESSIVE ? v.Zz8x8.AsSpan(0, 64) : usePred != 0 && v.Fcm == ILACE_FRAME ? v.Zz8x8.AsSpan(dcPredDir == 0 ? 128 : 192, 64) : v.Zzi8x8;
            int ret = DecodeAcRun(v, bl, scan, 1, codingset, 1, 0);
            if (ret < 0)
                return ret;

            // apply AC prediction if needed
            if (usePred != 0)
            {
                // scale predictors if needed
                q1 = Abs(q1) * 2 + (q1 < 0 ? 0 : v.Halfpq) - 1;
                if (q1 < 1)
                    return ErrInvalidData;
                if (q2 != 0)
                    q2 = Abs(q2) * 2 + (q2 < 0 ? 0 : v.Halfpq) - 1;
                if (q2 != 0 && q1 != q2)
                {
                    if (dcPredDir != 0)    // left
                    {
                        for (k = 1; k < 8; k++)
                            bl[(k << v.LeftBlkSh)] += (short)((int)((uint)(acVal[k] * q2) * (uint)Vc1Dqscale[q1 - 1] + 131072u) >> 18);
                    }
                    else
                    {
                        for (k = 1; k < 8; k++)
                            bl[(k << v.TopBlkSh)] += (short)((int)((uint)(acVal[k + 8] * q2) * (uint)Vc1Dqscale[q1 - 1] + 131072u) >> 18);
                    }
                }
                else
                {
                    if (dcPredDir != 0)    // left
                    {
                        for (k = 1; k < 8; k++)
                            bl[(k << v.LeftBlkSh)] += (short)acVal[k];
                    }
                    else
                    {
                        for (k = 1; k < 8; k++)
                            bl[(k << v.TopBlkSh)] += (short)acVal[k + 8];
                    }
                }
            }
            // save AC coeffs for further prediction
            var saved = acVal2.Span(16);
            int left = v.LeftBlkSh, top = v.TopBlkSh;
            for (k = 1; k < 8; k++) (saved[k], saved[k + 8]) = (bl[k << left], bl[k << top]);

            // scale AC coeffs
            ScaleAc(bl, scale, v.Pquantizer == 0 ? quant : 0);
        }
        else
        {
            int k = 0;

            acVal2.Clear(16);
            if (dcPredDir != 0)    // left
            {
                if (usePred != 0)
                {
                    acVal2.CopyFrom(acVal, 8);
                    q1 = Abs(q1) * 2 + (q1 < 0 ? 0 : v.Halfpq) - 1;
                    if (q1 < 1)
                        return ErrInvalidData;
                    if (q2 != 0)
                        q2 = Abs(q2) * 2 + (q2 < 0 ? 0 : v.Halfpq) - 1;
                    if (q2 != 0 && q1 != q2)
                    {
                        for (k = 1; k < 8; k++)
                            acVal2[k] = (short)((int)((uint)acVal2[k] * (uint)q2 * (uint)Vc1Dqscale[q1 - 1] + 131072u) >> 18);
                    }
                }
            }
            else
            {
                if (usePred != 0)
                {
                    (acVal2 + 8).CopyFrom(acVal + 8, 8);
                    q1 = Abs(q1) * 2 + (q1 < 0 ? 0 : v.Halfpq) - 1;
                    if (q1 < 1)
                        return ErrInvalidData;
                    if (q2 != 0)
                        q2 = Abs(q2) * 2 + (q2 < 0 ? 0 : v.Halfpq) - 1;
                    if (q2 != 0 && q1 != q2)
                    {
                        for (k = 1; k < 8; k++)
                            acVal2[k + 8] = (short)((int)((uint)acVal2[k + 8] * (uint)q2 * (uint)Vc1Dqscale[q1 - 1] + 131072u) >> 18);
                    }
                }
            }

            // apply AC prediction if needed
            if (usePred != 0)
            {
                if (dcPredDir != 0)    // left
                {
                    for (k = 1; k < 8; k++)
                    {
                        bl[(k << v.LeftBlkSh)] = (short)(acVal2[k] * scale);
                        if (v.Pquantizer == 0 && bl[(k << v.LeftBlkSh)] != 0)
                            bl[(k << v.LeftBlkSh)] += (short)(bl[(k << v.LeftBlkSh)] < 0 ? -quant : quant);
                    }
                }
                else
                {
                    for (k = 1; k < 8; k++)
                    {
                        bl[(k << v.TopBlkSh)] = (short)(acVal2[k + 8] * scale);
                        if (v.Pquantizer == 0 && bl[(k << v.TopBlkSh)] != 0)
                            bl[(k << v.TopBlkSh)] += (short)(bl[(k << v.TopBlkSh)] < 0 ? -quant : quant);
                    }
                }
            }
        }

        return 0;
    }

    /// <summary>Decode P block</summary>
    internal static int Vc1DecodePBlock(VC1Context v, HPtr<short> block, int n, int mquant, int ttmb, int firstBlock, HPtr<byte> dst, int linesize, int skipBlock, Ptr<int> ttmbOut)
    {
        MpvCtx s = v.S;
        BitCtx gb = v.Gb;
        int i = 0, j = 0;
        int subblkpat = 0;
        int scale = 0, off = 0, last = 0;
        int ttblk = ttmb & 7;
        int pat = 0;
        int quant = Abs(mquant), step = v.Pquantizer == 0 ? quant : 0;

        var bl = block.Span(64);
        bl.Clear();

        if (ttmb == -1)
            ttblk = Vc1TtblkToTt[v.TtIndex * 8 + GetVlc2(gb, Vc1TtblkVlc[v.TtIndex], 5, 1)];
        if (ttblk == TT_4X4)
            subblkpat = ~(GetVlc2(gb, Vc1SubblkpatVlc[v.TtIndex], 6, 1) + 1);
        if (ttblk != TT_8X8 && ttblk != TT_4X4 && (v.Ttmbf != 0 || (ttmb != -1 && (ttmb & 8) != 0 && firstBlock == 0) || (v.ResRtmFlag == 0 && firstBlock == 0)))
        {
            subblkpat = Decode012(gb);
            if (subblkpat != 0)
            {
                subblkpat ^= 3;    // swap decoded pattern bits
            }
            if (ttblk == TT_8X4_TOP || ttblk == TT_8X4_BOTTOM)
                ttblk = TT_8X4;
            if (ttblk == TT_4X8_RIGHT || ttblk == TT_4X8_LEFT)
                ttblk = TT_4X8;
        }
        scale = quant * 2 + (mquant < 0 ? 0 : v.Halfpq);

        // convert transforms like 8X4_TOP to generic TT and SUBBLKPAT
        if (ttblk == TT_8X4_TOP || ttblk == TT_8X4_BOTTOM)
        {
            subblkpat = 2 - (ttblk == TT_8X4_TOP ? 1 : 0);
            ttblk = TT_8X4;
        }
        if (ttblk == TT_4X8_RIGHT || ttblk == TT_4X8_LEFT)
        {
            subblkpat = 2 - (ttblk == TT_4X8_LEFT ? 1 : 0);
            ttblk = TT_4X8;
        }
        switch (ttblk)
        {
            case TT_8X8:
                pat = 15;
                i = 0;
                last = 0;
                i = DecodeAcRun(v, bl, v.Fcm == 0 ? v.Zz8x8.AsSpan(0, 64) : v.Zzi8x8, 0, v.Codingset2, scale, step);
                if (i < 0)
                    return i;
                if (skipBlock == 0)
                {
                    if (i == 1)
                        v.Vc1dsp.Vc1InvTrans8x8Dc(dst, linesize, block);
                    else
                    {
                        v.Vc1dsp.Vc1InvTrans8x8(block);
                        Lib.AddPixelsClamped(block, dst, linesize);
                    }
                }
                break;
            case TT_4X4:
                pat = ~subblkpat & 15;
                for (j = 0; j < 4; j++)
                {
                    last = subblkpat & 1 << 3 - j;
                    i = 0;
                    off = (j & 1) * 4 + (j & 2) * 16;
                    if (last == 0)
                    {
                        i = DecodeAcRun(v, bl[off..], v.Fcm == 0 ? Vc1SimpleProgressive4x4Zz : Vc1AdvInterlaced4x4Zz, 0, v.Codingset2, scale, step);
                        if (i < 0)
                            return i;
                    }
                    if ((subblkpat & 1 << 3 - j) == 0 && skipBlock == 0)
                    {
                        if (i == 1)
                            v.Vc1dsp.Vc1InvTrans4x4Dc(dst + ((j & 1) * 4 + (j & 2) * 2 * linesize), linesize, block + off);
                        else
                            v.Vc1dsp.Vc1InvTrans4x4(dst + ((j & 1) * 4 + (j & 2) * 2 * linesize), linesize, block + off);
                    }
                }
                break;
            case TT_8X4:
                pat = ~((subblkpat & 2) * 6 + (subblkpat & 1) * 3) & 15;
                for (j = 0; j < 2; j++)
                {
                    last = subblkpat & 1 << 1 - j;
                    i = 0;
                    off = j * 32;
                    if (last == 0)
                    {
                        i = DecodeAcRun(v, bl[off..], v.Fcm == 0 ? v.Zz8x4.Span(32) : Vc1AdvInterlaced8x4Zz, 0, v.Codingset2, scale, step);
                        if (i < 0)
                            return i;
                    }
                    if ((subblkpat & 1 << 1 - j) == 0 && skipBlock == 0)
                    {
                        if (i == 1)
                            v.Vc1dsp.Vc1InvTrans8x4Dc(dst + j * 4 * linesize, linesize, block + off);
                        else
                            v.Vc1dsp.Vc1InvTrans8x4(dst + j * 4 * linesize, linesize, block + off);
                    }
                }
                break;
            case TT_4X8:
                pat = ~(subblkpat * 5) & 15;
                for (j = 0; j < 2; j++)
                {
                    last = subblkpat & 1 << 1 - j;
                    i = 0;
                    off = j * 4;
                    if (last == 0)
                    {
                        i = DecodeAcRun(v, bl[off..], v.Fcm == 0 ? v.Zz4x8.Span(32) : Vc1AdvInterlaced4x8Zz, 0, v.Codingset2, scale, step);
                        if (i < 0)
                            return i;
                    }
                    if ((subblkpat & 1 << 1 - j) == 0 && skipBlock == 0)
                    {
                        if (i == 1)
                            v.Vc1dsp.Vc1InvTrans4x8Dc(dst + j * 4, linesize, block + off);
                        else
                            v.Vc1dsp.Vc1InvTrans4x8(dst + j * 4, linesize, block + off);
                    }
                }
                break;
        }
        if (!ttmbOut.IsNull)
            ttmbOut[0] |= ttblk << n * 4;
        return pat;
    }

    /// <summary>Decode one P-frame MB</summary>
    internal static int Vc1DecodePMb(VC1Context v)
    {
        MpvCtx s = v.S;
        BitCtx gb = v.Gb;
        int i = 0, j = 0;
        int mbPos = s.MbX + s.MbY * s.MbStride;
        int cbp = 0;    // cbp decoding stuff
        int mqdiff = 0, mquant = 0;    // MB quantization
        int ttmb = v.Ttfrm;    // MB Transform type

        bool mbHasCoeffs = true;    // last_flag
        int dmvX = 0, dmvY = 0;    // Differential MV components
        int index = 0, index1 = 0;    // LUT indexes
        int val = 0, sign = 0;    // temp values
        int firstBlock = 1;
        int dstIdx = 0, off = 0;
        int skipped = 0, fourmv = 0;
        int blockCbp = 0, pat = 0, blockTt = 0, blockIntra = 0;
        int ret = 0;

        mquant = v.Pq;    // lossy initialization

        if (v.MvTypeIsRaw != 0)
            fourmv = (int)GetBits1(gb);
        else
            fourmv = v.MvTypeMbPlane[mbPos];
        if (v.SkipIsRaw != 0)
            skipped = (int)GetBits1(gb);
        else
            skipped = v.S.MbskipTable[mbPos];

        if (fourmv == 0)    // 1MV mode
        {
            if (skipped == 0)
            {
                index = 1 + GetVlc2(gb, Vc1MvDiffVlc[v.MvTableIndex], 9, 2);
                if (index > 36)
                {
                    mbHasCoeffs = true;
                    index -= 37;
                }
                else
                    mbHasCoeffs = false;
                s.MbIntra = 0;
                if (index == 0)
                    dmvX = dmvY = 0;
                else if (index == 35)
                {
                    dmvX = (int)GetBits(gb, v.KX - 1 + s.QuarterSample);
                    dmvY = (int)GetBits(gb, v.KY - 1 + s.QuarterSample);
                }
                else if (index == 36)
                {
                    dmvX = 0;
                    dmvY = 0;
                    s.MbIntra = 1;
                }
                else
                {
                    index1 = index % 6;
                    dmvX = OffsetTable[9 + index1];
                    val = SizeTable[index1] - (s.QuarterSample == 0 && index1 == 5 ? 1 : 0);
                    if (val > 0)
                    {
                        val = (int)GetBits(gb, val);
                        sign = 0 - (val & 1);
                        dmvX = (sign ^ (val >> 1) + dmvX) - sign;
                    }
                    index1 = index / 6;
                    dmvY = OffsetTable[9 + index1];
                    val = SizeTable[index1] - (s.QuarterSample == 0 && index1 == 5 ? 1 : 0);
                    if (val > 0)
                    {
                        val = (int)GetBits(gb, val);
                        sign = 0 - (val & 1);
                        dmvY = (sign ^ (val >> 1) + dmvY) - sign;
                    }
                }

                if (s.MbIntra != 0)
                {
                    s.CurPic.MotionVal[1][s.BlockIndex[0] * 2] = 0;
                    s.CurPic.MotionVal[1][s.BlockIndex[0] * 2 + 1] = 0;
                }
                s.CurPic.MbType[mbPos] = (uint)(s.MbIntra != 0 ? 1 << 0 : 1 << 3);
                Vc1PredMv(v, 0, dmvX, dmvY, 1, v.RangeX, v.RangeY, v.MbType, 0, 0);

                // FIXME Set DC val for inter block ?
                if (s.MbIntra != 0 && !mbHasCoeffs)
                {
                    if (v.Dquantfrm != 0)
                    {
                        int edges = 0;
                        if (v.Dqprofile == DQPROFILE_ALL_MBS)
                        {
                            if (v.Dqbilevel != 0)
                                mquant = GetBits1(gb) != 0 ? -v.Altpq : v.Pq;
                            else
                            {
                                mqdiff = (int)GetBits(gb, 3);
                                if (mqdiff != 7)
                                    mquant = -v.Pq - mqdiff;
                                else
                                    mquant = (int)(0u - GetBits(gb, 5));
                            }
                        }
                        if (v.Dqprofile == DQPROFILE_SINGLE_EDGE)
                            edges = 1 << v.Dqsbedge;
                        else if (v.Dqprofile == DQPROFILE_DOUBLE_EDGES)
                            edges = (3 << v.Dqsbedge) % 15;
                        else if (v.Dqprofile == DQPROFILE_FOUR_EDGES)
                            edges = 15;
                        if ((edges & 1) != 0 && s.MbX == 0)
                            mquant = -v.Altpq;
                        if ((edges & 2) != 0 && s.MbY == 0)
                            mquant = -v.Altpq;
                        if ((edges & 4) != 0 && s.MbX == s.MbWidth - 1)
                            mquant = -v.Altpq;
                        if ((edges & 8) != 0 && s.MbY == (s.MbHeight >> v.FieldMode) - 1)
                            mquant = -v.Altpq;
                        if (mquant == 0 || mquant > 31 || mquant < -31)
                            mquant = 1;
                    }
                    s.AcPred = (int)GetBits1(gb);
                    cbp = 0;
                }
                else if (mbHasCoeffs)
                {
                    if (s.MbIntra != 0)
                        s.AcPred = (int)GetBits1(gb);
                    cbp = GetVlc2(gb, v.CbpcyVlc, 9, 2);
                    if (v.Dquantfrm != 0)
                    {
                        int edges = 0;
                        if (v.Dqprofile == DQPROFILE_ALL_MBS)
                        {
                            if (v.Dqbilevel != 0)
                                mquant = GetBits1(gb) != 0 ? -v.Altpq : v.Pq;
                            else
                            {
                                mqdiff = (int)GetBits(gb, 3);
                                if (mqdiff != 7)
                                    mquant = -v.Pq - mqdiff;
                                else
                                    mquant = (int)(0u - GetBits(gb, 5));
                            }
                        }
                        if (v.Dqprofile == DQPROFILE_SINGLE_EDGE)
                            edges = 1 << v.Dqsbedge;
                        else if (v.Dqprofile == DQPROFILE_DOUBLE_EDGES)
                            edges = (3 << v.Dqsbedge) % 15;
                        else if (v.Dqprofile == DQPROFILE_FOUR_EDGES)
                            edges = 15;
                        if ((edges & 1) != 0 && s.MbX == 0)
                            mquant = -v.Altpq;
                        if ((edges & 2) != 0 && s.MbY == 0)
                            mquant = -v.Altpq;
                        if ((edges & 4) != 0 && s.MbX == s.MbWidth - 1)
                            mquant = -v.Altpq;
                        if ((edges & 8) != 0 && s.MbY == (s.MbHeight >> v.FieldMode) - 1)
                            mquant = -v.Altpq;
                        if (mquant == 0 || mquant > 31 || mquant < -31)
                            mquant = 1;
                    }
                }
                else
                {
                    mquant = v.Pq;
                    cbp = 0;
                }
                s.CurPic.QscaleTable[mbPos] = (sbyte)mquant;

                if (v.Ttmbf == 0 && s.MbIntra == 0 && mbHasCoeffs)
                    ttmb = GetVlc2(gb, Vc1TtmbVlc[v.TtIndex], 9, 2);
                if (s.MbIntra == 0)
                    Vc1Mc1mv(v, 0);
                dstIdx = 0;
                for (i = 0; i < 6; i++)
                {
                    s.DcVal[s.BlockIndex[i]] = 0;
                    dstIdx += i >> 2;
                    val = cbp >> 5 - i & 1;
                    off = (i & 4) != 0 ? 0 : (i & 1) * 8 + (i & 2) * 4 * s.Linesize;
                    v.MbType[s.BlockIndex[i]] = (byte)s.MbIntra;
                    if (s.MbIntra != 0)
                    {
                        // check if prediction blocks A and C are available
                        v.AAvail = v.CAvail = 0;
                        if (i == 2 || i == 3 || s.FirstSliceLine == 0)
                            v.AAvail = v.MbType[s.BlockIndex[i] - s.BlockWrap[i]];
                        if (i == 1 || i == 3 || s.MbX != 0)
                            v.CAvail = v.MbType[s.BlockIndex[i] - 1];

                        ret = Vc1DecodeIntraBlock(v, v.Block + (v.CurBlkIdx * 384 + BlockMap[i] * 64), i, val, mquant, (i & 4) != 0 ? v.Codingset2 : v.Codingset);
                        if (ret < 0)
                            return ret;
                        v.Vc1dsp.Vc1InvTrans8x8(v.Block + (v.CurBlkIdx * 384 + BlockMap[i] * 64));
                        if (v.Rangeredfrm != 0)
                        {
                            for (j = 0; j < 64; j++)
                                v.Block[v.CurBlkIdx * 384 + BlockMap[i] * 64 + j] *= 2;
                        }
                        blockCbp |= 15 << (i << 2);
                        blockIntra |= 1 << i;
                    }
                    else if (val != 0)
                    {
                        pat = Vc1DecodePBlock(v, v.Block + (v.CurBlkIdx * 384 + BlockMap[i] * 64), i, mquant, ttmb, firstBlock, s.Dest[dstIdx] + off, (i & 4) != 0 ? s.Uvlinesize : s.Linesize, false ? 1 : 0, new Ptr<int>(ref blockTt));
                        if (pat < 0)
                            return pat;
                        blockCbp |= pat << (i << 2);
                        if (v.Ttmbf == 0 && ttmb < 8)
                            ttmb = -1;
                        firstBlock = 0;
                    }
                }
            }
            else
            {
                s.MbIntra = 0;
                for (i = 0; i < 6; i++)
                {
                    v.MbType[s.BlockIndex[i]] = 0;
                    s.DcVal[s.BlockIndex[i]] = 0;
                }
                s.CurPic.MbType[mbPos] = (uint)(1 << 17);
                s.CurPic.QscaleTable[mbPos] = 0;
                Vc1PredMv(v, 0, 0, 0, 1, v.RangeX, v.RangeY, v.MbType, 0, 0);
                Vc1Mc1mv(v, 0);
            }
        }
        else
        {
            if (skipped == 0)    // unskipped MB
            {
                int intraCount = 0, codedInter = 0;
                InlineArray6<int> isIntraBuf = default;
                Span<int> isIntra = isIntraBuf;
                InlineArray6<int> isCodedBuf = default;
                Span<int> isCoded = isCodedBuf;
                // Get CBPCY
                cbp = GetVlc2(gb, v.CbpcyVlc, 9, 2);
                for (i = 0; i < 6; i++)
                {
                    val = cbp >> 5 - i & 1;
                    s.DcVal[s.BlockIndex[i]] = 0;
                    s.MbIntra = 0;
                    if (i < 4)
                    {
                        dmvX = dmvY = 0;
                        s.MbIntra = 0;
                        mbHasCoeffs = false;
                        if (val != 0)
                        {
                            index = 1 + GetVlc2(gb, Vc1MvDiffVlc[v.MvTableIndex], 9, 2);
                            if (index > 36)
                            {
                                mbHasCoeffs = true;
                                index -= 37;
                            }
                            else
                                mbHasCoeffs = false;
                            s.MbIntra = 0;
                            if (index == 0)
                                dmvX = dmvY = 0;
                            else if (index == 35)
                            {
                                dmvX = (int)GetBits(gb, v.KX - 1 + s.QuarterSample);
                                dmvY = (int)GetBits(gb, v.KY - 1 + s.QuarterSample);
                            }
                            else if (index == 36)
                            {
                                dmvX = 0;
                                dmvY = 0;
                                s.MbIntra = 1;
                            }
                            else
                            {
                                index1 = index % 6;
                                dmvX = OffsetTable[9 + index1];
                                val = SizeTable[index1] - (s.QuarterSample == 0 && index1 == 5 ? 1 : 0);
                                if (val > 0)
                                {
                                    val = (int)GetBits(gb, val);
                                    sign = 0 - (val & 1);
                                    dmvX = (sign ^ (val >> 1) + dmvX) - sign;
                                }
                                index1 = index / 6;
                                dmvY = OffsetTable[9 + index1];
                                val = SizeTable[index1] - (s.QuarterSample == 0 && index1 == 5 ? 1 : 0);
                                if (val > 0)
                                {
                                    val = (int)GetBits(gb, val);
                                    sign = 0 - (val & 1);
                                    dmvY = (sign ^ (val >> 1) + dmvY) - sign;
                                }
                            }
                        }
                        Vc1PredMv(v, i, dmvX, dmvY, 0, v.RangeX, v.RangeY, v.MbType, 0, 0);
                        if (s.MbIntra == 0)
                            Vc1Mc4mvLuma(v, i, 0, 0);
                        intraCount += s.MbIntra;
                        isIntra[i] = s.MbIntra;
                        isCoded[i] = mbHasCoeffs ? 1 : 0;
                    }
                    if ((i & 4) != 0)
                    {
                        isIntra[i] = intraCount >= 3 ? 1 : 0;
                        isCoded[i] = val;
                    }
                    if (i == 4)
                        Vc1Mc4mvChroma(v, 0);
                    v.MbType[s.BlockIndex[i]] = (byte)isIntra[i];
                    if (codedInter == 0)
                        codedInter = (isIntra[i] == 0 ? 1 : 0) & isCoded[i];
                }
                // if there are no coded blocks then don't do anything more
                dstIdx = 0;
                if (intraCount == 0 && codedInter == 0)
                    goto end;
                if (v.Dquantfrm != 0)
                {
                    int edges = 0;
                    if (v.Dqprofile == DQPROFILE_ALL_MBS)
                    {
                        if (v.Dqbilevel != 0)
                            mquant = GetBits1(gb) != 0 ? -v.Altpq : v.Pq;
                        else
                        {
                            mqdiff = (int)GetBits(gb, 3);
                            if (mqdiff != 7)
                                mquant = -v.Pq - mqdiff;
                            else
                                mquant = (int)(0u - GetBits(gb, 5));
                        }
                    }
                    if (v.Dqprofile == DQPROFILE_SINGLE_EDGE)
                        edges = 1 << v.Dqsbedge;
                    else if (v.Dqprofile == DQPROFILE_DOUBLE_EDGES)
                        edges = (3 << v.Dqsbedge) % 15;
                    else if (v.Dqprofile == DQPROFILE_FOUR_EDGES)
                        edges = 15;
                    if ((edges & 1) != 0 && s.MbX == 0)
                        mquant = -v.Altpq;
                    if ((edges & 2) != 0 && s.MbY == 0)
                        mquant = -v.Altpq;
                    if ((edges & 4) != 0 && s.MbX == s.MbWidth - 1)
                        mquant = -v.Altpq;
                    if ((edges & 8) != 0 && s.MbY == (s.MbHeight >> v.FieldMode) - 1)
                        mquant = -v.Altpq;
                    if (mquant == 0 || mquant > 31 || mquant < -31)
                        mquant = 1;
                }
                s.CurPic.QscaleTable[mbPos] = (sbyte)mquant;
                // test if block is intra and has pred
                {
                    bool intrapred = false;
                    for (i = 0; i < 6; i++)
                    {
                        if (isIntra[i] != 0)
                        {
                            if (((s.FirstSliceLine == 0 || i == 2 || i == 3) && v.MbType[s.BlockIndex[i] - s.BlockWrap[i]] != 0) || ((s.MbX != 0 || i == 1 || i == 3) && v.MbType[s.BlockIndex[i] - 1] != 0))
                            {
                                intrapred = true;
                                break;
                            }
                        }
                    }
                    if (intrapred)
                        s.AcPred = (int)GetBits1(gb);
                    else
                        s.AcPred = 0;
                }
                if (v.Ttmbf == 0 && codedInter != 0)
                    ttmb = GetVlc2(gb, Vc1TtmbVlc[v.TtIndex], 9, 2);
                for (i = 0; i < 6; i++)
                {
                    dstIdx += i >> 2;
                    off = (i & 4) != 0 ? 0 : (i & 1) * 8 + (i & 2) * 4 * s.Linesize;
                    s.MbIntra = isIntra[i];
                    if (isIntra[i] != 0)
                    {
                        // check if prediction blocks A and C are available
                        v.AAvail = v.CAvail = 0;
                        if (i == 2 || i == 3 || s.FirstSliceLine == 0)
                            v.AAvail = v.MbType[s.BlockIndex[i] - s.BlockWrap[i]];
                        if (i == 1 || i == 3 || s.MbX != 0)
                            v.CAvail = v.MbType[s.BlockIndex[i] - 1];

                        ret = Vc1DecodeIntraBlock(v, v.Block + (v.CurBlkIdx * 384 + BlockMap[i] * 64), i, isCoded[i], mquant, (i & 4) != 0 ? v.Codingset2 : v.Codingset);
                        if (ret < 0)
                            return ret;
                        v.Vc1dsp.Vc1InvTrans8x8(v.Block + (v.CurBlkIdx * 384 + BlockMap[i] * 64));
                        if (v.Rangeredfrm != 0)
                        {
                            for (j = 0; j < 64; j++)
                                v.Block[v.CurBlkIdx * 384 + BlockMap[i] * 64 + j] *= 2;
                        }
                        blockCbp |= 15 << (i << 2);
                        blockIntra |= 1 << i;
                    }
                    else if (isCoded[i] != 0)
                    {
                        pat = Vc1DecodePBlock(v, v.Block + (v.CurBlkIdx * 384 + BlockMap[i] * 64), i, mquant, ttmb, firstBlock, s.Dest[dstIdx] + off, (i & 4) != 0 ? s.Uvlinesize : s.Linesize, false ? 1 : 0, new Ptr<int>(ref blockTt));
                        if (pat < 0)
                            return pat;
                        blockCbp |= pat << (i << 2);
                        if (v.Ttmbf == 0 && ttmb < 8)
                            ttmb = -1;
                        firstBlock = 0;
                    }
                }
            }
            else
            {
                s.MbIntra = 0;
                s.CurPic.QscaleTable[mbPos] = 0;
                for (i = 0; i < 6; i++)
                {
                    v.MbType[s.BlockIndex[i]] = 0;
                    s.DcVal[s.BlockIndex[i]] = 0;
                }
                for (i = 0; i < 4; i++)
                {
                    Vc1PredMv(v, i, 0, 0, 0, v.RangeX, v.RangeY, v.MbType, 0, 0);
                    Vc1Mc4mvLuma(v, i, 0, 0);
                }
                Vc1Mc4mvChroma(v, 0);
                s.CurPic.QscaleTable[mbPos] = 0;
            }
        }
    end:
        if (v.Overlap != 0 && v.Pq >= 9)
            Vc1POverlapFilter(v);
        Vc1PutBlocksClamped(v, 1);

        v.Cbp[s.MbX] = (uint)blockCbp;
        v.Ttblk[s.MbX] = blockTt;
        v.IsIntra[s.MbX] = (byte)blockIntra;

        return 0;
    }

    internal static int Vc1DecodePMbIntfr(VC1Context v)
    {
        MpvCtx s = v.S;
        BitCtx gb = v.Gb;
        int i = 0;
        int mbPos = s.MbX + s.MbY * s.MbStride;
        int cbp = 0;    // cbp decoding stuff
        int mqdiff = 0, mquant = 0;    // MB quantization
        int ttmb = v.Ttfrm;    // MB Transform type

        int mbHasCoeffs = 1;    // last_flag
        int dmvX = 0, dmvY = 0;    // Differential MV components
        int val = 0;    // temp value
        int firstBlock = 1;
        int dstIdx = 0, off = 0;
        int skipped = 0;
        bool fourmv = false, twomv = false;
        int blockCbp = 0, pat = 0, blockTt = 0;
        int idxMbmode = 0, mvbp = 0;
        int fieldtx = 0;
        int ret = 0;

        mquant = v.Pq;    // Lossy initialization

        if (v.SkipIsRaw != 0)
            skipped = (int)GetBits1(gb);
        else
            skipped = v.S.MbskipTable[mbPos];
        if (skipped == 0)
        {
            if (v.Fourmvswitch != 0)
            {
                idxMbmode = GetVlc2(gb, v.MbmodeVlc, 9, 2);    // try getting this done
            }
            else
            {
                idxMbmode = GetVlc2(gb, v.MbmodeVlc, 6, 2);    // in a single line
            }
            switch (Vc1MbmodeIntfrp[v.Fourmvswitch * 60 + idxMbmode * 4])
            {
                // store the motion vector type in a flag (useful later)
                case MV_PMODE_INTFR_4MV:
                    fourmv = true;
                    v.BlkMvType[s.BlockIndex[0]] = 0;
                    v.BlkMvType[s.BlockIndex[1]] = 0;
                    v.BlkMvType[s.BlockIndex[2]] = 0;
                    v.BlkMvType[s.BlockIndex[3]] = 0;
                    break;
                case MV_PMODE_INTFR_4MV_FIELD:
                    fourmv = true;
                    v.BlkMvType[s.BlockIndex[0]] = 1;
                    v.BlkMvType[s.BlockIndex[1]] = 1;
                    v.BlkMvType[s.BlockIndex[2]] = 1;
                    v.BlkMvType[s.BlockIndex[3]] = 1;
                    break;
                case MV_PMODE_INTFR_2MV_FIELD:
                    twomv = true;
                    v.BlkMvType[s.BlockIndex[0]] = 1;
                    v.BlkMvType[s.BlockIndex[1]] = 1;
                    v.BlkMvType[s.BlockIndex[2]] = 1;
                    v.BlkMvType[s.BlockIndex[3]] = 1;
                    break;
                case MV_PMODE_INTFR_1MV:
                    v.BlkMvType[s.BlockIndex[0]] = 0;
                    v.BlkMvType[s.BlockIndex[1]] = 0;
                    v.BlkMvType[s.BlockIndex[2]] = 0;
                    v.BlkMvType[s.BlockIndex[3]] = 0;
                    break;
            }
            if (Vc1MbmodeIntfrp[v.Fourmvswitch * 60 + idxMbmode * 4] == MV_PMODE_INTFR_INTRA)    // intra MB
            {
                for (i = 0; i < 4; i++)
                {
                    s.CurPic.MotionVal[1][s.BlockIndex[i] * 2] = 0;
                    s.CurPic.MotionVal[1][s.BlockIndex[i] * 2 + 1] = 0;
                }
                v.IsIntra[s.MbX] = 63;    // Set the bitfield to all 1.
                s.MbIntra = 1;
                s.CurPic.MbType[mbPos] = (uint)(1 << 0);
                fieldtx = v.FieldtxPlane[mbPos] = (byte)GetBits1(gb);
                mbHasCoeffs = (int)GetBits1(gb);
                if (mbHasCoeffs != 0)
                    cbp = 1 + GetVlc2(gb, v.CbpcyVlc, 9, 2);
                v.S.AcPred = v.AcpredPlane[mbPos] = (byte)GetBits1(gb);
                if (v.Dquantfrm != 0)
                {
                    int edges = 0;
                    if (v.Dqprofile == DQPROFILE_ALL_MBS)
                    {
                        if (v.Dqbilevel != 0)
                            mquant = GetBits1(gb) != 0 ? -v.Altpq : v.Pq;
                        else
                        {
                            mqdiff = (int)GetBits(gb, 3);
                            if (mqdiff != 7)
                                mquant = -v.Pq - mqdiff;
                            else
                                mquant = (int)(0u - GetBits(gb, 5));
                        }
                    }
                    if (v.Dqprofile == DQPROFILE_SINGLE_EDGE)
                        edges = 1 << v.Dqsbedge;
                    else if (v.Dqprofile == DQPROFILE_DOUBLE_EDGES)
                        edges = (3 << v.Dqsbedge) % 15;
                    else if (v.Dqprofile == DQPROFILE_FOUR_EDGES)
                        edges = 15;
                    if ((edges & 1) != 0 && s.MbX == 0)
                        mquant = -v.Altpq;
                    if ((edges & 2) != 0 && s.MbY == 0)
                        mquant = -v.Altpq;
                    if ((edges & 4) != 0 && s.MbX == s.MbWidth - 1)
                        mquant = -v.Altpq;
                    if ((edges & 8) != 0 && s.MbY == (s.MbHeight >> v.FieldMode) - 1)
                        mquant = -v.Altpq;
                    if (mquant == 0 || mquant > 31 || mquant < -31)
                        mquant = 1;
                }
                s.CurPic.QscaleTable[mbPos] = (sbyte)mquant;
                // Set DC scale - y and c use the same so we only set y
                s.YDcScale = Wmv3DcScaleTable[Abs(mquant)];
                dstIdx = 0;
                for (i = 0; i < 6; i++)
                {
                    v.AAvail = v.CAvail = 0;
                    v.MbType[s.BlockIndex[i]] = 1;
                    s.DcVal[s.BlockIndex[i]] = 0;
                    dstIdx += i >> 2;
                    val = cbp >> 5 - i & 1;
                    if (i == 2 || i == 3 || s.FirstSliceLine == 0)
                        v.AAvail = v.MbType[s.BlockIndex[i] - s.BlockWrap[i]];
                    if (i == 1 || i == 3 || s.MbX != 0)
                        v.CAvail = v.MbType[s.BlockIndex[i] - 1];

                    ret = Vc1DecodeIntraBlock(v, v.Block + (v.CurBlkIdx * 384 + BlockMap[i] * 64), i, val, mquant, (i & 4) != 0 ? v.Codingset2 : v.Codingset);
                    if (ret < 0)
                        return ret;
                    v.Vc1dsp.Vc1InvTrans8x8(v.Block + (v.CurBlkIdx * 384 + BlockMap[i] * 64));
                    blockCbp |= 15 << (i << 2);
                }
            }
            else
            {
                mbHasCoeffs = Vc1MbmodeIntfrp[v.Fourmvswitch * 60 + idxMbmode * 4 + 3];
                if (mbHasCoeffs != 0)
                    cbp = 1 + GetVlc2(gb, v.CbpcyVlc, 9, 2);
                if (Vc1MbmodeIntfrp[v.Fourmvswitch * 60 + idxMbmode * 4] == MV_PMODE_INTFR_2MV_FIELD)
                    v.Twomvbp = (byte)GetVlc2(gb, v.TwomvbpVlc, 3, 1);
                else
                {
                    if (Vc1MbmodeIntfrp[v.Fourmvswitch * 60 + idxMbmode * 4] == MV_PMODE_INTFR_4MV || Vc1MbmodeIntfrp[v.Fourmvswitch * 60 + idxMbmode * 4] == MV_PMODE_INTFR_4MV_FIELD)
                        v.Fourmvbp = (byte)GetVlc2(gb, v.FourmvbpVlc, 6, 1);
                }
                s.MbIntra = v.IsIntra[s.MbX] = 0;
                for (i = 0; i < 6; i++)
                    v.MbType[s.BlockIndex[i]] = 0;
                fieldtx = v.FieldtxPlane[mbPos] = Vc1MbmodeIntfrp[v.Fourmvswitch * 60 + idxMbmode * 4 + 1];
                // for all motion vector read MVDATA and motion compensate each block
                dstIdx = 0;
                if (fourmv)
                {
                    mvbp = v.Fourmvbp;
                    for (i = 0; i < 4; i++)
                    {
                        dmvX = dmvY = 0;
                        if ((mvbp & 8 >> i) != 0)
                            GetMvdataInterlaced(v, new Ptr<int>(ref dmvX), new Ptr<int>(ref dmvY), default);
                        Vc1PredMvIntfr(v, i, dmvX, dmvY, 0, v.RangeX, v.RangeY, 0);
                        Vc1Mc4mvLuma(v, i, 0, 0);
                    }
                    Vc1Mc4mvChroma4(v, 0, 0, 0);
                }
                else if (twomv)
                {
                    mvbp = v.Twomvbp;
                    dmvX = dmvY = 0;
                    if ((mvbp & 2) != 0)
                        GetMvdataInterlaced(v, new Ptr<int>(ref dmvX), new Ptr<int>(ref dmvY), default);
                    Vc1PredMvIntfr(v, 0, dmvX, dmvY, 2, v.RangeX, v.RangeY, 0);
                    Vc1Mc4mvLuma(v, 0, 0, 0);
                    Vc1Mc4mvLuma(v, 1, 0, 0);
                    dmvX = dmvY = 0;
                    if ((mvbp & 1) != 0)
                        GetMvdataInterlaced(v, new Ptr<int>(ref dmvX), new Ptr<int>(ref dmvY), default);
                    Vc1PredMvIntfr(v, 2, dmvX, dmvY, 2, v.RangeX, v.RangeY, 0);
                    Vc1Mc4mvLuma(v, 2, 0, 0);
                    Vc1Mc4mvLuma(v, 3, 0, 0);
                    Vc1Mc4mvChroma4(v, 0, 0, 0);
                }
                else
                {
                    mvbp = Vc1MbmodeIntfrp[v.Fourmvswitch * 60 + idxMbmode * 4 + 2];
                    dmvX = dmvY = 0;
                    if (mvbp != 0)
                        GetMvdataInterlaced(v, new Ptr<int>(ref dmvX), new Ptr<int>(ref dmvY), default);
                    Vc1PredMvIntfr(v, 0, dmvX, dmvY, 1, v.RangeX, v.RangeY, 0);
                    Vc1Mc1mv(v, 0);
                }
                if (cbp != 0)
                {
                    if (v.Dquantfrm != 0)    // p. 227
                    {
                        int edges = 0;
                        if (v.Dqprofile == DQPROFILE_ALL_MBS)
                        {
                            if (v.Dqbilevel != 0)
                                mquant = GetBits1(gb) != 0 ? -v.Altpq : v.Pq;
                            else
                            {
                                mqdiff = (int)GetBits(gb, 3);
                                if (mqdiff != 7)
                                    mquant = -v.Pq - mqdiff;
                                else
                                    mquant = (int)(0u - GetBits(gb, 5));
                            }
                        }
                        if (v.Dqprofile == DQPROFILE_SINGLE_EDGE)
                            edges = 1 << v.Dqsbedge;
                        else if (v.Dqprofile == DQPROFILE_DOUBLE_EDGES)
                            edges = (3 << v.Dqsbedge) % 15;
                        else if (v.Dqprofile == DQPROFILE_FOUR_EDGES)
                            edges = 15;
                        if ((edges & 1) != 0 && s.MbX == 0)
                            mquant = -v.Altpq;
                        if ((edges & 2) != 0 && s.MbY == 0)
                            mquant = -v.Altpq;
                        if ((edges & 4) != 0 && s.MbX == s.MbWidth - 1)
                            mquant = -v.Altpq;
                        if ((edges & 8) != 0 && s.MbY == (s.MbHeight >> v.FieldMode) - 1)
                            mquant = -v.Altpq;
                        if (mquant == 0 || mquant > 31 || mquant < -31)
                            mquant = 1;
                    }
                }
                s.CurPic.QscaleTable[mbPos] = (sbyte)mquant;
                if (v.Ttmbf == 0 && cbp != 0)
                    ttmb = GetVlc2(gb, Vc1TtmbVlc[v.TtIndex], 9, 2);
                for (i = 0; i < 6; i++)
                {
                    s.DcVal[s.BlockIndex[i]] = 0;
                    dstIdx += i >> 2;
                    val = cbp >> 5 - i & 1;
                    if (fieldtx == 0)
                        off = (i & 4) != 0 ? 0 : (i & 1) * 8 + (i & 2) * 4 * s.Linesize;
                    else
                        off = (i & 4) != 0 ? 0 : (i & 1) * 8 + (i > 1 ? 1 : 0) * s.Linesize;
                    if (val != 0)
                    {
                        pat = Vc1DecodePBlock(v, v.Block + (v.CurBlkIdx * 384 + BlockMap[i] * 64), i, mquant, ttmb, firstBlock, s.Dest[dstIdx] + off, (i & 4) != 0 ? s.Uvlinesize : s.Linesize << fieldtx, false ? 1 : 0, new Ptr<int>(ref blockTt));
                        if (pat < 0)
                            return pat;
                        blockCbp |= pat << (i << 2);
                        if (v.Ttmbf == 0 && ttmb < 8)
                            ttmb = -1;
                        firstBlock = 0;
                    }
                }
            }
        }
        else
        {
            s.MbIntra = v.IsIntra[s.MbX] = 0;
            for (i = 0; i < 6; i++)
            {
                v.MbType[s.BlockIndex[i]] = 0;
                s.DcVal[s.BlockIndex[i]] = 0;
            }
            s.CurPic.MbType[mbPos] = (uint)(1 << 17);
            s.CurPic.QscaleTable[mbPos] = 0;
            v.BlkMvType[s.BlockIndex[0]] = 0;
            v.BlkMvType[s.BlockIndex[1]] = 0;
            v.BlkMvType[s.BlockIndex[2]] = 0;
            v.BlkMvType[s.BlockIndex[3]] = 0;
            Vc1PredMvIntfr(v, 0, 0, 0, 1, v.RangeX, v.RangeY, 0);
            Vc1Mc1mv(v, 0);
            v.FieldtxPlane[mbPos] = 0;
        }
        if (v.Overlap != 0 && v.Pq >= 9)
            Vc1POverlapFilter(v);
        Vc1PutBlocksClamped(v, 1);

        v.Cbp[s.MbX] = (uint)blockCbp;
        v.Ttblk[s.MbX] = blockTt;

        return 0;
    }

    internal static int Vc1DecodePMbIntfi(VC1Context v)
    {
        MpvCtx s = v.S;
        BitCtx gb = v.Gb;
        int i = 0;
        int mbPos = s.MbX + s.MbY * s.MbStride;
        int cbp = 0;    // cbp decoding stuff
        int mqdiff = 0, mquant = 0;    // MB quantization
        int ttmb = v.Ttfrm;    // MB Transform type

        int mbHasCoeffs = 1;    // last_flag
        int dmvX = 0, dmvY = 0;    // Differential MV components
        int val = 0;    // temp values
        int firstBlock = 1;
        int dstIdx = 0, off = 0;
        int predFlag = 0;
        int blockCbp = 0, pat = 0, blockTt = 0;
        int idxMbmode = 0;
        int ret = 0;

        mquant = v.Pq;    // Lossy initialization

        idxMbmode = GetVlc2(gb, v.MbmodeVlc, 5, 2);
        if (idxMbmode <= 1)    // intra MB
        {
            v.IsIntra[s.MbX] = 63;    // Set the bitfield to all 1.
            s.MbIntra = 1;
            s.CurPic.MotionVal[1][(s.BlockIndex[0] + v.BlocksOff) * 2] = 0;
            s.CurPic.MotionVal[1][(s.BlockIndex[0] + v.BlocksOff) * 2 + 1] = 0;
            s.CurPic.MbType[mbPos + v.MbOff] = (uint)(1 << 0);
            if (v.Dquantfrm != 0)
            {
                int edges = 0;
                if (v.Dqprofile == DQPROFILE_ALL_MBS)
                {
                    if (v.Dqbilevel != 0)
                        mquant = GetBits1(gb) != 0 ? -v.Altpq : v.Pq;
                    else
                    {
                        mqdiff = (int)GetBits(gb, 3);
                        if (mqdiff != 7)
                            mquant = -v.Pq - mqdiff;
                        else
                            mquant = (int)(0u - GetBits(gb, 5));
                    }
                }
                if (v.Dqprofile == DQPROFILE_SINGLE_EDGE)
                    edges = 1 << v.Dqsbedge;
                else if (v.Dqprofile == DQPROFILE_DOUBLE_EDGES)
                    edges = (3 << v.Dqsbedge) % 15;
                else if (v.Dqprofile == DQPROFILE_FOUR_EDGES)
                    edges = 15;
                if ((edges & 1) != 0 && s.MbX == 0)
                    mquant = -v.Altpq;
                if ((edges & 2) != 0 && s.MbY == 0)
                    mquant = -v.Altpq;
                if ((edges & 4) != 0 && s.MbX == s.MbWidth - 1)
                    mquant = -v.Altpq;
                if ((edges & 8) != 0 && s.MbY == (s.MbHeight >> v.FieldMode) - 1)
                    mquant = -v.Altpq;
                if (mquant == 0 || mquant > 31 || mquant < -31)
                    mquant = 1;
            }
            s.CurPic.QscaleTable[mbPos] = (sbyte)mquant;
            // Set DC scale - y and c use the same so we only set y
            s.YDcScale = Wmv3DcScaleTable[Abs(mquant)];
            v.S.AcPred = v.AcpredPlane[mbPos] = (byte)GetBits1(gb);
            mbHasCoeffs = idxMbmode & 1;
            if (mbHasCoeffs != 0)
                cbp = 1 + GetVlc2(gb, v.CbpcyVlc, 9, 2);
            dstIdx = 0;
            for (i = 0; i < 6; i++)
            {
                v.AAvail = v.CAvail = 0;
                v.MbType[s.BlockIndex[i]] = 1;
                s.DcVal[s.BlockIndex[i]] = 0;
                dstIdx += i >> 2;
                val = cbp >> 5 - i & 1;
                if (i == 2 || i == 3 || s.FirstSliceLine == 0)
                    v.AAvail = v.MbType[s.BlockIndex[i] - s.BlockWrap[i]];
                if (i == 1 || i == 3 || s.MbX != 0)
                    v.CAvail = v.MbType[s.BlockIndex[i] - 1];

                ret = Vc1DecodeIntraBlock(v, v.Block + (v.CurBlkIdx * 384 + BlockMap[i] * 64), i, val, mquant, (i & 4) != 0 ? v.Codingset2 : v.Codingset);
                if (ret < 0)
                    return ret;
                v.Vc1dsp.Vc1InvTrans8x8(v.Block + (v.CurBlkIdx * 384 + BlockMap[i] * 64));
                blockCbp |= 15 << (i << 2);
            }
        }
        else
        {
            s.MbIntra = v.IsIntra[s.MbX] = 0;
            s.CurPic.MbType[mbPos + v.MbOff] = (uint)(1 << 3);
            for (i = 0; i < 6; i++)
                v.MbType[s.BlockIndex[i]] = 0;
            if (idxMbmode <= 5)    // 1-MV
            {
                dmvX = dmvY = predFlag = 0;
                if ((idxMbmode & 1) != 0)
                    GetMvdataInterlaced(v, new Ptr<int>(ref dmvX), new Ptr<int>(ref dmvY), new Ptr<int>(ref predFlag));
                Vc1PredMv(v, 0, dmvX, dmvY, 1, v.RangeX, v.RangeY, v.MbType, predFlag, 0);
                Vc1Mc1mv(v, 0);
                mbHasCoeffs = (idxMbmode & 2) == 0 ? 1 : 0;
            }
            else
            {
                v.Fourmvbp = (byte)GetVlc2(gb, v.FourmvbpVlc, 6, 1);
                for (i = 0; i < 4; i++)
                {
                    dmvX = dmvY = predFlag = 0;
                    if ((v.Fourmvbp & 8 >> i) != 0)
                        GetMvdataInterlaced(v, new Ptr<int>(ref dmvX), new Ptr<int>(ref dmvY), new Ptr<int>(ref predFlag));
                    Vc1PredMv(v, i, dmvX, dmvY, 0, v.RangeX, v.RangeY, v.MbType, predFlag, 0);
                    Vc1Mc4mvLuma(v, i, 0, 0);
                }
                Vc1Mc4mvChroma(v, 0);
                mbHasCoeffs = idxMbmode & 1;
            }
            if (mbHasCoeffs != 0)
                cbp = 1 + GetVlc2(gb, v.CbpcyVlc, 9, 2);
            if (cbp != 0)
            {
                if (v.Dquantfrm != 0)
                {
                    int edges = 0;
                    if (v.Dqprofile == DQPROFILE_ALL_MBS)
                    {
                        if (v.Dqbilevel != 0)
                            mquant = GetBits1(gb) != 0 ? -v.Altpq : v.Pq;
                        else
                        {
                            mqdiff = (int)GetBits(gb, 3);
                            if (mqdiff != 7)
                                mquant = -v.Pq - mqdiff;
                            else
                                mquant = (int)(0u - GetBits(gb, 5));
                        }
                    }
                    if (v.Dqprofile == DQPROFILE_SINGLE_EDGE)
                        edges = 1 << v.Dqsbedge;
                    else if (v.Dqprofile == DQPROFILE_DOUBLE_EDGES)
                        edges = (3 << v.Dqsbedge) % 15;
                    else if (v.Dqprofile == DQPROFILE_FOUR_EDGES)
                        edges = 15;
                    if ((edges & 1) != 0 && s.MbX == 0)
                        mquant = -v.Altpq;
                    if ((edges & 2) != 0 && s.MbY == 0)
                        mquant = -v.Altpq;
                    if ((edges & 4) != 0 && s.MbX == s.MbWidth - 1)
                        mquant = -v.Altpq;
                    if ((edges & 8) != 0 && s.MbY == (s.MbHeight >> v.FieldMode) - 1)
                        mquant = -v.Altpq;
                    if (mquant == 0 || mquant > 31 || mquant < -31)
                        mquant = 1;
                }
            }
            s.CurPic.QscaleTable[mbPos] = (sbyte)mquant;
            if (v.Ttmbf == 0 && cbp != 0)
                ttmb = GetVlc2(gb, Vc1TtmbVlc[v.TtIndex], 9, 2);
            dstIdx = 0;
            for (i = 0; i < 6; i++)
            {
                s.DcVal[s.BlockIndex[i]] = 0;
                dstIdx += i >> 2;
                val = cbp >> 5 - i & 1;
                off = (i & 4) != 0 ? 0 : (i & 1) * 8 + (i & 2) * 4 * s.Linesize;
                if (val != 0)
                {
                    pat = Vc1DecodePBlock(v, v.Block + (v.CurBlkIdx * 384 + BlockMap[i] * 64), i, mquant, ttmb, firstBlock, s.Dest[dstIdx] + off, (i & 4) != 0 ? s.Uvlinesize : s.Linesize, false ? 1 : 0, new Ptr<int>(ref blockTt));
                    if (pat < 0)
                        return pat;
                    blockCbp |= pat << (i << 2);
                    if (v.Ttmbf == 0 && ttmb < 8)
                        ttmb = -1;
                    firstBlock = 0;
                }
            }
        }
        if (v.Overlap != 0 && v.Pq >= 9)
            Vc1POverlapFilter(v);
        Vc1PutBlocksClamped(v, 1);

        v.Cbp[s.MbX] = (uint)blockCbp;
        v.Ttblk[s.MbX] = blockTt;

        return 0;
    }

    /// <summary>Decode one B-frame MB (in Main profile)</summary>
    internal static int Vc1DecodeBMb(VC1Context v)
    {
        MpvCtx s = v.S;
        BitCtx gb = v.Gb;
        int i = 0, j = 0;
        int mbPos = s.MbX + s.MbY * s.MbStride;
        int cbp = 0;    // cbp decoding stuff
        int mqdiff = 0, mquant = 0;    // MB quantization
        int ttmb = v.Ttfrm;    // MB Transform type
        bool mbHasCoeffs = false;    // last_flag
        int index = 0, index1 = 0;    // LUT indexes
        int val = 0, sign = 0;    // temp values
        int firstBlock = 1;
        int dstIdx = 0, off = 0;
        int skipped = 0, direct = 0;
        InlineArray2<int> dmvXBuf = default;
        Span<int> dmvX = dmvXBuf;
        InlineArray2<int> dmvYBuf = default;
        Span<int> dmvY = dmvYBuf;
        int bmvtype = BMV_TYPE_BACKWARD;
        int ret = 0;

        mquant = v.Pq;    // lossy initialization
        s.MbIntra = 0;

        if (v.DmbIsRaw != 0)
            direct = (int)GetBits1(gb);
        else
            direct = v.DirectMbPlane[mbPos];
        if (v.SkipIsRaw != 0)
            skipped = (int)GetBits1(gb);
        else
            skipped = v.S.MbskipTable[mbPos];

        dmvX[0] = dmvX[1] = dmvY[0] = dmvY[1] = 0;
        for (i = 0; i < 6; i++)
        {
            v.MbType[s.BlockIndex[i]] = 0;
            s.DcVal[s.BlockIndex[i]] = 0;
        }
        s.CurPic.QscaleTable[mbPos] = 0;

        if (direct == 0)
        {
            if (skipped == 0)
            {
                index = 1 + GetVlc2(gb, Vc1MvDiffVlc[v.MvTableIndex], 9, 2);
                if (index > 36)
                {
                    mbHasCoeffs = true;
                    index -= 37;
                }
                else
                    mbHasCoeffs = false;
                s.MbIntra = 0;
                if (index == 0)
                    dmvX[0] = dmvY[0] = 0;
                else if (index == 35)
                {
                    dmvX[0] = (int)GetBits(gb, v.KX - 1 + s.QuarterSample);
                    dmvY[0] = (int)GetBits(gb, v.KY - 1 + s.QuarterSample);
                }
                else if (index == 36)
                {
                    dmvX[0] = 0;
                    dmvY[0] = 0;
                    s.MbIntra = 1;
                }
                else
                {
                    index1 = index % 6;
                    dmvX[0] = OffsetTable[9 + index1];
                    val = SizeTable[index1] - (s.QuarterSample == 0 && index1 == 5 ? 1 : 0);
                    if (val > 0)
                    {
                        val = (int)GetBits(gb, val);
                        sign = 0 - (val & 1);
                        dmvX[0] = (sign ^ (val >> 1) + dmvX[0]) - sign;
                    }
                    index1 = index / 6;
                    dmvY[0] = OffsetTable[9 + index1];
                    val = SizeTable[index1] - (s.QuarterSample == 0 && index1 == 5 ? 1 : 0);
                    if (val > 0)
                    {
                        val = (int)GetBits(gb, val);
                        sign = 0 - (val & 1);
                        dmvY[0] = (sign ^ (val >> 1) + dmvY[0]) - sign;
                    }
                }
                dmvX[1] = dmvX[0];
                dmvY[1] = dmvY[0];
            }
            if (skipped != 0 || s.MbIntra == 0)
            {
                bmvtype = Decode012(gb);
                switch (bmvtype)
                {
                    case 0:
                        bmvtype = v.Bfraction >= 256 / 2 ? BMV_TYPE_BACKWARD : BMV_TYPE_FORWARD;
                        break;
                    case 1:
                        bmvtype = v.Bfraction >= 256 / 2 ? BMV_TYPE_FORWARD : BMV_TYPE_BACKWARD;
                        break;
                    case 2:
                        bmvtype = BMV_TYPE_INTERPOLATED;
                        dmvX[0] = dmvY[0] = 0;
                        break;
                }
            }
        }
        for (i = 0; i < 6; i++)
            v.MbType[s.BlockIndex[i]] = (byte)s.MbIntra;

        if (skipped != 0)
        {
            if (direct != 0)
                bmvtype = BMV_TYPE_INTERPOLATED;
            Vc1PredBMv(v, dmvX.P(), dmvY.P(), direct, bmvtype);
            Vc1BMc(v, dmvX.P(), dmvY.P(), direct, bmvtype);
            return 0;
        }
        if (direct != 0)
        {
            cbp = GetVlc2(gb, v.CbpcyVlc, 9, 2);
            if (v.Dquantfrm != 0)
            {
                int edges = 0;
                if (v.Dqprofile == DQPROFILE_ALL_MBS)
                {
                    if (v.Dqbilevel != 0)
                        mquant = GetBits1(gb) != 0 ? -v.Altpq : v.Pq;
                    else
                    {
                        mqdiff = (int)GetBits(gb, 3);
                        if (mqdiff != 7)
                            mquant = -v.Pq - mqdiff;
                        else
                            mquant = (int)(0u - GetBits(gb, 5));
                    }
                }
                if (v.Dqprofile == DQPROFILE_SINGLE_EDGE)
                    edges = 1 << v.Dqsbedge;
                else if (v.Dqprofile == DQPROFILE_DOUBLE_EDGES)
                    edges = (3 << v.Dqsbedge) % 15;
                else if (v.Dqprofile == DQPROFILE_FOUR_EDGES)
                    edges = 15;
                if ((edges & 1) != 0 && s.MbX == 0)
                    mquant = -v.Altpq;
                if ((edges & 2) != 0 && s.MbY == 0)
                    mquant = -v.Altpq;
                if ((edges & 4) != 0 && s.MbX == s.MbWidth - 1)
                    mquant = -v.Altpq;
                if ((edges & 8) != 0 && s.MbY == (s.MbHeight >> v.FieldMode) - 1)
                    mquant = -v.Altpq;
                if (mquant == 0 || mquant > 31 || mquant < -31)
                    mquant = 1;
            }
            s.MbIntra = 0;
            s.CurPic.QscaleTable[mbPos] = (sbyte)mquant;
            if (v.Ttmbf == 0)
                ttmb = GetVlc2(gb, Vc1TtmbVlc[v.TtIndex], 9, 2);
            dmvX[0] = dmvY[0] = dmvX[1] = dmvY[1] = 0;
            Vc1PredBMv(v, dmvX.P(), dmvY.P(), direct, bmvtype);
            Vc1BMc(v, dmvX.P(), dmvY.P(), direct, bmvtype);
        }
        else
        {
            if (!mbHasCoeffs && s.MbIntra == 0)
            {
                // no coded blocks - effectively skipped
                Vc1PredBMv(v, dmvX.P(), dmvY.P(), direct, bmvtype);
                Vc1BMc(v, dmvX.P(), dmvY.P(), direct, bmvtype);
                return 0;
            }
            if (s.MbIntra != 0 && !mbHasCoeffs)
            {
                if (v.Dquantfrm != 0)
                {
                    int edges = 0;
                    if (v.Dqprofile == DQPROFILE_ALL_MBS)
                    {
                        if (v.Dqbilevel != 0)
                            mquant = GetBits1(gb) != 0 ? -v.Altpq : v.Pq;
                        else
                        {
                            mqdiff = (int)GetBits(gb, 3);
                            if (mqdiff != 7)
                                mquant = -v.Pq - mqdiff;
                            else
                                mquant = (int)(0u - GetBits(gb, 5));
                        }
                    }
                    if (v.Dqprofile == DQPROFILE_SINGLE_EDGE)
                        edges = 1 << v.Dqsbedge;
                    else if (v.Dqprofile == DQPROFILE_DOUBLE_EDGES)
                        edges = (3 << v.Dqsbedge) % 15;
                    else if (v.Dqprofile == DQPROFILE_FOUR_EDGES)
                        edges = 15;
                    if ((edges & 1) != 0 && s.MbX == 0)
                        mquant = -v.Altpq;
                    if ((edges & 2) != 0 && s.MbY == 0)
                        mquant = -v.Altpq;
                    if ((edges & 4) != 0 && s.MbX == s.MbWidth - 1)
                        mquant = -v.Altpq;
                    if ((edges & 8) != 0 && s.MbY == (s.MbHeight >> v.FieldMode) - 1)
                        mquant = -v.Altpq;
                    if (mquant == 0 || mquant > 31 || mquant < -31)
                        mquant = 1;
                }
                s.CurPic.QscaleTable[mbPos] = (sbyte)mquant;
                s.AcPred = (int)GetBits1(gb);
                cbp = 0;
                Vc1PredBMv(v, dmvX.P(), dmvY.P(), direct, bmvtype);
            }
            else
            {
                if (bmvtype == BMV_TYPE_INTERPOLATED)
                {
                    index = 1 + GetVlc2(gb, Vc1MvDiffVlc[v.MvTableIndex], 9, 2);
                    if (index > 36)
                    {
                        mbHasCoeffs = true;
                        index -= 37;
                    }
                    else
                        mbHasCoeffs = false;
                    s.MbIntra = 0;
                    if (index == 0)
                        dmvX[0] = dmvY[0] = 0;
                    else if (index == 35)
                    {
                        dmvX[0] = (int)GetBits(gb, v.KX - 1 + s.QuarterSample);
                        dmvY[0] = (int)GetBits(gb, v.KY - 1 + s.QuarterSample);
                    }
                    else if (index == 36)
                    {
                        dmvX[0] = 0;
                        dmvY[0] = 0;
                        s.MbIntra = 1;
                    }
                    else
                    {
                        index1 = index % 6;
                        dmvX[0] = OffsetTable[9 + index1];
                        val = SizeTable[index1] - (s.QuarterSample == 0 && index1 == 5 ? 1 : 0);
                        if (val > 0)
                        {
                            val = (int)GetBits(gb, val);
                            sign = 0 - (val & 1);
                            dmvX[0] = (sign ^ (val >> 1) + dmvX[0]) - sign;
                        }
                        index1 = index / 6;
                        dmvY[0] = OffsetTable[9 + index1];
                        val = SizeTable[index1] - (s.QuarterSample == 0 && index1 == 5 ? 1 : 0);
                        if (val > 0)
                        {
                            val = (int)GetBits(gb, val);
                            sign = 0 - (val & 1);
                            dmvY[0] = (sign ^ (val >> 1) + dmvY[0]) - sign;
                        }
                    }
                    if (!mbHasCoeffs)
                    {
                        // interpolated skipped block
                        Vc1PredBMv(v, dmvX.P(), dmvY.P(), direct, bmvtype);
                        Vc1BMc(v, dmvX.P(), dmvY.P(), direct, bmvtype);
                        return 0;
                    }
                }
                Vc1PredBMv(v, dmvX.P(), dmvY.P(), direct, bmvtype);
                if (s.MbIntra == 0)
                    Vc1BMc(v, dmvX.P(), dmvY.P(), direct, bmvtype);
                if (s.MbIntra != 0)
                    s.AcPred = (int)GetBits1(gb);
                cbp = GetVlc2(gb, v.CbpcyVlc, 9, 2);
                if (v.Dquantfrm != 0)
                {
                    int edges = 0;
                    if (v.Dqprofile == DQPROFILE_ALL_MBS)
                    {
                        if (v.Dqbilevel != 0)
                            mquant = GetBits1(gb) != 0 ? -v.Altpq : v.Pq;
                        else
                        {
                            mqdiff = (int)GetBits(gb, 3);
                            if (mqdiff != 7)
                                mquant = -v.Pq - mqdiff;
                            else
                                mquant = (int)(0u - GetBits(gb, 5));
                        }
                    }
                    if (v.Dqprofile == DQPROFILE_SINGLE_EDGE)
                        edges = 1 << v.Dqsbedge;
                    else if (v.Dqprofile == DQPROFILE_DOUBLE_EDGES)
                        edges = (3 << v.Dqsbedge) % 15;
                    else if (v.Dqprofile == DQPROFILE_FOUR_EDGES)
                        edges = 15;
                    if ((edges & 1) != 0 && s.MbX == 0)
                        mquant = -v.Altpq;
                    if ((edges & 2) != 0 && s.MbY == 0)
                        mquant = -v.Altpq;
                    if ((edges & 4) != 0 && s.MbX == s.MbWidth - 1)
                        mquant = -v.Altpq;
                    if ((edges & 8) != 0 && s.MbY == (s.MbHeight >> v.FieldMode) - 1)
                        mquant = -v.Altpq;
                    if (mquant == 0 || mquant > 31 || mquant < -31)
                        mquant = 1;
                }
                s.CurPic.QscaleTable[mbPos] = (sbyte)mquant;
                if (v.Ttmbf == 0 && s.MbIntra == 0 && mbHasCoeffs)
                    ttmb = GetVlc2(gb, Vc1TtmbVlc[v.TtIndex], 9, 2);
            }
        }
        dstIdx = 0;
        for (i = 0; i < 6; i++)
        {
            s.DcVal[s.BlockIndex[i]] = 0;
            dstIdx += i >> 2;
            val = cbp >> 5 - i & 1;
            off = (i & 4) != 0 ? 0 : (i & 1) * 8 + (i & 2) * 4 * s.Linesize;
            v.MbType[s.BlockIndex[i]] = (byte)s.MbIntra;
            if (s.MbIntra != 0)
            {
                // check if prediction blocks A and C are available
                v.AAvail = v.CAvail = 0;
                if (i == 2 || i == 3 || s.FirstSliceLine == 0)
                    v.AAvail = v.MbType[s.BlockIndex[i] - s.BlockWrap[i]];
                if (i == 1 || i == 3 || s.MbX != 0)
                    v.CAvail = v.MbType[s.BlockIndex[i] - 1];

                ret = Vc1DecodeIntraBlock(v, v.Blk.H(), i, val, mquant, (i & 4) != 0 ? v.Codingset2 : v.Codingset);
                if (ret < 0)
                    return ret;
                v.Vc1dsp.Vc1InvTrans8x8(v.Blk.H());
                if (v.Rangeredfrm != 0)
                {
                    for (j = 0; j < 64; j++)
                        v.Blk[j] *= 2;
                }
                Lib.PutSignedPixelsClamped(v.Blk.H(), s.Dest[dstIdx] + off, (i & 4) != 0 ? s.Uvlinesize : s.Linesize);
            }
            else if (val != 0)
            {
                int pat = Vc1DecodePBlock(v, v.Blk.H(), i, mquant, ttmb, firstBlock, s.Dest[dstIdx] + off, (i & 4) != 0 ? s.Uvlinesize : s.Linesize, false ? 1 : 0, default);
                if (pat < 0)
                    return pat;
                if (v.Ttmbf == 0 && ttmb < 8)
                    ttmb = -1;
                firstBlock = 0;
            }
        }
        return 0;
    }

    /// <summary>Decode one B-frame MB (in interlaced field B picture)</summary>
    internal static int Vc1DecodeBMbIntfi(VC1Context v)
    {
        MpvCtx s = v.S;
        BitCtx gb = v.Gb;
        int i = 0, j = 0;
        int mbPos = s.MbX + s.MbY * s.MbStride;
        int cbp = 0;    // cbp decoding stuff
        int mqdiff = 0, mquant = 0;    // MB quantization
        int ttmb = v.Ttfrm;    // MB Transform type
        int mbHasCoeffs = 0;    // last_flag
        int val = 0;    // temp value
        int firstBlock = 1;
        int dstIdx = 0, off = 0;
        int fwd = 0;
        InlineArray2<int> dmvXBuf = default;
        Span<int> dmvX = dmvXBuf;
        InlineArray2<int> dmvYBuf = default;
        Span<int> dmvY = dmvYBuf;
        InlineArray2<int> predFlagBuf = default;
        Span<int> predFlag = predFlagBuf;
        int bmvtype = BMV_TYPE_BACKWARD;
        int blockCbp = 0, pat = 0, blockTt = 0;
        int idxMbmode = 0;
        int ret = 0;

        mquant = v.Pq;    // Lossy initialization
        s.MbIntra = 0;

        idxMbmode = GetVlc2(gb, v.MbmodeVlc, 5, 2);
        if (idxMbmode <= 1)    // intra MB
        {
            v.IsIntra[s.MbX] = 63;    // Set the bitfield to all 1.
            s.MbIntra = 1;
            s.CurPic.MotionVal[1][s.BlockIndex[0] * 2] = 0;
            s.CurPic.MotionVal[1][s.BlockIndex[0] * 2 + 1] = 0;
            s.CurPic.MbType[mbPos + v.MbOff] = (uint)(1 << 0);
            if (v.Dquantfrm != 0)
            {
                int edges = 0;
                if (v.Dqprofile == DQPROFILE_ALL_MBS)
                {
                    if (v.Dqbilevel != 0)
                        mquant = GetBits1(gb) != 0 ? -v.Altpq : v.Pq;
                    else
                    {
                        mqdiff = (int)GetBits(gb, 3);
                        if (mqdiff != 7)
                            mquant = -v.Pq - mqdiff;
                        else
                            mquant = (int)(0u - GetBits(gb, 5));
                    }
                }
                if (v.Dqprofile == DQPROFILE_SINGLE_EDGE)
                    edges = 1 << v.Dqsbedge;
                else if (v.Dqprofile == DQPROFILE_DOUBLE_EDGES)
                    edges = (3 << v.Dqsbedge) % 15;
                else if (v.Dqprofile == DQPROFILE_FOUR_EDGES)
                    edges = 15;
                if ((edges & 1) != 0 && s.MbX == 0)
                    mquant = -v.Altpq;
                if ((edges & 2) != 0 && s.MbY == 0)
                    mquant = -v.Altpq;
                if ((edges & 4) != 0 && s.MbX == s.MbWidth - 1)
                    mquant = -v.Altpq;
                if ((edges & 8) != 0 && s.MbY == (s.MbHeight >> v.FieldMode) - 1)
                    mquant = -v.Altpq;
                if (mquant == 0 || mquant > 31 || mquant < -31)
                    mquant = 1;
            }
            s.CurPic.QscaleTable[mbPos] = (sbyte)mquant;
            // Set DC scale - y and c use the same so we only set y
            s.YDcScale = Wmv3DcScaleTable[Abs(mquant)];
            v.S.AcPred = v.AcpredPlane[mbPos] = (byte)GetBits1(gb);
            mbHasCoeffs = idxMbmode & 1;
            if (mbHasCoeffs != 0)
                cbp = 1 + GetVlc2(gb, v.CbpcyVlc, 9, 2);
            dstIdx = 0;
            for (i = 0; i < 6; i++)
            {
                v.AAvail = v.CAvail = 0;
                v.MbType[s.BlockIndex[i]] = 1;
                s.DcVal[s.BlockIndex[i]] = 0;
                dstIdx += i >> 2;
                val = cbp >> 5 - i & 1;
                if (i == 2 || i == 3 || s.FirstSliceLine == 0)
                    v.AAvail = v.MbType[s.BlockIndex[i] - s.BlockWrap[i]];
                if (i == 1 || i == 3 || s.MbX != 0)
                    v.CAvail = v.MbType[s.BlockIndex[i] - 1];

                ret = Vc1DecodeIntraBlock(v, v.Blk.H(), i, val, mquant, (i & 4) != 0 ? v.Codingset2 : v.Codingset);
                if (ret < 0)
                    return ret;
                v.Vc1dsp.Vc1InvTrans8x8(v.Blk.H());
                if (v.Rangeredfrm != 0)
                {
                    for (j = 0; j < 64; j++)
                        v.Blk[j] <<= 1;
                }
                off = (i & 4) != 0 ? 0 : (i & 1) * 8 + (i & 2) * 4 * s.Linesize;
                Lib.PutSignedPixelsClamped(v.Blk.H(), s.Dest[dstIdx] + off, (i & 4) != 0 ? s.Uvlinesize : s.Linesize);
            }
        }
        else
        {
            s.MbIntra = v.IsIntra[s.MbX] = 0;
            s.CurPic.MbType[mbPos + v.MbOff] = (uint)(1 << 3);
            for (i = 0; i < 6; i++)
                v.MbType[s.BlockIndex[i]] = 0;
            if (v.FmbIsRaw != 0)
                fwd = v.ForwardMbPlane[mbPos] = (byte)GetBits1(gb);
            else
                fwd = v.ForwardMbPlane[mbPos];
            if (idxMbmode <= 5)    // 1-MV
            {
                int interpmvp = 0;
                dmvX[0] = dmvX[1] = dmvY[0] = dmvY[1] = 0;
                predFlag[0] = predFlag[1] = 0;
                if (fwd != 0)
                    bmvtype = BMV_TYPE_FORWARD;
                else
                {
                    bmvtype = Decode012(gb);
                    switch (bmvtype)
                    {
                        case 0:
                            bmvtype = BMV_TYPE_BACKWARD;
                            break;
                        case 1:
                            bmvtype = BMV_TYPE_DIRECT;
                            break;
                        case 2:
                            bmvtype = BMV_TYPE_INTERPOLATED;
                            interpmvp = (int)GetBits1(gb);
                            break;
                    }
                }
                v.Bmvtype = bmvtype;
                if (bmvtype != BMV_TYPE_DIRECT && (idxMbmode & 1) != 0)
                    GetMvdataInterlaced(v, dmvX.P((bmvtype == BMV_TYPE_BACKWARD ? 1 : 0)), dmvY.P((bmvtype == BMV_TYPE_BACKWARD ? 1 : 0)), predFlag.P((bmvtype == BMV_TYPE_BACKWARD ? 1 : 0)));
                if (interpmvp != 0)
                    GetMvdataInterlaced(v, dmvX.P(1), dmvY.P(1), predFlag.P(1));
                if (bmvtype == BMV_TYPE_DIRECT)
                {
                    dmvX[0] = dmvY[0] = predFlag[0] = 0;
                    dmvX[1] = dmvY[1] = predFlag[0] = 0;
                    if (s.NextPic.Ptr.FieldPicture == 0)
                        return ErrInvalidData;
                }
                Vc1PredBMvIntfi(v, 0, dmvX.P(), dmvY.P(), 1, predFlag.P());
                Vc1BMc(v, dmvX.P(), dmvY.P(), bmvtype == BMV_TYPE_DIRECT ? 1 : 0, bmvtype);
                mbHasCoeffs = (idxMbmode & 2) == 0 ? 1 : 0;
            }
            else
            {
                if (fwd != 0)
                    bmvtype = BMV_TYPE_FORWARD;
                v.Bmvtype = bmvtype;
                v.Fourmvbp = (byte)GetVlc2(gb, v.FourmvbpVlc, 6, 1);
                for (i = 0; i < 4; i++)
                {
                    dmvX[0] = dmvY[0] = predFlag[0] = 0;
                    dmvX[1] = dmvY[1] = predFlag[1] = 0;
                    if ((v.Fourmvbp & 8 >> i) != 0)
                        GetMvdataInterlaced(v, dmvX.P((bmvtype == BMV_TYPE_BACKWARD ? 1 : 0)), dmvY.P((bmvtype == BMV_TYPE_BACKWARD ? 1 : 0)), predFlag.P((bmvtype == BMV_TYPE_BACKWARD ? 1 : 0)));
                    Vc1PredBMvIntfi(v, i, dmvX.P(), dmvY.P(), 0, predFlag.P());
                    Vc1Mc4mvLuma(v, i, bmvtype == BMV_TYPE_BACKWARD ? 1 : 0, 0);
                }
                Vc1Mc4mvChroma(v, bmvtype == BMV_TYPE_BACKWARD ? 1 : 0);
                mbHasCoeffs = idxMbmode & 1;
            }
            if (mbHasCoeffs != 0)
                cbp = 1 + GetVlc2(gb, v.CbpcyVlc, 9, 2);
            if (cbp != 0)
            {
                if (v.Dquantfrm != 0)
                {
                    int edges = 0;
                    if (v.Dqprofile == DQPROFILE_ALL_MBS)
                    {
                        if (v.Dqbilevel != 0)
                            mquant = GetBits1(gb) != 0 ? -v.Altpq : v.Pq;
                        else
                        {
                            mqdiff = (int)GetBits(gb, 3);
                            if (mqdiff != 7)
                                mquant = -v.Pq - mqdiff;
                            else
                                mquant = (int)(0u - GetBits(gb, 5));
                        }
                    }
                    if (v.Dqprofile == DQPROFILE_SINGLE_EDGE)
                        edges = 1 << v.Dqsbedge;
                    else if (v.Dqprofile == DQPROFILE_DOUBLE_EDGES)
                        edges = (3 << v.Dqsbedge) % 15;
                    else if (v.Dqprofile == DQPROFILE_FOUR_EDGES)
                        edges = 15;
                    if ((edges & 1) != 0 && s.MbX == 0)
                        mquant = -v.Altpq;
                    if ((edges & 2) != 0 && s.MbY == 0)
                        mquant = -v.Altpq;
                    if ((edges & 4) != 0 && s.MbX == s.MbWidth - 1)
                        mquant = -v.Altpq;
                    if ((edges & 8) != 0 && s.MbY == (s.MbHeight >> v.FieldMode) - 1)
                        mquant = -v.Altpq;
                    if (mquant == 0 || mquant > 31 || mquant < -31)
                        mquant = 1;
                }
            }
            s.CurPic.QscaleTable[mbPos] = (sbyte)mquant;
            if (v.Ttmbf == 0 && cbp != 0)
                ttmb = GetVlc2(gb, Vc1TtmbVlc[v.TtIndex], 9, 2);
            dstIdx = 0;
            for (i = 0; i < 6; i++)
            {
                s.DcVal[s.BlockIndex[i]] = 0;
                dstIdx += i >> 2;
                val = cbp >> 5 - i & 1;
                off = (i & 4) != 0 ? 0 : (i & 1) * 8 + (i & 2) * 4 * s.Linesize;
                if (val != 0)
                {
                    pat = Vc1DecodePBlock(v, v.Blk.H(), i, mquant, ttmb, firstBlock, s.Dest[dstIdx] + off, (i & 4) != 0 ? s.Uvlinesize : s.Linesize, false ? 1 : 0, new Ptr<int>(ref blockTt));
                    if (pat < 0)
                        return pat;
                    blockCbp |= pat << (i << 2);
                    if (v.Ttmbf == 0 && ttmb < 8)
                        ttmb = -1;
                    firstBlock = 0;
                }
            }
        }
        v.Cbp[s.MbX] = (uint)blockCbp;
        v.Ttblk[s.MbX] = blockTt;

        return 0;
    }

    /// <summary>Decode one B-frame MB (in interlaced frame B picture)</summary>
    internal static int Vc1DecodeBMbIntfr(VC1Context v)
    {
        MpvCtx s = v.S;
        BitCtx gb = v.Gb;
        int i = 0, j = 0;
        int mbPos = s.MbX + s.MbY * s.MbStride;
        int cbp = 0;    // cbp decoding stuff
        int mqdiff = 0, mquant = 0;    // MB quantization
        int ttmb = v.Ttfrm;    // MB Transform type
        int mvsw = 0;    // motion vector switch
        int mbHasCoeffs = 1;    // last_flag
        int dmvX = 0, dmvY = 0;    // Differential MV components
        int val = 0;    // temp value
        int firstBlock = 1;
        int dstIdx = 0, off = 0;
        int skipped = 0, direct = 0;
        bool twomv = false;
        int blockCbp = 0, pat = 0, blockTt = 0;
        int idxMbmode = 0, mvbp = 0;
        int strideY = 0, fieldtx = 0;
        int bmvtype = BMV_TYPE_BACKWARD;
        int dir = 0, dir2 = 0;
        int ret = 0;

        mquant = v.Pq;    // Lossy initialization
        s.MbIntra = 0;
        if (v.SkipIsRaw != 0)
            skipped = (int)GetBits1(gb);
        else
            skipped = v.S.MbskipTable[mbPos];

        if (skipped == 0)
        {
            idxMbmode = GetVlc2(gb, v.MbmodeVlc, 6, 2);
            if (Vc1MbmodeIntfrp[idxMbmode * 4] == MV_PMODE_INTFR_2MV_FIELD)
            {
                twomv = true;
                v.BlkMvType[s.BlockIndex[0]] = 1;
                v.BlkMvType[s.BlockIndex[1]] = 1;
                v.BlkMvType[s.BlockIndex[2]] = 1;
                v.BlkMvType[s.BlockIndex[3]] = 1;
            }
            else
            {
                v.BlkMvType[s.BlockIndex[0]] = 0;
                v.BlkMvType[s.BlockIndex[1]] = 0;
                v.BlkMvType[s.BlockIndex[2]] = 0;
                v.BlkMvType[s.BlockIndex[3]] = 0;
            }
        }

        if (Vc1MbmodeIntfrp[idxMbmode * 4] == MV_PMODE_INTFR_INTRA)    // intra MB
        {
            for (i = 0; i < 4; i++)
            {
                s.Mv[i * 2] = s.CurPic.MotionVal[0][s.BlockIndex[i] * 2] = 0;
                s.Mv[i * 2 + 1] = s.CurPic.MotionVal[0][s.BlockIndex[i] * 2 + 1] = 0;
                s.Mv[8 + i * 2] = s.CurPic.MotionVal[1][s.BlockIndex[i] * 2] = 0;
                s.Mv[8 + i * 2 + 1] = s.CurPic.MotionVal[1][s.BlockIndex[i] * 2 + 1] = 0;
            }
            v.IsIntra[s.MbX] = 63;    // Set the bitfield to all 1.
            s.MbIntra = 1;
            s.CurPic.MbType[mbPos] = (uint)(1 << 0);
            fieldtx = v.FieldtxPlane[mbPos] = (byte)GetBits1(gb);
            mbHasCoeffs = (int)GetBits1(gb);
            if (mbHasCoeffs != 0)
                cbp = 1 + GetVlc2(gb, v.CbpcyVlc, 9, 2);
            v.S.AcPred = v.AcpredPlane[mbPos] = (byte)GetBits1(gb);
            if (v.Dquantfrm != 0)
            {
                int edges = 0;
                if (v.Dqprofile == DQPROFILE_ALL_MBS)
                {
                    if (v.Dqbilevel != 0)
                        mquant = GetBits1(gb) != 0 ? -v.Altpq : v.Pq;
                    else
                    {
                        mqdiff = (int)GetBits(gb, 3);
                        if (mqdiff != 7)
                            mquant = -v.Pq - mqdiff;
                        else
                            mquant = (int)(0u - GetBits(gb, 5));
                    }
                }
                if (v.Dqprofile == DQPROFILE_SINGLE_EDGE)
                    edges = 1 << v.Dqsbedge;
                else if (v.Dqprofile == DQPROFILE_DOUBLE_EDGES)
                    edges = (3 << v.Dqsbedge) % 15;
                else if (v.Dqprofile == DQPROFILE_FOUR_EDGES)
                    edges = 15;
                if ((edges & 1) != 0 && s.MbX == 0)
                    mquant = -v.Altpq;
                if ((edges & 2) != 0 && s.MbY == 0)
                    mquant = -v.Altpq;
                if ((edges & 4) != 0 && s.MbX == s.MbWidth - 1)
                    mquant = -v.Altpq;
                if ((edges & 8) != 0 && s.MbY == (s.MbHeight >> v.FieldMode) - 1)
                    mquant = -v.Altpq;
                if (mquant == 0 || mquant > 31 || mquant < -31)
                    mquant = 1;
            }
            s.CurPic.QscaleTable[mbPos] = (sbyte)mquant;
            // Set DC scale - y and c use the same so we only set y
            s.YDcScale = Wmv3DcScaleTable[Abs(mquant)];
            dstIdx = 0;
            for (i = 0; i < 6; i++)
            {
                v.AAvail = v.CAvail = 0;
                v.MbType[s.BlockIndex[i]] = 1;
                s.DcVal[s.BlockIndex[i]] = 0;
                dstIdx += i >> 2;
                val = cbp >> 5 - i & 1;
                if (i == 2 || i == 3 || s.FirstSliceLine == 0)
                    v.AAvail = v.MbType[s.BlockIndex[i] - s.BlockWrap[i]];
                if (i == 1 || i == 3 || s.MbX != 0)
                    v.CAvail = v.MbType[s.BlockIndex[i] - 1];

                ret = Vc1DecodeIntraBlock(v, v.Blk.H(), i, val, mquant, (i & 4) != 0 ? v.Codingset2 : v.Codingset);
                if (ret < 0)
                    return ret;
                v.Vc1dsp.Vc1InvTrans8x8(v.Blk.H());
                if (i < 4)
                {
                    strideY = s.Linesize << fieldtx;
                    off = fieldtx != 0 ? (i & 1) * 8 + ((i & 2) >> 1) * s.Linesize : (i & 1) * 8 + 4 * (i & 2) * s.Linesize;
                }
                else
                {
                    strideY = s.Uvlinesize;
                    off = 0;
                }
                Lib.PutSignedPixelsClamped(v.Blk.H(), s.Dest[dstIdx] + off, strideY);
            }
        }
        else
        {
            s.MbIntra = v.IsIntra[s.MbX] = 0;

            if (v.DmbIsRaw != 0)
                direct = (int)GetBits1(gb);
            else
                direct = v.DirectMbPlane[mbPos];

            if (direct != 0)
            {
                s.Mv[0] = s.CurPic.MotionVal[0][s.BlockIndex[0] * 2] = (short)ScaleMv(s.NextPic.MotionVal[1][s.BlockIndex[0] * 2], v.Bfraction, 0, s.QuarterSample);
                s.Mv[1] = s.CurPic.MotionVal[0][s.BlockIndex[0] * 2 + 1] = (short)ScaleMv(s.NextPic.MotionVal[1][s.BlockIndex[0] * 2 + 1], v.Bfraction, 0, s.QuarterSample);
                s.Mv[8] = s.CurPic.MotionVal[1][s.BlockIndex[0] * 2] = (short)ScaleMv(s.NextPic.MotionVal[1][s.BlockIndex[0] * 2], v.Bfraction, 1, s.QuarterSample);
                s.Mv[8 + 1] = s.CurPic.MotionVal[1][s.BlockIndex[0] * 2 + 1] = (short)ScaleMv(s.NextPic.MotionVal[1][s.BlockIndex[0] * 2 + 1], v.Bfraction, 1, s.QuarterSample);

                if (twomv)
                {
                    s.Mv[4] = s.CurPic.MotionVal[0][s.BlockIndex[2] * 2] = (short)ScaleMv(s.NextPic.MotionVal[1][s.BlockIndex[2] * 2], v.Bfraction, 0, s.QuarterSample);
                    s.Mv[4 + 1] = s.CurPic.MotionVal[0][s.BlockIndex[2] * 2 + 1] = (short)ScaleMv(s.NextPic.MotionVal[1][s.BlockIndex[2] * 2 + 1], v.Bfraction, 0, s.QuarterSample);
                    s.Mv[8 + 4] = s.CurPic.MotionVal[1][s.BlockIndex[2] * 2] = (short)ScaleMv(s.NextPic.MotionVal[1][s.BlockIndex[2] * 2], v.Bfraction, 1, s.QuarterSample);
                    s.Mv[8 + 4 + 1] = s.CurPic.MotionVal[1][s.BlockIndex[2] * 2 + 1] = (short)ScaleMv(s.NextPic.MotionVal[1][s.BlockIndex[2] * 2 + 1], v.Bfraction, 1, s.QuarterSample);

                    for (i = 1; i < 4; i += 2)
                    {
                        s.Mv[i * 2] = s.CurPic.MotionVal[0][s.BlockIndex[i] * 2] = (short)s.Mv[(i - 1) * 2];
                        s.Mv[i * 2 + 1] = s.CurPic.MotionVal[0][s.BlockIndex[i] * 2 + 1] = (short)s.Mv[(i - 1) * 2 + 1];
                        s.Mv[8 + i * 2] = s.CurPic.MotionVal[1][s.BlockIndex[i] * 2] = (short)s.Mv[8 + (i - 1) * 2];
                        s.Mv[8 + i * 2 + 1] = s.CurPic.MotionVal[1][s.BlockIndex[i] * 2 + 1] = (short)s.Mv[8 + (i - 1) * 2 + 1];
                    }
                }
                else
                {
                    for (i = 1; i < 4; i++)
                    {
                        s.Mv[i * 2] = s.CurPic.MotionVal[0][s.BlockIndex[i] * 2] = (short)s.Mv[0];
                        s.Mv[i * 2 + 1] = s.CurPic.MotionVal[0][s.BlockIndex[i] * 2 + 1] = (short)s.Mv[1];
                        s.Mv[8 + i * 2] = s.CurPic.MotionVal[1][s.BlockIndex[i] * 2] = (short)s.Mv[8];
                        s.Mv[8 + i * 2 + 1] = s.CurPic.MotionVal[1][s.BlockIndex[i] * 2 + 1] = (short)s.Mv[8 + 1];
                    }
                }
            }

            if (direct == 0)
            {
                if (skipped != 0 || s.MbIntra == 0)
                {
                    bmvtype = Decode012(gb);
                    switch (bmvtype)
                    {
                        case 0:
                            bmvtype = v.Bfraction >= 256 / 2 ? BMV_TYPE_BACKWARD : BMV_TYPE_FORWARD;
                            break;
                        case 1:
                            bmvtype = v.Bfraction >= 256 / 2 ? BMV_TYPE_FORWARD : BMV_TYPE_BACKWARD;
                            break;
                        case 2:
                            bmvtype = BMV_TYPE_INTERPOLATED;
                            break;
                    }
                }

                if (twomv && bmvtype != BMV_TYPE_INTERPOLATED)
                    mvsw = (int)GetBits1(gb);
            }

            if (skipped == 0)    // inter MB
            {
                mbHasCoeffs = Vc1MbmodeIntfrp[idxMbmode * 4 + 3];
                if (mbHasCoeffs != 0)
                    cbp = 1 + GetVlc2(gb, v.CbpcyVlc, 9, 2);
                if (direct == 0)
                {
                    if (bmvtype == BMV_TYPE_INTERPOLATED && twomv)
                        v.Fourmvbp = (byte)GetVlc2(gb, v.FourmvbpVlc, 6, 1);
                    else if (bmvtype == BMV_TYPE_INTERPOLATED || twomv)
                        v.Twomvbp = (byte)GetVlc2(gb, v.TwomvbpVlc, 3, 1);
                }

                for (i = 0; i < 6; i++)
                    v.MbType[s.BlockIndex[i]] = 0;
                fieldtx = v.FieldtxPlane[mbPos] = Vc1MbmodeIntfrp[idxMbmode * 4 + 1];
                // for all motion vector read MVDATA and motion compensate each block
                dstIdx = 0;
                if (direct != 0)
                {
                    if (twomv)
                    {
                        for (i = 0; i < 4; i++)
                        {
                            Vc1Mc4mvLuma(v, i, 0, 0);
                            Vc1Mc4mvLuma(v, i, 1, 1);
                        }
                        Vc1Mc4mvChroma4(v, 0, 0, 0);
                        Vc1Mc4mvChroma4(v, 1, 1, 1);
                    }
                    else
                    {
                        Vc1Mc1mv(v, 0);
                        Vc1InterpMc(v);
                    }
                }
                else if (twomv && bmvtype == BMV_TYPE_INTERPOLATED)
                {
                    mvbp = v.Fourmvbp;
                    for (i = 0; i < 4; i++)
                    {
                        dir = i == 1 || i == 3 ? 1 : 0;
                        dmvX = dmvY = 0;
                        val = mvbp >> 3 - i & 1;
                        if (val != 0)
                            GetMvdataInterlaced(v, new Ptr<int>(ref dmvX), new Ptr<int>(ref dmvY), default);
                        j = i > 1 ? 2 : 0;
                        Vc1PredMvIntfr(v, j, dmvX, dmvY, 2, v.RangeX, v.RangeY, dir);
                        Vc1Mc4mvLuma(v, j, dir, dir);
                        Vc1Mc4mvLuma(v, j + 1, dir, dir);
                    }

                    Vc1Mc4mvChroma4(v, 0, 0, 0);
                    Vc1Mc4mvChroma4(v, 1, 1, 1);
                }
                else if (bmvtype == BMV_TYPE_INTERPOLATED)
                {
                    mvbp = v.Twomvbp;
                    dmvX = dmvY = 0;
                    if ((mvbp & 2) != 0)
                        GetMvdataInterlaced(v, new Ptr<int>(ref dmvX), new Ptr<int>(ref dmvY), default);

                    Vc1PredMvIntfr(v, 0, dmvX, dmvY, 1, v.RangeX, v.RangeY, 0);
                    Vc1Mc1mv(v, 0);

                    dmvX = dmvY = 0;
                    if ((mvbp & 1) != 0)
                        GetMvdataInterlaced(v, new Ptr<int>(ref dmvX), new Ptr<int>(ref dmvY), default);

                    Vc1PredMvIntfr(v, 0, dmvX, dmvY, 1, v.RangeX, v.RangeY, 1);
                    Vc1InterpMc(v);
                }
                else if (twomv)
                {
                    dir = bmvtype == BMV_TYPE_BACKWARD ? 1 : 0;
                    dir2 = dir;
                    if (mvsw != 0)
                        dir2 = dir == 0 ? 1 : 0;
                    mvbp = v.Twomvbp;
                    dmvX = dmvY = 0;
                    if ((mvbp & 2) != 0)
                        GetMvdataInterlaced(v, new Ptr<int>(ref dmvX), new Ptr<int>(ref dmvY), default);
                    Vc1PredMvIntfr(v, 0, dmvX, dmvY, 2, v.RangeX, v.RangeY, dir);

                    dmvX = dmvY = 0;
                    if ((mvbp & 1) != 0)
                        GetMvdataInterlaced(v, new Ptr<int>(ref dmvX), new Ptr<int>(ref dmvY), default);
                    Vc1PredMvIntfr(v, 2, dmvX, dmvY, 2, v.RangeX, v.RangeY, dir2);

                    if (mvsw != 0)
                    {
                        for (i = 0; i < 2; i++)
                        {
                            s.Mv[dir * 8 + (i + 2) * 2] = s.Mv[dir * 8 + i * 2] = s.CurPic.MotionVal[dir][s.BlockIndex[i + 2] * 2] = s.CurPic.MotionVal[dir][s.BlockIndex[i] * 2];
                            s.Mv[dir * 8 + (i + 2) * 2 + 1] = s.Mv[dir * 8 + i * 2 + 1] = s.CurPic.MotionVal[dir][s.BlockIndex[i + 2] * 2 + 1] = s.CurPic.MotionVal[dir][s.BlockIndex[i] * 2 + 1];
                            s.Mv[dir2 * 8 + (i + 2) * 2] = s.Mv[dir2 * 8 + i * 2] = s.CurPic.MotionVal[dir2][s.BlockIndex[i] * 2] = s.CurPic.MotionVal[dir2][s.BlockIndex[i + 2] * 2];
                            s.Mv[dir2 * 8 + (i + 2) * 2 + 1] = s.Mv[dir2 * 8 + i * 2 + 1] = s.CurPic.MotionVal[dir2][s.BlockIndex[i] * 2 + 1] = s.CurPic.MotionVal[dir2][s.BlockIndex[i + 2] * 2 + 1];
                        }
                    }
                    else
                    {
                        Vc1PredMvIntfr(v, 0, 0, 0, 2, v.RangeX, v.RangeY, dir == 0 ? 1 : 0);
                        Vc1PredMvIntfr(v, 2, 0, 0, 2, v.RangeX, v.RangeY, dir == 0 ? 1 : 0);
                    }

                    Vc1Mc4mvLuma(v, 0, dir, 0);
                    Vc1Mc4mvLuma(v, 1, dir, 0);
                    Vc1Mc4mvLuma(v, 2, dir2, 0);
                    Vc1Mc4mvLuma(v, 3, dir2, 0);
                    Vc1Mc4mvChroma4(v, dir, dir2, 0);
                }
                else
                {
                    dir = bmvtype == BMV_TYPE_BACKWARD ? 1 : 0;

                    mvbp = Vc1MbmodeIntfrp[idxMbmode * 4 + 2];
                    dmvX = dmvY = 0;
                    if (mvbp != 0)
                        GetMvdataInterlaced(v, new Ptr<int>(ref dmvX), new Ptr<int>(ref dmvY), default);

                    Vc1PredMvIntfr(v, 0, dmvX, dmvY, 1, v.RangeX, v.RangeY, dir);
                    v.BlkMvType[s.BlockIndex[0]] = 1;
                    v.BlkMvType[s.BlockIndex[1]] = 1;
                    v.BlkMvType[s.BlockIndex[2]] = 1;
                    v.BlkMvType[s.BlockIndex[3]] = 1;
                    Vc1PredMvIntfr(v, 0, 0, 0, 2, v.RangeX, v.RangeY, dir == 0 ? 1 : 0);
                    for (i = 0; i < 2; i++)
                    {
                        s.Mv[(dir == 0 ? 1 : 0) * 8 + (i + 2) * 2] = s.Mv[(dir == 0 ? 1 : 0) * 8 + i * 2] = s.CurPic.MotionVal[(dir == 0 ? 1 : 0)][s.BlockIndex[i + 2] * 2] = s.CurPic.MotionVal[(dir == 0 ? 1 : 0)][s.BlockIndex[i] * 2];
                        s.Mv[(dir == 0 ? 1 : 0) * 8 + (i + 2) * 2 + 1] = s.Mv[(dir == 0 ? 1 : 0) * 8 + i * 2 + 1] = s.CurPic.MotionVal[(dir == 0 ? 1 : 0)][s.BlockIndex[i + 2] * 2 + 1] = s.CurPic.MotionVal[(dir == 0 ? 1 : 0)][s.BlockIndex[i] * 2 + 1];
                    }
                    Vc1Mc1mv(v, dir);
                }

                if (cbp != 0)
                {
                    if (v.Dquantfrm != 0)    // p. 227
                    {
                        int edges = 0;
                        if (v.Dqprofile == DQPROFILE_ALL_MBS)
                        {
                            if (v.Dqbilevel != 0)
                                mquant = GetBits1(gb) != 0 ? -v.Altpq : v.Pq;
                            else
                            {
                                mqdiff = (int)GetBits(gb, 3);
                                if (mqdiff != 7)
                                    mquant = -v.Pq - mqdiff;
                                else
                                    mquant = (int)(0u - GetBits(gb, 5));
                            }
                        }
                        if (v.Dqprofile == DQPROFILE_SINGLE_EDGE)
                            edges = 1 << v.Dqsbedge;
                        else if (v.Dqprofile == DQPROFILE_DOUBLE_EDGES)
                            edges = (3 << v.Dqsbedge) % 15;
                        else if (v.Dqprofile == DQPROFILE_FOUR_EDGES)
                            edges = 15;
                        if ((edges & 1) != 0 && s.MbX == 0)
                            mquant = -v.Altpq;
                        if ((edges & 2) != 0 && s.MbY == 0)
                            mquant = -v.Altpq;
                        if ((edges & 4) != 0 && s.MbX == s.MbWidth - 1)
                            mquant = -v.Altpq;
                        if ((edges & 8) != 0 && s.MbY == (s.MbHeight >> v.FieldMode) - 1)
                            mquant = -v.Altpq;
                        if (mquant == 0 || mquant > 31 || mquant < -31)
                            mquant = 1;
                    }
                }
                s.CurPic.QscaleTable[mbPos] = (sbyte)mquant;
                if (v.Ttmbf == 0 && cbp != 0)
                    ttmb = GetVlc2(gb, Vc1TtmbVlc[v.TtIndex], 9, 2);
                for (i = 0; i < 6; i++)
                {
                    s.DcVal[s.BlockIndex[i]] = 0;
                    dstIdx += i >> 2;
                    val = cbp >> 5 - i & 1;
                    if (fieldtx == 0)
                        off = (i & 4) != 0 ? 0 : (i & 1) * 8 + (i & 2) * 4 * s.Linesize;
                    else
                        off = (i & 4) != 0 ? 0 : (i & 1) * 8 + (i > 1 ? 1 : 0) * s.Linesize;
                    if (val != 0)
                    {
                        pat = Vc1DecodePBlock(v, v.Blk.H(), i, mquant, ttmb, firstBlock, s.Dest[dstIdx] + off, (i & 4) != 0 ? s.Uvlinesize : s.Linesize << fieldtx, false ? 1 : 0, new Ptr<int>(ref blockTt));
                        if (pat < 0)
                            return pat;
                        blockCbp |= pat << (i << 2);
                        if (v.Ttmbf == 0 && ttmb < 8)
                            ttmb = -1;
                        firstBlock = 0;
                    }
                }
            }
            else
            {
                dir = 0;
                for (i = 0; i < 6; i++)
                {
                    v.MbType[s.BlockIndex[i]] = 0;
                    s.DcVal[s.BlockIndex[i]] = 0;
                }
                s.CurPic.MbType[mbPos] = (uint)(1 << 17);
                s.CurPic.QscaleTable[mbPos] = 0;
                v.BlkMvType[s.BlockIndex[0]] = 0;
                v.BlkMvType[s.BlockIndex[1]] = 0;
                v.BlkMvType[s.BlockIndex[2]] = 0;
                v.BlkMvType[s.BlockIndex[3]] = 0;

                if (direct == 0)
                {
                    if (bmvtype == BMV_TYPE_INTERPOLATED)
                    {
                        Vc1PredMvIntfr(v, 0, 0, 0, 1, v.RangeX, v.RangeY, 0);
                        Vc1PredMvIntfr(v, 0, 0, 0, 1, v.RangeX, v.RangeY, 1);
                    }
                    else
                    {
                        dir = bmvtype == BMV_TYPE_BACKWARD ? 1 : 0;
                        Vc1PredMvIntfr(v, 0, 0, 0, 1, v.RangeX, v.RangeY, dir);
                        if (mvsw != 0)
                        {
                            int dir22 = dir;
                            if (mvsw != 0)
                                dir22 = dir == 0 ? 1 : 0;
                            for (i = 0; i < 2; i++)
                            {
                                s.Mv[dir * 8 + (i + 2) * 2] = s.Mv[dir * 8 + i * 2] = s.CurPic.MotionVal[dir][s.BlockIndex[i + 2] * 2] = s.CurPic.MotionVal[dir][s.BlockIndex[i] * 2];
                                s.Mv[dir * 8 + (i + 2) * 2 + 1] = s.Mv[dir * 8 + i * 2 + 1] = s.CurPic.MotionVal[dir][s.BlockIndex[i + 2] * 2 + 1] = s.CurPic.MotionVal[dir][s.BlockIndex[i] * 2 + 1];
                                s.Mv[dir22 * 8 + (i + 2) * 2] = s.Mv[dir22 * 8 + i * 2] = s.CurPic.MotionVal[dir22][s.BlockIndex[i] * 2] = s.CurPic.MotionVal[dir22][s.BlockIndex[i + 2] * 2];
                                s.Mv[dir22 * 8 + (i + 2) * 2 + 1] = s.Mv[dir22 * 8 + i * 2 + 1] = s.CurPic.MotionVal[dir22][s.BlockIndex[i] * 2 + 1] = s.CurPic.MotionVal[dir22][s.BlockIndex[i + 2] * 2 + 1];
                            }
                        }
                        else
                        {
                            v.BlkMvType[s.BlockIndex[0]] = 1;
                            v.BlkMvType[s.BlockIndex[1]] = 1;
                            v.BlkMvType[s.BlockIndex[2]] = 1;
                            v.BlkMvType[s.BlockIndex[3]] = 1;
                            Vc1PredMvIntfr(v, 0, 0, 0, 2, v.RangeX, v.RangeY, dir == 0 ? 1 : 0);
                            for (i = 0; i < 2; i++)
                            {
                                s.Mv[(dir == 0 ? 1 : 0) * 8 + (i + 2) * 2] = s.Mv[(dir == 0 ? 1 : 0) * 8 + i * 2] = s.CurPic.MotionVal[(dir == 0 ? 1 : 0)][s.BlockIndex[i + 2] * 2] = s.CurPic.MotionVal[(dir == 0 ? 1 : 0)][s.BlockIndex[i] * 2];
                                s.Mv[(dir == 0 ? 1 : 0) * 8 + (i + 2) * 2 + 1] = s.Mv[(dir == 0 ? 1 : 0) * 8 + i * 2 + 1] = s.CurPic.MotionVal[(dir == 0 ? 1 : 0)][s.BlockIndex[i + 2] * 2 + 1] = s.CurPic.MotionVal[(dir == 0 ? 1 : 0)][s.BlockIndex[i] * 2 + 1];
                            }
                        }
                    }
                }

                Vc1Mc1mv(v, dir);
                if (direct != 0 || bmvtype == BMV_TYPE_INTERPOLATED)
                    Vc1InterpMc(v);
                v.FieldtxPlane[mbPos] = 0;
            }
        }
        v.Cbp[s.MbX] = (uint)blockCbp;
        v.Ttblk[s.MbX] = blockTt;

        return 0;
    }

    /// <summary>Decode blocks of I-frame</summary>
    internal static void Vc1DecodeIBlocks(VC1Context v)
    {
        int k = 0, j = 0;
        MpvCtx s = v.S;
        int cbp = 0, val = 0;
        int mbPos = 0;

        // select coding mode used for VLC tables selection
        switch (v.YAcTableIndex)
        {
            case 0:
                v.Codingset = v.Pqindex <= 8 ? CS_HIGH_RATE_INTRA : CS_LOW_MOT_INTRA;
                break;
            case 1:
                v.Codingset = CS_HIGH_MOT_INTRA;
                break;
            case 2:
                v.Codingset = CS_MID_RATE_INTRA;
                break;
        }

        switch (v.CAcTableIndex)
        {
            case 0:
                v.Codingset2 = v.Pqindex <= 8 ? CS_HIGH_RATE_INTER : CS_LOW_MOT_INTER;
                break;
            case 1:
                v.Codingset2 = CS_HIGH_MOT_INTER;
                break;
            case 2:
                v.Codingset2 = CS_MID_RATE_INTER;
                break;
        }

        // Set DC scale - y and c use the same so we only set y
        s.YDcScale = Wmv3DcScaleTable[v.Pq];

        // do frame decode
        s.MbX = s.MbY = 0;
        s.MbIntra = 1;
        s.FirstSliceLine = 1;
        for (s.MbY = s.StartMbY; s.MbY < s.EndMbY; s.MbY++)
        {
            s.MbX = 0;
            InitBlockIndex(v);
            for (; s.MbX < v.EndMbX; s.MbX++)
            {
                UpdateBlockIndex(s);
                Lib.ClearBlocks(v.Block + v.CurBlkIdx * 384);
                mbPos = s.MbX + s.MbY * s.MbWidth;
                s.CurPic.MbType[mbPos] = (uint)(1 << 0);
                s.CurPic.QscaleTable[mbPos] = (sbyte)v.Pq;
                for (int i = 0; i < 4; i++)
                {
                    s.CurPic.MotionVal[1][s.BlockIndex[i] * 2] = 0;
                    s.CurPic.MotionVal[1][s.BlockIndex[i] * 2 + 1] = 0;
                }

                // do actual MB decoding and displaying
                cbp = GetVlc2(v.Gb, Msmp4MbIVlc, 9, 2);
                v.S.AcPred = (int)GetBits1(v.Gb);

                for (k = 0; k < 6; k++)
                {
                    v.MbType[s.BlockIndex[k]] = 1;

                    val = cbp >> 5 - k & 1;

                    if (k < 4)
                        val = Vc1CodedBlockPred(v.S, k, val);
                    cbp |= val << 5 - k;

                    Vc1DecodeIBlock(v, v.Block + (v.CurBlkIdx * 384 + BlockMap[k] * 64), k, val, k < 4 ? v.Codingset : v.Codingset2);

                    v.Vc1dsp.Vc1InvTrans8x8(v.Block + (v.CurBlkIdx * 384 + BlockMap[k] * 64));
                }

                if (v.Overlap != 0 && v.Pq >= 9)
                {
                    Vc1IOverlapFilter(v);
                    if (v.Rangeredfrm != 0)
                    {
                        for (k = 0; k < 6; k++)
                        {
                            for (j = 0; j < 64; j++)
                                v.Block[v.CurBlkIdx * 384 + k * 64 + j] *= 2;
                        }
                    }
                    Vc1PutBlocksClamped(v, 1);
                }
                else
                {
                    if (v.Rangeredfrm != 0)
                    {
                        for (k = 0; k < 6; k++)
                        {
                            for (j = 0; j < 64; j++)
                                v.Block[v.CurBlkIdx * 384 + k * 64 + j] = (short)((v.Block[v.CurBlkIdx * 384 + k * 64 + j] - 64) * 2);
                        }
                    }
                    Vc1PutBlocksClamped(v, 0);
                }

                if (v.LoopFilter != 0)
                    Vc1ILoopFilter(v);

                if (GetBitsLeft(v.Gb) < 0)
                {
                    ErAddSlice(s.Er, 0, 0, s.MbX, s.MbY, 2 | 4 | 8);
                    return;
                }

                v.TopleftBlkIdx = (v.TopleftBlkIdx + 1) % (v.EndMbX + 2);
                v.TopBlkIdx = (v.TopBlkIdx + 1) % (v.EndMbX + 2);
                v.LeftBlkIdx = (v.LeftBlkIdx + 1) % (v.EndMbX + 2);
                v.CurBlkIdx = (v.CurBlkIdx + 1) % (v.EndMbX + 2);
            }

            s.FirstSliceLine = 0;
        }
        // This is intentionally mb_height and not end_mb_y - unlike in advanced profile, these only differ are when decoding MSS2 rectangles.
        ErAddSlice(s.Er, 0, 0, s.MbWidth - 1, s.MbHeight - 1, 16 | 32 | 64);
    }

    /// <summary>Decode blocks of I-frame for advanced profile</summary>
    internal static int Vc1DecodeIBlocksAdv(VC1Context v)
    {
        int k = 0;
        MpvCtx s = v.S;
        BitCtx gb = v.Gb;
        int cbp = 0, val = 0;
        int mbPos = 0;
        int mquant = 0;
        int mqdiff = 0;

        if (GetBitsLeft(gb) <= 1)
            return ErrInvalidData;

        // select coding mode used for VLC tables selection
        switch (v.YAcTableIndex)
        {
            case 0:
                v.Codingset = v.Pqindex <= 8 ? CS_HIGH_RATE_INTRA : CS_LOW_MOT_INTRA;
                break;
            case 1:
                v.Codingset = CS_HIGH_MOT_INTRA;
                break;
            case 2:
                v.Codingset = CS_MID_RATE_INTRA;
                break;
        }

        switch (v.CAcTableIndex)
        {
            case 0:
                v.Codingset2 = v.Pqindex <= 8 ? CS_HIGH_RATE_INTER : CS_LOW_MOT_INTER;
                break;
            case 1:
                v.Codingset2 = CS_HIGH_MOT_INTER;
                break;
            case 2:
                v.Codingset2 = CS_MID_RATE_INTER;
                break;
        }

        // do frame decode
        s.MbIntra = 1;
        s.FirstSliceLine = 1;
        s.MbX = 0;
        s.MbY = s.StartMbY;
        if (s.StartMbY != 0)
            (s.CodedBlock + ((2 * s.MbY - 1) * s.B8Stride - 2)).Clear((int)((ulong)(1 + s.B8Stride) * 1UL));
        for (; s.MbY < s.EndMbY; s.MbY++)
        {
            s.MbX = 0;
            InitBlockIndex(v);
            for (; s.MbX < s.MbWidth; s.MbX++)
            {
                mquant = v.Pq;
                UpdateBlockIndex(s);
                Lib.ClearBlocks(v.Block + v.CurBlkIdx * 384);
                mbPos = s.MbX + s.MbY * s.MbStride;
                s.CurPic.MbType[mbPos + v.MbOff] = (uint)(1 << 0);
                for (int i = 0; i < 4; i++)
                {
                    s.CurPic.MotionVal[1][(s.BlockIndex[i] + v.BlocksOff) * 2] = 0;
                    s.CurPic.MotionVal[1][(s.BlockIndex[i] + v.BlocksOff) * 2 + 1] = 0;
                }

                // do actual MB decoding and displaying
                if (v.FieldtxIsRaw != 0)
                    v.FieldtxPlane[mbPos] = (byte)GetBits1(gb);
                if (GetBitsLeft(gb) <= 1)
                {
                    ErAddSlice(s.Er, 0, s.StartMbY, s.MbX, s.MbY, 2 | 4 | 8);
                    return 0;
                }

                cbp = GetVlc2(gb, Msmp4MbIVlc, 9, 2);
                if (v.AcpredIsRaw != 0)
                    v.S.AcPred = (int)GetBits1(gb);
                else
                    v.S.AcPred = v.AcpredPlane[mbPos];

                if (v.Condover == CONDOVER_SELECT && v.OverflgIsRaw != 0)
                    v.OverFlagsPlane[mbPos] = (byte)GetBits1(gb);

                if (v.Dquantfrm != 0)
                {
                    int edges = 0;
                    if (v.Dqprofile == DQPROFILE_ALL_MBS)
                    {
                        if (v.Dqbilevel != 0)
                            mquant = GetBits1(gb) != 0 ? -v.Altpq : v.Pq;
                        else
                        {
                            mqdiff = (int)GetBits(gb, 3);
                            if (mqdiff != 7)
                                mquant = -v.Pq - mqdiff;
                            else
                                mquant = (int)(0u - GetBits(gb, 5));
                        }
                    }
                    if (v.Dqprofile == DQPROFILE_SINGLE_EDGE)
                        edges = 1 << v.Dqsbedge;
                    else if (v.Dqprofile == DQPROFILE_DOUBLE_EDGES)
                        edges = (3 << v.Dqsbedge) % 15;
                    else if (v.Dqprofile == DQPROFILE_FOUR_EDGES)
                        edges = 15;
                    if ((edges & 1) != 0 && s.MbX == 0)
                        mquant = -v.Altpq;
                    if ((edges & 2) != 0 && s.MbY == 0)
                        mquant = -v.Altpq;
                    if ((edges & 4) != 0 && s.MbX == s.MbWidth - 1)
                        mquant = -v.Altpq;
                    if ((edges & 8) != 0 && s.MbY == (s.MbHeight >> v.FieldMode) - 1)
                        mquant = -v.Altpq;
                    if (mquant == 0 || mquant > 31 || mquant < -31)
                        mquant = 1;
                }

                s.CurPic.QscaleTable[mbPos] = (sbyte)mquant;
                // Set DC scale - y and c use the same so we only set y
                s.YDcScale = Wmv3DcScaleTable[Abs(mquant)];

                for (k = 0; k < 6; k++)
                {
                    v.MbType[s.BlockIndex[k]] = 1;

                    val = cbp >> 5 - k & 1;

                    if (k < 4)
                        val = Vc1CodedBlockPred(v.S, k, val);
                    cbp |= val << 5 - k;

                    v.AAvail = s.FirstSliceLine == 0 || k == 2 || k == 3 ? 1 : 0;
                    v.CAvail = s.MbX != 0 || k == 1 || k == 3 ? 1 : 0;

                    Vc1DecodeIBlockAdv(v, v.Block + (v.CurBlkIdx * 384 + BlockMap[k] * 64), k, val, k < 4 ? v.Codingset : v.Codingset2, mquant);

                    v.Vc1dsp.Vc1InvTrans8x8(v.Block + (v.CurBlkIdx * 384 + BlockMap[k] * 64));
                }

                if (v.Overlap != 0 && (v.Pq >= 9 || v.Condover != CONDOVER_NONE))
                    Vc1IOverlapFilter(v);
                Vc1PutBlocksClamped(v, 1);
                if (v.LoopFilter != 0)
                    Vc1ILoopFilter(v);

                if (GetBitsLeft(gb) < 0)
                {
                    // TODO: may need modification to handle slice coding
                    ErAddSlice(s.Er, 0, s.StartMbY, s.MbX, s.MbY, 2 | 4 | 8);
                    return 0;
                }
                v.TopleftBlkIdx++;
                if (v.TopleftBlkIdx >= v.NAllocatedBlks)
                    v.TopleftBlkIdx = 0;
                v.TopBlkIdx++;
                if (v.TopBlkIdx >= v.NAllocatedBlks)
                    v.TopBlkIdx = 0;
                v.LeftBlkIdx++;
                if (v.LeftBlkIdx >= v.NAllocatedBlks)
                    v.LeftBlkIdx = 0;
                v.CurBlkIdx++;
                if (v.CurBlkIdx >= v.NAllocatedBlks)
                    v.CurBlkIdx = 0;
            }
            s.FirstSliceLine = 0;
        }

        ErAddSlice(s.Er, 0, s.StartMbY << v.FieldMode, s.MbWidth - 1, (s.EndMbY << v.FieldMode) - 1, 16 | 32 | 64);
        return 0;
    }

    internal static void Vc1DecodePBlocks(VC1Context v)
    {
        MpvCtx s = v.S;
        bool applyLoopFilter = false;
        int ret = 0;

        // select coding mode used for VLC tables selection
        switch (v.CAcTableIndex)
        {
            case 0:
                v.Codingset = v.Pqindex <= 8 ? CS_HIGH_RATE_INTRA : CS_LOW_MOT_INTRA;
                break;
            case 1:
                v.Codingset = CS_HIGH_MOT_INTRA;
                break;
            case 2:
                v.Codingset = CS_MID_RATE_INTRA;
                break;
        }

        switch (v.CAcTableIndex)
        {
            case 0:
                v.Codingset2 = v.Pqindex <= 8 ? CS_HIGH_RATE_INTER : CS_LOW_MOT_INTER;
                break;
            case 1:
                v.Codingset2 = CS_HIGH_MOT_INTER;
                break;
            case 2:
                v.Codingset2 = CS_MID_RATE_INTER;
                break;
        }

        applyLoopFilter = v.LoopFilter != 0 && !(s.Avctx.SkipLoopFilter >= AVDISCARD_NONKEY);
        s.FirstSliceLine = 1;
        v.CbpBase.Clear(s.MbStride * 3);
        for (s.MbY = s.StartMbY; s.MbY < s.EndMbY; s.MbY++)
        {
            s.MbX = 0;
            InitBlockIndex(v);
            for (; s.MbX < s.MbWidth; s.MbX++)
            {
                UpdateBlockIndex(s);

                if (v.Fcm == ILACE_FIELD || (v.Fcm == PROGRESSIVE && v.MvTypeIsRaw != 0) || v.SkipIsRaw != 0)
                {
                    if (GetBitsLeft(v.Gb) < 1)
                    {
                        ErAddSlice(s.Er, 0, s.StartMbY, s.MbX, s.MbY, 2 | 4 | 8);
                        return;
                    }
                }

                if (v.Fcm == ILACE_FIELD)
                {
                    ret = Vc1DecodePMbIntfi(v);
                    if (applyLoopFilter)
                        Vc1PLoopFilter(v);
                }
                else if (v.Fcm == ILACE_FRAME)
                {
                    ret = Vc1DecodePMbIntfr(v);
                    if (applyLoopFilter)
                        Vc1PIntfrLoopFilter(v);
                }
                else
                {
                    ret = Vc1DecodePMb(v);
                    if (applyLoopFilter)
                        Vc1PLoopFilter(v);
                }
                if (ret < 0 || GetBitsLeft(v.Gb) < 0 || GetBitsCount(v.Gb) < 0)
                {
                    // TODO: may need modification to handle slice coding
                    ErAddSlice(s.Er, 0, s.StartMbY, s.MbX, s.MbY, 2 | 4 | 8);
                    return;
                }
                v.TopleftBlkIdx++;
                if (v.TopleftBlkIdx >= v.NAllocatedBlks)
                    v.TopleftBlkIdx = 0;
                v.TopBlkIdx++;
                if (v.TopBlkIdx >= v.NAllocatedBlks)
                    v.TopBlkIdx = 0;
                v.LeftBlkIdx++;
                if (v.LeftBlkIdx >= v.NAllocatedBlks)
                    v.LeftBlkIdx = 0;
                v.CurBlkIdx++;
                if (v.CurBlkIdx >= v.NAllocatedBlks)
                    v.CurBlkIdx = 0;
            }
            v.CbpBase.CopyFrom(v.Cbp - s.MbStride, s.MbStride * 2);
            v.TtblkBase.CopyFrom(v.Ttblk - s.MbStride, s.MbStride * 2);
            v.IsIntraBase.CopyFrom(v.IsIntra - s.MbStride, (int)(1UL * 2UL * (ulong)s.MbStride));
            v.LumaMvBase.CopyFrom(v.LumaMv + -(s.MbStride * 2), s.MbStride * 4);
            s.FirstSliceLine = 0;
        }
        ErAddSlice(s.Er, 0, s.StartMbY << v.FieldMode, s.MbWidth - 1, (s.EndMbY << v.FieldMode) - 1, 16 | 32 | 64);
    }

    internal static void Vc1DecodeBBlocks(VC1Context v)
    {
        MpvCtx s = v.S;

        // select coding mode used for VLC tables selection
        switch (v.CAcTableIndex)
        {
            case 0:
                v.Codingset = v.Pqindex <= 8 ? CS_HIGH_RATE_INTRA : CS_LOW_MOT_INTRA;
                break;
            case 1:
                v.Codingset = CS_HIGH_MOT_INTRA;
                break;
            case 2:
                v.Codingset = CS_MID_RATE_INTRA;
                break;
        }

        switch (v.CAcTableIndex)
        {
            case 0:
                v.Codingset2 = v.Pqindex <= 8 ? CS_HIGH_RATE_INTER : CS_LOW_MOT_INTER;
                break;
            case 1:
                v.Codingset2 = CS_HIGH_MOT_INTER;
                break;
            case 2:
                v.Codingset2 = CS_MID_RATE_INTER;
                break;
        }

        s.FirstSliceLine = 1;
        for (s.MbY = s.StartMbY; s.MbY < s.EndMbY; s.MbY++)
        {
            s.MbX = 0;
            InitBlockIndex(v);
            for (; s.MbX < s.MbWidth; s.MbX++)
            {
                UpdateBlockIndex(s);

                if (v.Fcm == ILACE_FIELD || v.SkipIsRaw != 0 || v.DmbIsRaw != 0)
                {
                    if (GetBitsLeft(v.Gb) < 1)
                    {
                        ErAddSlice(s.Er, 0, s.StartMbY, s.MbX, s.MbY, 2 | 4 | 8);
                        return;
                    }
                }

                if (v.Fcm == ILACE_FIELD)
                {
                    Vc1DecodeBMbIntfi(v);
                    if (v.LoopFilter != 0)
                        Vc1BIntfiLoopFilter(v);
                }
                else if (v.Fcm == ILACE_FRAME)
                {
                    Vc1DecodeBMbIntfr(v);
                    if (v.LoopFilter != 0)
                        Vc1PIntfrLoopFilter(v);
                }
                else
                {
                    Vc1DecodeBMb(v);
                    if (v.LoopFilter != 0)
                        Vc1ILoopFilter(v);
                }
                if (GetBitsLeft(v.Gb) < 0 || GetBitsCount(v.Gb) < 0)
                {
                    // TODO: may need modification to handle slice coding
                    ErAddSlice(s.Er, 0, s.StartMbY, s.MbX, s.MbY, 2 | 4 | 8);
                    return;
                }
            }
            v.CbpBase.CopyFrom(v.Cbp - s.MbStride, s.MbStride * 2);
            v.TtblkBase.CopyFrom(v.Ttblk - s.MbStride, s.MbStride * 2);
            v.IsIntraBase.CopyFrom(v.IsIntra - s.MbStride, (int)(1UL * 2UL * (ulong)s.MbStride));
            s.FirstSliceLine = 0;
        }
        ErAddSlice(s.Er, 0, s.StartMbY << v.FieldMode, s.MbWidth - 1, (s.EndMbY << v.FieldMode) - 1, 16 | 32 | 64);
    }

    internal static void Vc1DecodeSkipBlocks(VC1Context v)
    {
        MpvCtx s = v.S;

        if (v.S.LastPic.Data[0].IsNull)
            return;

        ErAddSlice(s.Er, 0, s.StartMbY, s.MbWidth - 1, s.EndMbY - 1, 16 | 32 | 64);
        s.FirstSliceLine = 1;
        for (s.MbY = s.StartMbY; s.MbY < s.EndMbY; s.MbY++)
        {
            s.MbX = 0;
            InitBlockIndex(v);
            UpdateBlockIndex(s);
            s.Dest[0].CopyFrom(s.LastPic.Data[0] + s.MbY * 16 * s.Linesize, s.Linesize * 16);
            s.Dest[1].CopyFrom(s.LastPic.Data[1] + s.MbY * 8 * s.Uvlinesize, s.Uvlinesize * 8);
            s.Dest[2].CopyFrom(s.LastPic.Data[2] + s.MbY * 8 * s.Uvlinesize, s.Uvlinesize * 8);
            s.FirstSliceLine = 0;
        }
    }

    internal static void Vc1DecodeBlocks(VC1Context v)
    {
        v.Esc3LevelLength = 0;
        if (v.X8Type != 0)
        {
            DecodeX8(v);

            ErAddSlice(v.S.Er, 0, 0, (v.S.MbX >> 1) - 1, (v.S.MbY >> 1) - 1, 16 | 32 | 64);
        }
        else
        {
            v.CurBlkIdx = 0;
            v.LeftBlkIdx = -1;
            v.TopleftBlkIdx = 1;
            v.TopBlkIdx = 2;
            switch ((uint)v.S.PictType)
            {
                case (uint)AV_PICTURE_TYPE_I:
                    if (v.Profile == PROFILE_ADVANCED)
                        Vc1DecodeIBlocksAdv(v);
                    else
                        Vc1DecodeIBlocks(v);
                    break;
                case (uint)AV_PICTURE_TYPE_P:
                    if (v.PFrameSkipped != 0)
                        Vc1DecodeSkipBlocks(v);
                    else
                        Vc1DecodePBlocks(v);
                    break;
                case (uint)AV_PICTURE_TYPE_B:
                    if (v.BiType != 0)
                    {
                        if (v.Profile == PROFILE_ADVANCED)
                            Vc1DecodeIBlocksAdv(v);
                        else
                            Vc1DecodeIBlocks(v);
                    }
                    else
                        Vc1DecodeBBlocks(v);
                    break;
            }
        }
    }
}
