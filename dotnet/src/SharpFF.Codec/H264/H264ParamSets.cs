// Port of libavcodec/h264_ps.c, h2645_vui.c and h2645data.c (LGPL-2.1-or-later).
using SharpFF.Util;

namespace SharpFF.Codec.H264;

/// <summary>Sequence parameter set.</summary>
public sealed class H264Sps
{
    public int SpsId, ProfileIdc, LevelIdc, ChromaFormatIdc;
    public bool TransformBypass;
    public int Log2MaxFrameNum, PocType, Log2MaxPocLsb;
    public bool DeltaPicOrderAlwaysZero;
    public int OffsetForNonRefPic, OffsetForTopToBottomField, PocCycleLength;
    public int[] OffsetForRefFrame = [];
    public int RefFrameCount;
    public bool GapsInFrameNumAllowed;
    public int MbWidth, MbHeight;
    public int FrameMbsOnly;
    public bool MbAff, Direct8x8Inference;
    public int CropLeft, CropRight, CropTop, CropBottom;
    public bool VuiPresent;
    // VUI
    public Rational Sar = new(0, 1);
    public bool VideoSignalTypePresent, ColourDescriptionPresent;
    public int VideoFullRange = -1;
    public int ColourPrimaries, Transfer, Matrix = 2, ChromaLocation;
    public bool TimingInfoPresent, FixedFrameRate;
    public uint NumUnitsInTick, TimeScale;
    public bool BitstreamRestriction;
    public int NumReorderFrames, MaxDecFrameBuffering;
    public bool ScalingMatrixPresent;
    public readonly byte[] ScalingMatrix4 = new byte[6 * 16];
    public readonly byte[] ScalingMatrix8 = new byte[6 * 64];
    public bool NalHrd, VclHrd, PicStructPresent;
    public int TimeOffsetLength = 24, CpbCnt, InitialCpbRemovalDelayLength, CpbRemovalDelayLength, DpbOutputDelayLength;
    public int BitDepthLuma, BitDepthChroma;
    public bool ResidualColorTransform;
    public int ConstraintSetFlags;
    public uint PayloadCrc;
    /// <summary>RBSP payload after the NAL header, plus the reader's exact bit size: identifies repeats.</summary>
    public byte[] Data = [];
    public int DataBits;

    /// <summary>ff_h264_get_profile.</summary>
    public int Profile => ProfileIdc switch
    {
        66 => ProfileIdc | ((ConstraintSetFlags & 2) != 0 ? 1 << 9 : 0),
        110 or 122 or 244 => ProfileIdc | ((ConstraintSetFlags & 8) != 0 ? 1 << 11 : 0),
        _ => ProfileIdc,
    };
}

/// <summary>Picture parameter set.</summary>
public sealed class H264Pps
{
    public int PpsId, SpsId;
    public bool Cabac;
    public int PicOrderPresent;
    public int RefCount0, RefCount1;
    public int WeightedPred, WeightedBipredIdc;
    public int InitQp, InitQs;
    public int ChromaQpOffset0, ChromaQpOffset1;
    public bool DeblockingParamsPresent, ConstrainedIntraPred, RedundantPicCntPresent;
    public bool Transform8x8Mode;
    public readonly byte[] ScalingMatrix4 = new byte[6 * 16];
    public readonly byte[] ScalingMatrix8 = new byte[6 * 64];
    /// <summary>chroma_qp_table[2][QP_MAX_NUM + 1], flattened with a stride of 128.</summary>
    public readonly byte[] ChromaQpTable = new byte[256];
    public bool ChromaQpDiff;
    /// <summary>dequant4_coeff[i][qp * 16 + x], dequant8_coeff[i][qp * 64 + x].</summary>
    public readonly int[][] Dequant4 = new int[6][];
    public readonly int[][] Dequant8 = new int[6][];
    public H264Sps Sps = null!;
    public byte[] Data = [];
    public int DataBits;
}

public sealed class H264ParamSets
{
    public const int MaxSps = 32, MaxPps = 256, MaxDpbFrames = 16;

    public readonly H264Sps?[] SpsList = new H264Sps?[MaxSps];
    /// <summary>AV_CODEC_FLAG2_IGNORE_CROP.</summary>
    public bool IgnoreCrop;
    /// <summary>-strict strict or higher.</summary>
    public bool Strict;
    public readonly H264Pps?[] PpsList = new H264Pps?[MaxPps];
    public H264Pps? Pps;
    public H264Sps? Sps;

    private static ReadOnlySpan<int> LevelMaxDpbMbs =>
    [
        10, 396, 11, 900, 12, 2376, 13, 2376, 20, 2376, 21, 4752, 22, 8100, 30, 8100, 31, 18000, 32, 20480,
        40, 32768, 41, 32768, 42, 34816, 50, 110400, 51, 184320, 52, 184320,
    ];

    private static ReadOnlySpan<byte> PixelAspect =>
    [
        0, 1, 1, 1, 12, 11, 10, 11, 16, 11, 40, 33, 24, 11, 20, 11, 32, 11, 80, 33, 18, 11, 15, 11, 64, 33, 160, 99,
        4, 3, 3, 2, 2, 1,
    ];

    private static bool DecodeHrd(ref H264Bits gb, H264Sps sps)
    {
        int count = gb.Ue31() + 1;
        if ((uint)count > 32) return false;
        gb.Get(8);
        for (int i = 0; i < count; i++)
        {
            gb.UeLong();
            gb.UeLong();
            gb.Get1();
        }
        sps.InitialCpbRemovalDelayLength = gb.Get(5) + 1;
        sps.CpbRemovalDelayLength = gb.Get(5) + 1;
        sps.DpbOutputDelayLength = gb.Get(5) + 1;
        sps.TimeOffsetLength = gb.Get(5);
        sps.CpbCnt = count;
        return true;
    }

    private static void DecodeCommonVui(ref H264Bits gb, H264Sps sps)
    {
        if (gb.Get1() != 0)
        {
            int idc = gb.Get(8);
            if (idc < PixelAspect.Length / 2) sps.Sar = new(PixelAspect[idc * 2], PixelAspect[idc * 2 + 1]);
            else if (idc == 255)
            {
                int n = gb.Get(16), d = gb.Get(16);
                sps.Sar = n == 0 || d == 0 ? new(0, 1) : new(n, d);
            }
        }
        if (gb.Get1() != 0) gb.Get1(); // overscan
        sps.VideoSignalTypePresent = gb.Get1() != 0;
        if (sps.VideoSignalTypePresent)
        {
            gb.Get(3);
            sps.VideoFullRange = gb.Get1();
            sps.ColourDescriptionPresent = gb.Get1() != 0;
            if (sps.ColourDescriptionPresent)
            {
                int pri = gb.Get(8), trc = gb.Get(8), spc = gb.Get(8);
                sps.ColourPrimaries = pri is (>= 1 and <= 12 and not 3) or 22 ? pri : 2;
                sps.Transfer = trc is >= 1 and <= 18 and not 3 ? trc : 2;
                sps.Matrix = spc is >= 0 and <= 17 and not 3 ? spc : 2;
            }
        }
        if (gb.Get1() != 0)
        {
            int top = gb.Ue31();
            gb.Ue31();
            sps.ChromaLocation = (uint)top <= 5 ? top + 1 : 0;
        }
        else sps.ChromaLocation = 1;
    }

    private static bool DecodeVui(ref H264Bits gb, H264Sps sps)
    {
        DecodeCommonVui(ref gb, sps);
        if (gb.Peek(1) != 0 && gb.Left < 10) return true; // truncated VUI
        sps.TimingInfoPresent = gb.Get1() != 0;
        if (sps.TimingInfoPresent)
        {
            uint units = gb.GetLong(32), scale = gb.GetLong(32);
            if (units == 0 || scale == 0) sps.TimingInfoPresent = false;
            else (sps.NumUnitsInTick, sps.TimeScale) = (units, scale);
            sps.FixedFrameRate = gb.Get1() != 0;
        }
        sps.NalHrd = gb.Get1() != 0;
        if (sps.NalHrd && !DecodeHrd(ref gb, sps)) return false;
        sps.VclHrd = gb.Get1() != 0;
        if (sps.VclHrd && !DecodeHrd(ref gb, sps)) return false;
        if (sps.NalHrd || sps.VclHrd) gb.Get1();
        sps.PicStructPresent = gb.Get1() != 0;
        if (gb.Left == 0) return true;
        sps.BitstreamRestriction = gb.Get1() != 0;
        if (sps.BitstreamRestriction)
        {
            gb.Get1();
            for (int i = 0; i < 4; i++) gb.Ue31();
            sps.NumReorderFrames = gb.Ue31();
            sps.MaxDecFrameBuffering = gb.Ue31();
            if (gb.Left < 0)
            {
                sps.NumReorderFrames = 0;
                sps.BitstreamRestriction = false;
            }
            if ((uint)sps.NumReorderFrames > 16) return false;
        }
        return true;
    }

    private static bool DecodeScalingList(ref H264Bits gb, Span<byte> factors, ReadOnlySpan<byte> jvt, ReadOnlySpan<byte> fallback)
    {
        int size = factors.Length, last = 8, next = 8;
        var scan = size == 16 ? H264Tables.ZigzagScan : H264Tables.ZigzagDirect;
        if (gb.Get1() == 0)
        {
            fallback.CopyTo(factors);
            return true;
        }
        for (int i = 0; i < size; i++)
        {
            if (next != 0)
            {
                int v = gb.Se();
                if (v is < -128 or > 127) return false;
                next = (last + v) & 0xff;
            }
            if (i == 0 && next == 0)
            {
                jvt.CopyTo(factors);
                break;
            }
            last = next != 0 ? next : last;
            factors[scan[i]] = (byte)last;
        }
        return true;
    }

    /// <summary>Returns &lt;0 on error, 1 if an SPS matrix was filled, else 0.</summary>
    private static int DecodeScalingMatrices(ref H264Bits gb, H264Sps sps, H264Pps? pps, bool present, byte[] m4, byte[] m8)
    {
        if (!present) return 0;
        bool fallbackSps = pps is not null && sps.ScalingMatrixPresent;
        ReadOnlySpan<byte> d4 = H264Tables.DefaultScaling4, d8 = H264Tables.DefaultScaling8;
        bool ok = true;
        for (int i = 0; i < 6; i++)
        {
            var jvt = d4.Slice(i / 3 * 16, 16);
            var fb = i % 3 != 0 ? m4.AsSpan((i - 1) * 16, 16) : fallbackSps ? sps.ScalingMatrix4.AsSpan(i * 16, 16) : jvt;
            ok &= DecodeScalingList(ref gb, m4.AsSpan(i * 16, 16), jvt, fb);
        }
        if (pps is null || pps.Transform8x8Mode)
        {
            for (int k = 0; k < (sps.ChromaFormatIdc == 3 ? 6 : 2); k++)
            {
                int i = (k & 1) * 3 + k / 2;
                var jvt = d8.Slice((k & 1) * 64, 64);
                var fb = k >= 2 ? m8.AsSpan((i - 1) * 64, 64) : fallbackSps ? sps.ScalingMatrix8.AsSpan(i * 64, 64) : jvt;
                ok &= DecodeScalingList(ref gb, m8.AsSpan(i * 64, 64), jvt, fb);
            }
        }
        return !ok ? -1 : pps is null ? 1 : 0;
    }

    /// <summary>ff_h264_decode_seq_parameter_set. <paramref name="gb"/> is positioned after the NAL header.</summary>
    public bool DecodeSps(ref H264Bits gb, bool ignoreTruncation, uint codecTag = 0)
    {
        int start = gb.Pos >> 3, bits = gb.Left;
        var payload = gb.Buf.AsSpan(start, Math.Min((bits + 7) >> 3, 4096));
        var s = new H264Sps();
        s.ProfileIdc = gb.Get(8);
        for (int i = 0; i < 6; i++) s.ConstraintSetFlags |= gb.Get1() << i;
        gb.Skip(2);
        s.LevelIdc = gb.Get(8);
        s.SpsId = gb.Ue31();
        if ((uint)s.SpsId >= MaxSps) return false;

        if (SpsList[s.SpsId] is { } old && old.DataBits == bits && payload.SequenceEqual(old.Data)) return true;

        s.ScalingMatrix4.AsSpan().Fill(16);
        s.ScalingMatrix8.AsSpan().Fill(16);
        if (s.ProfileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 144)
        {
            s.ChromaFormatIdc = gb.Ue31();
            if ((uint)s.ChromaFormatIdc > 3) return false;
            if (s.ChromaFormatIdc == 3)
            {
                s.ResidualColorTransform = gb.Get1() != 0;
                if (s.ResidualColorTransform) return false; // separate colour planes are not supported
            }
            s.BitDepthLuma = gb.Ue31() + 8;
            s.BitDepthChroma = gb.Ue31() + 8;
            if (s.BitDepthChroma != s.BitDepthLuma) return false;
            if (s.BitDepthLuma is < 8 or > 14) return false;
            s.TransformBypass = gb.Get1() != 0;
            int ret = DecodeScalingMatrices(ref gb, s, null, gb.Get1() != 0, s.ScalingMatrix4, s.ScalingMatrix8);
            if (ret < 0) return false;
            s.ScalingMatrixPresent = ret != 0;
        }
        else
        {
            s.ChromaFormatIdc = 1;
            s.BitDepthLuma = s.BitDepthChroma = 8;
        }

        int log2 = gb.Ue31();
        if (log2 is < 0 or > 12) return false;
        s.Log2MaxFrameNum = log2 + 4;
        s.PocType = gb.Ue31();
        if (s.PocType == 0)
        {
            uint t = (uint)gb.Ue31();
            if (t > 12) return false;
            s.Log2MaxPocLsb = (int)t + 4;
        }
        else if (s.PocType == 1)
        {
            s.DeltaPicOrderAlwaysZero = gb.Get1() != 0;
            s.OffsetForNonRefPic = gb.SeLong();
            s.OffsetForTopToBottomField = gb.SeLong();
            if (s.OffsetForNonRefPic == int.MinValue || s.OffsetForTopToBottomField == int.MinValue) return false;
            s.PocCycleLength = gb.Ue();
            if ((uint)s.PocCycleLength >= 256) return false;
            s.OffsetForRefFrame = new int[s.PocCycleLength];
            for (int i = 0; i < s.PocCycleLength; i++)
            {
                s.OffsetForRefFrame[i] = gb.SeLong();
                if (s.OffsetForRefFrame[i] == int.MinValue) return false;
            }
        }
        else if (s.PocType != 2) return false;

        s.RefFrameCount = gb.Ue31();
        if (codecTag == ('S' | 'M' << 8 | 'V' << 16 | (uint)'2' << 24)) s.RefFrameCount = Math.Max(2, s.RefFrameCount);
        if (s.RefFrameCount > MaxDpbFrames) return false;
        s.GapsInFrameNumAllowed = gb.Get1() != 0;
        s.MbWidth = gb.Ue() + 1;
        s.MbHeight = gb.Ue() + 1;
        s.FrameMbsOnly = gb.Get1();
        if (s.MbWidth <= 0 || s.MbHeight <= 0) return false;
        s.MbHeight *= 2 - s.FrameMbsOnly;
        if (s.FrameMbsOnly == 0) s.MbAff = gb.Get1() != 0;
        // av_image_check_size
        if ((long)(16 * s.MbWidth + 128) * (16 * s.MbHeight + 128) >= int.MaxValue / 8) return false;

        s.Direct8x8Inference = gb.Get1() != 0;
        if (gb.Get1() != 0)
        {
            uint l = (uint)gb.Ue(), r = (uint)gb.Ue(), t = (uint)gb.Ue(), b = (uint)gb.Ue();
            int stepX = s.ChromaFormatIdc is 1 or 2 ? 2 : 1;
            int stepY = (2 - s.FrameMbsOnly) << (s.ChromaFormatIdc == 1 ? 1 : 0);
            uint maxX = (uint)(int.MaxValue / 4 / stepX), maxY = (uint)(int.MaxValue / 4 / stepY);
            if (IgnoreCrop) (l, r, t, b) = (0, 0, 0, 0);
            if (l > maxX || r > maxX || t > maxY || b > maxY ||
                (l + r) * (uint)stepX >= (uint)(16 * s.MbWidth) || (t + b) * (uint)stepY >= (uint)(16 * s.MbHeight)) return false;
            s.CropLeft = (int)l * stepX;
            s.CropRight = (int)r * stepX;
            s.CropTop = (int)t * stepY;
            s.CropBottom = (int)b * stepY;
        }
        s.VuiPresent = gb.Get1() != 0;
        if (s.VuiPresent && !DecodeVui(ref gb, s)) return false;
        if (gb.Left < 0 && !ignoreTruncation) return false;

        // derive the maximum delay from the level if it is not stored
        if (!s.BitstreamRestriction && (s.RefFrameCount != 0 || Strict))
        {
            s.NumReorderFrames = MaxDpbFrames - 1;
            for (int i = 0; i < LevelMaxDpbMbs.Length; i += 2)
                if (LevelMaxDpbMbs[i] == s.LevelIdc)
                {
                    s.NumReorderFrames = Math.Min(LevelMaxDpbMbs[i + 1] / (s.MbWidth * s.MbHeight), s.NumReorderFrames);
                    break;
                }
        }

        s.Data = payload.ToArray();
        s.DataBits = bits;
        uint crc = Crc.Crc32IeeeLe.Update(0, s.Data);
        if ((bits & 7) == 0 && s.Data.Length < 4096 - 1) crc = Crc.Crc32IeeeLe.Update(crc, [0x80]); // re-added stop bit
        s.PayloadCrc = crc;
        SpsList[s.SpsId] = s;
        return true;
    }

    private static void InitDequant(H264Pps pps, H264Sps sps)
    {
        int maxQp = 51 + 6 * (sps.BitDepthLuma - 8);
        for (int i = 0; i < 6; i++)
        {
            int[]? t = null;
            for (int j = 0; j < i && t is null; j++)
                if (pps.ScalingMatrix4.AsSpan(j * 16, 16).SequenceEqual(pps.ScalingMatrix4.AsSpan(i * 16, 16))) t = pps.Dequant4[j];
            if (t is null)
            {
                t = new int[(maxQp + 4) * 16]; // chroma 4:2:2 DC uses qp + 3
                for (int q = 0; q < maxQp + 1; q++)
                    for (int x = 0; x < 16; x++)
                        t[q * 16 + ((x >> 2) | ((x << 2) & 0xF))] =
                            H264Tables.Dequant4Init[q % 6 * 3 + (x & 1) + ((x >> 2) & 1)] * pps.ScalingMatrix4[i * 16 + x] << (q / 6 + 2);
            }
            pps.Dequant4[i] = t;
        }
        // the C tables are sized for the maximum bit depth, so qp + 3 reads the zero rows above max_qp
        if (pps.Transform8x8Mode)
        {
            for (int i = 0; i < 6; i++)
            {
                int[]? t = null;
                for (int j = 0; j < i && t is null; j++)
                    if (pps.ScalingMatrix8.AsSpan(j * 64, 64).SequenceEqual(pps.ScalingMatrix8.AsSpan(i * 64, 64))) t = pps.Dequant8[j];
                if (t is null)
                {
                    t = new int[(maxQp + 1) * 64];
                    for (int q = 0; q < maxQp + 1; q++)
                        for (int x = 0; x < 64; x++)
                            t[q * 64 + ((x >> 3) | ((x & 7) << 3))] =
                                H264Tables.Dequant8Init[q % 6 * 6 + H264Tables.Dequant8InitScan[((x >> 1) & 12) | (x & 3)]] *
                                pps.ScalingMatrix8[i * 64 + x] << (q / 6);
                }
                pps.Dequant8[i] = t;
            }
        }
        if (sps.TransformBypass)
            for (int i = 0; i < 6; i++)
            {
                pps.Dequant4[i].AsSpan(0, 16).Fill(1 << 6);
                if (pps.Transform8x8Mode) pps.Dequant8[i].AsSpan(0, 64).Fill(1 << 6);
            }
    }

    private static ReadOnlySpan<byte> ChromaQp8 =>
    [
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29,
        29, 30, 31, 32, 32, 33, 34, 34, 35, 35, 36, 36, 37, 37, 37, 38, 38, 38, 39, 39, 39, 39,
    ];

    private static void BuildQpTable(H264Pps pps, int t, int index, int depth)
    {
        int bd = 6 * (depth - 8), maxQp = 51 + bd;
        for (int i = 0; i <= maxQp; i++)
        {
            int q = Math.Clamp(i + index, 0, maxQp);
            pps.ChromaQpTable[t * 128 + i] = (byte)(q < bd ? q : ChromaQp8[q - bd] + bd);
        }
    }

    /// <summary>ff_h264_decode_picture_parameter_set.</summary>
    /// <param name="extension">Read the part after redundant_pic_cnt_present_flag.</param>
    public bool DecodePps(ref H264Bits gb, bool extension = true)
    {
        int start = gb.Pos >> 3, end = gb.End, bits = gb.Left;
        int id = gb.Ue();
        if ((uint)id >= MaxPps) return false;
        int spsId = gb.Ue31();
        if ((uint)spsId >= MaxSps || SpsList[spsId] is not { } sps) return false;
        var payload = gb.Buf.AsSpan(start, (bits + 7) >> 3);
        if (PpsList[id] is { } old && old.Sps == sps && old.DataBits == bits && payload.SequenceEqual(old.Data)) return true;

        var p = new H264Pps { PpsId = id, SpsId = spsId, Sps = sps };
        if (sps.BitDepthLuma is 11 or 13 or > 14) return false;
        p.Cabac = gb.Get1() != 0;
        p.PicOrderPresent = gb.Get1();
        if (gb.Ue() + 1 > 1) return false; // FMO is not supported
        p.RefCount0 = gb.Ue() + 1;
        p.RefCount1 = gb.Ue() + 1;
        if ((uint)(p.RefCount0 - 1) > 31 || (uint)(p.RefCount1 - 1) > 31) return false;
        int bd = 6 * (sps.BitDepthLuma - 8);
        p.WeightedPred = gb.Get1();
        p.WeightedBipredIdc = gb.Get(2);
        p.InitQp = gb.Se() + 26 + bd;
        p.InitQs = gb.Se() + 26 + bd;
        p.ChromaQpOffset0 = gb.Se();
        if (p.ChromaQpOffset0 is < -12 or > 12) return false;
        p.DeblockingParamsPresent = gb.Get1() != 0;
        p.ConstrainedIntraPred = gb.Get1() != 0;
        p.RedundantPicCntPresent = gb.Get1() != 0;
        sps.ScalingMatrix4.CopyTo(p.ScalingMatrix4, 0);
        sps.ScalingMatrix8.CopyTo(p.ScalingMatrix8, 0);
        bool noMore = sps.ProfileIdc is 66 or 77 or 88 && (sps.ConstraintSetFlags & 7) != 0;
        if (extension && end - gb.Pos > 0 && !noMore)
        {
            p.Transform8x8Mode = gb.Get1() != 0;
            if (DecodeScalingMatrices(ref gb, sps, p, gb.Get1() != 0, p.ScalingMatrix4, p.ScalingMatrix8) < 0) return false;
            p.ChromaQpOffset1 = gb.Se();
            if (p.ChromaQpOffset1 is < -12 or > 12) return false;
        }
        else p.ChromaQpOffset1 = p.ChromaQpOffset0;
        BuildQpTable(p, 0, p.ChromaQpOffset0, sps.BitDepthLuma);
        BuildQpTable(p, 1, p.ChromaQpOffset1, sps.BitDepthLuma);
        InitDequant(p, sps);
        p.ChromaQpDiff = p.ChromaQpOffset0 != p.ChromaQpOffset1;
        p.Data = payload.ToArray();
        p.DataBits = bits;
        PpsList[id] = p;
        return true;
    }
}
