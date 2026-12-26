// Port of libavcodec/msmpeg4enc.c, wmv2enc.c and the encoder side of msmpeg4.c (LGPL-2.1-or-later).
using System.Numerics;
using SharpFF.Codec.Mpeg4;
using SharpFF.Util;

namespace SharpFF.Codec.MpegEncode;

internal sealed partial class MpvContext
{
    /// <summary>ff_mpeg4_clean_buffers.</summary>
    public void CleanAc()
    {
        int l = B8Stride, c = MbStride, u = BIdx + 2 * MbHeight * l + MbY * c + MbX - 1;
        AcVal.AsSpan((BIdx + (2 * MbY - 1) * l + MbX * 2 - 1) * 16, (2 * l + 1) * 16).Clear();
        AcVal.AsSpan(u * 16, (c + 1) * 16).Clear();
        AcVal.AsSpan((u + c * (MbHeight + 1)) * 16, (c + 1) * 16).Clear();
        LastMv[0] = LastMv[1] = LastMv[4] = LastMv[5] = 0;
    }
}

/// <summary>Microsoft MPEG-4 versions 2 and 3, WMV1 (version 4) and WMV2 (version 5).</summary>
internal sealed class MsMpeg4Encoder : MpvEnc
{
    private const int V2 = 2, V3 = 3, Wmv1 = 4, Wmv2 = 5, DcMax = 119, Max = 65;

    private static readonly EncRl[] s_rl =
    [
        new(Mpeg4Tables.Ms0Vlc, Mpeg4Tables.Ms0Run, Mpeg4Tables.Ms0Level, 85),
        new(Mpeg4Tables.Ms2Vlc, Mpeg4Tables.Ms2Run, Mpeg4Tables.Ms2Level, 119),
        new(Mpeg4Tables.Mpeg4IntraVlc, Mpeg4Tables.Mpeg4IntraRun, Mpeg4Tables.Mpeg4IntraLevel, 67),
        new(Mpeg4Tables.Ms1Vlc, Mpeg4Tables.Ms1Run, Mpeg4Tables.Ms1Level, 81),
        new(Mpeg4Tables.Ms4Vlc, Mpeg4Tables.Ms4Run, Mpeg4Tables.Ms4Level, 99),
        H263Enc.Inter,
    ];
    /// <summary>rl_length [table][(level * 65 + run) * 2 + last].</summary>
    private static readonly byte[][] s_rlLength = [.. s_rl.Select(Lengths)];
    /// <summary>[table][mx * 64 + my] = code &lt;&lt; 8 | bits.</summary>
    private static readonly uint[][] s_mv = [MvTable(Mpeg4Tables.MsMv0, Mpeg4Tables.MsMv0Lens, 0, 20), MvTable(Mpeg4Tables.MsMv1, Mpeg4Tables.MsMv1Lens, 0xB, 16)];
    private static readonly uint[] s_v2Lum = V2Dc(Mpeg4Tables.DcTabLum), s_v2Chroma = V2Dc(Mpeg4Tables.DcTabChrom);
    private static readonly byte[] s_wmv1Scan = Mpeg4Tables.Wmv1Scan.ToArray();

    /// <summary>ac_stats [intra][chroma][level][run][last].</summary>
    private readonly int[] _stats = new int[4 * Max * Max * 2];
    private readonly int _version;
    private int _rlIndex, _rlChroma, _sliceHeight, _cbpTable;
    private bool _interIntra;

    public MsMpeg4Encoder(CodecParameters par, Rational tb, CodecOptions o, int version) : base(par, tb, o) => MsVersion = _version = version;

    protected override MpvEnc NewInstance(CodecParameters par, Rational timeBase, CodecOptions options) => new MsMpeg4Encoder(par, timeBase, options, _version);

    // ---------------------------------------------------------------- tables

    private static byte[] Lengths(EncRl rl)
    {
        var t = new byte[Max * Max * 2];
        for (int level = 1; level < Max; level++)
            for (int run = 0; run < Max; run++)
                for (int last = 0; last < 2; last++) t[(level * Max + run) * 2 + last] = (byte)CodeSize(rl, last, run, level);
        return t;
    }

    private static int Find(EncRl rl, int last, int run, int level) => run < 64 ? rl.Index(last, run, level) : rl.N;
    private static int MaxLevel(EncRl rl, int last, int run) => run < 64 ? rl.MaxLevel[last * 64 + run] : 0;
    private static int MaxRun(EncRl rl, int last, int level) => level < 64 ? rl.MaxRun[last * 64 + level] : 0;

    /// <summary>get_size_of_code (inter).</summary>
    private static int CodeSize(EncRl rl, int last, int run, int level)
    {
        int code = Find(rl, last, run, level), size = rl.Bits(code);
        if (code != rl.N) return size + 1;
        int l = level - MaxLevel(rl, last, run);
        if (l >= 1 && (code = Find(rl, last, run, l)) != rl.N) return size + 2 + rl.Bits(code);
        size++;
        int r = run - MaxRun(rl, last, level) - 1;
        if (level <= 64 && r >= 0 && (code = Find(rl, last, r, level)) != rl.N) return size + 2 + rl.Bits(code);
        return size + 16;
    }

    private static uint[] MvTable(ReadOnlySpan<ushort> syms, ReadOnlySpan<byte> lens, uint escCode, int escLen)
    {
        var t = new uint[4096];
        for (uint i = 0; i < 4096; i++) t[i] = escCode << 20 | i << 8 | (uint)escLen;
        uint code = 0;
        for (int i = 0; i < syms.Length; i++)
        {
            int len = lens[i];
            t[syms[i] >> 8 << 6 | syms[i] & 0xFF] = code >> (24 - len) | (uint)len;
            code += 1u << (32 - len);
        }
        t[0] = escCode << 20 | (uint)escLen;
        return t;
    }

    /// <summary>init_h263_dc_for_msmpeg4.</summary>
    private static uint[] V2Dc(ReadOnlySpan<byte> sizes)
    {
        var t = new uint[512];
        for (int level = -256; level < 256; level++)
        {
            int size = 32 - BitOperations.LeadingZeroCount((uint)Math.Abs(level)), l = level < 0 ? -level ^ (1 << size) - 1 : level;
            int code = sizes[2 * size], n = sizes[2 * size + 1];
            code ^= (1 << n) - 1;
            if (size > 0)
            {
                code = code << size | l;
                n += size;
                if (size > 8)
                {
                    code = code << 1 | 1;
                    n++;
                }
            }
            t[level + 256] = (uint)code << 8 | (uint)n;
        }
        return t;
    }

    // ---------------------------------------------------------------- initialisation

    protected override void Setup()
    {
        Format = OutFormat.H263;
        LowDelay = true;
        FlipFlopRounding = _version >= V3;
        var s = Main;
        s.H263Pred = 1;
        s.UnrestrictedMv = true;
    }

    protected override void InitCodec()
    {
        var s = Main;
        if (_version == V3)
        {
            s.YDcScaleTable = Mpeg4Tables.YDcScale.ToArray();
            s.CDcScaleTable = Mpeg4Tables.CDcScale.ToArray();
        }
        if (_version < Wmv1) return;
        if (_version == Wmv2)
        {
            IdctAlgo = IdctKind.Wmv2;
            SetPermutation();
        }
        s.YDcScaleTable = Mpeg4Tables.Wmv1YDcScale.ToArray();
        s.CDcScaleTable = Mpeg4Tables.Wmv1CDcScale.ToArray();
        IntraScan = new(s_wmv1Scan.AsSpan(64, 64), Perm);
        InterScan = new(s_wmv1Scan.AsSpan(0, 64), Perm);
        (MinQCoeff, MaxQCoeff) = (-255, 255);
    }

    protected override void Finish()
    {
        if (_version != Wmv2) return;
        var pb = new PutBits(new byte[16], 0, 16);
        pb.Put(5, TimeBase.Den / TimeBase.Num & 31);
        pb.Put(11, (int)Math.Min(Opt.BitRate / 1024, 2047));
        pb.Put(1, 1);
        pb.Put(1, LoopFilter ? 1 : 0);
        pb.Put(4, 0b1101);
        pb.Put(3, 1);
        pb.Flush();
        Par.ExtraData = pb.Buf[..4];
        _sliceHeight = Main.MbHeight;
    }

    // ---------------------------------------------------------------- headers

    private static void Code012(ref PutBits pb, int n) => pb.Put(n == 0 ? 1 : 2, n == 0 ? 0 : n >= 2 ? 3 : 2);

    private void FindBestTables()
    {
        var s = Main;
        int best = 0, bestSize = int.MaxValue, chromaBest = 0, bestChroma = int.MaxValue;
        bool intra = s.PictType == PictureType.I;
        const int block = Max * Max * 2;
        for (int i = 0; i < 3; i++)
        {
            int size = i > 0 ? 1 : 0, chroma = size;
            byte[] a = s_rlLength[i], b = s_rlLength[i + 3];
            for (int level = 0; level < Max; level++)
                for (int run = 0; run < Max; run++)
                {
                    int before = size + chroma, k = (level * Max + run) * 2;
                    for (int e = k; e < k + 2; e++)
                    {
                        int inter = _stats[e] + _stats[block + e], luma = _stats[2 * block + e], chr = _stats[3 * block + e];
                        size += luma * a[e];
                        if (intra) chroma += chr * b[e];
                        else size += (chr + inter) * b[e];
                    }
                    if (before == size + chroma) break;
                }
            if (size < bestSize) (bestSize, best) = (size, i);
            if (chroma < bestChroma) (bestChroma, chromaBest) = (chroma, i);
        }
        if (!intra) chromaBest = best;
        _stats.AsSpan().Clear();
        (_rlIndex, _rlChroma) = (best, chromaBest);
        if (s.PictType != _lastNonBType) (_rlIndex, _rlChroma) = (2, intra ? 1 : 2);
    }

    private void ExtHeader(ref PutBits pb)
    {
        int fps = Par.FrameRate is { Num: > 0, Den: > 0 } r ? r.Num / r.Den : TimeBase.Den / TimeBase.Num;
        pb.Put(5, Math.Min(fps, 31));
        pb.Put(11, (int)Math.Min(Opt.BitRate / 1024, 2047));
        if (_version >= V3) pb.Put(1, FlipFlopRounding ? 1 : 0);
    }

    protected override void EncodePictureHeader()
    {
        var s = Main;
        ref var pb = ref s.Pb;
        bool intra = s.PictType == PictureType.I;
        s.Esc3LevelLength = 0;
        if (_version == Wmv2)
        {
            pb.Put(1, (int)s.PictType - 1);
            if (intra) pb.Put(7, 0);
            pb.Put(5, s.QScale);
            if (intra)
            {
                pb.Put(2, 0);
                Code012(ref pb, _rlChroma);
                Code012(ref pb, _rlIndex);
                pb.Put(1, 1);
                return;
            }
            pb.Put(2, 0);
            Code012(ref pb, 0);
            _cbpTable = s.QScale > 20 ? 2 : s.QScale > 10 ? 1 : 0;
            pb.Put(1, 0);
            pb.Put(1, 1);
            Code012(ref pb, 0);
            pb.Put(1, 0);
            Code012(ref pb, _rlIndex);
            _rlChroma = _rlIndex;
            pb.Put(2, 3);
            return;
        }
        FindBestTables();
        pb.Put(2, (int)s.PictType - 1);
        pb.Put(5, s.QScale);
        if (_version <= V2) _rlIndex = _rlChroma = 2;
        bool mbac = _version == Wmv1 && Opt.BitRate > 50 * 1024;
        if (_version == Wmv1) _interIntra = s.Width * s.Height < 320 * 240 && Opt.BitRate <= 128 * 1024 && s.PictType == PictureType.P;
        if (intra)
        {
            _sliceHeight = s.MbHeight;
            pb.Put(5, 0x17);
            if (_version == Wmv1)
            {
                ExtHeader(ref pb);
                if (mbac) pb.Put(1, 0);
            }
            if (_version <= V2) return;
            Code012(ref pb, _rlChroma);
            Code012(ref pb, _rlIndex);
            pb.Put(1, 1);
            return;
        }
        pb.Put(1, 1);
        if (mbac) pb.Put(1, 0);
        if (_version <= V2) return;
        Code012(ref pb, _rlIndex);
        pb.Put(2, 3);
    }

    public override void EndThread(MpvContext s)
    {
        if (_version < Wmv1 && s.PictType == PictureType.I) ExtHeader(ref s.Pb);
    }

    // ---------------------------------------------------------------- macroblocks

    private static int Wrap(int v) => v <= -64 ? v + 64 : v >= 64 ? v - 64 : v;

    private static void MotionV2(MpvContext s, int val)
    {
        if (val == 0)
        {
            s.Pb.Put(1, 1);
            return;
        }
        int size = s.FCode - 1;
        val = Wrap(val);
        int sign = val < 0 ? 1 : 0;
        val = Math.Abs(val) - 1;
        int code = (val >> size) + 1;
        s.Pb.Put(Mpeg4Tables.MvTab[2 * code + 1] + 1, Mpeg4Tables.MvTab[2 * code] << 1 | sign);
        if (size > 0) s.Pb.Put(size, val & (1 << size) - 1);
    }

    private static void PutPair(MpvContext s, ReadOnlySpan<uint> t, int i) => s.Pb.Put((int)t[2 * i + 1], t[2 * i]);

    private void InterCbpCode(MpvContext s, int i)
    {
        if (_version == Wmv2) PutPair(s, _cbpTable switch { 0 => Mpeg4Tables.MbNonIntra2, 1 => Mpeg4Tables.MbNonIntra3, _ => Mpeg4Tables.MbNonIntra4 }, i);
        else PutPair(s, Mpeg4Tables.MbNonIntra, i);
    }

    public override void EncodeMacroblock(MpvContext s, int motionX, int motionY)
    {
        if (s.MbX == 0)
        {
            s.FirstSliceLine = _sliceHeight != 0 && s.MbY % _sliceHeight == 0;
            if (s.FirstSliceLine && _version < Wmv1) s.CleanAc();
        }
        int cbp = 0;
        if (s.MbIntra)
        {
            for (int i = 0; i < 6; i++)
                if (s.BlockLastIndex[i] >= 1) cbp |= 32 >> i;
            IntraHeader(s, cbp);
            s.MiscBits += s.BitsDiff();
            for (int i = 0; i < 6; i++) EncodeBlock(s, i);
            s.ITexBits += s.BitsDiff();
            if (_version != Wmv2) s.ICount++;
            return;
        }
        for (int i = 0; i < 6; i++)
            if (s.BlockLastIndex[i] >= 0) cbp |= 32 >> i;
        if (_version != Wmv2)
        {
            if ((cbp | motionX | motionY) == 0)
            {
                s.Pb.Put(1, 1);
                s.LastBits++;
                s.MiscBits++;
                return;
            }
            s.Pb.Put(1, 0);
        }
        int px, py;
        if (_version <= V2)
        {
            int c = cbp & 3, y = (c != 3 ? cbp ^ 0x3C : cbp) >> 2;
            s.Pb.Put(Mpeg4Tables.V2MbType[2 * c + 1], Mpeg4Tables.V2MbType[2 * c]);
            s.Pb.Put(Mpeg4Tables.CbpyTab[2 * y + 1], Mpeg4Tables.CbpyTab[2 * y]);
            s.MiscBits += s.BitsDiff();
            s.PredMotion(0, 0, out px, out py);
            MotionV2(s, motionX - px);
            MotionV2(s, motionY - py);
        }
        else
        {
            InterCbpCode(s, cbp + 64);
            s.MiscBits += s.BitsDiff();
            s.PredMotion(0, 0, out px, out py);
            uint c = s_mv[1][Wrap(motionX - px) + 32 << 6 | Wrap(motionY - py) + 32];
            s.Pb.Put((int)(c & 0xFF), c >> 8);
        }
        s.MvBits += s.BitsDiff();
        for (int i = 0; i < 6; i++) EncodeBlock(s, i);
        s.PTexBits += s.BitsDiff();
    }

    private void IntraHeader(MpvContext s, int cbp)
    {
        ref var pb = ref s.Pb;
        bool intra = s.PictType == PictureType.I;
        int c = cbp & 3;
        if (!intra && _version != Wmv2) pb.Put(1, 0);
        if (_version <= V2)
        {
            if (intra) pb.Put(Mpeg4Tables.V2IntraCbpc[2 * c + 1], Mpeg4Tables.V2IntraCbpc[2 * c]);
            else pb.Put(Mpeg4Tables.V2MbType[2 * c + 9], Mpeg4Tables.V2MbType[2 * c + 8]);
            pb.Put(1, 0);
            pb.Put(Mpeg4Tables.CbpyTab[2 * (cbp >> 2) + 1], Mpeg4Tables.CbpyTab[2 * (cbp >> 2)]);
            return;
        }
        if (intra || _version == Wmv2)
        {
            for (int i = 0; i < 4; i++)
            {
                int xy = s.BlockIndex[i], wrap = s.B8Stride, val = cbp >> (5 - i) & 1;
                byte[] t = s.CodedBlock;
                int a = t[xy - 1], b = t[xy - 1 - wrap], d = t[xy - wrap];
                t[xy] = (byte)val;
                c |= (val ^ (b == d ? a : d)) << (5 - i);
            }
        }
        if (intra) pb.Put(Mpeg4Tables.MsMbI[2 * c + 1], (int)Mpeg4Tables.MsMbI[2 * c]);
        else InterCbpCode(s, cbp);
        pb.Put(1, 0);
        if (_interIntra) pb.Put(Mpeg4Tables.InterIntra[1], Mpeg4Tables.InterIntra[0]);
    }

    private static int GetDc(byte[] src, int o, int stride, int scale)
    {
        int sum = 0;
        for (int y = 0; y < 8; y++)
            foreach (byte v in src.AsSpan(o + y * stride, 8)) sum += v;
        return (sum + (scale >> 1)) / scale;
    }

    /// <summary>ff_msmpeg4_pred_dc.</summary>
    private int PredDc(MpvContext s, int n, int scale)
    {
        int o = s.BlockIndex[n], wrap = n < 4 ? s.B8Stride : s.MbStride, a = s.DcVal[o - 1], b = s.DcVal[o - 1 - wrap], c = s.DcVal[o - wrap];
        if (s.FirstSliceLine && (n & 2) == 0 && _version < Wmv1) b = c = 1024;
        int half = scale >> 1;
        a = (a + half) / scale;
        b = (b + half) / scale;
        c = (c + half) / scale;
        if (_version <= V3) return Math.Abs(a - b) <= Math.Abs(b - c) ? c : a;
        if (_interIntra)
        {
            if (n == 1) return a;
            if (n == 2) return c;
            if (n != 3)
            {
                if (s.MbX == 0) return (1024 + half) / scale;
                var p = s.Cur;
                int stride = n < 4 ? p.Line : p.UvLine, bs = n < 4 ? 16 : 8;
                return GetDc(p.B, p.Plane(n < 4 ? 0 : n - 3) + s.MbY * bs * stride + s.MbX * bs - 8, stride, scale * 8);
            }
        }
        return Math.Abs(a - b) < Math.Abs(b - c) ? c : a;
    }

    private void EncodeDc(MpvContext s, ref PutBits pb, int level, int n)
    {
        int scale = n < 4 ? s.YDcScale : s.CDcScale, pred = PredDc(s, n, scale);
        s.DcVal[s.BlockIndex[n]] = (short)(level * scale);
        level -= pred;
        if (_version <= V2)
        {
            uint c = (n < 4 ? s_v2Lum : s_v2Chroma)[level + 256];
            pb.Put((int)(c & 0xFF), c >> 8);
            return;
        }
        int sign = level < 0 ? 1 : 0;
        level = Math.Abs(level);
        int code = Math.Min(level, DcMax), k = 480 + (n < 4 ? 0 : 240) + 2 * code;
        pb.Put((int)Mpeg4Tables.MsDc[k + 1], Mpeg4Tables.MsDc[k]);
        if (code == DcMax) pb.Put(8, level & 0xFF);
        if (level != 0) pb.Put(1, sign);
    }

    /// <summary>ff_msmpeg4_encode_block.</summary>
    private void EncodeBlock(MpvContext s, int n)
    {
        var pb = s.Pb;
        ReadOnlySpan<short> block = s.Block(n)[..64];
        bool intra = s.MbIntra;
        int i = 0, runDiff, last = s.BlockLastIndex[n];
        EncRl rl;
        ReadOnlySpan<byte> scan;
        if (intra)
        {
            EncodeDc(s, ref pb, block[0], n);
            i = 1;
            rl = s_rl[n < 4 ? _rlIndex : 3 + _rlChroma];
            runDiff = _version >= Wmv1 ? 1 : 0;
            scan = IntraScan.Perm.AsSpan(0, 64);
        }
        else
        {
            rl = s_rl[3 + _rlIndex];
            runDiff = _version > V2 ? 1 : 0;
            scan = InterScan.Perm.AsSpan(0, 64);
        }
        ulong nonZero = (intra ? IntraScan : InterScan).NonZero(block);
        if (_version >= Wmv1 && last > 0)
        {
            last = 63 - BitOperations.LeadingZeroCount(nonZero);
            s.BlockLastIndex[n] = last;
        }
        int prev = i - 1;
        var stats = _stats.AsSpan(((intra ? 2 : 0) + (n > 3 ? 1 : 0)) * Max * Max * 2, Max * Max * 2);
        ulong left = last < i ? 0 : nonZero & ulong.MaxValue >> 63 - last & ulong.MaxValue << i;
        stats[(40 * Max + 63) * 2] += BitOperations.PopCount(left);
        for (; left != 0; left &= left - 1)
        {
            i = BitOperations.TrailingZeroCount(left);
            int slevel = block[scan[i & 63] & 63];
            int run = i - prev - 1, isLast = i == last ? 1 : 0, sign = slevel < 0 ? 1 : 0, level = Math.Abs(slevel);
            prev = i;
            if (level < Max) stats[(level * Max + run) * 2 + isLast]++;
            uint c = rl.Code(isLast, run, level);
            if (c != 0) pb.Put((int)(c & 0xFF), c >> 8 | (uint)sign);
            else Escape(s, ref pb, rl, isLast, run, level, slevel, runDiff);
        }
        s.Pb = pb;
    }

    private void Escape(MpvContext s, ref PutBits pb, EncRl rl, int last, int run, int level, int slevel, int runDiff)
    {
        int sign = slevel < 0 ? 1 : 0, l = level - MaxLevel(rl, last, run);
        pb.Put(rl.EscBits, rl.EscCode);
        uint c = l >= 1 ? rl.Code(last, run, l) : 0;
        if (c != 0)
        {
            pb.Put(1, 1);
            pb.Put((int)(c & 0xFF), c >> 8 | (uint)sign);
            return;
        }
        pb.Put(1, 0);
        int r = level > 64 ? -1 : run - MaxRun(rl, last, level) - runDiff;
        c = r < 0 || _version == Wmv1 && Find(rl, last, r + 1, level) == rl.N ? 0 : rl.Code(last, r, level);
        if (c != 0)
        {
            pb.Put(1, 1);
            pb.Put((int)(c & 0xFF), c >> 8 | (uint)sign);
            return;
        }
        pb.Put(1, 0);
        pb.Put(1, last);
        if (_version < Wmv1)
        {
            pb.Put(6, run);
            pb.Put(8, slevel & 0xFF);
            return;
        }
        if (s.Esc3LevelLength == 0)
        {
            s.Esc3LevelLength = 8;
            pb.Put(s.QScale < 8 ? 6 : 8, 3);
        }
        pb.Put(6, run);
        pb.Put(1, sign);
        pb.Put(8, level & 0xFF);
    }
}
